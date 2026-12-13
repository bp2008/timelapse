using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BPUtil;
using BPUtil.SimpleHttp;
using Timelapse.Config;
using Timelapse.Ingest;
using Timelapse.Security;
using Timelapse.Storage;

namespace Timelapse.Web
{
	/// <summary>
	/// <para>The admin console.  It listens on its own port, accepts only TLS connections, and only from addresses in
	/// <see cref="ServerSettings.AdminAllowedIpRanges"/> (judged by the TCP peer address; forwarding headers are ignored).</para>
	/// <para>Every API call except login requires a session cookie; every POST also requires a JSON content type, a
	/// same-origin browser context and the session's CSRF token.</para>
	/// <para>The admin console can edit the Site, Cameras and Admin sections of the settings.  Network, TLS and storage settings are
	/// deliberately editable only in the settings file.</para>
	/// </summary>
	public sealed partial class AdminServer : HttpServerAsync
	{
		private readonly CameraQueries queries;
		private readonly ArchiveManager archives;
		private readonly Ingestor ingestor;
		private readonly StaticAssets assets;
		private readonly AdminSessions sessions = new AdminSessions();
		private readonly string shellTemplate;
		private readonly DateTime startedUtc = DateTime.UtcNow;
		private const int MaxBodyBytes = LegacyImporter.MaxBytes + 64 * 1024;

		/// <summary>The built-in FTP server (set after construction).</summary>
		internal Timelapse.Ftp.FtpServer Ftp { get; set; }

		public AdminServer(ICertificateSelector certificateSelector, CameraQueries queries, ArchiveManager archives, Ingestor ingestor, StaticAssets assets) : base(certificateSelector)
		{
			this.queries = queries;
			this.archives = archives;
			this.ingestor = ingestor;
			this.assets = assets;
			ReadFormBodies = false;
			shellTemplate = assets.GetText("index.html") ?? "<!DOCTYPE html><title>Timelapse Admin</title><p>The admin client is missing from this build.</p>";
		}

		/// <summary>
		/// Applies port/address settings.  The admin console only works over TLS; plain HTTP is accepted on the same port only to
		/// answer every request with a redirect to HTTPS (see <see cref="RouteAsync"/>).
		/// </summary>
		public void ApplyBindings(ServerSettings s)
		{
			List<Binding> bindings = new List<Binding>();
			PublicServer.AddBindings(bindings, s.AdminBindAddresses, s.AdminHttpsPort, AllowedConnectionTypes.httpAndHttps);
			SetBindings(bindings.ToArray());
		}

		protected override void stopServer()
		{
		}

		public override bool shouldLogRequestsToFile()
		{
			return false;
		}

		public override async Task handleRequest(HttpProcessor p, string method, CancellationToken cancellationToken = default)
		{
			try
			{
				await RouteAsync(p, method, cancellationToken).ConfigureAwait(false);
			}
			catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
			{
				throw;
			}
			catch (Exception ex)
			{
				Logger.Debug(ex, "Admin request " + p.Request.Url?.AbsolutePath);
				if (!p.Response.ResponseHeaderWritten)
					WebCommon.JsonError(p, "500 Internal Server Error", "An unexpected error occurred.  See the log for details.");
			}
			finally
			{
				WebCommon.ApplySecurityHeaders(p, true);
			}
		}

