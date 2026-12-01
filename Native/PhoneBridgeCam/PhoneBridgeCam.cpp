// PhoneBridge Camera: a Windows 11 virtual webcam fed by the iPhone stream.
//
// Windows' camera service (Frame Server) loads this DLL and asks it for frames whenever an app
// opens "PhoneBridge Camera". Frames come from PhoneBridge over loopback (127.0.0.1) as JPEGs,
// are decoded with WIC, fitted into 1280x720, and handed out as NV12 or RGB32.
//
// Pieces: Activate (what Windows creates by CLSID) -> Source (the camera) -> Stream (its video pin).
// PBCam_Start/PBCam_Stop are called by PhoneBridge itself to make the camera appear/disappear.

#include <windows.h>
#include <mfapi.h>
#include <mfidl.h>
#include <mferror.h>
#include <mfvirtualcamera.h>
#include <ks.h>
#include <ksproxy.h>
#include <ksmedia.h>
#include <wincodec.h>
#include <winhttp.h>
#include <wrl/client.h>
#include <wrl/implements.h>
#include <wrl/module.h>
#include <atomic>
#include <mutex>
#include <string>
#include <thread>
#include <vector>

#pragma comment(lib, "mfplat.lib")
#pragma comment(lib, "mfuuid.lib")
#pragma comment(lib, "mfsensorgroup.lib")
#pragma comment(lib, "windowscodecs.lib")
#pragma comment(lib, "winhttp.lib")
#pragma comment(lib, "ole32.lib")
#pragma comment(lib, "advapi32.lib")

using Microsoft::WRL::ComPtr;
using Microsoft::WRL::RuntimeClass;
using Microsoft::WRL::RuntimeClassFlags;
using Microsoft::WRL::ClassicCom;
using Microsoft::WRL::ChainInterfaces;
using Microsoft::WRL::Make;

static const int W = 1280;
static const int H = 720;
static const UINT64 FrameTime = 333333;
static const wchar_t* ClsidStr = L"{7B5C3A2E-4F1D-4C8A-9E2B-6D1F0A3C5B71}";

static HMODULE g_mod = nullptr;

// ======================= frames from PhoneBridge =======================

struct FrameStore {
	std::mutex mtx;
	std::vector<BYTE> bgra = std::vector<BYTE>(W * H * 4, 0);
	ULONGLONG lastTick = 0;
};

static FrameStore g_frames;
static std::atomic<int> g_users{ 0 };
static std::atomic<bool> g_fetching{ false };

static bool HttpGetLatest(HINTERNET con, long long after, std::vector<BYTE>& body, long long& frameNo) {
	std::wstring path = L"/camera/latest?after=" + std::to_wstring(after);
	HINTERNET req = WinHttpOpenRequest(con, L"GET", path.c_str(), nullptr, WINHTTP_NO_REFERER, WINHTTP_DEFAULT_ACCEPT_TYPES, 0);
	if (!req) return false;
	bool ok = false;
	if (WinHttpSendRequest(req, WINHTTP_NO_ADDITIONAL_HEADERS, 0, WINHTTP_NO_REQUEST_DATA, 0, 0, 0) && WinHttpReceiveResponse(req, nullptr)) {
		DWORD status = 0, len = sizeof(status);
		WinHttpQueryHeaders(req, WINHTTP_QUERY_STATUS_CODE | WINHTTP_QUERY_FLAG_NUMBER, WINHTTP_HEADER_NAME_BY_INDEX, &status, &len, WINHTTP_NO_HEADER_INDEX);
		if (status == 200) {
			wchar_t num[32] = {};
			DWORD numLen = sizeof(num);
			if (WinHttpQueryHeaders(req, WINHTTP_QUERY_CUSTOM, L"X-Frame", num, &numLen, WINHTTP_NO_HEADER_INDEX))
				frameNo = _wtoi64(num);
			body.clear();
			DWORD avail = 0;
			while (WinHttpQueryDataAvailable(req, &avail) && avail > 0) {
				std::size_t at = body.size();
				body.resize(at + avail);
				DWORD got = 0;
				if (!WinHttpReadData(req, body.data() + at, avail, &got)) break;
				body.resize(at + got);
			}
			ok = !body.empty();
		}
	}
	WinHttpCloseHandle(req);
	return ok;
}

