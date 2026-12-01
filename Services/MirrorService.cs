using System.Diagnostics;
using System.IO;
using Microsoft.Win32;

namespace PhoneBridge.Services;

/// <summary>How hard the receiver works. Auto picks Best or Balanced from the PC's hardware.</summary>
public enum MirrorQuality { Auto, Best, Balanced, Light }

/// <summary>
/// Starts and stops the AirPlay receiver (uxplay-windows), and tunes it for the PC it runs on.
/// We don't implement AirPlay ourselves: it's a large encrypted protocol, and uxplay already does it.
/// </summary>
public sealed class MirrorService
{
	public static readonly string ExePath = Path.Combine(
		Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "uxplay-windows", "uxplay-windows.exe");

	// The receiver also launches helper processes that announce the PC over Bluetooth.
	static readonly string[] ProcessNames = { "uxplay-windows", "uxplay-bluetooth-beacon" };

	/// <summary>The name the iPhone shows in its Screen Mirroring list.</summary>
	public const string ReceiverName = "uxplay-windows";

	/// <summary>The receiver reads its command-line options from this file at startup.</summary>
	static readonly string ArgumentsFile = Path.Combine(
		Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "leapbtw", "uxplay-windows", "arguments.txt");

	/// <summary>The quality chosen in the app. Auto is resolved by <see cref="Effective"/>.</summary>
	public MirrorQuality Quality { get; set; } = MirrorQuality.Auto;

	public bool IsInstalled => File.Exists(ExePath);

	public bool IsRunning
	{
		get
		{
			var procs = Process.GetProcessesByName(ProcessNames[0]);
			foreach (var p in procs) p.Dispose(); // Process objects hold OS handles; release them
			return procs.Length > 0;
		}
	}

	// ======================= quality =======================

	/// <summary>Auto resolved to a concrete preset for this PC.</summary>
	public MirrorQuality Effective => Quality == MirrorQuality.Auto ? DetectQuality() : Quality;

	/// <summary>
	/// Best if the PC has a real graphics card (4 GB+ of its own video memory), otherwise Balanced.
	/// Integrated graphics decode 1080p at 30 fps comfortably; 60 fps is where weak PCs fall behind.
	/// Light is never picked automatically: it's the manual fallback for very old machines.
	/// </summary>
	public static MirrorQuality DetectQuality() =>
		LargestDedicatedVideoMemory() >= 4L * 1024 * 1024 * 1024 ? MirrorQuality.Best : MirrorQuality.Balanced;

	/// <summary>
	/// Reads each display adapter's dedicated memory from the registry, where the graphics
	/// driver records it. No admin rights needed, and no extra library (WMI/DXGI) to pull in.
	/// </summary>
	static long LargestDedicatedVideoMemory()
	{
		const string displayClass = @"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}";
		long best = 0;
		try
		{
			using var root = Registry.LocalMachine.OpenSubKey(displayClass);
			if (root is null) return 0;
			foreach (var name in root.GetSubKeyNames())
			{
				if (name.Length != 4 || !name.All(char.IsDigit)) continue; // adapters are 0000, 0001, ...
				using var key = root.OpenSubKey(name);
				// Drivers store it in different shapes: 64-bit number, raw bytes, or an older 32-bit value.
				long mem = key?.GetValue("HardwareInformation.qwMemorySize") switch
				{
					long l => l,
					byte[] b when b.Length >= 8 => BitConverter.ToInt64(b, 0),
					_ => key?.GetValue("HardwareInformation.MemorySize") switch
					{
						int i => (uint)i,
						byte[] b when b.Length >= 4 => BitConverter.ToUInt32(b, 0),
						_ => 0,
					},
				};
				best = Math.Max(best, mem);
			}
		}
		catch (Exception e) when (e is System.Security.SecurityException or UnauthorizedAccessException or IOException) { }
		return best;
	}

	/// <summary>Receiver options for each preset. Frame-dropping (the default "-vsync") stays on in all of them.</summary>
	static string[] OptionsFor(MirrorQuality q) => q switch
	{
		MirrorQuality.Best => new[] { "-fps", "60" },                      // 1080p, 60 fps
		MirrorQuality.Light => new[] { "-s", "1280x720@30", "-fps", "30" }, // asks the iPhone for 720p: about half the data
		_ => new[] { "-fps", "30" },                                       // Balanced: 1080p, 30 fps
	};

