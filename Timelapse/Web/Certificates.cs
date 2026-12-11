using System;
using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using BPUtil;
using BPUtil.SimpleHttp;
using Timelapse.Config;

namespace Timelapse.Web
{
	/// <summary>
	/// Supplies the TLS certificate shared by the public HTTPS port and the admin port.  The certificate is configured
	/// only in the settings file (never via the admin console).  When none is configured, a self-signed certificate is
	/// generated once in the data directory and reused.
	/// </summary>
	public static class Certificates
	{
		private static readonly object createLock = new object();
		private static volatile bool selfSignedExists;

		/// <summary>Creates the certificate selector used by both servers.  The configured file is re-read when it changes on disk.</summary>
		public static ICertificateSelector CreateSelector()
		{
			return new ReloadingCertificateSelector(GetPfxInfo);
		}

		/// <summary>True if a certificate file is configured (as opposed to the generated self-signed one).</summary>
		public static bool IsConfigured => !string.IsNullOrWhiteSpace(SettingsStore.Current.Settings.Server.CertificatePath);

		private static CertificatePfxInfo GetPfxInfo()
		{
			ServerSettings s = SettingsStore.Current.Settings.Server;
			if (!string.IsNullOrWhiteSpace(s.CertificatePath))
				return new CertificatePfxInfo(s.CertificatePath, string.IsNullOrEmpty(s.CertificatePassword) ? null : s.CertificatePassword);
			EnsureSelfSigned();
			return new CertificatePfxInfo(AppPaths.SelfSignedCertificateFile, null);
		}

		/// <summary>Generates the self-signed certificate if it does not exist yet.</summary>
		public static void EnsureSelfSigned()
		{
			if (selfSignedExists)
				return;
			if (File.Exists(AppPaths.SelfSignedCertificateFile))
			{
				selfSignedExists = true;
				return;
			}
			lock (createLock)
			{
				if (File.Exists(AppPaths.SelfSignedCertificateFile))
					return;
				Directory.CreateDirectory(AppPaths.TlsDir);
				AppPaths.RestrictDirectory(AppPaths.TlsDir);
				AppPaths.WriteFileAtomic(AppPaths.SelfSignedCertificateFile, CreateSelfSignedPfx());
				selfSignedExists = true;
				Logger.Info("Generated a self-signed TLS certificate: " + AppPaths.SelfSignedCertificateFile);
			}
		}

		/// <summary>Creates a self-signed ECDSA P-256 certificate for "localhost" and this machine's name, exported as an unencrypted PFX (the file itself is readable only by the service account).</summary>
		internal static byte[] CreateSelfSignedPfx()
		{
			using (ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256))
			{
				string host = SafeHostName();
				CertificateRequest req = new CertificateRequest("CN=" + host + ", O=Timelapse (self-signed)", key, HashAlgorithmName.SHA256);
				SubjectAlternativeNameBuilder san = new SubjectAlternativeNameBuilder();
				san.AddDnsName("localhost");
				if (!host.Equals("localhost", StringComparison.OrdinalIgnoreCase))
					san.AddDnsName(host);
				san.AddIpAddress(IPAddress.Loopback);
				san.AddIpAddress(IPAddress.IPv6Loopback);
				req.CertificateExtensions.Add(san.Build());
				req.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
				req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
				req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new Oid("1.3.6.1.5.5.7.3.1") }, false));
				using (X509Certificate2 cert = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(20)))
					return cert.Export(X509ContentType.Pfx, (string)null);
			}
		}

		private static string SafeHostName()
		{
			try
			{
				string h = Dns.GetHostName();
				if (!string.IsNullOrWhiteSpace(h) && Uri.CheckHostName(h) == UriHostNameType.Dns && h.Length <= 63)
					return h;
			}
			catch { }
			return "localhost";
		}
	}
}