// Decodes a JPEG and fits it into WxH (keeping its shape; black bars where it doesn't fill).
static bool DecodeFit(IWICImagingFactory* wic, const std::vector<BYTE>& jpeg, std::vector<BYTE>& out) {
	ComPtr<IWICStream> stream;
	ComPtr<IWICBitmapDecoder> dec;
	ComPtr<IWICBitmapFrameDecode> frame;
	ComPtr<IWICFormatConverter> conv;
	ComPtr<IWICBitmapScaler> scaler;
	if (FAILED(wic->CreateStream(&stream))) return false;
	if (FAILED(stream->InitializeFromMemory(const_cast<BYTE*>(jpeg.data()), (DWORD)jpeg.size()))) return false;
	if (FAILED(wic->CreateDecoderFromStream(stream.Get(), nullptr, WICDecodeMetadataCacheOnDemand, &dec))) return false;
	if (FAILED(dec->GetFrame(0, &frame))) return false;
	UINT fw = 0, fh = 0;
	frame->GetSize(&fw, &fh);
	if (!fw || !fh) return false;
	double scale = (std::min)((double)W / fw, (double)H / fh);
	UINT tw = (std::max)(1u, (UINT)(fw * scale)) & ~1u, th = (std::max)(1u, (UINT)(fh * scale)) & ~1u;
	if (FAILED(wic->CreateFormatConverter(&conv))) return false;
	if (FAILED(conv->Initialize(frame.Get(), GUID_WICPixelFormat32bppBGRA, WICBitmapDitherTypeNone, nullptr, 0, WICBitmapPaletteTypeCustom))) return false;
	if (FAILED(wic->CreateBitmapScaler(&scaler))) return false;
	if (FAILED(scaler->Initialize(conv.Get(), tw, th, WICBitmapInterpolationModeLinear))) return false;
	std::vector<BYTE> fit(tw * th * 4);
	if (FAILED(scaler->CopyPixels(nullptr, tw * 4, (UINT)fit.size(), fit.data()))) return false;
	out.assign(W * H * 4, 0);
	UINT ox = (W - tw) / 2, oy = (H - th) / 2;
	for (UINT y = 0; y < th; y++) {
		memcpy(&out[((oy + y) * W + ox) * 4], &fit[y * tw * 4], tw * 4);
	}
	return true;
}

// Runs while any app has the camera open: always asks PhoneBridge for the newest frame only.
static void FetchLoop() {
	CoInitializeEx(nullptr, COINIT_MULTITHREADED);
	ComPtr<IWICImagingFactory> wic;
	CoCreateInstance(CLSID_WICImagingFactory, nullptr, CLSCTX_INPROC_SERVER, IID_PPV_ARGS(&wic));
	HINTERNET ses = WinHttpOpen(L"PhoneBridgeCam", WINHTTP_ACCESS_TYPE_NO_PROXY, WINHTTP_NO_PROXY_NAME, WINHTTP_NO_PROXY_BYPASS, 0);
	if (ses) WinHttpSetTimeouts(ses, 1000, 1000, 3000, 3000);
	HINTERNET con = ses ? WinHttpConnect(ses, L"127.0.0.1", 47820, 0) : nullptr;
	long long after = 0;
	std::vector<BYTE> jpeg, img;
	while (g_users.load() > 0) {
		long long no = after;
		if (!con || !wic || !HttpGetLatest(con, after, jpeg, no)) {
			Sleep(300);
			continue;
		}
		after = no;
		if (!DecodeFit(wic.Get(), jpeg, img)) continue;
		std::lock_guard<std::mutex> lock(g_frames.mtx);
		g_frames.bgra.swap(img);
		g_frames.lastTick = GetTickCount64();
	}
	if (con) WinHttpCloseHandle(con);
	if (ses) WinHttpCloseHandle(ses);
	wic.Reset();
	CoUninitialize();
	g_fetching = false;
}

static void AddUser() {
	g_users++;
	bool expected = false;
	if (g_fetching.compare_exchange_strong(expected, true))
		std::thread(FetchLoop).detach();
}

static void RemoveUser() {
	g_users--;
}

static void FillBgra(BYTE* dst) {
	std::lock_guard<std::mutex> lock(g_frames.mtx);
	bool live = g_frames.lastTick && GetTickCount64() - g_frames.lastTick < 3000;
	if (live) memcpy(dst, g_frames.bgra.data(), g_frames.bgra.size());
	else memset(dst, 0x18, W * H * 4);
}