		private async Task RouteAsync(HttpProcessor p, string method, CancellationToken ct)
		{
			RuntimeConfig rc = SettingsStore.Current;
			IPAddress peer = IpRange.Normalize(p.TrueRemoteIPAddress);
			if (!rc.AdminAllowed.Contains(peer))
			{
				Logger.Info("Admin console request refused from " + peer + (p.TrueSecureConnection ? "" : " (not TLS)"));
				WebCommon.Text(p, "403 Forbidden", "Forbidden.");
				p.Response.PreventKeepalive();
				return;
			}
			if (!p.TrueSecureConnection)
			{
				// Plain HTTP: nothing is served and nothing is read; the only answer is a redirect to the same host and port over TLS.
				p.Response.FullResponseBytes(Array.Empty<byte>(), null, "302 Found");
				p.Response.Headers["Location"] = HttpsRedirectUrl(p.Request.Headers.Get("Host"), p.LocalEndPoint);
				p.Response.Headers["Cache-Control"] = "no-store";
				p.Response.PreventKeepalive();
				return;
			}
			if (method != "GET" && method != "HEAD" && method != "POST")
			{
				WebCommon.Text(p, "405 Method Not Allowed", "Method not allowed.");
				p.Response.Headers["Allow"] = "GET, HEAD, POST";
				return;
			}
			string[] seg = WebCommon.GetPathSegments(p);
			if (seg == null)
			{
				WebCommon.Text(p, "404 Not Found", "Not found.");
				return;
			}
			bool post = method == "POST";
			if (post && !CheckPostContext(p))
				return;

			if (seg.Length == 0 && !post)
			{
				string html = shellTemplate.Replace("%ASSETS%", "/assets/" + assets.Version).Replace("%TITLE%", WebCommon.Html(rc.Settings.Site.Title + " Admin"));
				p.Response.FullResponseUTF8(html, "text/html; charset=utf-8");
				p.Response.Headers["Cache-Control"] = "no-store";
				return;
			}
			if (seg.Length == 3 && seg[0] == "assets" && !post)
			{
				StaticAssets.Asset a = seg[2] == "index.html" ? null : assets.Get(seg[2]);
				if (a == null)
				{
					WebCommon.Text(p, "404 Not Found", "Not found.");
					return;
				}
				p.Response.FullResponseBytes(a.Data, a.ContentType);
				p.Response.Headers["Cache-Control"] = seg[1] == assets.Version ? "private, max-age=31536000, immutable" : "no-store";
				return;
			}
			if (seg.Length == 2 && seg[0] == "api" && seg[1] == "login" && post)
			{
				await LoginAsync(p, peer, ct).ConfigureAwait(false);
				return;
			}

			AdminSessions.Session session = sessions.Get(p);
			if (seg.Length == 2 && seg[0] == "api" && seg[1] == "session" && !post)
			{
				WebCommon.Json(p, session == null
					? (object)new { loggedIn = false, version = Globals.AssemblyVersion }
					: new { loggedIn = true, version = Globals.AssemblyVersion, username = session.Username, csrf = session.CsrfToken });
				return;
			}
			if (session == null)
			{
				WebCommon.JsonError(p, "401 Unauthorized", "Not logged in.");
				return;
			}
			if (post && !WebCommon.FixedTimeEquals(p.Request.Headers.Get("X-CSRF-Token"), session.CsrfToken))
			{
				WebCommon.JsonError(p, "403 Forbidden", "Missing or invalid CSRF token.  Reload the page.");
				return;
			}

			if (seg.Length == 3 && seg[0] == "img" && !post)
			{
				CameraRuntime cam = rc.GetCamera(seg[1]);
				if (cam == null || !seg[2].EndsWith(".jpg", StringComparison.Ordinal))
				{
					WebCommon.Text(p, "404 Not Found", "Not found.");
					return;
				}
				await PublicServer.ServeCameraImageAsync(p, queries, cam, seg[2].Substring(0, seg[2].Length - 4), ct, true).ConfigureAwait(false);
				return;
			}
			if (seg.Length < 2 || seg[0] != "api")
			{
				WebCommon.JsonError(p, "404 Not Found", "Not found.");
				return;
			}
			string api = string.Join("/", seg.Skip(1));
			if (seg[1] == "ftp")
			{
				await RouteFtpAsync(p, api.Substring(4), post, ct).ConfigureAwait(false);
				return;
			}
			if (!post)
			{
				switch (api)
				{
					case "settings":
						GetSettings(p);
						return;
					case "status":
						await GetStatusAsync(p, ct).ConfigureAwait(false);
						return;
				}
			}
			else
			{
				switch (api)
				{
					case "logout":
						sessions.Remove(p);
						WebCommon.Json(p, new { ok = true });
						AdminSessions.ClearCookie(p);
						return;
					case "settings":
						await SaveSettingsAsync(p, ct).ConfigureAwait(false);
						return;
					case "password":
						await ChangePasswordAsync(p, session, ct).ConfigureAwait(false);
						return;
					case "legacy-import":
						await LegacyImportAsync(p, ct).ConfigureAwait(false);
						return;
					case "test-timestamp":
						await TestTimestampAsync(p, ct).ConfigureAwait(false);
						return;
					case "clear-caches":
						Logger.Info("Caches cleared from the admin console by " + session.Username + "; rescanning the image archive.");
						archives.ClearCaches();
						WebCommon.Json(p, new { ok = true });
						return;
				}
			}
			WebCommon.JsonError(p, "404 Not Found", "Not found.");
		}

