using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace PhoneBridge.Services;

/// <summary>
/// "PhoneBridge Camera": the virtual webcam other apps (Zoom, Teams, Discord, OBS, Camera) can pick.
///
/// The camera itself lives in PhoneBridgeCam.dll (native C++), because Windows loads it into its own
/// camera service (Frame Server). That service runs as a system account that can't read inside a
/// user's folders, so the DLL is installed once to Program Files and registered: one admin prompt.
/// After that, <see cref="Start"/> makes the camera appear for as long as PhoneBridge runs.
/// </summary>
public sealed class WebcamService
{
	public const string Clsid = "{7B5C3A2E-4F1D-4C8A-9E2B-6D1F0A3C5B71}";
	public static readonly string InstallDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "PhoneBridge Camera");
	public static readonly string InstalledDll = Path.Combine(InstallDir, "PhoneBridgeCam.dll");
	static readonly string BundledDll = Path.Combine(AppContext.BaseDirectory, "PhoneBridgeCam.dll");

	IntPtr _lib;
	bool _running;

	public string? LastError { get; private set; }
	public bool IsRunning => _running;

	/// <summary>Installed and registered (the registry points at the Program Files copy).</summary>
	public bool IsInstalled
	{
		get
		{
			if (!File.Exists(InstalledDll)) return false;
			using var key = Registry.LocalMachine.OpenSubKey($@"Software\Classes\CLSID\{Clsid}\InprocServer32");
			return string.Equals(key?.GetValue(null) as string, InstalledDll, StringComparison.OrdinalIgnoreCase);
		}
	}

	/// <summary>The copy in Program Files is older than the one shipped with this PhoneBridge.</summary>
	public bool NeedsUpdate =>
		IsInstalled && File.Exists(BundledDll)
		&& !File.ReadAllBytes(BundledDll).AsSpan().SequenceEqual(File.ReadAllBytes(InstalledDll));

	[UnmanagedFunctionPointer(CallingConvention.StdCall)]
	delegate int CamFn();

	/// <summary>Makes "PhoneBridge Camera" appear in apps. Safe to call when already running.</summary>
	public bool Start()
	{
		if (_running) return true;
		if (!IsInstalled) { LastError = "not installed"; return false; }
		try
		{
			// The DLL is loaded from Program Files, the same copy the camera service uses.
			if (_lib == IntPtr.Zero) _lib = NativeLibrary.Load(InstalledDll);
			var start = Marshal.GetDelegateForFunctionPointer<CamFn>(NativeLibrary.GetExport(_lib, "PBCam_Start"));
			// Media Foundation wants a "multi-threaded" COM thread; the UI thread isn't one, so run it on a pool thread.
			int hr = Task.Run(() => start()).GetAwaiter().GetResult();
			_running = hr >= 0;
			LastError = _running ? null : $"Windows refused to start the camera (0x{hr:X8})";
			return _running;
		}
		catch (Exception e) when (e is DllNotFoundException or BadImageFormatException or EntryPointNotFoundException)
		{
			LastError = e.Message;
			return false;
		}
	}

	public void Stop()
	{
		if (_lib == IntPtr.Zero) return;
		if (_running)
		{
			var stop = Marshal.GetDelegateForFunctionPointer<CamFn>(NativeLibrary.GetExport(_lib, "PBCam_Stop"));
			Task.Run(() => stop()).Wait(TimeSpan.FromSeconds(3));
			_running = false;
		}
		NativeLibrary.Free(_lib); // let go of the file so an update can replace it
		_lib = IntPtr.Zero;
	}

	/// <summary>
	/// Copies the DLL to Program Files and registers it, in one elevated PowerShell run (one UAC prompt).
	///
	/// Updating: the old DLL may still be loaded (by PhoneBridge itself, since COM keeps it loaded after
	/// the camera stops, or by the camera service while an app uses the camera), and Windows refuses to
	/// overwrite a file in use. It does allow renaming one, so the old file is renamed out of the way
	/// first and the new one copied in. Leftover renamed copies are deleted on later runs once free.
	/// </summary>
	public async Task<bool> InstallAsync()
	{
		if (!File.Exists(BundledDll)) { LastError = "PhoneBridgeCam.dll is missing next to PhoneBridge.exe"; return false; }
		Stop();
		var script = $$"""
			$ErrorActionPreference = 'Stop'
			Stop-Service FrameServer, FrameServerMonitor -Force -ErrorAction SilentlyContinue
			New-Item -ItemType Directory -Force '{{InstallDir}}' | Out-Null
			Get-ChildItem '{{InstallDir}}' -Filter 'PhoneBridgeCam.old-*.dll' | Remove-Item -Force -ErrorAction SilentlyContinue
			if (Test-Path '{{InstalledDll}}') {
				Rename-Item '{{InstalledDll}}' -NewName ('PhoneBridgeCam.old-' + [guid]::NewGuid().ToString('N') + '.dll')
			}
			Copy-Item -Force '{{BundledDll}}' '{{InstalledDll}}'
			$p = Start-Process regsvr32.exe -ArgumentList '/s', '"{{InstalledDll}}"' -Wait -PassThru
			exit $p.ExitCode
			""";
		bool ok = await RunElevatedAsync(script);
		var error = LastError;
		if (IsInstalled) Start(); // the new version, or the old one again if the update failed
		LastError = error ?? LastError;
		return ok;
	}

	public async Task<bool> UninstallAsync()
	{
		Stop();
		var script = $$"""
			Stop-Service FrameServer, FrameServerMonitor -Force -ErrorAction SilentlyContinue
			if (Test-Path '{{InstalledDll}}') { Start-Process regsvr32.exe -ArgumentList '/u', '/s', '"{{InstalledDll}}"' -Wait }
			Remove-Item -Recurse -Force '{{InstallDir}}' -ErrorAction SilentlyContinue
			exit 0
			""";
		return await RunElevatedAsync(script);
	}

	async Task<bool> RunElevatedAsync(string script)
	{
		var file = Path.Combine(Path.GetTempPath(), $"phonebridge-webcam-{Guid.NewGuid():N}.ps1");
		await File.WriteAllTextAsync(file, script);
		try
		{
			using var p = Process.Start(new ProcessStartInfo("powershell.exe", $"-NoProfile -ExecutionPolicy Bypass -File \"{file}\"")
			{
				UseShellExecute = true,
				Verb = "runas", // shows the Windows admin prompt
				WindowStyle = ProcessWindowStyle.Hidden,
			});
			if (p is null) return false;
			await p.WaitForExitAsync();
			LastError = p.ExitCode == 0 ? null : $"setup failed (code {p.ExitCode})";
			return p.ExitCode == 0;
		}
		catch (System.ComponentModel.Win32Exception) // the user said No to the admin prompt
		{
			LastError = "the admin prompt was cancelled";
			return false;
		}
		finally
		{
			File.Delete(file);
		}
	}
}
