using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;
using PhoneBridge.Services;
using QRCoder;

namespace PhoneBridge;

// What the list rows bind to. Plain records: the lists are rebuilt on every change,
// so nothing needs INotifyPropertyChanged.
public sealed record FileRow(string Name, string Meta, string Glyph, string FullPath)
{
	/// <summary>Only pictures get a Copy button (it copies the picture itself, not the file).</summary>
	public Visibility CopyVisibility => MainWindow.IsImage(Name) ? Visibility.Visible : Visibility.Collapsed;
}
public sealed record TextRow(string Text, string Meta, string Glyph);

public partial class MainWindow : Window
{
	readonly BridgeState _state;
	readonly MirrorService _mirror;
	readonly BridgeServer _server;
	readonly AppSettings _settings;
	readonly CameraService _camera;
	readonly WebcamService _webcam;
	readonly DispatcherTimer _timer;
	readonly DispatcherTimer _syncTimer;
	int _syncBatch;
	readonly DispatcherTimer _autoCopyTimer;
	string? _autoCopyPath;  // newest picture waiting to be copied
	bool _autoCopyNotify;   // announce it (Send button) or leave it to the sync notice
	bool _batchCopied;      // the sync notice should mention the clipboard
	bool _refreshQueued;
	bool _loadingSettings;

	public MainWindow(BridgeState state, MirrorService mirror, BridgeServer server, AppSettings settings, CameraService camera, WebcamService webcam)
	{
		InitializeComponent();
		_state = state;
		_mirror = mirror;
		_server = server;
		_settings = settings;
		_camera = camera;
		_webcam = webcam;
		_camera.FrameArrived += OnCameraFrame;
		_camera.StatusChanged += () => Dispatcher.InvokeAsync(UpdateCamera);

		_loadingSettings = true; // so setting IsChecked below doesn't trigger a save
		MirrorAutoStart.IsChecked = settings.StartMirrorOnLaunch;
		AutoCopy.IsChecked = settings.AutoCopyFromPhone;
		AutoCopyPhotos.IsChecked = settings.AutoCopyPhotos;
		FillQualityBox();
		_loadingSettings = false;

		// These events fire on server / file-watcher threads. WPF controls may only be touched
		// from the UI thread, so every handler hops over with Dispatcher.InvokeAsync.
		_state.Changed += QueueRefresh;
		_state.TextFromPhone += item => Dispatcher.InvokeAsync(() => OnTextFromPhone(item));
		// Called from a server thread: Invoke (not InvokeAsync) waits for the UI thread to read it.
		_state.ReadPcClipboard = () => Dispatcher.Invoke(() =>
		{
			for (int i = 0; i < 10; i++) // another app may be holding the clipboard for a moment
			{
				try { return Clipboard.ContainsText() ? Clipboard.GetText() : ""; }
				catch (COMException) { Thread.Sleep(30); }
			}
			return "";
		});
		_syncTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
		_syncTimer.Tick += (_, _) =>
		{
			_syncTimer.Stop();
			var msg = _syncBatch == 1 ? "1 new photo from iPhone" : $"{_syncBatch} new photos from iPhone";
			if (_batchCopied) msg += _syncBatch == 1 ? ", copied to the clipboard" : " (the newest is on the clipboard)";
			_syncBatch = 0;
			_batchCopied = false;
			if (IsVisible) ShowToast(msg);
			else Tray?.Notify("iPhone sync", msg + ". They're in PhoneBridge › Received.");
		};
		// Auto-copy waits for pictures to stop arriving (1 s, under the 3 s sync notice), then copies the
		// newest once, instead of decoding every photo of a batch only to replace it on the clipboard.
		_autoCopyTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
		_autoCopyTimer.Tick += async (_, _) =>
		{
			_autoCopyTimer.Stop();
			if (_autoCopyPath is not { } path) return;
			_autoCopyPath = null;
			bool notify = _autoCopyNotify;
			bool ok = await CopyImageAsync(path) is null;
			if (!notify) { _batchCopied = ok; return; } // the sync notice reports it
			var name = Path.GetFileName(path);
			var msg = ok ? $"{name} from iPhone is on the clipboard · press Ctrl+V to paste" : $"{name} was saved to PhoneBridge › Received.";
			if (IsVisible) ShowToast(ok ? "Picture from iPhone copied · press Ctrl+V to paste" : $"Received {name}");
			else Tray?.Notify("Received from iPhone", msg);
		};
		_state.FileFromPhone += (name, viaSync) => Dispatcher.InvokeAsync(() =>
		{
			bool copyIt = _settings.AutoCopyPhotos && IsImage(name);
			if (copyIt)
			{
				_autoCopyPath = Path.Combine(_state.ReceivedDir, name);
				_autoCopyNotify = !viaSync;
				_autoCopyTimer.Stop();
				_autoCopyTimer.Start();
			}
			if (viaSync)
			{
				// Sync can bring 50 photos in a row: count them and announce once when they stop
				// arriving (each new photo restarts the 3-second wait), not 50 notifications.
				_syncBatch++;
				_syncTimer.Stop();
				_syncTimer.Start();
			}
			// In the window you see the file appear in the list; in the tray you'd miss it, so notify.
			// (Pictures being auto-copied are announced once they're on the clipboard.)
			else if (!copyIt && !IsVisible) Tray?.Notify("Received from iPhone", $"{name} was saved to PhoneBridge › Received.");
		});

		// One timer keeps the mirroring status and the "2 min ago" labels current.
		_timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
		_timer.Tick += (_, _) => { UpdateMirror(); UpdateCamera(); if (DateTime.Now.Second < 2) Refresh(); };
		_timer.Start();

		ShowPairing();
		Refresh();
		UpdateMirror();
	}