		/// <summary>
		/// The HTTPS address of the admin console's start page for a plain-HTTP request: the host name from the Host header if it
		/// is a plain host name or IP address (anything else could make this an open redirect), otherwise the address the client
		/// connected to; and always the port the client connected to.
		/// </summary>
		public static string HttpsRedirectUrl(string hostHeader, IPEndPoint local)
		{
			string host = ParseHostHeader(hostHeader);
			if (host == null)
			{
				IPAddress a = local.Address.IsIPv4MappedToIPv6 ? local.Address.MapToIPv4() : local.Address;
				host = a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 ? "[" + new IPAddress(a.GetAddressBytes()) + "]" : a.ToString();
			}
			return "https://" + host + (local.Port == 443 ? "" : ":" + local.Port.ToString(CultureInfo.InvariantCulture)) + "/";
		}

		/// <summary>The host part of a Host header ("name", "name:port", "[v6]" or "[v6]:port") if it is valid, else null.</summary>
		private static string ParseHostHeader(string h)
		{
			if (string.IsNullOrEmpty(h) || h.Length > 300)
				return null;
			string host, port = null;
			if (h[0] == '[')
			{
				int end = h.IndexOf(']');
				if (end < 0)
					return null;
				if (!IPAddress.TryParse(h.Substring(1, end - 1), out IPAddress v6) || v6.AddressFamily != System.Net.Sockets.AddressFamily.InterNetworkV6)
					return null;
				host = "[" + new IPAddress(v6.GetAddressBytes()) + "]"; // drops any zone ID
				if (end + 1 < h.Length)
				{
					if (h[end + 1] != ':')
						return null;
					port = h.Substring(end + 2);
				}
			}
			else
			{
				int colon = h.IndexOf(':');
				host = colon < 0 ? h : h.Substring(0, colon);
				port = colon < 0 ? null : h.Substring(colon + 1);
				if (host.Length == 0 || host.Length > 253 || host[0] == '.' || host[0] == '-')
					return null;
				foreach (char c in host)
					if (!((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '.' || c == '-'))
						return null;
				host = host.ToLowerInvariant();
			}
			if (port != null && (port.Length == 0 || port.Length > 5 || !port.All(c => c >= '0' && c <= '9')))
				return null;
			return host;
		}

		/// <summary>
		/// Cross-site request defenses for POST: JSON content type (not sendable by HTML forms without CORS preflight),
		/// Sec-Fetch-Site and Origin must indicate the same origin when present.
		/// </summary>
		private static bool CheckPostContext(HttpProcessor p)
		{
			string ct = p.Request.Headers.Get("Content-Type") ?? "";
			if (!ct.StartsWith("application/json", StringComparison.OrdinalIgnoreCase))
			{
				WebCommon.JsonError(p, "415 Unsupported Media Type", "Expected application/json.");
				return false;
			}
			string site = p.Request.Headers.Get("Sec-Fetch-Site");
			if (site != null && site != "same-origin")
			{
				WebCommon.JsonError(p, "403 Forbidden", "Cross-site request refused.");
				return false;
			}
			string origin = p.Request.Headers.Get("Origin");
			string host = p.Request.Headers.Get("Host");
			if (origin != null && (host == null || !string.Equals(origin, "https://" + host, StringComparison.OrdinalIgnoreCase)))
			{
				WebCommon.JsonError(p, "403 Forbidden", "Cross-origin request refused.");
				return false;
			}
			return true;
		}

		private static async Task<T> ReadJsonAsync<T>(HttpProcessor p, CancellationToken ct) where T : class
		{
			if (p.Request.ContentLength > MaxBodyBytes)
				throw new BodyException("Request body is too large.");
			MemoryStream ms;
			try
			{
				ms = await p.Request.GetRequestBodyMemoryStreamAsync(MaxBodyBytes, ct).ConfigureAwait(false);
			}
			catch (OperationCanceledException)
			{
				throw;
			}
			catch (Exception ex)
			{
				throw new BodyException(ex.Message);
			}
			if (ms == null || ms.Length == 0)
				throw new BodyException("Request body is empty.");
			try
			{
				return JsonSerializer.Deserialize<T>(ms.ToArray(), WebCommon.JsonOptions) ?? throw new BodyException("Request body is empty.");
			}
			catch (JsonException ex)
			{
				throw new BodyException("Invalid JSON: " + ex.Message);
			}
		}

		private sealed class BodyException : Exception
		{
			public BodyException(string message) : base(message) { }
		}

		private static async Task<T> TryReadJsonAsync<T>(HttpProcessor p, CancellationToken ct) where T : class
		{
			try
			{
				return await ReadJsonAsync<T>(p, ct).ConfigureAwait(false);
			}
			catch (BodyException ex)
			{
				WebCommon.JsonError(p, "400 Bad Request", ex.Message);
				p.Response.PreventKeepalive();
				return null;
			}
		}

		#region Login
		private sealed class LoginRequest
		{
			public string Username { get; set; }
			public string Password { get; set; }
		}

		private async Task LoginAsync(HttpProcessor p, IPAddress peer, CancellationToken ct)
		{
			TimeSpan delay = sessions.GetLoginDelay(peer);
			if (delay > TimeSpan.Zero)
			{
				WebCommon.JsonError(p, "429 Too Many Requests", "Too many failed login attempts.  Try again in " + Math.Ceiling(delay.TotalSeconds) + " seconds.");
				p.Response.Headers["Retry-After"] = ((int)Math.Ceiling(delay.TotalSeconds)).ToString();
				return;
			}
			LoginRequest req = await TryReadJsonAsync<LoginRequest>(p, ct).ConfigureAwait(false);
			if (req == null)
				return;
			SettingsStore.SyncAdminFromDisk();
			AdminSettings admin = SettingsStore.Current.Settings.Admin;
			string user = (req.Username ?? "").Trim();
			string pass = req.Password ?? "";
			bool userOk = WebCommon.FixedTimeEquals(user.ToLowerInvariant(), admin.Username.ToLowerInvariant());
			// The password is always verified (even for a wrong username) so response timing does not reveal the username.
			bool passOk = await sessions.VerifyAsync(() => PasswordHasher.Verify(pass, admin.PasswordHash), ct).ConfigureAwait(false);
			if (!userOk || !passOk)
			{
				sessions.RecordFailure(peer);
				Logger.Info("Admin console: failed login from " + peer);
				WebCommon.JsonError(p, "401 Unauthorized", "Invalid username or password.");
				return;
			}
			sessions.RecordSuccess(peer);
			string token = sessions.Create(admin.Username, out AdminSessions.Session s);
			Logger.Info("Admin console: " + admin.Username + " logged in from " + peer);
			WebCommon.Json(p, new { loggedIn = true, version = Globals.AssemblyVersion, username = s.Username, csrf = s.CsrfToken });
			AdminSessions.SetCookie(p, token);
		}

		private sealed class PasswordRequest
		{
			public string CurrentPassword { get; set; }
			public string NewPassword { get; set; }
			public string NewUsername { get; set; }
		}

		private async Task ChangePasswordAsync(HttpProcessor p, AdminSessions.Session session, CancellationToken ct)
		{
			IPAddress peer = p.TrueRemoteIPAddress;
			TimeSpan delay = sessions.GetLoginDelay(peer);
			if (delay > TimeSpan.Zero)
			{
				WebCommon.JsonError(p, "429 Too Many Requests", "Too many failed attempts.  Try again in " + Math.Ceiling(delay.TotalSeconds) + " seconds.");
				return;
			}
			PasswordRequest req = await TryReadJsonAsync<PasswordRequest>(p, ct).ConfigureAwait(false);
			if (req == null)
				return;
			SettingsStore.SyncAdminFromDisk();
			AdminSettings admin = SettingsStore.Current.Settings.Admin;
			bool ok = await sessions.VerifyAsync(() => PasswordHasher.Verify(req.CurrentPassword ?? "", admin.PasswordHash), ct).ConfigureAwait(false);
			if (!ok)
			{
				sessions.RecordFailure(peer);
				WebCommon.JsonError(p, "400 Bad Request", "The current password is incorrect.");
				return;
			}
			string newPass = req.NewPassword ?? "";
			if (newPass.Length < 10 || newPass.Length > PasswordHasher.MaxPasswordLength)
			{
				WebCommon.JsonError(p, "400 Bad Request", "The new password must be between 10 and " + PasswordHasher.MaxPasswordLength + " characters long.");
				return;
			}
			string hash = await Task.Run(() => PasswordHasher.Hash(newPass), ct).ConfigureAwait(false);
			string newUser = string.IsNullOrWhiteSpace(req.NewUsername) ? null : req.NewUsername.Trim();
			List<string> errors = SettingsStore.Update(s =>
			{
				s.Admin.PasswordHash = hash;
				if (newUser != null)
					s.Admin.Username = newUser;
				return null;
			});
			if (errors != null)
			{
				WebCommon.Json(p, new { error = "The change was not saved.", errors }, "400 Bad Request");
				return;
			}
			SettingsStore.DeleteInitialPasswordFile();
			sessions.RemoveAll(except: session);
			session.Username = SettingsStore.Current.Settings.Admin.Username;
			Logger.Info("Admin console: credentials changed by " + session.Username + " from " + peer);
			WebCommon.Json(p, new { ok = true, username = session.Username });
		}
		#endregion

		#region Settings
		private void GetSettings(HttpProcessor p)
		{
			RuntimeConfig rc = SettingsStore.Current;
			Settings s = rc.Settings;
			WebCommon.Json(p, new
			{
				revision = rc.Revision,
				site = s.Site,
				cameras = s.Cameras,
				admin = new { username = s.Admin.Username },
				server = new
				{
					s.Server.HttpPort,
					s.Server.HttpsPort,
					s.Server.AdminHttpsPort,
					s.Server.PublicBindAddresses,
					s.Server.AdminBindAddresses,
					s.Server.AdminAllowedIpRanges,
					certificate = string.IsNullOrWhiteSpace(s.Server.CertificatePath) ? "Self-signed (generated): " + AppPaths.SelfSignedCertificateFile : s.Server.CertificatePath,
					s.Server.LogRequests,
				},
				storage = new
				{
					imageArchivePath = rc.ArchiveRoot,
					imageDumpRoot = rc.DumpRoot,
					s.Storage.ImageCacheMegabytes,
					s.Storage.IngestIntervalSeconds,
					s.Storage.MaxImageMegabytes,
				},
				dataDir = AppPaths.DataDir,
				settingsFile = AppPaths.SettingsFile,
				initialPasswordFileExists = File.Exists(AppPaths.InitialAdminPasswordFile),
				timeZones = TimeZones.ListIanaIds(),
				serverTimeZone = TimeZones.LocalIanaId,
				reservedIds = SettingsStore.ReservedIds.OrderBy(x => x, StringComparer.Ordinal),
				ftp = FtpOptionsForClient(s.Ftp),
				ftpUsers = FtpUsersForClient(s.Ftp),
				ftpStagingRoot = Timelapse.Ftp.FtpServer.StagingRoot,
			});
		}

		private sealed class SaveSettingsRequest
		{
			public long Revision { get; set; }
			public SiteSettings Site { get; set; }
			public List<CameraSettings> Cameras { get; set; }
			/// <summary>FTP server options.  Accounts (<see cref="FtpSettings.Users"/>) are ignored here; they have their own endpoints.</summary>
			public FtpSettings Ftp { get; set; }
		}

		private async Task SaveSettingsAsync(HttpProcessor p, CancellationToken ct)
		{
			SaveSettingsRequest req = await TryReadJsonAsync<SaveSettingsRequest>(p, ct).ConfigureAwait(false);
			if (req == null)
				return;
			if (req.Site == null || req.Cameras == null)
			{
				WebCommon.JsonError(p, "400 Bad Request", "Missing site or cameras.");
				return;
			}
			if (req.Cameras.Count > 1000)
			{
				WebCommon.JsonError(p, "400 Bad Request", "Too many cameras.");
				return;
			}
			SettingsStore.SyncAdminFromDisk();
			bool conflict = false;
			List<string> errors = SettingsStore.Update(s =>
			{
				if (SettingsStore.Current.Revision != req.Revision)
				{
					conflict = true;
					return "The settings were changed elsewhere since you loaded them.  Reload the page and try again.";
				}
				s.Site = req.Site;
				s.Cameras = req.Cameras;
				if (req.Ftp != null)
				{
					req.Ftp.Users = s.Ftp.Users;
					req.Ftp.Lockout ??= new FtpLockoutSettings();
					s.Ftp = req.Ftp;
				}
				return null;
			});
			if (errors != null)
			{
				WebCommon.Json(p, new { error = conflict ? errors[0] : "The settings were not saved.", errors }, conflict ? "409 Conflict" : "400 Bad Request");
				return;
			}
			Logger.Info("Admin console: settings saved from " + p.TrueRemoteIPAddress);
			WebCommon.Json(p, new { ok = true, revision = SettingsStore.Current.Revision });
		}

		private sealed class LegacyImportRequest
		{
			public string Xml { get; set; }
		}

		private async Task LegacyImportAsync(HttpProcessor p, CancellationToken ct)
		{
			LegacyImportRequest req = await TryReadJsonAsync<LegacyImportRequest>(p, ct).ConfigureAwait(false);
			if (req == null)
				return;
			LegacyImporter.Result r;
			try
			{
				r = LegacyImporter.Convert(req.Xml ?? "");
			}
			catch (Exception ex) when (ex is ArgumentException || ex is System.Xml.XmlException)
			{
				WebCommon.JsonError(p, "400 Bad Request", ex.Message);
				return;
			}
			WebCommon.Json(p, r);
		}

		private sealed class TestTimestampRequest
		{
			public CameraSettings Camera { get; set; }
			public string FileName { get; set; }
		}

		private async Task TestTimestampAsync(HttpProcessor p, CancellationToken ct)
		{
			TestTimestampRequest req = await TryReadJsonAsync<TestTimestampRequest>(p, ct).ConfigureAwait(false);
			if (req == null)
				return;
			if (req.Camera == null || string.IsNullOrEmpty(req.FileName) || req.FileName.Length > 255)
			{
				WebCommon.JsonError(p, "400 Bad Request", "Missing camera or file name.");
				return;
			}
			if (req.Camera.TimestampSource == TimestampSource.RegularExpression)
			{
				string err = TimestampRules.ValidateRegex(req.Camera.TimestampRegex, req.Camera.TimestampRegexGroups);
				if (err != null)
				{
					WebCommon.Json(p, new { ok = false, error = err });
					return;
				}
			}
			Settings tmp = new Settings();
			req.Camera.Id = "test";
			req.Camera.DumpFolder = "";
			req.Camera.AllowedIpRanges = new List<string>();
			tmp.Cameras.Add(req.Camera);
			CameraRuntime cam = new RuntimeConfig(tmp).Cameras[0];
			DateTime now = DateTime.UtcNow;
			DateTime local = TimestampRules.GetLocalTimestamp(cam, req.FileName, now, now, out string temp);
			WebCommon.Json(p, new { ok = true, timestamp = BundleKey.Make(local, temp), usedFileTime = local == cam.ToCameraTime(now) });
		}
		#endregion

		#region Status
		private async Task GetStatusAsync(HttpProcessor p, CancellationToken ct)
		{
			RuntimeConfig rc = SettingsStore.Current;
			List<object> cams = new List<object>();
			foreach (CameraRuntime c in rc.Cameras)
			{
				CameraArchive a = archives.Get(c);
				CameraQueries.LatestInfo l = a.FirstScan.IsCompleted ? await queries.GetLatestAsync(c, ct).ConfigureAwait(false) : new CameraQueries.LatestInfo();
				DateOnly[] days = a.Days;
				Ingestor.CameraStats st = ingestor.GetStats(c.Id);
				cams.Add(new
				{
					id = c.Id,
					name = c.Settings.Name,
					visible = c.Settings.Visible,
					listed = c.Settings.Listed,
					restricted = c.IsRestricted,
					scanned = a.Scanned,
					rescanning = a.Rebuilding,
					dayListFromCache = a.LoadedFromCache,
					days = days.Length,
					firstDay = days.Length > 0 ? BundleKey.FormatDay(days[0]) : null,
					lastDay = days.Length > 0 ? BundleKey.FormatDay(days[^1]) : null,
					latest = l.Timestamp,
					latestTime = l.Utc == null ? (long?)null : WebCommon.ToUnixMs(l.Utc.Value),
					stale = l.Stale,
					archiveDir = c.ArchiveDir,
					dumpDir = c.DumpDir,
					dumpDirExists = c.DumpDir != null && Directory.Exists(c.DumpDir),
					ingest = new
					{
						st.FilesIngested,
						st.DuplicatesDiscarded,
						st.FilesRejected,
						st.PendingFiles,
						st.QueuedFiles,
						lastIngestTime = st.LastIngestUtc == null ? (long?)null : WebCommon.ToUnixMs(st.LastIngestUtc.Value),
						lastPassTime = st.LastPassUtc == null ? (long?)null : WebCommon.ToUnixMs(st.LastPassUtc.Value),
						st.LastError,
						lastErrorTime = st.LastErrorUtc == null ? (long?)null : WebCommon.ToUnixMs(st.LastErrorUtc.Value),
					},
				});
			}
			(long bytes, long capacity, int count, long hits, long misses) cache = archives.Store.ImageCacheStats;
			WebCommon.Json(p, new
			{
				version = Globals.AssemblyVersion,
				serverTime = WebCommon.ToUnixMs(DateTime.UtcNow),
				startedTime = WebCommon.ToUnixMs(startedUtc),
				os = System.Runtime.InteropServices.RuntimeInformation.OSDescription,
				runtime = System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription,
				memoryBytes = Environment.WorkingSet,
				imageCache = new { cache.bytes, cache.capacity, cache.count, cache.hits, cache.misses },
				imageArchive = new { path = rc.ArchiveRoot, available = archives.AvailabilityOf(rc.ArchiveRoot).IsAvailable() },
				publicServiceEnabled = rc.Settings.Site.PublicServiceEnabled,
				cameras = cams,
			});
		}
		#endregion
	}
}