	// Flags PhoneBridge manages. Each takes at most one value after it.
	static readonly string[] ManagedFlags = { "-fps", "-vsync", "-s" };

	/// <summary>
	/// Rewrites the receiver's options for the current quality, keeping anything else
	/// (like the name). Returns true if the file changed, meaning a running receiver
	/// must restart to pick it up.
	/// </summary>
	bool WriteOptions()
	{
		if (!IsInstalled) return false;
		string current;
		try { current = File.Exists(ArgumentsFile) ? File.ReadAllText(ArgumentsFile).Trim() : $"-n {ReceiverName} -nh"; }
		catch (IOException) { return false; }

		// Drop our flags (and their values), then append the preset. This also removes the
		// "-vsync no" an earlier version added: it let delay pile up without limit.
		var args = new List<string>();
		var tokens = current.Split(' ', StringSplitOptions.RemoveEmptyEntries);
		for (int i = 0; i < tokens.Length; i++)
		{
			if (ManagedFlags.Contains(tokens[i]))
			{
				if (i + 1 < tokens.Length && !tokens[i + 1].StartsWith('-')) i++; // skip its value too
				continue;
			}
			args.Add(tokens[i]);
		}
		args.AddRange(OptionsFor(Effective));

		var updated = string.Join(' ', args);
		if (updated == current) return false;
		Directory.CreateDirectory(Path.GetDirectoryName(ArgumentsFile)!);
		File.WriteAllText(ArgumentsFile, updated);
		return true;
	}

	/// <summary>Applies the current quality; restarts the receiver if it's running with old options.</summary>
	public void ApplySettings()
	{
		PreferStrongestGpu();
		if (WriteOptions() && IsRunning)
		{
			Stop();
			Start();
		}
	}

	// ======================= GPU choice =======================

	const string GpuPrefsKey = @"Software\Microsoft\DirectX\UserGpuPreferences";

	/// <summary>
	/// Sets the Windows "High performance" graphics option for the receiver (Settings › System ›
	/// Display › Graphics). On PCs with two GPUs, programs otherwise get adapter #0, which is
	/// often the weak built-in one, and frames then cross between cards and arrive late.
	/// It means "the strongest GPU here", not a brand, and on single-GPU PCs it changes nothing.
	/// If the user already chose a preference for the receiver, we leave it alone.
	/// </summary>
	public void PreferStrongestGpu()
	{
		if (!IsInstalled) return;
		try
		{
			using var key = Registry.CurrentUser.CreateSubKey(GpuPrefsKey);
			// The value holds several "name=value;" settings (HDR, etc.). Keep them; only add ours.
			var existing = key.GetValue(ExePath) as string ?? "";
			if (existing.Contains("GpuPreference=", StringComparison.OrdinalIgnoreCase)) return;
			key.SetValue(ExePath, existing + "GpuPreference=2;"); // 2 = High performance
		}
		catch (Exception e) when (e is UnauthorizedAccessException or IOException or System.Security.SecurityException) { }
	}

	// ======================= process =======================

	public bool Start()
	{
		if (!IsInstalled) return false;
		if (IsRunning) return true;
		PreferStrongestGpu();
		WriteOptions();
		// UseShellExecute=true: start it as if double-clicked, fully independent of us,
		// so it keeps working even if PhoneBridge closes.
		using var _ = Process.Start(new ProcessStartInfo(ExePath)
		{
			UseShellExecute = true,
			WorkingDirectory = Path.GetDirectoryName(ExePath)!,
		});
		return true;
	}

	public void Stop()
	{
		var procs = ProcessNames.SelectMany(Process.GetProcessesByName).ToList();
		try
		{
			// Ask every process to stop first, then wait for all of them together. Waiting after
			// each kill made the waits add up (several seconds); this way it's ~150 ms total.
			foreach (var p in procs)
			{
				try { p.Kill(); }
				catch (InvalidOperationException) { } // already exited between listing and killing
				catch (System.ComponentModel.Win32Exception) { } // access denied: not ours to stop
			}
			// Kill only *requests* termination; wait so a Start() right after
			// doesn't see the old process as still running.
			var deadline = DateTime.UtcNow.AddSeconds(2);
			foreach (var p in procs)
			{
				var left = deadline - DateTime.UtcNow;
				if (left > TimeSpan.Zero) p.WaitForExit(left);
			}
		}
		finally
		{
			foreach (var p in procs) p.Dispose();
		}
	}
}