	/// <summary>Set by App after creating the tray icon (the icon needs the window first).</summary>
	public TrayIcon? Tray { get; set; }

	/// <summary>
	/// The close button (X) hides the window instead of exiting, so files and text from the
	/// iPhone keep arriving. Quitting is done from the tray menu.
	/// </summary>
	protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
	{
		if (!App.IsQuitting)
		{
			e.Cancel = true; // keep the window object alive; just hide it
			Hide();
			_previewOn = false; // no one can see the preview: stop decoding frames
			if (!_settings.TrayHintShown)
			{
				Tray?.Notify("PhoneBridge is still running",
					"It's in the tray by the clock. Right-click the icon and choose Quit to close it.");
				_settings.TrayHintShown = true;
				_settings.Save();
			}
		}
		base.OnClosing(e);
	}

	public void ShowFromTray()
	{
		Show();
		_previewOn = CamTab.IsChecked == true;
		if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
		Activate();
		Refresh(); // labels like "2 min ago" may be stale after a while hidden
		UpdateMirror();
	}

	protected override void OnClosed(EventArgs e)
	{
		_timer.Stop();
		_state.Changed -= QueueRefresh;
		base.OnClosed(e);
	}

	// ======================= refresh =======================

	/// <summary>
	/// Coalesces bursts of change events (copying 50 photos fires 50+ watcher events)
	/// into a single redraw on the UI thread.
	/// </summary>
	void QueueRefresh()
	{
		if (_refreshQueued) return;
		_refreshQueued = true;
		Dispatcher.InvokeAsync(() => { _refreshQueued = false; Refresh(); }, DispatcherPriority.Background);
	}

	void Refresh()
	{
		var received = BridgeState.ListFiles(_state.ReceivedDir);
		var shared = BridgeState.ListFiles(_state.SharedDir);
		var texts = _state.Texts;

		ReceivedList.ItemsSource = received.Select(ToRow).ToList();
		SharedList.ItemsSource = shared.Select(ToRow).ToList();
		TextList.ItemsSource = texts.Select(t => new TextRow(
			t.Text,
			(t.FromPhone ? "From iPhone" : "From this PC") + " · " + Ago(t.Time),
			t.FromPhone ? "" : "")).ToList();

		ReceivedEmpty.Visibility = received.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
		SharedEmpty.Visibility = shared.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
		TextEmpty.Visibility = texts.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
		ReceivedCount.Text = Count(received.Count, "file") + (received.Count > 0 ? " · " + Size(received.Sum(f => f.Size)) : "");
		SharedCount.Text = Count(shared.Count, "file") + " on offer";
	}