static void FillNv12(BYTE* dst) {
	std::vector<BYTE> src(W * H * 4);
	FillBgra(src.data());
	BYTE* yp = dst;
	BYTE* uv = dst + W * H;
	for (int y = 0; y < H; y++) {
		const BYTE* row = &src[y * W * 4];
		for (int x = 0; x < W; x++) {
			int b = row[x * 4], g = row[x * 4 + 1], r = row[x * 4 + 2];
			yp[y * W + x] = (BYTE)(((66 * r + 129 * g + 25 * b + 128) >> 8) + 16);
			if ((y & 1) == 0 && (x & 1) == 0) {
				uv[(y / 2) * W + x] = (BYTE)(((-38 * r - 74 * g + 112 * b + 128) >> 8) + 128);
				uv[(y / 2) * W + x + 1] = (BYTE)(((112 * r - 94 * g - 18 * b + 128) >> 8) + 128);
			}
		}
	}
}

// ======================= the stream (video pin) =======================

static HRESULT MakeType(const GUID& sub, IMFMediaType** out) {
	ComPtr<IMFMediaType> t;
	HRESULT hr = MFCreateMediaType(&t);
	if (FAILED(hr)) return hr;
	t->SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Video);
	t->SetGUID(MF_MT_SUBTYPE, sub);
	MFSetAttributeSize(t.Get(), MF_MT_FRAME_SIZE, W, H);
	MFSetAttributeRatio(t.Get(), MF_MT_FRAME_RATE, 30, 1);
	MFSetAttributeRatio(t.Get(), MF_MT_PIXEL_ASPECT_RATIO, 1, 1);
	t->SetUINT32(MF_MT_INTERLACE_MODE, MFVideoInterlace_Progressive);
	t->SetUINT32(MF_MT_ALL_SAMPLES_INDEPENDENT, TRUE);
	bool nv12 = sub == MFVideoFormat_NV12;
	t->SetUINT32(MF_MT_DEFAULT_STRIDE, nv12 ? W : W * 4);
	t->SetUINT32(MF_MT_SAMPLE_SIZE, nv12 ? W * H * 3 / 2 : W * H * 4);
	*out = t.Detach();
	return S_OK;
}

static void SetPinAttributes(IMFAttributes* a) {
	a->SetGUID(MF_DEVICESTREAM_STREAM_CATEGORY, PINNAME_VIDEO_CAPTURE);
	a->SetUINT32(MF_DEVICESTREAM_STREAM_ID, 0);
	a->SetUINT32(MF_DEVICESTREAM_FRAMESERVER_SHARED, 1);
	a->SetUINT32(MF_DEVICESTREAM_ATTRIBUTE_FRAMESOURCE_TYPES, MFFrameSourceTypes_Color);
}

class Stream : public RuntimeClass<RuntimeClassFlags<ClassicCom>, ChainInterfaces<IMFMediaStream2, IMFMediaStream, IMFMediaEventGenerator>, IKsControl> {
public:
	HRESULT Init(IMFMediaSource* src) {
		m_src = src;
		HRESULT hr = MFCreateEventQueue(&m_queue);
		if (FAILED(hr)) return hr;
		ComPtr<IMFMediaType> types[2];
		MakeType(MFVideoFormat_NV12, &types[0]);
		MakeType(MFVideoFormat_RGB32, &types[1]);
		IMFMediaType* raw[2] = { types[0].Get(), types[1].Get() };
		hr = MFCreateStreamDescriptor(0, 2, raw, &m_sd);
		if (FAILED(hr)) return hr;
		ComPtr<IMFMediaTypeHandler> mth;
		m_sd->GetMediaTypeHandler(&mth);
		mth->SetCurrentMediaType(types[0].Get());
		SetPinAttributes(m_sd.Get());
		hr = MFCreateAttributes(&m_attrs, 4);
		if (FAILED(hr)) return hr;
		SetPinAttributes(m_attrs.Get());
		AddUser();
		return S_OK;
	}

	~Stream() {
		RemoveUser();
	}

	IMFAttributes* Attrs() { return m_attrs.Get(); }
	IMFStreamDescriptor* Descriptor() { return m_sd.Get(); }

