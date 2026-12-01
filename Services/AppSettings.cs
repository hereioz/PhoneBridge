using System.IO;
using System.Text.Json;

namespace PhoneBridge.Services;

/// <summary>User preferences, saved as JSON in %APPDATA%\PhoneBridge\settings.json.</summary>
public sealed class AppSettings
{
	static readonly string FilePath = Path.Combine(
		Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "PhoneBridge", "settings.json");

	public bool StartMirrorOnLaunch { get; set; } = true;
	public bool AutoCopyFromPhone { get; set; } = true;
	/// <summary>Put each picture that arrives from the iPhone on the PC clipboard (the newest wins).</summary>
	public bool AutoCopyPhotos { get; set; } = true;
	public MirrorQuality MirrorQuality { get; set; } = MirrorQuality.Auto;
	/// <summary>Whether we've already explained that closing the window keeps PhoneBridge in the tray.</summary>
	public bool TrayHintShown { get; set; }

	public static AppSettings Load()
	{
		try
		{
			return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath)) ?? new AppSettings();
		}
		catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
		{
			// Missing or corrupt file: fall back to defaults rather than refusing to start.
			return new AppSettings();
		}
	}

	public void Save()
	{
		Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
		File.WriteAllText(FilePath, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
	}
}