	static FileRow ToRow(FileEntry f) => new(f.Name, $"{Size(f.Size)} · {Ago(f.Modified)}", GlyphFor(f.Name), f.FullPath);

	// ======================= pairing =======================

	void ShowPairing()
	{
		var url = _server.PhoneUrl;
		LinkText.Text = url.Split("?k=")[0];   // show the address but not the secret part
		StatusText.Text = $"Online · {BridgeServer.LanAddress()}";

		// QRCoder makes a PNG in memory; BitmapImage decodes it for WPF.
		using var gen = new QRCodeGenerator();
		using var data = gen.CreateQrCode(url, QRCodeGenerator.ECCLevel.M);
		var png = new PngByteQRCode(data).GetGraphic(8, drawQuietZones: false);
		var img = new BitmapImage();
		img.BeginInit();
		img.CacheOption = BitmapCacheOption.OnLoad; // read everything now so the stream can be dropped
		img.StreamSource = new MemoryStream(png);
		img.EndInit();
		img.Freeze();
		QrImage.Source = img;
	}

	void OnCopyLink(object sender, RoutedEventArgs e)
	{
		if (SetClipboard(_server.PhoneUrl)) ShowToast("Link copied. Open it in Safari on the iPhone.");
	}

	void OnNewLink(object sender, RoutedEventArgs e)
	{
		var answer = MessageBox.Show(this,
			"Make a new pairing code?\n\nPhones connected with the current code will lose access until they scan the new one.",
			"New code", MessageBoxButton.OKCancel, MessageBoxImage.Question);
		if (answer != MessageBoxResult.OK) return;
		_state.NewToken();
		ShowPairing();
		ShowToast("New code ready. Old connections no longer work.");
	}

	// ======================= mirroring =======================

	void UpdateMirror()
	{
		bool installed = _mirror.IsInstalled, running = installed && _mirror.IsRunning;

		MirrorState.Text = !installed ? "Not installed" : running ? "Ready" : "Off";
		MirrorDot.Fill = (Brush)FindResource(running ? "SystemFillColorSuccessBrush" : "TextFillColorTertiaryBrush");
		MirrorHelp.Text = !installed
			? "Needs the free uxplay-windows AirPlay receiver. Install it once and mirroring works from Control Center."
			: running
				? $"On the iPhone: Control Center › Screen Mirroring › {MirrorService.ReceiverName}."
				: "Turn on to let the iPhone find this PC in Control Center › Screen Mirroring.";
		MirrorButtonText.Text = !installed ? "Install receiver" : running ? "Turn off" : "Turn on";
		MirrorButtonIcon.Text = !installed ? "" : running ? "" : "";
		// The accent (filled blue) style marks the action we expect you to take next.
		MirrorButton.SetResourceReference(StyleProperty, running ? typeof(Button) : "AccentButtonStyle");
	}

	void OnMirrorToggle(object sender, RoutedEventArgs e)
	{
		if (!_mirror.IsInstalled)
		{
			// winget shows its own console window with progress, and Windows asks for admin consent.
			Process.Start(new ProcessStartInfo("winget", "install --id leapbtw.uxplay --exact --accept-package-agreements")
			{
				UseShellExecute = true,
			})?.Dispose();
			ShowToast("Installing the receiver. Follow the Windows prompts.");
			return;
		}
		if (_mirror.IsRunning) { _mirror.Stop(); ShowToast("Screen mirroring turned off"); }
		else { _mirror.Start(); ShowToast("Screen mirroring is on"); }
		// The process takes a moment to appear; the 2-second timer picks it up.
		Dispatcher.InvokeAsync(UpdateMirror, DispatcherPriority.Background);
	}