	HRESULT Start() {
		std::lock_guard<std::mutex> lock(m_mtx);
		if (m_shutdown) return MF_E_SHUTDOWN;
		m_state = MF_STREAM_STATE_RUNNING;
		return m_queue->QueueEventParamVar(MEStreamStarted, GUID_NULL, S_OK, nullptr);
	}

	HRESULT Stop() {
		std::lock_guard<std::mutex> lock(m_mtx);
		if (m_shutdown) return MF_E_SHUTDOWN;
		m_state = MF_STREAM_STATE_STOPPED;
		return m_queue->QueueEventParamVar(MEStreamStopped, GUID_NULL, S_OK, nullptr);
	}

	void Shutdown() {
		std::lock_guard<std::mutex> lock(m_mtx);
		if (m_shutdown) return;
		m_shutdown = true;
		if (m_queue) m_queue->Shutdown();
		m_src.Reset();
	}

	// IMFMediaEventGenerator
	IFACEMETHODIMP GetEvent(DWORD flags, IMFMediaEvent** e) override {
		ComPtr<IMFMediaEventQueue> q;
		{
			std::lock_guard<std::mutex> lock(m_mtx);
			if (m_shutdown) return MF_E_SHUTDOWN;
			q = m_queue;
		}
		return q->GetEvent(flags, e);
	}
	IFACEMETHODIMP BeginGetEvent(IMFAsyncCallback* cb, IUnknown* st) override {
		std::lock_guard<std::mutex> lock(m_mtx);
		return m_shutdown ? MF_E_SHUTDOWN : m_queue->BeginGetEvent(cb, st);
	}
	IFACEMETHODIMP EndGetEvent(IMFAsyncResult* r, IMFMediaEvent** e) override {
		std::lock_guard<std::mutex> lock(m_mtx);
		return m_shutdown ? MF_E_SHUTDOWN : m_queue->EndGetEvent(r, e);
	}
	IFACEMETHODIMP QueueEvent(MediaEventType t, REFGUID ext, HRESULT st, const PROPVARIANT* v) override {
		std::lock_guard<std::mutex> lock(m_mtx);
		return m_shutdown ? MF_E_SHUTDOWN : m_queue->QueueEventParamVar(t, ext, st, v);
	}

	// IMFMediaStream
	IFACEMETHODIMP GetMediaSource(IMFMediaSource** s) override {
		std::lock_guard<std::mutex> lock(m_mtx);
		if (m_shutdown) return MF_E_SHUTDOWN;
		return m_src.CopyTo(s);
	}
	IFACEMETHODIMP GetStreamDescriptor(IMFStreamDescriptor** sd) override {
		std::lock_guard<std::mutex> lock(m_mtx);
		if (m_shutdown) return MF_E_SHUTDOWN;
		return m_sd.CopyTo(sd);
	}
	IFACEMETHODIMP RequestSample(IUnknown* token) override {
		// Real cameras deliver at their own pace; without this an app reading as fast as it can
		// would get thousands of frames a second. The wait happens outside the lock.
		LONGLONG waitMs = 0;
		{
			std::lock_guard<std::mutex> lock(m_mtx);
			if (m_shutdown) return MF_E_SHUTDOWN;
			if (m_state != MF_STREAM_STATE_RUNNING) return MF_E_INVALIDREQUEST;
			LARGE_INTEGER now, freq;
			QueryPerformanceCounter(&now);
			QueryPerformanceFrequency(&freq);
			LONGLONG period = freq.QuadPart / 30;
			if (m_next > now.QuadPart) waitMs = (m_next - now.QuadPart) * 1000 / freq.QuadPart;
			m_next = (std::max)(m_next, now.QuadPart - period) + period;
		}
		if (waitMs > 0) Sleep((DWORD)waitMs);

		std::lock_guard<std::mutex> lock(m_mtx);
		if (m_shutdown) return MF_E_SHUTDOWN;
		if (m_state != MF_STREAM_STATE_RUNNING) return MF_E_INVALIDREQUEST;

		ComPtr<IMFMediaTypeHandler> mth;
		ComPtr<IMFMediaType> cur;
		GUID sub = MFVideoFormat_NV12;
		if (SUCCEEDED(m_sd->GetMediaTypeHandler(&mth)) && SUCCEEDED(mth->GetCurrentMediaType(&cur)))
			cur->GetGUID(MF_MT_SUBTYPE, &sub);
		bool nv12 = sub == MFVideoFormat_NV12;
		DWORD size = nv12 ? W * H * 3 / 2 : W * H * 4;

		ComPtr<IMFSample> smp;
		ComPtr<IMFMediaBuffer> buf;
		HRESULT hr = MFCreateSample(&smp);
		if (SUCCEEDED(hr)) hr = MFCreateMemoryBuffer(size, &buf);
		if (FAILED(hr)) return hr;
		BYTE* p = nullptr;
		buf->Lock(&p, nullptr, nullptr);
		if (nv12) FillNv12(p);
		else FillBgra(p);
		buf->Unlock();
		buf->SetCurrentLength(size);
		smp->AddBuffer(buf.Get());
		smp->SetSampleTime(MFGetSystemTime());
		smp->SetSampleDuration(FrameTime);
		if (token) smp->SetUnknown(MFSampleExtension_Token, token);
		return m_queue->QueueEventParamUnk(MEMediaSample, GUID_NULL, S_OK, smp.Get());
	}

