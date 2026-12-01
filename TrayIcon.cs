using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Media;
using PhoneBridge.Services;
using Forms = System.Windows.Forms;

namespace PhoneBridge;

/// <summary>
/// The icon in the notification area (next to the clock). Left-click opens the window;
/// right-click shows a menu. The icon itself comes from Windows Forms (NotifyIcon), because
/// WPF has no tray API, but the menu is a WPF ContextMenu so it gets the Windows 11 look.
/// </summary>
public sealed class TrayIcon : IDisposable
{
	readonly Forms.NotifyIcon _icon;
	readonly ContextMenu _menu;
	readonly MenuItem _mirrorItem;
	readonly MirrorService _mirror;

	public event Action? OpenRequested;
	public event Action? OpenReceivedRequested;
	public event Action? QuitRequested;

	public TrayIcon(MirrorService mirror)
	{
		_mirror = mirror;

		_icon = new Forms.NotifyIcon
		{
			Icon = LoadIcon(),
			Text = "PhoneBridge", // hover tooltip
			Visible = true,
		};
		_icon.MouseClick += (_, e) =>
		{
			if (e.Button == Forms.MouseButtons.Left) OpenRequested?.Invoke();
			else if (e.Button == Forms.MouseButtons.Right) ShowMenu();
		};
		_icon.BalloonTipClicked += (_, _) => OpenRequested?.Invoke();

		_mirrorItem = Item("", "", () =>
		{
			if (_mirror.IsRunning) _mirror.Stop(); else _mirror.Start();
		});

		_menu = new ContextMenu { Placement = PlacementMode.MousePoint };
		var open = Item("Open PhoneBridge", "", () => OpenRequested?.Invoke());
		open.FontWeight = FontWeights.SemiBold; // the default action, as in other Windows tray menus
		_menu.Items.Add(open);
		_menu.Items.Add(new Separator());
		_menu.Items.Add(_mirrorItem);
		_menu.Items.Add(Item("Open Received folder", "", () => OpenReceivedRequested?.Invoke()));
		_menu.Items.Add(new Separator());
		_menu.Items.Add(Item("Quit PhoneBridge", "", () => QuitRequested?.Invoke()));

		// A tray menu belongs to no window. Unless its popup is made the foreground window,
		// clicking somewhere else on the desktop won't close it.
		_menu.Opened += (_, _) =>
		{
			if (PresentationSource.FromVisual(_menu) is HwndSource src) SetForegroundWindow(src.Handle);
		};
	}

	void ShowMenu()
	{
		// Refresh the mirroring item each time, since the receiver can be started or stopped elsewhere.
		_mirrorItem.Header = _mirror.IsRunning ? "Turn off screen mirroring" : "Turn on screen mirroring";
		_mirrorItem.IsEnabled = _mirror.IsInstalled;
		_menu.IsOpen = true;
	}

	/// <summary>A Windows notification from the tray icon. Clicking it opens the window.</summary>
	public void Notify(string title, string text) =>
		_icon.ShowBalloonTip(4000, title, text, Forms.ToolTipIcon.None);

	static MenuItem Item(string header, string glyph, Action onClick)
	{
		var item = new MenuItem
		{
			Header = header,
			Icon = new TextBlock
			{
				Text = glyph,
				FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
				FontSize = 14,
			},
		};
		item.Click += (_, _) => onClick();
		return item;
	}

	static System.Drawing.Icon LoadIcon()
	{
		// Same .ico as the window, read from inside the .exe. Asking for the small-icon size
		// lets Windows pick the sharpest image for the screen's scaling (16 px, 24 px, ...).
		var info = Application.GetResourceStream(new Uri("pack://application:,,,/Assets/PhoneBridge.ico"));
		using var stream = info.Stream;
		return new System.Drawing.Icon(stream, Forms.SystemInformation.SmallIconSize);
	}

	public void Dispose()
	{
		// Without this the icon lingers in the tray until the mouse passes over it.
		_icon.Visible = false;
		_icon.Dispose();
	}

	[DllImport("user32.dll")]
	static extern bool SetForegroundWindow(IntPtr hWnd);
}
