using System.Diagnostics;
using System.IO;
using System.Windows;
using PhoneBridge.Services;

namespace PhoneBridge;

public partial class App : Application
{
	const string InstanceName = "PhoneBridge.SingleInstance";
	const string ShowSignalName = "PhoneBridge.ShowWindow";
	const string QuitSignalName = "PhoneBridge.Quit";

	Mutex? _singleInstance;
	EventWaitHandle? _showSignal, _quitSignal;
	BridgeServer? _server;
	MirrorService? _mirror;
	WebcamService? _webcam;
	TrayIcon? _tray;

	/// <summary>
	/// True once the user really wants to exit (Quit in the tray menu, or Windows shutting down).
	/// Until then, closing the window only hides it to the tray.
	/// </summary>
	public static bool IsQuitting { get; private set; }

	protected override async void OnStartup(StartupEventArgs e)
	{
		base.OnStartup(e);

		// Only one copy may run: two copies would fight over the same port and folders.
		_singleInstance = new Mutex(initiallyOwned: true, InstanceName, out bool isFirst);
		if (!isFirst)
		{
			// The first copy is probably hidden in the tray. Instead of an error, ask it to show itself:
			// a named event is a flag both processes can see, and setting it wakes the first copy.
			// "PhoneBridge.exe --quit" asks the running copy to quit instead (for scripts and uninstallers).
			// "--background" (start with Windows) leaves an already running copy alone.
			var name = e.Args.Contains("--quit") ? QuitSignalName : ShowSignalName;
			if (!e.Args.Contains("--background") && EventWaitHandle.TryOpenExisting(name, out var signal))
				using (signal) signal.Set();
			Shutdown();
			return;
		}
		if (e.Args.Contains("--quit")) { Shutdown(); return; } // nothing running to quit
		_showSignal = new EventWaitHandle(false, EventResetMode.AutoReset, ShowSignalName);
		_quitSignal = new EventWaitHandle(false, EventResetMode.AutoReset, QuitSignalName);

		var settings = AppSettings.Load();
		var state = new BridgeState();
		_mirror = new MirrorService();
		var camera = new CameraService();
		_server = new BridgeServer(state, _mirror, camera, new CertificateService());

		try
		{
			await _server.StartAsync();
		}
		catch (IOException ex) // Kestrel reports "address already in use" as an IOException
		{
			MessageBox.Show($"PhoneBridge couldn't start its connection on port {BridgeServer.Port}.\n\n{ex.Message}",
				"PhoneBridge", MessageBoxButton.OK, MessageBoxImage.Error);
			Shutdown();
			return;
		}

		_mirror.Quality = settings.MirrorQuality;
		_mirror.ApplySettings(); // restarts the receiver only if its options were out of date
		if (settings.StartMirrorOnLaunch) _mirror.Start();

		_webcam = new WebcamService();
		var window = new MainWindow(state, _mirror, _server, settings, camera, _webcam);
		MainWindow = window;

		_tray = new TrayIcon(_mirror);
		_tray.OpenRequested += window.ShowFromTray;
		_tray.OpenReceivedRequested += () => Process.Start(new ProcessStartInfo(state.ReceivedDir) { UseShellExecute = true })?.Dispose();
		_tray.QuitRequested += Quit;
		window.Tray = _tray;

		// Wait (on a pool thread, without blocking anything) for a second copy's "show yourself" signal.
		ThreadPool.RegisterWaitForSingleObject(_showSignal, (_, _) => Dispatcher.InvokeAsync(window.ShowFromTray),
			null, Timeout.Infinite, executeOnlyOnce: false);
		ThreadPool.RegisterWaitForSingleObject(_quitSignal, (_, _) => Dispatcher.InvokeAsync(Quit),
			null, Timeout.Infinite, executeOnlyOnce: true);

		// Started with Windows ("--background"): stay in the tray until the user opens it.
		if (!e.Args.Contains("--background")) window.Show();

		// Make "PhoneBridge Camera" appear in apps (if installed). Off the UI thread: Windows may take
		// a moment to set up the camera, and the window shouldn't wait for it.
		_ = Task.Run(() =>
		{
			if (_webcam.IsInstalled) _webcam.Start();
			Dispatcher.InvokeAsync(window.UpdateWebcam);
		});
	}

	bool _cleanedUp;

	/// <summary>Really exit: the window's close button only hides it.</summary>
	public void Quit()
	{
		if (IsQuitting) return;
		IsQuitting = true;

		// Make it *look* finished right away: remove the tray icon and hide the window.
		_tray?.Dispose();
		_tray = null;
		MainWindow?.Hide();

		// Then clean up. Queued at Background priority, so it runs only after WPF has closed
		// the menu and repainted. The slow parts run on pool threads, so the UI thread never
		// blocks: that blocking is what kept the menu frozen on screen.
		Dispatcher.InvokeAsync(async () =>
		{
			await CleanUpAsync();
			Shutdown(); // ShutdownMode is OnExplicitShutdown, so only this ends the app
		}, System.Windows.Threading.DispatcherPriority.Background);
	}

	/// <summary>Stops the receiver and the web server at the same time, with a time limit.</summary>
	async Task CleanUpAsync()
	{
		if (_cleanedUp) return;
		_cleanedUp = true;
		var stopReceiver = Task.Run(() => { _mirror?.Stop(); _webcam?.Stop(); });
		var stopServer = _server is null ? Task.CompletedTask : _server.DisposeAsync().AsTask();
		// ConfigureAwait(false) so this can finish even while OnExit blocks the UI thread waiting for it.
		await Task.WhenAny(Task.WhenAll(stopReceiver, stopServer), Task.Delay(TimeSpan.FromSeconds(3))).ConfigureAwait(false);
	}

	protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
	{
		// Windows is signing out or shutting down. Without this, hiding to the tray
		// would cancel the window close and hold up the shutdown.
		IsQuitting = true;
		base.OnSessionEnding(e);
		Shutdown();
	}

	protected override void OnExit(ExitEventArgs e)
	{
		// Quit already cleaned up. This path is for Windows shutting down: there's no menu to keep
		// responsive, so it's fine to wait here. Closing PhoneBridge closes the screen receiver
		// too, so nothing is left running unseen. Skipped if startup failed (no tray yet), so a
		// failed start never touches a receiver.
		if (!_cleanedUp && _tray is not null) CleanUpAsync().Wait(TimeSpan.FromSeconds(4));
		_tray?.Dispose();
		_showSignal?.Dispose();
		_quitSignal?.Dispose();
		_singleInstance?.Dispose();
		base.OnExit(e);
	}
}