	// IMFMediaStream2
	IFACEMETHODIMP SetStreamState(MF_STREAM_STATE s) override {
		if (s == MF_STREAM_STATE_RUNNING) return Start();
		if (s == MF_STREAM_STATE_STOPPED) return Stop();
		return MF_E_INVALID_STATE_TRANSITION;
	}
	IFACEMETHODIMP GetStreamState(MF_STREAM_STATE* s) override {
		std::lock_guard<std::mutex> lock(m_mtx);
		*s = m_state;
		return S_OK;
	}

	// IKsControl: no camera controls (focus, exposure...) to offer
	IFACEMETHODIMP KsProperty(PKSPROPERTY, ULONG, LPVOID, ULONG, ULONG*) override { return HRESULT_FROM_WIN32(ERROR_SET_NOT_FOUND); }
	IFACEMETHODIMP KsMethod(PKSMETHOD, ULONG, LPVOID, ULONG, ULONG*) override { return HRESULT_FROM_WIN32(ERROR_SET_NOT_FOUND); }
	IFACEMETHODIMP KsEvent(PKSEVENT, ULONG, LPVOID, ULONG, ULONG*) override { return HRESULT_FROM_WIN32(ERROR_SET_NOT_FOUND); }

private:
	std::mutex m_mtx;
	bool m_shutdown = false;
	MF_STREAM_STATE m_state = MF_STREAM_STATE_STOPPED;
	LONGLONG m_next = 0;
	ComPtr<IMFMediaSource> m_src;
	ComPtr<IMFMediaEventQueue> m_queue;
	ComPtr<IMFStreamDescriptor> m_sd;
	ComPtr<IMFAttributes> m_attrs;
};

// ======================= the source (the camera) =======================

class Source : public RuntimeClass<RuntimeClassFlags<ClassicCom>, ChainInterfaces<IMFMediaSourceEx, IMFMediaSource, IMFMediaEventGenerator>, IMFGetService, IKsControl> {
public:
	HRESULT Init() {
		HRESULT hr = MFCreateEventQueue(&m_queue);
		if (SUCCEEDED(hr)) hr = MFCreateAttributes(&m_attrs, 2);
		if (FAILED(hr)) return hr;
		m_stream = Make<Stream>();
		if (!m_stream) return E_OUTOFMEMORY;
		hr = m_stream->Init(this);
		if (FAILED(hr)) return hr;
		IMFStreamDescriptor* sd = m_stream->Descriptor();
		hr = MFCreatePresentationDescriptor(1, &sd, &m_pd);
		if (SUCCEEDED(hr)) hr = m_pd->SelectStream(0);
		return hr;
	}

	// IMFMediaEventGenerator
	IFACEMETHODIMP GetEvent(DWORD flags, IMFMediaEvent** e) override {
		ComPtr<IMFMediaEventQueue> q;
		{
			std::lock_guard<std::mutex> lock(m_mtx);
			if (m_shutdown) return MF_E_SHUTDOWN;
			q = m_queue;
		}
		return q->GetEvent(flags, e);
	}
	IFACEMETHODIMP BeginGetEvent(IMFAsyncCallback* cb, IUnknown* st) override {
		std::lock_guard<std::mutex> lock(m_mtx);
		return m_shutdown ? MF_E_SHUTDOWN : m_queue->BeginGetEvent(cb, st);
	}
	IFACEMETHODIMP EndGetEvent(IMFAsyncResult* r, IMFMediaEvent** e) override {
		std::lock_guard<std::mutex> lock(m_mtx);
		return m_shutdown ? MF_E_SHUTDOWN : m_queue->EndGetEvent(r, e);
	}
	IFACEMETHODIMP QueueEvent(MediaEventType t, REFGUID ext, HRESULT st, const PROPVARIANT* v) override {
		std::lock_guard<std::mutex> lock(m_mtx);
		return m_shutdown ? MF_E_SHUTDOWN : m_queue->QueueEventParamVar(t, ext, st, v);
	}

