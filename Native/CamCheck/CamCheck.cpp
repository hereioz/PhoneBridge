// CamCheck: opens "PhoneBridge Camera" like a video app would, reads frames, saves one as a BMP.
// Usage: CamCheck.exe [output.bmp]

#include <windows.h>
#include <mfapi.h>
#include <mfidl.h>
#include <mfreadwrite.h>
#include <wrl/client.h>
#include <iostream>
#include <string>
#include <vector>
#include <fstream>

#pragma comment(lib, "mfplat.lib")
#pragma comment(lib, "mf.lib")
#pragma comment(lib, "mfreadwrite.lib")
#pragma comment(lib, "mfuuid.lib")
#pragma comment(lib, "ole32.lib")

using Microsoft::WRL::ComPtr;

static void SaveBmp(const std::string& path, const BYTE* bgra, int w, int h) {
	BITMAPFILEHEADER fh = {};
	BITMAPINFOHEADER ih = {};
	ih.biSize = sizeof(ih);
	ih.biWidth = w;
	ih.biHeight = -h;
	ih.biPlanes = 1;
	ih.biBitCount = 32;
	fh.bfType = 0x4D42;
	fh.bfOffBits = sizeof(fh) + sizeof(ih);
	fh.bfSize = fh.bfOffBits + w * h * 4;
	std::ofstream f(path, std::ios::binary);
	f.write((const char*)&fh, sizeof(fh));
	f.write((const char*)&ih, sizeof(ih));
	f.write((const char*)bgra, w * h * 4);
}

int main(int argc, char** argv)
{
	std::string out = argc > 1 ? argv[1] : std::string("frame.bmp");
	CoInitializeEx(nullptr, COINIT_MULTITHREADED);
	MFStartup(MF_VERSION);

	ComPtr<IMFAttributes> q;
	MFCreateAttributes(&q, 1);
	q->SetGUID(MF_DEVSOURCE_ATTRIBUTE_SOURCE_TYPE, MF_DEVSOURCE_ATTRIBUTE_SOURCE_TYPE_VIDCAP_GUID);
	IMFActivate** devs = nullptr;
	UINT32 count = 0;
	MFEnumDeviceSources(q.Get(), &devs, &count);
	std::cout << "cameras: " << count << "\n";

	IMFActivate* pb = nullptr;
	for (UINT32 i = 0; i < count; i++)
	{
		wchar_t* name = nullptr;
		UINT32 len = 0;
		devs[i]->GetAllocatedString(MF_DEVSOURCE_ATTRIBUTE_FRIENDLY_NAME, &name, &len);
		std::wcout << L"  - " << (name ? name : L"?") << L"\n";
		if (name && std::wstring(name).rfind(L"PhoneBridge Camera", 0) == 0) pb = devs[i];
		CoTaskMemFree(name);
	}
	if (!pb)
	{
		std::cout << "RESULT: PhoneBridge Camera not found";
		exit(2);
	}

	ComPtr<IMFMediaSource> src;
	HRESULT hr = pb->ActivateObject(IID_PPV_ARGS(&src));
	if (FAILED(hr))
	{
		std::cout << "RESULT: could not open camera, hr=0x" << std::hex << hr;
		exit(3);
	}

	ComPtr<IMFAttributes> ra;
	MFCreateAttributes(&ra, 1);
	ra->SetUINT32(MF_SOURCE_READER_ENABLE_VIDEO_PROCESSING, TRUE);
	ComPtr<IMFSourceReader> rd;
	hr = MFCreateSourceReaderFromMediaSource(src.Get(), ra.Get(), &rd);
	if (FAILED(hr))
	{
		std::cout << "RESULT: no source reader, hr=0x" << std::hex << hr;
		exit(4);
	}

	ComPtr<IMFMediaType> native;
	for (DWORD i = 0; SUCCEEDED(rd->GetNativeMediaType(MF_SOURCE_READER_FIRST_VIDEO_STREAM, i, &native)); i++)
	{
		GUID sub;
		UINT32 w = 0, h = 0;
		native->GetGUID(MF_MT_SUBTYPE, &sub);
		MFGetAttributeSize(native.Get(), MF_MT_FRAME_SIZE, &w, &h);
		std::cout << "  format " << i << ": " << (sub == MFVideoFormat_NV12 ? "NV12" : sub == MFVideoFormat_RGB32 ? "RGB32" : "other") << " " << w << "x" << h << "\n";
		native.Reset();
	}

	ComPtr<IMFMediaType> want;
	MFCreateMediaType(&want);
	want->SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Video);
	want->SetGUID(MF_MT_SUBTYPE, MFVideoFormat_RGB32);
	hr = rd->SetCurrentMediaType(MF_SOURCE_READER_FIRST_VIDEO_STREAM, nullptr, want.Get());
	if (FAILED(hr))
	{
		std::cout << "RESULT: could not set RGB32, hr=0x" << std::hex << hr;
		exit(5);
	}

	int got = 0;
	ULONGLONG t0 = GetTickCount64();
	ComPtr<IMFSample> last;
	while (GetTickCount64() - t0 < 5000)
	{
		DWORD flags = 0;
		ComPtr<IMFSample> s;
		hr = rd->ReadSample(MF_SOURCE_READER_FIRST_VIDEO_STREAM, 0, nullptr, &flags, nullptr, &s);
		if (FAILED(hr))
		{
			std::cout << "RESULT: ReadSample failed, hr=0x" << std::hex << hr;
			exit(6);
		}
		if (s)
		{
			got++;
			last = s;
		}
	}
	std::cout << "frames in 5 s: " << got << "\n";
	if (!last)
	{
		std::cout << "RESULT: no frames";
		exit(7);
	}

	ComPtr<IMFMediaBuffer> buf;
	last->ConvertToContiguousBuffer(&buf);
	BYTE* p = nullptr;
	DWORD len = 0;
	buf->Lock(&p, nullptr, &len);
	if (len >= 1280 * 720 * 4) SaveBmp(out, p, 1280, 720);
	buf->Unlock();
	src->Shutdown();
	std::cout << "RESULT: OK, saved " << out;
}
