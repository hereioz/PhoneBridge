using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace PhoneBridge.Services;

/// <summary>
/// HTTPS for the camera page. Safari only lets a page use the camera over HTTPS, and HTTPS needs a
/// certificate the iPhone trusts. A public one is impossible for a home IP address, so PhoneBridge
/// acts as its own tiny certificate authority (CA):
///
///   1. A root CA, made once and kept for years. The iPhone installs and trusts this, once.
///   2. A server certificate for this PC's current addresses, signed by that CA. Re-made whenever
///      the addresses change, and the iPhone keeps trusting it because it trusts the CA.
///
/// The CA's private key never leaves %APPDATA%\PhoneBridge. Whoever had it could fake sites to a
/// phone that trusts this CA, which is why each PC makes its own and nothing is shared.
/// </summary>
public sealed class CertificateService
{
	static readonly string Dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "PhoneBridge");
	static readonly string CaFile = Path.Combine(Dir, "camera-ca.pfx");
	static readonly string ServerFile = Path.Combine(Dir, "camera-server.pfx");

	public X509Certificate2 Ca { get; }
	public X509Certificate2 Server { get; }

	public CertificateService()
	{
		Directory.CreateDirectory(Dir);
		Ca = LoadOrCreateCa();
		Server = LoadOrCreateServer(Ca);
	}

	/// <summary>Public part of the CA (no private key), DER-encoded: what the iPhone installs.</summary>
	public byte[] CaDer => Ca.Export(X509ContentType.Cert);

	static X509Certificate2 LoadOrCreateCa()
	{
		if (TryLoad(CaFile) is { } existing && existing.NotAfter > DateTime.Now.AddDays(30)) return existing;

		using var key = RSA.Create(2048);
		var req = new CertificateRequest($"CN=PhoneBridge on {Environment.MachineName}", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
		req.CertificateExtensions.Add(new X509BasicConstraintsExtension(certificateAuthority: true, false, 0, critical: true));
		req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, critical: true));
		req.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(req.PublicKey, false));
		var ca = req.CreateSelfSigned(DateTimeOffset.Now.AddDays(-1), DateTimeOffset.Now.AddYears(10));
		return Save(ca, CaFile);
	}

	X509Certificate2 LoadOrCreateServer(X509Certificate2 ca)
	{
		var addresses = CurrentAddresses();
		if (TryLoad(ServerFile) is { } existing
			&& existing.NotAfter > DateTime.Now.AddDays(30)
			&& existing.Issuer == ca.Subject
			&& CoversAddresses(existing, addresses))
			return existing;

		using var key = RSA.Create(2048);
		var req = new CertificateRequest($"CN={Environment.MachineName}", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
		var san = new SubjectAlternativeNameBuilder();
		foreach (var ip in addresses) san.AddIpAddress(ip);
		san.AddDnsName(Environment.MachineName);
		san.AddDnsName(Environment.MachineName + ".local");
		san.AddDnsName("localhost");
		req.CertificateExtensions.Add(san.Build());
		req.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
		req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, true));
		// iOS requires the "server authentication" purpose on HTTPS certificates.
		req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new Oid("1.3.6.1.5.5.7.3.1") }, false));
		req.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(req.PublicKey, false));
		req.CertificateExtensions.Add(X509AuthorityKeyIdentifierExtension.CreateFromCertificate(ca, true, false));

		// 397 days: Apple caps HTTPS certificate lifetimes around 13 months, so stay under it.
		var serial = RandomNumberGenerator.GetBytes(16);
		using var signed = req.Create(ca, DateTimeOffset.Now.AddDays(-1), DateTimeOffset.Now.AddDays(397), serial);
		return Save(signed.CopyWithPrivateKey(key), ServerFile);
	}

	/// <summary>This PC's IPv4 addresses on its network adapters (plus loopback), for the certificate.</summary>
	static List<IPAddress> CurrentAddresses()
	{
		var list = System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces()
			.Where(n => n.OperationalStatus == System.Net.NetworkInformation.OperationalStatus.Up)
			.SelectMany(n => n.GetIPProperties().UnicastAddresses)
			.Select(a => a.Address)
			.Where(a => a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
			.Distinct()
			.ToList();
		if (!list.Contains(IPAddress.Loopback)) list.Add(IPAddress.Loopback);
		return list;
	}

	static bool CoversAddresses(X509Certificate2 cert, List<IPAddress> addresses)
	{
		var ext = cert.Extensions.OfType<X509SubjectAlternativeNameExtension>().FirstOrDefault();
		if (ext is null) return false;
		var covered = ext.EnumerateIPAddresses().ToHashSet();
		return addresses.All(covered.Contains);
	}

	static X509Certificate2? TryLoad(string path)
	{
		try { return File.Exists(path) ? X509CertificateLoader.LoadPkcs12FromFile(path, null, X509KeyStorageFlags.Exportable) : null; }
		catch (CryptographicException) { return null; } // damaged file: make a new one
	}

	/// <summary>
	/// Saves with its private key and reloads from that file. The reload matters on Windows: the
	/// TLS code (Schannel) can't use a key that only exists in memory, only one loaded from PKCS#12.
	/// </summary>
	static X509Certificate2 Save(X509Certificate2 cert, string path)
	{
		File.WriteAllBytes(path, cert.Export(X509ContentType.Pkcs12));
		return X509CertificateLoader.LoadPkcs12FromFile(path, null, X509KeyStorageFlags.Exportable);
	}

	/// <summary>
	/// An iOS configuration profile containing the CA. Safari offers to install a .mobileconfig
	/// directly, which is friendlier than a bare certificate file.
	/// </summary>
	public string MobileConfig()
	{
		var b64 = Convert.ToBase64String(CaDer);
		var id = Convert.ToHexString(SHA256.HashData(CaDer))[..16];
		return $"""
			<?xml version="1.0" encoding="UTF-8"?>
			<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
			<plist version="1.0">
			<dict>
				<key>PayloadContent</key>
				<array>
					<dict>
						<key>PayloadCertificateFileName</key><string>PhoneBridge.cer</string>
						<key>PayloadContent</key><data>{b64}</data>
						<key>PayloadDisplayName</key><string>PhoneBridge camera ({Environment.MachineName})</string>
						<key>PayloadIdentifier</key><string>com.phonebridge.camera.ca.{id}</string>
						<key>PayloadType</key><string>com.apple.security.root</string>
						<key>PayloadUUID</key><string>{Guid.NewGuid()}</string>
						<key>PayloadVersion</key><integer>1</integer>
					</dict>
				</array>
				<key>PayloadDescription</key><string>Lets your iPhone use its camera with PhoneBridge on {Environment.MachineName}.</string>
				<key>PayloadDisplayName</key><string>PhoneBridge camera</string>
				<key>PayloadIdentifier</key><string>com.phonebridge.camera.{id}</string>
				<key>PayloadRemovalDisallowed</key><false/>
				<key>PayloadType</key><string>Configuration</string>
				<key>PayloadUUID</key><string>{Guid.NewGuid()}</string>
				<key>PayloadVersion</key><integer>1</integer>
			</dict>
			</plist>
			""";
	}
}