	// IMFMediaSource
	IFACEMETHODIMP GetCharacteristics(DWORD* c) override {
		std::lock_guard<std::mutex> lock(m_mtx);
		if (m_shutdown) return MF_E_SHUTDOWN;
		*c = MFMEDIASOURCE_IS_LIVE;
		return S_OK;
	}
	IFACEMETHODIMP CreatePresentationDescriptor(IMFPresentationDescriptor** pd) override {
		std::lock_guard<std::mutex> lock(m_mtx);
		if (m_shutdown) return MF_E_SHUTDOWN;
		return m_pd->Clone(pd);
	}
	IFACEMETHODIMP Start(IMFPresentationDescriptor* pd, const GUID* fmt, const PROPVARIANT* pos) override {
		std::lock_guard<std::mutex> lock(m_mtx);
		if (m_shutdown) return MF_E_SHUTDOWN;
		if (!pd || !pos) return E_INVALIDARG;
		if (fmt && *fmt != GUID_NULL) return MF_E_UNSUPPORTED_TIME_FORMAT;
		BOOL sel = FALSE;
		ComPtr<IMFStreamDescriptor> sd;
		HRESULT hr = pd->GetStreamDescriptorByIndex(0, &sel, &sd);
		if (FAILED(hr)) return hr;
		if (sel) {
			hr = m_queue->QueueEventParamUnk(m_started ? MEUpdatedStream : MENewStream, GUID_NULL, S_OK, static_cast<IMFMediaStream*>(m_stream.Get()));
			if (FAILED(hr)) return hr;
			m_started = true;
			hr = m_stream->Start();
			if (FAILED(hr)) return hr;
		}
		PROPVARIANT now;
		PropVariantInit(&now);
		now.vt = VT_I8;
		now.hVal.QuadPart = MFGetSystemTime();
		return m_queue->QueueEventParamVar(MESourceStarted, GUID_NULL, S_OK, &now);
	}
	IFACEMETHODIMP Stop() override {
		std::lock_guard<std::mutex> lock(m_mtx);
		if (m_shutdown) return MF_E_SHUTDOWN;
		m_stream->Stop();
		return m_queue->QueueEventParamVar(MESourceStopped, GUID_NULL, S_OK, nullptr);
	}
	IFACEMETHODIMP Pause() override { return MF_E_INVALID_STATE_TRANSITION; }
	IFACEMETHODIMP Shutdown() override {
		std::lock_guard<std::mutex> lock(m_mtx);
		if (m_shutdown) return MF_E_SHUTDOWN;
		m_shutdown = true;
		if (m_stream) m_stream->Shutdown();
		if (m_queue) m_queue->Shutdown();
		return S_OK;
	}

	// IMFMediaSourceEx
	IFACEMETHODIMP GetSourceAttributes(IMFAttributes** a) override {
		std::lock_guard<std::mutex> lock(m_mtx);
		if (m_shutdown) return MF_E_SHUTDOWN;
		return m_attrs.CopyTo(a);
	}
	IFACEMETHODIMP GetStreamAttributes(DWORD id, IMFAttributes** a) override {
		std::lock_guard<std::mutex> lock(m_mtx);
		if (m_shutdown) return MF_E_SHUTDOWN;
		if (id != 0) return MF_E_INVALIDSTREAMNUMBER;
		*a = m_stream->Attrs();
		(*a)->AddRef();
		return S_OK;
	}
	IFACEMETHODIMP SetD3DManager(IUnknown*) override { return S_OK; }

	// IMFGetService
	IFACEMETHODIMP GetService(REFGUID, REFIID, LPVOID*) override { return MF_E_UNSUPPORTED_SERVICE; }