	static string Describe(MirrorQuality q) => q switch
	{
		MirrorQuality.Best => "Best · 1080p, 60 fps",
		MirrorQuality.Balanced => "Balanced · 1080p, 30 fps",
		MirrorQuality.Light => "Light · 720p, 30 fps",
		_ => "",
	};

	void FillQualityBox()
	{
		// Tag holds the enum value; the text is just for people. Auto says what it picked,
		// so you can tell why your PC got 30 fps instead of 60.
		var detected = MirrorService.DetectQuality();
		QualityBox.Items.Clear();
		foreach (var q in Enum.GetValues<MirrorQuality>())
		{
			var text = q == MirrorQuality.Auto ? $"Auto ({detected})" : Describe(q);
			QualityBox.Items.Add(new ComboBoxItem { Content = text, Tag = q, ToolTip = q == MirrorQuality.Auto ? $"Chosen for this PC: {Describe(detected)}" : null });
		}
		QualityBox.SelectedIndex = (int)_settings.MirrorQuality;
	}

	void OnQualityChanged(object sender, SelectionChangedEventArgs e)
	{
		if (_loadingSettings || QualityBox.SelectedItem is not ComboBoxItem { Tag: MirrorQuality q }) return;
		_settings.MirrorQuality = q;
		_settings.Save();
		bool wasRunning = _mirror.IsRunning;
		_mirror.Quality = q;
		_mirror.ApplySettings(); // rewrites the receiver's options; restarts it if running
		ShowToast(wasRunning
			? $"Quality set to {Describe(_mirror.Effective)}. Start mirroring again on the iPhone."
			: $"Quality set to {Describe(_mirror.Effective)}");
	}

	// ======================= files =======================

	void OnDragEnter(object sender, DragEventArgs e)
	{
		bool files = e.Data.GetDataPresent(DataFormats.FileDrop);
		e.Effects = files ? DragDropEffects.Copy : DragDropEffects.None;
		e.Handled = true;
		if (!files) return;
		FilesTab.IsChecked = true; // dragging files over the window jumps to the Files tab
		DropBorder.Stroke = (Brush)FindResource("AccentFillColorDefaultBrush");
		DropTitle.Text = "Release to send to your iPhone";
	}

	void OnDragLeave(object sender, DragEventArgs e) => ResetDropZone();

