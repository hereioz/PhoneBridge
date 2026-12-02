using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Net.Http.Headers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace PhoneBridge.Services;

/// <summary>
/// The small web server the iPhone talks to. It runs inside the app (Kestrel,
/// ASP.NET Core's server) on a background thread; the window never goes through it.
///
/// Routes (all but the first four need the access cookie):
///   GET  /?k=TOKEN            pair: sets the cookie, then shows the phone page
///   GET  /install?k=TOKEN     same page, but keeps the token in the address so
///                             "Add to Home Screen" saves a link that can pair itself
///   GET  /manifest.webmanifest?k=TOKEN   tells iOS how to install the page as an app
///   GET  /icon-180.png, /icon-512.png    Home Screen icons (not secret)
///   GET  /api/state           texts, files on offer, mirroring status
///   POST /api/upload          body = raw file bytes, X-Filename header = name
///   POST /api/text            {"text": "..."}
///   POST /api/mirror          start the AirPlay receiver
///   GET  /files/{name}        download a file the PC is offering
///   GET  /api/sync            returns the PC clipboard as text ("Paste from PC" shortcut)
///   POST /api/sync            from iPhone Shortcuts: a form field "text" goes to the PC clipboard;
///                             file fields are photos (skipped if still in Received; a "share" field always saves)
///                             ("Copy to PC"); file fields are synced photos. Multipart form with one or
///                             more files; skips ones already synced. Auth: X-PhoneBridge-Key header
///
/// Camera (webcam): served over HTTPS on <see cref="HttpsPort"/>, because Safari only allows
/// camera access on secure pages.
///   GET  /camera-profile.mobileconfig   iOS profile that installs PhoneBridge's certificate
///   GET  /camera/ping                   open; lets the http page test whether HTTPS is trusted yet
///   GET  /camera?k=TOKEN                the camera page (pairs over HTTPS, like "/")
///   WS   /camera/ws                     the phone streams JPEG frames here
///   GET  /camera/latest?after=N         this PC only: newest frame for the virtual webcam DLL
/// </summary>
public sealed class BridgeServer : IAsyncDisposable
{
	public const int Port = 47820;
	/// <summary>HTTPS port for the camera page (same server, second listener).</summary>
	public const int HttpsPort = 47821;
	const string Cookie = "pb";
	/// <summary>Header Shortcuts uses instead of the cookie (it can't share Safari's cookies).</summary>
	public const string KeyHeader = "X-PhoneBridge-Key";

	readonly BridgeState _state;
	readonly MirrorService _mirror;
	readonly CameraService _camera;
	readonly CertificateService _certs;
	WebApplication? _app;

	public BridgeServer(BridgeState state, MirrorService mirror, CameraService camera, CertificateService certs)
	{
		_state = state;
		_mirror = mirror;
		_camera = camera;
		_certs = certs;
	}

	// The QR code uses the IP address: it works on every network, so the first connection always does.
	public string PhoneUrl => $"http://{LanAddress()}:{Port}/?k={_state.Token}";

	/// <summary>
	/// This PC's name on the home network, like "desktop-lfj7bk9.local". The router can hand the PC a
	/// different IP address after a restart, which would break a saved Home Screen app or Shortcut;
	/// the name stays the same. iPhones look ".local" names up with Bonjour (multicast DNS), which
	/// Windows and the Bonjour service installed with uxplay answer, but some networks block it. So the
	/// phone page tests the name (GET /ping) and switches to it only if it works; otherwise everything
	/// stays on the IP address. Falls back to the IP if the PC's name can't be used in an address.
	/// </summary>
	public static string PcHost()
	{
		var name = Environment.MachineName.ToLowerInvariant();
		return System.Text.RegularExpressions.Regex.IsMatch(name, "^[a-z0-9]([a-z0-9-]{0,61}[a-z0-9])?$")
			? name + ".local"
			: LanAddress();
	}