	// IKsControl
	IFACEMETHODIMP KsProperty(PKSPROPERTY, ULONG, LPVOID, ULONG, ULONG*) override { return HRESULT_FROM_WIN32(ERROR_SET_NOT_FOUND); }
	IFACEMETHODIMP KsMethod(PKSMETHOD, ULONG, LPVOID, ULONG, ULONG*) override { return HRESULT_FROM_WIN32(ERROR_SET_NOT_FOUND); }
	IFACEMETHODIMP KsEvent(PKSEVENT, ULONG, LPVOID, ULONG, ULONG*) override { return HRESULT_FROM_WIN32(ERROR_SET_NOT_FOUND); }

private:
	std::mutex m_mtx;
	bool m_shutdown = false;
	bool m_started = false;
	ComPtr<IMFMediaEventQueue> m_queue;
	ComPtr<IMFAttributes> m_attrs;
	ComPtr<IMFPresentationDescriptor> m_pd;
	ComPtr<Stream> m_stream;
};

// ======================= activate (what Windows creates) =======================

#define FWD(name, sig, args) IFACEMETHODIMP name sig override { return m_attrs->name args; }

class __declspec(uuid("7B5C3A2E-4F1D-4C8A-9E2B-6D1F0A3C5B71")) Activate
	: public RuntimeClass<RuntimeClassFlags<ClassicCom>, ChainInterfaces<IMFActivate, IMFAttributes>> {
public:
	HRESULT RuntimeClassInitialize() {
		return MFCreateAttributes(&m_attrs, 4);
	}

	IFACEMETHODIMP ActivateObject(REFIID riid, void** ppv) override {
		std::lock_guard<std::mutex> lock(m_mtx);
		if (!m_source) {
			ComPtr<Source> src = Make<Source>();
			if (!src) return E_OUTOFMEMORY;
			HRESULT hr = src->Init();
			if (FAILED(hr)) return hr;
			m_source = src;
		}
		return m_source.CopyTo(riid, ppv);
	}
	IFACEMETHODIMP ShutdownObject() override {
		std::lock_guard<std::mutex> lock(m_mtx);
		if (m_source) m_source->Shutdown();
		m_source.Reset();
		return S_OK;
	}
	IFACEMETHODIMP DetachObject() override {
		std::lock_guard<std::mutex> lock(m_mtx);
		m_source.Reset();
		return S_OK;
	}

	FWD(GetItem, (REFGUID k, PROPVARIANT* v), (k, v))
	FWD(GetItemType, (REFGUID k, MF_ATTRIBUTE_TYPE* t), (k, t))
	FWD(CompareItem, (REFGUID k, REFPROPVARIANT v, BOOL* r), (k, v, r))
	FWD(Compare, (IMFAttributes* o, MF_ATTRIBUTES_MATCH_TYPE m, BOOL* r), (o, m, r))
	FWD(GetUINT32, (REFGUID k, UINT32* v), (k, v))
	FWD(GetUINT64, (REFGUID k, UINT64* v), (k, v))
	FWD(GetDouble, (REFGUID k, double* v), (k, v))
	FWD(GetGUID, (REFGUID k, GUID* v), (k, v))
	FWD(GetStringLength, (REFGUID k, UINT32* l), (k, l))
	FWD(GetString, (REFGUID k, LPWSTR s, UINT32 n, UINT32* l), (k, s, n, l))
	FWD(GetAllocatedString, (REFGUID k, LPWSTR* s, UINT32* l), (k, s, l))
	FWD(GetBlobSize, (REFGUID k, UINT32* n), (k, n))
	FWD(GetBlob, (REFGUID k, UINT8* b, UINT32 n, UINT32* got), (k, b, n, got))
	FWD(GetAllocatedBlob, (REFGUID k, UINT8** b, UINT32* n), (k, b, n))
	FWD(GetUnknown, (REFGUID k, REFIID riid, LPVOID* p), (k, riid, p))
	FWD(SetItem, (REFGUID k, REFPROPVARIANT v), (k, v))
	FWD(DeleteItem, (REFGUID k), (k))
	FWD(DeleteAllItems, (), ())
	FWD(SetUINT32, (REFGUID k, UINT32 v), (k, v))
	FWD(SetUINT64, (REFGUID k, UINT64 v), (k, v))
	FWD(SetDouble, (REFGUID k, double v), (k, v))
	FWD(SetGUID, (REFGUID k, REFGUID v), (k, v))
	FWD(SetString, (REFGUID k, LPCWSTR v), (k, v))
	FWD(SetBlob, (REFGUID k, const UINT8* b, UINT32 n), (k, b, n))
	FWD(SetUnknown, (REFGUID k, IUnknown* p), (k, p))
	FWD(LockStore, (), ())
	FWD(UnlockStore, (), ())
	FWD(GetCount, (UINT32* n), (n))
	FWD(GetItemByIndex, (UINT32 i, GUID* k, PROPVARIANT* v), (i, k, v))
	FWD(CopyAllItems, (IMFAttributes* d), (d))

private:
	std::mutex m_mtx;
	ComPtr<IMFAttributes> m_attrs;
	ComPtr<Source> m_source;
};