	void ResetDropZone()
	{
		// Re-link to the theme brush (not a fixed color) so it still follows light/dark switches.
		DropBorder.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, "ControlStrokeColorDefaultBrush");
		DropTitle.Text = "Drop files here to send them to your iPhone";
	}

	async void OnDrop(object sender, DragEventArgs e)
	{
		ResetDropZone();
		if (e.Data.GetData(DataFormats.FileDrop) is string[] paths) await OfferFiles(paths);
	}

	void OnChooseFiles(object sender, RoutedEventArgs e)
	{
		var dlg = new OpenFileDialog { Multiselect = true, Title = "Choose files to send to your iPhone" };
		if (dlg.ShowDialog(this) == true) _ = OfferFiles(dlg.FileNames);
	}

	/// <summary>Copies files into the Shared folder, which is what the iPhone page lists.</summary>
	async Task OfferFiles(IEnumerable<string> paths)
	{
		var files = paths.Where(File.Exists).ToList(); // folders are skipped
		if (files.Count == 0) { ShowToast("Only files can be sent, not folders."); return; }
		ShowToast($"Copying {Count(files.Count, "file")}…");
		// Copy on a background thread: a big video would otherwise freeze the window.
		await Task.Run(() =>
		{
			foreach (var src in files)
				File.Copy(src, BridgeState.UniquePath(_state.SharedDir, Path.GetFileName(src)));
		});
		ShowToast(files.Count == 1 ? $"{Path.GetFileName(files[0])} is ready on the iPhone" : $"{files.Count} files are ready on the iPhone");
	}

	void OnRowClick(object sender, MouseButtonEventArgs e)
	{
		if (e.ClickCount == 2 && sender is FrameworkElement { Tag: FileRow row }) OpenPath(row.FullPath);
	}

	void OnOpenFile(object sender, RoutedEventArgs e) => OpenPath(RowOf(sender).FullPath);

	void OnShowInFolder(object sender, RoutedEventArgs e) =>
		Process.Start("explorer.exe", $"/select,\"{RowOf(sender).FullPath}\"")?.Dispose();

	void OnDeleteReceived(object sender, RoutedEventArgs e)
	{
		var row = RowOf(sender);
		// Recycle Bin instead of permanent delete: a misclick on a photo shouldn't lose it.
		if (RecycleBin.Send(row.FullPath)) ShowToast($"{row.Name} moved to the Recycle Bin");
	}

	void OnRemoveShared(object sender, RoutedEventArgs e)
	{
		// Safe to delete outright: it's our copy; the original stays wherever it was dropped from.
		var row = RowOf(sender);
		try { File.Delete(row.FullPath); }
		catch (IOException) { ShowToast("That file is in use. Try again in a moment."); }
	}

	void OnOpenReceived(object sender, RoutedEventArgs e) => OpenPath(_state.ReceivedDir);
	void OnOpenBaseFolder(object sender, RoutedEventArgs e) => OpenPath(_state.BaseDir);

	static FileRow RowOf(object sender) => (FileRow)((FrameworkElement)sender).Tag;

	static void OpenPath(string path) =>
		Process.Start(new ProcessStartInfo(path) { UseShellExecute = true })?.Dispose(); // "open with default app"

	// ======================= text & clipboard =======================

	void OnTextFromPhone(TextItem item)
	{
		bool copied = _settings.AutoCopyFromPhone && SetClipboard(item.Text);
		if (IsVisible)
			ShowToast(copied ? "Text from iPhone copied. Press Ctrl+V to paste." : "New text from iPhone");
		else
			Tray?.Notify(copied ? "Text from iPhone copied" : "New text from iPhone",
				item.Text.Length > 120 ? item.Text[..120] + "…" : item.Text);
	}

	void OnSendText(object sender, RoutedEventArgs e)
	{
		var text = SendBox.Text;
		if (string.IsNullOrWhiteSpace(text)) return;
		_state.AddText(text, fromPhone: false);
		SendBox.Clear();
		ShowToast("Sent. Tap Copy on the iPhone to use it.");
	}

	void OnSendBoxKey(object sender, KeyEventArgs e)
	{
		if (e.Key == Key.Enter && Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
		{
			OnSendText(sender, e);
			e.Handled = true; // otherwise the TextBox also inserts a new line
		}
	}

	void OnPasteClipboard(object sender, RoutedEventArgs e)
	{
		if (Clipboard.ContainsText()) SendBox.Text = Clipboard.GetText();
		SendBox.Focus();
		SendBox.CaretIndex = SendBox.Text.Length;
	}

	void OnCopyText(object sender, RoutedEventArgs e)
	{
		if (SetClipboard(((TextRow)((FrameworkElement)sender).Tag).Text)) ShowToast("Copied");
	}

	void OnClearTexts(object sender, RoutedEventArgs e) => _state.ClearTexts();

	public static bool IsImage(string name) => Path.GetExtension(name).ToLowerInvariant()
		is ".jpg" or ".jpeg" or ".png" or ".heic" or ".heif" or ".gif" or ".webp" or ".bmp" or ".tif" or ".tiff";

	/// <summary>
	/// Puts a received picture on the PC clipboard, so Ctrl+V pastes it into chat apps, Word, Paint...
	/// The clipboard gets the picture in two forms, and each app takes the one it understands:
	///   - the pixels ("Bitmap", plus "PNG" so apps that support it keep transparency)
	///   - the file itself, so pasting in File Explorer or a chat app's upload copies the original.
	///     Not for HEIC: most apps can't show it, and they'd pick the unreadable file over the pixels.
	/// </summary>
	async void OnCopyImage(object sender, RoutedEventArgs e)
	{
		var button = (Button)sender;
		button.IsEnabled = false;
		var error = await CopyImageAsync(RowOf(sender).FullPath);
		button.IsEnabled = true;
		ShowToast(error ?? "Picture copied · paste it with Ctrl+V");
	}

	/// <summary>Copies a picture file to the clipboard (see <see cref="OnCopyImage"/>). Returns null, or why it failed.</summary>
	async Task<string?> CopyImageAsync(string fullPath)
	{
		try
		{
			// Decoding a 12-48 MP photo takes a moment: do it off the UI thread. Freeze() makes the
			// result read-only, which is what lets another thread hand it back to the UI thread.
			var (image, png) = await Task.Run(() =>
			{
				var frame = BitmapDecoder.Create(new Uri(fullPath), BitmapCreateOptions.None, BitmapCacheOption.OnLoad).Frames[0];
				// Photos often store "rotate 90°" in EXIF instead of rotated pixels; apply it so the paste is upright.
				// Then copy the pixels into a plain 32-bit bitmap. Handing WPF the decoder's frame directly
				// left the clipboard's "Bitmap" format empty (apps that paste that format got nothing).
				var bgra = new FormatConvertedBitmap(Rotated(frame), PixelFormats.Bgra32, null, 0);
				int stride = bgra.PixelWidth * 4;
				var pixels = new byte[stride * bgra.PixelHeight];
				bgra.CopyPixels(pixels, stride, 0);
				var upright = BitmapSource.Create(bgra.PixelWidth, bgra.PixelHeight, 96, 96, PixelFormats.Bgra32, null, pixels, stride);
				upright.Freeze();
				var encoder = new PngBitmapEncoder();
				encoder.Frames.Add(BitmapFrame.Create(upright));
				var ms = new MemoryStream();
				encoder.Save(ms);
				return (upright, ms);
			});

			var data = new DataObject();
			data.SetImage(image);
			data.SetData("PNG", png);
			var ext = Path.GetExtension(fullPath).ToLowerInvariant();
			if (ext is not (".heic" or ".heif"))
				data.SetFileDropList(new System.Collections.Specialized.StringCollection { fullPath });

			for (int i = 0; ; i++) // another app may be holding the clipboard for a moment
			{
				try { Clipboard.SetDataObject(data, copy: true); break; }
				catch (COMException) when (i < 10) { await Task.Delay(30); }
			}
			return null;
		}
		catch (Exception ex) when (ex is NotSupportedException or FileFormatException or COMException or IOException
			or UnauthorizedAccessException or ArgumentException)
		{
			return Path.GetExtension(fullPath).ToLowerInvariant() is ".heic" or ".heif"
				? "Windows can't read HEIC photos yet: install “HEIF Image Extensions” from the Microsoft Store"
				: "Couldn't copy this picture";
		}
	}

	/// <summary>Applies the EXIF orientation (tag 274) of a photo; returns it unchanged if there's none.</summary>
	static BitmapSource Rotated(BitmapFrame frame)
	{
		ushort orientation = 1;
		try
		{
			if (frame.Metadata is BitmapMetadata meta && meta.GetQuery("System.Photo.Orientation") is ushort o) orientation = o;
		}
		catch (NotSupportedException) { } // formats without metadata (BMP, some PNGs)
		var (angle, flip) = orientation switch
		{
			2 => (0, true), 3 => (180, false), 4 => (180, true),
			5 => (90, true), 6 => (90, false), 7 => (270, true), 8 => (270, false),
			_ => (0, false),
		};
		if (angle == 0 && !flip) return frame;
		var t = new TransformGroup();
		if (flip) t.Children.Add(new ScaleTransform(-1, 1));
		t.Children.Add(new RotateTransform(angle));
		return new TransformedBitmap(frame, t);
	}

	/// <summary>
	/// The clipboard is shared by every app, and Windows lets only one open it at a time.
	/// If another app holds it this throws, so retry briefly instead of crashing.
	/// </summary>
	static bool SetClipboard(string text)
	{
		for (int i = 0; i < 10; i++)
		{
			try { Clipboard.SetText(text); return true; }
			catch (COMException) { Thread.Sleep(30); }
		}
		return false;
	}

	// ======================= misc UI =======================

	void OnTabChanged(object sender, RoutedEventArgs e)
	{
		if (FilesView is null) return; // fires once during InitializeComponent, before the views exist
		FilesView.Visibility = FilesTab.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
		ClipView.Visibility = ClipTab.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
		CamView.Visibility = CamTab.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
		_previewOn = CamTab.IsChecked == true && IsVisible;
		if (!_previewOn) CamImage.Source = null; // let go of the last frame while hidden
		UpdateCamera();
	}

	// ======================= camera =======================

	// Read from the server thread, written on the UI thread. volatile = always read the latest value.
	volatile bool _previewOn;
	int _decoding; // 1 while a frame is being decoded/shown; newer frames are skipped meanwhile

	/// <summary>
	/// Runs on the server thread for every frame. Decodes the JPEG right here (not on the UI
	/// thread, which would make the window stutter) and hands the finished picture over.
	/// Skipped entirely when the Camera tab isn't showing, and frames are dropped while the
	/// previous one is still being drawn, so the preview never lags behind.
	/// </summary>
	void OnCameraFrame(byte[] jpeg)
	{
		if (!_previewOn || Interlocked.Exchange(ref _decoding, 1) == 1) return;
		try
		{
			var img = new BitmapImage();
			img.BeginInit();
			img.CacheOption = BitmapCacheOption.OnLoad;
			img.StreamSource = new MemoryStream(jpeg);
			img.EndInit();
			img.Freeze(); // frozen = safe to pass to another thread
			Dispatcher.InvokeAsync(() =>
			{
				if (_previewOn) CamImage.Source = img;
				Volatile.Write(ref _decoding, 0);
			});
		}
		catch (Exception) // a damaged frame: skip it
		{
			Volatile.Write(ref _decoding, 0);
		}
	}

	void UpdateCamera()
	{
		bool on = _camera.Connected;
		CamEmpty.Visibility = on && CamImage.Source is not null ? Visibility.Collapsed : Visibility.Visible;
		if (!on) CamImage.Source = null;
		CamDot.Fill = (Brush)FindResource(on ? "SystemFillColorSuccessBrush" : "TextFillColorTertiaryBrush");
		CamStatus.Text = on ? "iPhone camera connected" : "Waiting for the iPhone";
		CamDetail.Text = !on ? "Not streaming"
			: $"{_camera.Fps:0} fps · {_camera.Width}×{_camera.Height} · {(_camera.Facing == "user" ? "Front" : "Back")} camera";
	}

	public void UpdateWebcam()
	{
		bool installed = _webcam.IsInstalled, update = installed && _webcam.NeedsUpdate;
		WebcamInstall.Visibility = !installed || update ? Visibility.Visible : Visibility.Collapsed;
		WebcamInstallText.Text = update ? "Update webcam" : "Install webcam";
		WebcamRemove.Visibility = installed ? Visibility.Visible : Visibility.Collapsed;
		WebcamTitle.Text = !installed ? "PhoneBridge Camera · not installed"
			: _webcam.IsRunning ? "PhoneBridge Camera · ready" : "PhoneBridge Camera · installed, not running";
		WebcamDetail.Text = !installed
			? "Install once (asks for admin permission) to use your iPhone as a webcam in Zoom, Teams, Discord, OBS and Camera."
			: _webcam.IsRunning
				? "Choose \"PhoneBridge Camera\" as the camera in your app. It shows the iPhone picture while it's streaming."
				: $"It couldn't start: {_webcam.LastError ?? "unknown reason"}. Try Update webcam, or restart PhoneBridge.";
	}

	async void OnWebcamInstall(object sender, RoutedEventArgs e)
	{
		WebcamInstall.IsEnabled = false;
		ShowToast("Windows will ask for permission to install the webcam.");
		bool ok = await _webcam.InstallAsync();
		WebcamInstall.IsEnabled = true;
		UpdateWebcam();
		ShowToast(ok ? "PhoneBridge Camera is ready. Pick it in your video app." : $"Webcam setup didn't finish: {_webcam.LastError}");
	}

	async void OnWebcamRemove(object sender, RoutedEventArgs e)
	{
		if (MessageBox.Show(this, "Remove PhoneBridge Camera from this PC?\n\nApps will no longer see it. You can install it again any time.",
			"Remove webcam", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;
		bool ok = await _webcam.UninstallAsync();
		UpdateWebcam();
		ShowToast(ok ? "PhoneBridge Camera removed" : $"Couldn't remove it: {_webcam.LastError}");
	}

	void OnCopyCameraLink(object sender, RoutedEventArgs e)
	{
		if (SetClipboard(_server.CameraUrl)) ShowToast("Camera link copied. Open it in Safari on the iPhone.");
	}

	void OnSettingChanged(object sender, RoutedEventArgs e)
	{
		if (_loadingSettings || _settings is null) return;
		_settings.StartMirrorOnLaunch = MirrorAutoStart.IsChecked == true;
		_settings.AutoCopyFromPhone = AutoCopy.IsChecked == true;
		_settings.AutoCopyPhotos = AutoCopyPhotos.IsChecked == true;
		_settings.Save();
	}

	void ShowToast(string message)
	{
		ToastText.Text = message;
		var fade = new DoubleAnimationUsingKeyFrames();
		fade.KeyFrames.Add(new EasingDoubleKeyFrame(1, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(150))));
		fade.KeyFrames.Add(new EasingDoubleKeyFrame(1, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(2400))));
		fade.KeyFrames.Add(new EasingDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(2700))));
		Toast.BeginAnimation(OpacityProperty, fade); // starting a new one replaces any toast still showing
	}

	// ======================= formatting =======================

	static string Count(int n, string word) => $"{n} {word}{(n == 1 ? "" : "s")}";

	static string Size(long bytes)
	{
		string[] units = { "B", "KB", "MB", "GB" };
		double v = bytes; int i = 0;
		while (v >= 1024 && i < units.Length - 1) { v /= 1024; i++; }
		return i == 0 ? $"{bytes} B" : $"{v:0.#} {units[i]}";
	}

	static string Ago(DateTime t)
	{
		var s = DateTime.Now - t;
		if (s.TotalMinutes < 1) return "just now";
		if (s.TotalHours < 1) return $"{(int)s.TotalMinutes} min ago";
		if (s.TotalDays < 1) return $"{(int)s.TotalHours} h ago";
		return t.ToString("d MMM");
	}

	static string GlyphFor(string name) => Path.GetExtension(name).ToLowerInvariant() switch
	{
		".jpg" or ".jpeg" or ".png" or ".heic" or ".heif" or ".gif" or ".webp" or ".bmp" => "", // photo
		".mov" or ".mp4" or ".m4v" or ".avi" or ".mkv" => "",                                   // video
		".mp3" or ".m4a" or ".wav" or ".aac" or ".flac" => "",                                   // audio
		".zip" or ".rar" or ".7z" => "",                                                         // package
		_ => "",                                                                                 // document
	};
}

/// <summary>Sends a file to the Recycle Bin via the Windows shell (File.Delete would erase it for good).</summary>
static class RecycleBin
{
	[StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
	struct SHFILEOPSTRUCT
	{
		public IntPtr hwnd;
		public uint wFunc;
		public string pFrom;
		public string? pTo;
		public ushort fFlags;
		public int fAnyOperationsAborted;
		public IntPtr hNameMappings;
		public string? lpszProgressTitle;
	}

	[DllImport("shell32.dll", CharSet = CharSet.Unicode)]
	static extern int SHFileOperation(ref SHFILEOPSTRUCT op);

	const uint FO_DELETE = 3;
	const ushort FOF_ALLOWUNDO = 0x40, FOF_NOCONFIRMATION = 0x10, FOF_SILENT = 0x4;

	public static bool Send(string path)
	{
		var op = new SHFILEOPSTRUCT
		{
			wFunc = FO_DELETE,
			pFrom = path + "\0\0", // the API takes a list of paths ending in a double null
			fFlags = FOF_ALLOWUNDO | FOF_NOCONFIRMATION | FOF_SILENT,
		};
		return SHFileOperation(ref op) == 0;
	}
}