	public async Task StartAsync()
	{
		var builder = WebApplication.CreateSlimBuilder();
		builder.Logging.ClearProviders(); // no console in a GUI app; keep it quiet
		// On stop, the server waits for open requests to finish (30 s by default). A phone with the
		// page open keeps a connection going, so cap it: quitting should feel instant.
		builder.Services.Configure<Microsoft.Extensions.Hosting.HostOptions>(o => o.ShutdownTimeout = TimeSpan.FromSeconds(1));
		builder.WebHost.ConfigureKestrel(k =>
		{
			k.ListenAnyIP(Port);                   // reachable from the Wi-Fi, not just this PC
			k.ListenAnyIP(HttpsPort, o => o.UseHttps(_certs.Server)); // camera page: Safari needs HTTPS
			k.Limits.MaxRequestBodySize = null;    // default is 30 MB, too small for videos
		});

		var app = builder.Build();
		var page = LoadText("phone.html");
		var icon180 = LoadBytes("icon-180.png");
		var icon512 = LoadBytes("icon-512.png");
		var cameraPage = LoadText("camera.html");

		// WebSockets: a connection that stays open both ways, used to stream camera frames.
		app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(15) });

		// These check the token themselves (from the URL), or serve nothing secret.
		// iOS fetches icons and the manifest without cookies, so they can't sit behind the cookie gate.
		string[] open = { "/", "/install", "/manifest.webmanifest", "/icon-180.png", "/icon-512.png", "/camera", "/camera/ping", "/camera/latest", "/ping" };

		// Request log: one line per request, to diagnose phones and Shortcuts that stall or fail.
		// The path is logged without the query string, so the key in a setup link never lands in the file.
		app.Use(async (ctx, next) =>
		{
			var started = DateTime.Now;
			var watch = System.Diagnostics.Stopwatch.StartNew();
			string outcome = "";
			if (HttpMethods.IsPost(ctx.Request.Method)) // uploads can take a while: note the start too
				Log($"{started:HH:mm:ss} {ctx.Connection.RemoteIpAddress} {ctx.Request.Method} {ctx.Request.Path} started in={ctx.Request.ContentLength?.ToString() ?? "?"}B");
			try { await next(ctx); }
			catch (Exception e) { outcome = " ERROR " + e.GetType().Name; throw; }
			finally
			{
				if (ctx.Request.Path != "/api/state" && ctx.Request.Path != "/camera/latest") // polled constantly: too noisy to log
					Log($"{started:HH:mm:ss} {ctx.Connection.RemoteIpAddress} {ctx.Request.Method} {ctx.Request.Path} " +
						$"in={ctx.Request.ContentLength?.ToString() ?? "?"}B -> {ctx.Response.StatusCode} {watch.ElapsedMilliseconds}ms" +
						$"{(ctx.RequestAborted.IsCancellationRequested ? " (phone disconnected)" : "")}{outcome} " +
						$"UA={ctx.Request.Headers.UserAgent}");
			}
		});

		// Gate: everything else needs the cookie (browser) or the key header (Shortcuts).
		app.Use(async (ctx, next) =>
		{
			if (open.Contains(ctx.Request.Path.Value)
				|| _state.CheckToken(ctx.Request.Cookies[Cookie])
				|| _state.CheckToken(ctx.Request.Headers[KeyHeader].ToString())
				// The sync address may carry the key itself ("setup link"), so a Shortcut needs just
				// one value pasted in, no headers. Only for /api/sync: the rest of the site still
				// needs the cookie or header.
				|| (ctx.Request.Path == "/api/sync" && _state.CheckToken(ctx.Request.Query["k"].ToString())))
			{
				await next(ctx);
				return;
			}
			ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
		});

		app.MapGet("/", (HttpContext ctx) =>
		{
			var k = ctx.Request.Query["k"].ToString();
			if (k.Length > 0 && _state.CheckToken(k))
			{
				// Swap the secret from the URL into a cookie, then redirect so it leaves the address bar
				// (and won't end up in a screenshot or a shared link).
				SetPairCookie(ctx);
				return Results.Redirect("/");
			}
			if (!_state.CheckToken(ctx.Request.Cookies[Cookie]))
				return Results.Content(LockedPage, "text/html; charset=utf-8", statusCode: 403);
			return Results.Content(RenderPage(page), "text/html; charset=utf-8");
		});

		// Install step. A Home Screen app on iOS gets its own cookie storage, separate from Safari,
		// so it starts out unpaired. Showing the page at a URL that still holds the token means
		// "Add to Home Screen" saves that URL, and the installed app pairs itself on first launch.
		// The token is visible in the address bar only during this step, which the user starts.
		app.MapGet("/install", (HttpContext ctx) =>
		{
			if (!_state.CheckToken(ctx.Request.Query["k"].ToString()))
				return Results.Content(LockedPage, "text/html; charset=utf-8", statusCode: 403);
			SetPairCookie(ctx);
			return Results.Content(RenderPage(page), "text/html; charset=utf-8");
		});

		// Web app manifest: name, icon and "open full-screen". start_url carries the token for the
		// same reason as /install, for iOS versions that use it instead of the current address.
		app.MapGet("/manifest.webmanifest", (HttpContext ctx) =>
		{
			if (!_state.CheckToken(ctx.Request.Query["k"].ToString())) return Results.StatusCode(403);
			return Results.Json(new
			{
				name = "PhoneBridge",
				short_name = "PhoneBridge",
				start_url = $"/?k={_state.Token}",
				scope = "/",
				display = "standalone",
				background_color = "#000000",
				theme_color = "#0066d6",
				icons = new[]
				{
					new { src = "/icon-180.png", sizes = "180x180", type = "image/png" },
					new { src = "/icon-512.png", sizes = "512x512", type = "image/png" },
				},
			}, contentType: "application/manifest+json");
		});

		// ---- camera ----------------------------------------------------------------------

		// The certificate, wrapped as an iOS profile. Opening this in Safari offers to install it.
		app.MapGet("/camera-profile.mobileconfig", () =>
			Results.Text(_certs.MobileConfig(), "application/x-apple-aspen-config; charset=utf-8"));

		// The phone page calls this by the PC's name (see PcHost) to learn whether name lookups work
		// on this network. Open and says nothing secret, so it needs no key.
		app.MapGet("/ping", (HttpContext ctx) =>
		{
			ctx.Response.Headers.AccessControlAllowOrigin = "*"; // asked from the page open on the IP address (another origin)
			return Results.Text("phonebridge");
		});

		// Answers only if the phone trusts our HTTPS certificate, since otherwise Safari refuses
		// the connection. The http page polls this to know when the certificate setup is done.
		app.MapGet("/camera/ping", (HttpContext ctx) =>
		{
			ctx.Response.Headers.AccessControlAllowOrigin = "*"; // asked from the http page (another origin)
			return Results.Text(ctx.Request.IsHttps ? "ok" : "use https");
		});

		app.MapGet("/camera", (HttpContext ctx) =>
		{
			var host = ctx.Request.Host.Host;
			if (!ctx.Request.IsHttps) // camera only works over HTTPS: hop over, keeping the key
				return Results.Redirect($"https://{host}:{HttpsPort}/camera{ctx.Request.QueryString}");
			var k = ctx.Request.Query["k"].ToString();
			if (k.Length > 0 && _state.CheckToken(k))
			{
				// http and https count as different sites, so the http cookie isn't sent on the
				// first jump here. Pair again over https, the same way "/" does.
				SetPairCookie(ctx);
				return Results.Redirect("/camera");
			}
			if (!_state.CheckToken(ctx.Request.Cookies[Cookie]))
				return Results.Content(LockedPage, "text/html; charset=utf-8", statusCode: 403);
			return Results.Content(cameraPage, "text/html; charset=utf-8");
		});

		// The phone sends: a text message {"w":..,"h":..,"facing":..} when the picture changes,
		// and a binary message per frame (one JPEG). One phone at a time: a new one replaces the old.
		app.Map("/camera/ws", async (HttpContext ctx) =>
		{
			if (!ctx.WebSockets.IsWebSocketRequest) return Results.BadRequest();
			using var ws = await ctx.WebSockets.AcceptWebSocketAsync();
			_cameraSocket?.Abort();
			_cameraSocket = ws;
			_camera.OnConnected();
			var buffer = new byte[64 * 1024];
			using var message = new MemoryStream();
			try
			{
				while (ws.State == System.Net.WebSockets.WebSocketState.Open)
				{
					var r = await ws.ReceiveAsync(buffer, ctx.RequestAborted);
					if (r.MessageType == System.Net.WebSockets.WebSocketMessageType.Close) break;
					message.Write(buffer, 0, r.Count);
					if (message.Length > 16 * 1024 * 1024) break; // nobody sends 16 MB frames: drop the connection
					if (!r.EndOfMessage) continue; // a message can arrive in pieces: keep collecting

					if (r.MessageType == System.Net.WebSockets.WebSocketMessageType.Binary)
						_camera.OnFrame(message.ToArray());
					else
					{
						var info = System.Text.Json.JsonDocument.Parse(message.ToArray()).RootElement;
						_camera.OnInfo(info.GetProperty("w").GetInt32(), info.GetProperty("h").GetInt32(),
							info.TryGetProperty("facing", out var f) ? f.GetString() ?? "" : "");
					}
					message.SetLength(0);
				}
			}
			catch (Exception e) when (e is System.Net.WebSockets.WebSocketException or OperationCanceledException or System.Text.Json.JsonException) { }
			finally
			{
				if (_cameraSocket == ws) { _cameraSocket = null; _camera.OnDisconnected(); }
			}
			return Results.Empty;
		});

		// Feed for the PhoneBridge Camera DLL, which runs inside Windows' camera service and has no
		// cookie or key. So it's only answered for requests from this same PC (loopback); anything
		// from the network is refused. Waits up to 1.5 s for a frame newer than "after".
		app.MapGet("/camera/latest", async (HttpContext ctx) =>
		{
			if (ctx.Connection.RemoteIpAddress is not { } ip || !IPAddress.IsLoopback(ip)) return Results.StatusCode(403);
			long.TryParse(ctx.Request.Query["after"], out var after);
			using var cts = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted);
			cts.CancelAfter(TimeSpan.FromMilliseconds(1500));
			try
			{
				var (jpeg, number) = await _camera.NextFrameAsync(after, cts.Token);
				ctx.Response.Headers["X-Frame"] = number.ToString();
				return Results.File(jpeg, "image/jpeg");
			}
			catch (OperationCanceledException)
			{
				return Results.NoContent(); // nothing new yet; the DLL simply asks again
			}
		});

		app.MapGet("/icon-180.png", () => Results.File(icon180, "image/png"));
		app.MapGet("/icon-512.png", () => Results.File(icon512, "image/png"));

		app.MapGet("/api/state", () => new
		{
			texts = _state.Texts.Select(t => new { id = t.Id, text = t.Text, from = t.FromPhone ? "phone" : "pc", time = ToUnix(t.Time) }),
			shared = BridgeState.ListFiles(_state.SharedDir).Select(f => new { name = f.Name, size = f.Size, time = ToUnix(f.Modified) }),
			mirror = new { installed = _mirror.IsInstalled, running = _mirror.IsRunning, name = MirrorService.ReceiverName },
			sync = new { last = _state.LastSync is { } t ? ToUnix(t) : (double?)null, count = _state.SyncedCount },
		});

		app.MapPost("/api/upload", async (HttpContext ctx) =>
		{
			var name = BridgeState.SafeName(Uri.UnescapeDataString(ctx.Request.Headers["X-Filename"].ToString()));
			var path = BridgeState.UniquePath(_state.ReceivedDir, name);
			var part = path + ".part";
			try
			{
				// Stream to disk instead of buffering: a 4 GB video shouldn't need 4 GB of RAM.
				// Writing to ".part" first means a half-finished upload never looks like a real file.
				await using (var fs = File.Create(part))
					await ctx.Request.Body.CopyToAsync(fs, ctx.RequestAborted);
				File.Move(part, path);
			}
			catch
			{
				File.Delete(part);
				return Results.StatusCode(500);
			}
			_state.RaiseFileFromPhone(Path.GetFileName(path));
			return Results.Ok(new { ok = true, name = Path.GetFileName(path) });
		});

		// Automatic sync. A Shortcut posts a form with the photo as a file field (its file name comes
		// along in the form). Read as a stream with MultipartReader instead of ReadFormAsync: the
		// latter caps uploads at 128 MB and buffers them, which videos would blow through.
		app.MapPost("/api/sync", async (HttpContext ctx) =>
		{
			// A form with only text fields (the "Copy to PC" shortcut) arrives URL-encoded, not as
			// multipart: Shortcuts only switches to multipart when a file is attached. Small, so read it whole.
			if (MediaTypeHeaderValue.TryParse(ctx.Request.ContentType, out var formType)
				&& formType.MediaType.Equals("application/x-www-form-urlencoded", StringComparison.OrdinalIgnoreCase))
			{
				var form = await ctx.Request.ReadFormAsync(ctx.RequestAborted);
				var text = form["text"].ToString();
				if (text.Length > 100_000) text = text[..100_000];
				if (string.IsNullOrWhiteSpace(text))
					return Results.Text("Nothing to send: the iPhone clipboard has no text.", "text/plain; charset=utf-8", statusCode: 400);
				_state.AddText(text, fromPhone: true);
				return Results.Text("Copied to the PC clipboard ✓", "text/plain; charset=utf-8");
			}

			if (!MediaTypeHeaderValue.TryParse(ctx.Request.ContentType, out var type)
				|| HeaderUtilities.RemoveQuotes(type.Boundary).Value is not { Length: > 0 } boundary)
				return Results.BadRequest(new { error = "Send a Form with a File field (photos) or a Text field named text (clipboard)." });

			var saved = new List<string>();
			int skipped = 0;
			bool gotText = false;
			var reader = new MultipartReader(boundary, ctx.Request.Body);
			while (await reader.ReadNextSectionAsync(ctx.RequestAborted) is { } section)
			{
				if (!ContentDispositionHeaderValue.TryParse(section.ContentDisposition, out var cd)) continue;
				var raw = HeaderUtilities.RemoveQuotes(cd.FileNameStar.HasValue ? cd.FileNameStar : cd.FileName).Value;
				if (string.IsNullOrEmpty(raw))
				{
					// A plain field. "text" is the "Copy to PC" shortcut sending the iPhone clipboard.
					if (HeaderUtilities.RemoveQuotes(cd.Name).Value != "text") continue;
					using var sr = new StreamReader(section.Body);
					var text = await sr.ReadToEndAsync(ctx.RequestAborted);
					if (text.Length > 100_000) text = text[..100_000];
					if (!string.IsNullOrWhiteSpace(text))
					{
						_state.AddText(text, fromPhone: true); // same path as the page's Send: lands on the PC clipboard
						gotText = true;
					}
					continue;
				}
				var name = BridgeState.SafeName(raw);
				// A photo still in Received is skipped, so running a shortcut twice doesn't make copies
				// (one deleted from the PC is saved again). A field named "share" always saves.
				bool share = HeaderUtilities.RemoveQuotes(cd.Name).Value == "share";

				// Save to a temporary ".part" first: the size (needed to spot duplicates) is only known at the end.
				var part = Path.Combine(_state.ReceivedDir, $".sync-{Guid.NewGuid():N}.part");
				try
				{
					await using (var fs = File.Create(part))
						await section.Body.CopyToAsync(fs, ctx.RequestAborted);
					var size = new FileInfo(part).Length;
					if (!share && _state.AlreadyReceived(name, size))
					{
						File.Delete(part);
						_state.MarkSynced(name, size); // remember it, in case it came from the Send button
						skipped++;
						continue;
					}
					var path = BridgeState.UniquePath(_state.ReceivedDir, name);
					File.Move(part, path);
					_state.MarkSynced(name, size);
					saved.Add(Path.GetFileName(path));
					_state.RaiseFileFromPhone(Path.GetFileName(path), viaSync: true);
				}
				catch
				{
					File.Delete(part);
					throw;
				}
			}
			// "Copy to PC" shows the reply in its notification, so make it a sentence, not JSON.
			if (gotText && saved.Count == 0 && skipped == 0)
				return Results.Text("Copied to the PC clipboard ✓", "text/plain; charset=utf-8");
			// A sentence, so a shortcut can show the reply as its notification.
			var reply = saved.Count switch
			{
				0 when skipped > 0 => "Already on the PC ✓",
				0 => "Nothing to send.",
				1 => "Sent to the PC ✓",
				_ => $"Sent {saved.Count} items to the PC ✓",
			};
			return Results.Text(reply, "text/plain; charset=utf-8");
		});

		// "Paste from PC": the shortcut copies whatever this returns onto the iPhone clipboard.
		app.MapGet("/api/sync", () =>
		{
			var text = _state.ReadPcClipboard?.Invoke() ?? "";
			if (text.Length > 0) _state.AddText(text, fromPhone: false); // shows in the history as sent to iPhone
			return Results.Text(text, "text/plain; charset=utf-8");
		});

		app.MapPost("/api/text", (TextBody body) =>
		{
			var text = body.text ?? "";
			if (string.IsNullOrWhiteSpace(text)) return Results.BadRequest();
			if (text.Length > 100_000) text = text[..100_000];
			_state.AddText(text, fromPhone: true);
			return Results.Ok(new { ok = true });
		});

		app.MapPost("/api/mirror", () => Results.Ok(new { ok = _mirror.Start() }));

		app.MapGet("/files/{name}", (string name) =>
		{
			var path = BridgeState.FileIn(_state.SharedDir, name);
			return path is null
				? Results.NotFound()
				// enableRangeProcessing lets Safari resume and seek in large files.
				: Results.File(path, "application/octet-stream", Path.GetFileName(path), enableRangeProcessing: true);
		});

		await app.StartAsync();
		_app = app;
	}

	System.Net.WebSockets.WebSocket? _cameraSocket;

	/// <summary>The camera page's address on this PC, with the key so it pairs over HTTPS.</summary>
	public string CameraUrl => $"https://{LanAddress()}:{HttpsPort}/camera?k={_state.Token}";

	public async ValueTask DisposeAsync()
	{
		if (_app is null) return;
		// ConfigureAwait(false): carry on on any thread, not specifically the UI thread. If the
		// UI thread is blocked waiting for this to finish, resuming there would never happen
		// (a deadlock), which is what used to freeze the tray menu on Quit.
		await _app.StopAsync().ConfigureAwait(false);
		await _app.DisposeAsync().ConfigureAwait(false);
	}

	/// <summary>
	/// Finds this PC's address on the home network. "Connecting" a UDP socket sends nothing,
	/// it just makes Windows pick the interface it would route through, which is the Wi-Fi/Ethernet one.
	/// </summary>
	public static string LanAddress()
	{
		try
		{
			using var s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
			s.Connect("10.255.255.255", 1);
			return ((IPEndPoint)s.LocalEndPoint!).Address.ToString();
		}
		catch (SocketException)
		{
			return "127.0.0.1";
		}
	}

	static double ToUnix(DateTime t) => new DateTimeOffset(t).ToUnixTimeMilliseconds() / 1000.0;

	public static readonly string LogFile = Path.Combine(
		Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "PhoneBridge", "requests.log");
	static readonly object LogLock = new();

	static void Log(string line)
	{
		try
		{
			lock (LogLock) // requests run in parallel; keep lines from interleaving
			{
				var info = new FileInfo(LogFile);
				if (info.Exists && info.Length > 1_000_000) info.Delete(); // keep it small: start over at 1 MB
				Directory.CreateDirectory(Path.GetDirectoryName(LogFile)!);
				File.AppendAllText(LogFile, line + Environment.NewLine);
			}
		}
		catch (IOException) { } // logging must never break a request
	}

	void SetPairCookie(HttpContext ctx) =>
		ctx.Response.Cookies.Append(Cookie, _state.Token, new CookieOptions
		{
			HttpOnly = true,                      // page scripts can't read it
			// Lax, not Strict: other sites still can't make the phone send it with uploads or other
			// background requests, but it is sent when the phone simply opens the page. Strict broke the
			// hop from the IP address to the PC's name (a different "site"), which arrived without it.
			SameSite = Microsoft.AspNetCore.Http.SameSiteMode.Lax,
			MaxAge = TimeSpan.FromDays(365),
		});

	/// <summary>
	/// Fills in the token. Only ever sent to a phone that's already paired, which knows it anyway;
	/// the page needs it for the install link and manifest. Done per request because "New code"
	/// can change the token while the app runs.
	/// </summary>
	string RenderPage(string template) => template
		.Replace("__TOKEN__", _state.Token)
		.Replace("__HTTPS_PORT__", HttpsPort.ToString())
		.Replace("__PC_HOST__", PcHost())
		.Replace("__PC_NAME__", System.Net.WebUtility.HtmlEncode(Environment.MachineName))
		.Replace("__SHORTCUT_LINK__", SyncShortcutLink)
		.Replace("__CLIP_TO_LINK__", CopyToPcShortcutLink)
		.Replace("__CLIP_FROM_LINK__", PasteFromPcShortcutLink)
		.Replace("__SHARE_LINK__", SendToPcShortcutLink);

	/// <summary>Shared "Share Image To Pc" Shortcut (Photos share menu → PC). Empty = not published yet.</summary>
	public const string SendToPcShortcutLink = "https://www.icloud.com/shortcuts/75292c7ce7b544a693e887df8854b8f9";

	/// <summary>
	/// iCloud link to the shared, generic "PhoneBridge Sync" Shortcut. It holds no address or key:
	/// when added, iOS asks for this phone's setup link. Empty = not published yet, so the page
	/// shows the build-it-yourself steps instead of the one-tap button.
	/// </summary>
	public const string SyncShortcutLink = "https://www.icloud.com/shortcuts/d27df61d0f144c07a71e1adbc7978146";

	/// <summary>Shared "Copy to PC" Shortcut (iPhone clipboard → PC). Empty = not published yet.</summary>
	public const string CopyToPcShortcutLink = "https://www.icloud.com/shortcuts/950ee2bb3455400cb4154c888e013426";

	/// <summary>Shared "Paste from PC" Shortcut (PC clipboard → iPhone). Empty = not published yet.</summary>
	public const string PasteFromPcShortcutLink = "https://www.icloud.com/shortcuts/df1328e0eb004f5e9c8146c45514a4c8";

	static Stream Resource(string name) =>
		Assembly.GetExecutingAssembly().GetManifestResourceStream(name)
			?? throw new InvalidOperationException($"Missing embedded resource {name}");

	static string LoadText(string name)
	{
		using var r = new StreamReader(Resource(name));
		return r.ReadToEnd();
	}

	static byte[] LoadBytes(string name)
	{
		using var s = Resource(name);
		using var ms = new MemoryStream();
		s.CopyTo(ms);
		return ms.ToArray();
	}

	// Shown when not paired. In the installed (Home Screen) app it explains how to re-pair,
	// since scanning a QR code opens Safari, not the installed app.
	const string LockedPage = """
		<!doctype html><meta name=viewport content="width=device-width,initial-scale=1,viewport-fit=cover">
		<meta name="color-scheme" content="light dark">
		<body style="font:17px/1.4 -apple-system,system-ui,sans-serif;padding:60px 28px;text-align:center">
		<h2>PhoneBridge</h2>
		<p id="msg">Scan the QR code in the PhoneBridge app on your PC to connect.</p>
		<script>
		if (navigator.standalone || matchMedia("(display-mode: standalone)").matches)
		  document.getElementById("msg").textContent =
		    "This app isn't connected anymore (the PC may have made a new code). Delete this icon, " +
		    "scan the new QR code in Safari, and tap “Add to Home Screen” on the page again.";
		</script></body>
		""";

	// Shape of the JSON the phone posts to /api/text. Lower-case to match the JSON key.
	sealed record TextBody(string? text);
}