CoCreatableClass(Activate);

// ======================= DLL entry points =======================

BOOL APIENTRY DllMain(HMODULE mod, DWORD reason, LPVOID)
{
	if (reason == DLL_PROCESS_ATTACH)
	{
		g_mod = mod;
		DisableThreadLibraryCalls(mod);
	}
	return TRUE;
}

STDAPI DllGetClassObject(REFCLSID clsid, REFIID riid, LPVOID* ppv)
{
	return Microsoft::WRL::Module<Microsoft::WRL::InProc>::GetModule().GetClassObject(clsid, riid, ppv);
}

STDAPI DllCanUnloadNow()
{
	if (g_fetching.load()) return S_FALSE;
	return Microsoft::WRL::Module<Microsoft::WRL::InProc>::GetModule().Terminate() ? S_OK : S_FALSE;
}

STDAPI DllRegisterServer()
{
	wchar_t path[MAX_PATH];
	GetModuleFileNameW(g_mod, path, MAX_PATH);
	std::wstring key = std::wstring(L"Software\\Classes\\CLSID\\") + ClsidStr;
	std::wstring inproc = key + L"\\InprocServer32";
	LSTATUS st = RegSetKeyValueW(HKEY_LOCAL_MACHINE, key.c_str(), nullptr, REG_SZ, L"PhoneBridge Camera", sizeof(L"PhoneBridge Camera"));
	if (st == ERROR_SUCCESS)
		st = RegSetKeyValueW(HKEY_LOCAL_MACHINE, inproc.c_str(), nullptr, REG_SZ, path, (DWORD)((wcslen(path) + 1) * sizeof(wchar_t)));
	if (st == ERROR_SUCCESS)
		st = RegSetKeyValueW(HKEY_LOCAL_MACHINE, inproc.c_str(), L"ThreadingModel", REG_SZ, L"Both", sizeof(L"Both"));
	return HRESULT_FROM_WIN32(st);
}

STDAPI DllUnregisterServer()
{
	std::wstring key = std::wstring(L"Software\\Classes\\CLSID\\") + ClsidStr;
	LSTATUS st = RegDeleteTreeW(HKEY_LOCAL_MACHINE, key.c_str());
	return st == ERROR_FILE_NOT_FOUND ? S_OK : HRESULT_FROM_WIN32(st);
}

// ======================= called by PhoneBridge =======================

static ComPtr<IMFVirtualCamera> g_vcam;

// Session lifetime: the camera exists only while PhoneBridge keeps this object alive,
// so "PhoneBridge Camera" disappears from apps when PhoneBridge quits.
extern "C" __declspec(dllexport) HRESULT __stdcall PBCam_Start()
{
	if (g_vcam) return S_OK;
	HRESULT hr = MFStartup(MF_VERSION);
	if (FAILED(hr)) return hr;
	ComPtr<IMFVirtualCamera> vcam;
	hr = MFCreateVirtualCamera(MFVirtualCameraType_SoftwareCameraSource, MFVirtualCameraLifetime_Session,
		MFVirtualCameraAccess_CurrentUser, L"PhoneBridge Camera", ClsidStr, nullptr, 0, &vcam);
	if (FAILED(hr)) return hr;
	hr = vcam->Start(nullptr);
	if (FAILED(hr)) return hr;
	g_vcam = vcam;
	return S_OK;
}

extern "C" __declspec(dllexport) HRESULT __stdcall PBCam_Stop()
{
	if (!g_vcam) return S_OK;
	HRESULT hr = g_vcam->Shutdown();
	g_vcam.Reset();
	return hr;
}
