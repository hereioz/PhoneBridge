using System.IO;
using System.Security.Cryptography;

namespace PhoneBridge.Services;

public sealed record TextItem(string Id, string Text, bool FromPhone, DateTime Time);

public sealed record FileEntry(string Name, string FullPath, long Size, DateTime Modified);

/// <summary>
/// Everything the web server (phone side) and the window (PC side) share.
/// Both run in one process, so instead of talking over HTTP the window just
/// reads this object and listens to <see cref="Changed"/>.
/// </summary>
public sealed class BridgeState
{
	const int MaxTexts = 50;

	public string BaseDir { get; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "PhoneBridge");
	public string ReceivedDir => Path.Combine(BaseDir, "Received"); // phone -> PC
	public string SharedDir => Path.Combine(BaseDir, "Shared");     // PC -> phone

	readonly string _tokenFile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "PhoneBridge", "token.txt");
	readonly List<TextItem> _texts = new();
	readonly object _lock = new();
	readonly FileSystemWatcher[] _watchers;

	/// <summary>Raised on any thread when files or texts change. UI code must marshal to its own thread.</summary>
	public event Action? Changed;

	/// <summary>Raised when the phone sends text, so the window can put it on the clipboard.</summary>
	public event Action<TextItem>? TextFromPhone;

	/// <summary>
	/// Raised when an upload from the phone finishes, with the saved file's name and whether
	/// it came from automatic sync (true) or the "Send" button (false).
	/// </summary>
	public event Action<string, bool>? FileFromPhone;

	public void RaiseFileFromPhone(string name, bool viaSync = false) => FileFromPhone?.Invoke(name, viaSync);

	/// <summary>
	/// Reads the PC clipboard as text. Set by the window, because Windows only allows clipboard
	/// access from a UI (STA) thread, and the web server runs on background threads.
	/// </summary>
	public Func<string?>? ReadPcClipboard { get; set; }

	// ---- automatic sync: remembers what was already synced ------------------

	readonly string _syncLedgerFile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "PhoneBridge", "synced.txt");
	HashSet<string>? _syncLedger;

	/// <summary>When the last photo arrived through automatic sync (null = never).</summary>
	public DateTime? LastSync => File.Exists(_syncLedgerFile) ? File.GetLastWriteTime(_syncLedgerFile) : null;

	public int SyncedCount { get { lock (_lock) return Ledger().Count; } }

	// "name|size" identifies a photo well enough: the Shortcut sends the same file under the same
	// name every time. Lower-case because Windows file names ignore case.
	static string SyncKey(string name, long size) => $"{name.ToLowerInvariant()}|{size}";

	HashSet<string> Ledger()
	{
		if (_syncLedger is not null) return _syncLedger;
		_syncLedger = File.Exists(_syncLedgerFile) ? File.ReadAllLines(_syncLedgerFile).ToHashSet() : new HashSet<string>();
		return _syncLedger;
	}

	/// <summary>
	/// True if this photo is still in Received: same name (or a "name (2).jpg" copy of it) and same size.
	/// Shortcuts send a photo under the same name every time, so this stops "Send Pic To Pc" making
	/// copies when run twice. It deliberately ignores the sync history: a photo the user deleted from
	/// the PC, then shares again, is wanted again.
	/// </summary>
	public bool AlreadyReceived(string name, long size)
	{
		var stem = Path.GetFileNameWithoutExtension(name);
		var ext = Path.GetExtension(name);
		var dir = new DirectoryInfo(ReceivedDir);
		if (!dir.Exists) return false;
		return dir.EnumerateFiles(stem + "*" + ext).Any(f => f.Length == size
			&& (f.Name.Equals(name, StringComparison.OrdinalIgnoreCase)
				|| System.Text.RegularExpressions.Regex.IsMatch(f.Name[stem.Length..^ext.Length], @"^ \(\d+\)$")));
	}

	public void MarkSynced(string name, long size)
	{
		lock (_lock)
		{
			// Append-only text file: one line per photo, cheap to add to and survives restarts.
			if (Ledger().Add(SyncKey(name, size)))
			{
				Directory.CreateDirectory(Path.GetDirectoryName(_syncLedgerFile)!);
				File.AppendAllText(_syncLedgerFile, SyncKey(name, size) + Environment.NewLine);
			}
		}
	}

	public string Token { get; private set; }

	public BridgeState()
	{
		Directory.CreateDirectory(ReceivedDir);
		Directory.CreateDirectory(SharedDir);
		Token = LoadOrCreateToken();

		// Watch both folders so files added or deleted in Explorer show up in the app too.
		_watchers = new[] { ReceivedDir, SharedDir }.Select(dir =>
		{
			var w = new FileSystemWatcher(dir) { EnableRaisingEvents = true };
			w.Created += (_, _) => RaiseChanged();
			w.Deleted += (_, _) => RaiseChanged();
			w.Renamed += (_, _) => RaiseChanged();
			return w;
		}).ToArray();
	}

	// ---- access token: the secret inside the QR code ----------------------

	string LoadOrCreateToken()
	{
		try
		{
			var t = File.ReadAllText(_tokenFile).Trim();
			if (t.Length >= 12) return t;
		}
		catch (IOException) { }
		catch (UnauthorizedAccessException) { }
		return NewToken();
	}

	/// <summary>Makes a new secret. Every phone paired with the old one loses access.</summary>
	public string NewToken()
	{
		// 12 random bytes = 96 bits: far too many to guess over Wi-Fi.
		Token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(12)).Replace('+', '-').Replace('/', '_');
		Directory.CreateDirectory(Path.GetDirectoryName(_tokenFile)!);
		File.WriteAllText(_tokenFile, Token);
		RaiseChanged();
		return Token;
	}

	public bool CheckToken(string? candidate)
	{
		if (string.IsNullOrEmpty(candidate)) return false;
		// Constant-time compare: a normal == stops at the first wrong character,
		// and that timing difference can leak the secret one character at a time.
		var a = System.Text.Encoding.UTF8.GetBytes(candidate);
		var b = System.Text.Encoding.UTF8.GetBytes(Token);
		return CryptographicOperations.FixedTimeEquals(a, b);
	}

	// ---- texts ---------------------------------------------------------------

	public IReadOnlyList<TextItem> Texts
	{
		get { lock (_lock) return _texts.ToList(); } // copy, so callers never see the list change under them
	}

	public TextItem AddText(string text, bool fromPhone)
	{
		var item = new TextItem(Convert.ToHexString(RandomNumberGenerator.GetBytes(4)), text, fromPhone, DateTime.Now);
		lock (_lock)
		{
			_texts.Insert(0, item);
			if (_texts.Count > MaxTexts) _texts.RemoveRange(MaxTexts, _texts.Count - MaxTexts);
		}
		RaiseChanged();
		if (fromPhone) TextFromPhone?.Invoke(item);
		return item;
	}

	public void ClearTexts()
	{
		lock (_lock) _texts.Clear();
		RaiseChanged();
	}

	// ---- files ---------------------------------------------------------------

	public static IReadOnlyList<FileEntry> ListFiles(string dir) =>
		new DirectoryInfo(dir).EnumerateFiles()
			.Where(f => !f.Name.EndsWith(".part", StringComparison.OrdinalIgnoreCase)) // uploads still in progress
			.OrderByDescending(f => f.LastWriteTime)
			.Select(f => new FileEntry(f.Name, f.FullName, f.Length, f.LastWriteTime))
			.ToList();

	/// <summary>
	/// Turns a name that came from the network into a plain file name.
	/// This is the security gate: without it a phone could send "..\..\Windows\evil.dll".
	/// </summary>
	public static string SafeName(string? raw)
	{
		var name = Path.GetFileName((raw ?? "").Replace('\\', '/').Split('/').Last()).Trim().Trim('.');
		foreach (var c in Path.GetInvalidFileNameChars()) name = name.Replace(c, '_');
		if (name.Length > 200) name = name[..200];
		return name.Length == 0 ? "file" : name;
	}

	/// <summary>"photo.jpg" -> "photo (1).jpg" if taken, so nothing is ever overwritten.</summary>
	public static string UniquePath(string dir, string name)
	{
		var path = Path.Combine(dir, name);
		var stem = Path.GetFileNameWithoutExtension(name);
		var ext = Path.GetExtension(name);
		for (int n = 1; File.Exists(path) || File.Exists(path + ".part"); n++)
			path = Path.Combine(dir, $"{stem} ({n}){ext}");
		return path;
	}

	/// <summary>Resolves a file inside <paramref name="dir"/>, or null if the name tries to leave it.</summary>
	public static string? FileIn(string dir, string name)
	{
		var safe = SafeName(name);
		if (safe != name) return null;
		var path = Path.Combine(dir, safe);
		return File.Exists(path) ? path : null;
	}

	public void RaiseChanged() => Changed?.Invoke();
}
