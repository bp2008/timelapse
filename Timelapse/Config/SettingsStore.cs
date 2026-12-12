using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using BPUtil;
using Timelapse.Security;

namespace Timelapse.Config
{
	/// <summary>
	/// Loads, validates and saves <c>settings.json</c>, and publishes an immutable <see cref="RuntimeConfig"/> snapshot.
	/// </summary>
	public static class SettingsStore
	{
		/// <summary>JSON options for the settings file (tolerant of comments and trailing commas, since people edit it by hand).</summary>
		public static readonly JsonSerializerOptions FileJsonOptions = new JsonSerializerOptions()
		{
			WriteIndented = true,
			ReadCommentHandling = JsonCommentHandling.Skip,
			AllowTrailingCommas = true,
			PropertyNameCaseInsensitive = true,
			Converters = { new JsonStringEnumConverter() },
		};

		private static readonly object saveLock = new object();
		private static volatile RuntimeConfig current;
		private static long revisionCounter;
		/// <summary>Fingerprint of the admin-editable sections as last loaded or saved, to detect edits made to the file while running.</summary>
		private static string editableFingerprint;

		private static string Fingerprint(Settings s)
		{
			return JsonSerializer.Serialize(new { s.Site, s.Cameras, s.Ftp }, FileJsonOptions);
		}

		private static void Activate(RuntimeConfig rc)
		{
			rc.Revision = System.Threading.Interlocked.Increment(ref revisionCounter);
			current = rc;
		}

		/// <summary>The active configuration.  Read it once per request into a local and use that copy.</summary>
		public static RuntimeConfig Current => current ?? throw new InvalidOperationException("Settings have not been loaded.");

		/// <summary>The active configuration, or null before settings are loaded.</summary>
		public static RuntimeConfig CurrentOrNull => current;

		/// <summary>Raised after the site or camera configuration changes.</summary>
		public static event Action<RuntimeConfig> Changed;

		/// <summary>
		/// Loads the settings file, creating it with defaults (and a random admin password) if it does not exist.
		/// Throws if the file exists but is invalid, rather than silently replacing it.
		/// </summary>
		public static RuntimeConfig Load()
		{
			lock (saveLock)
			{
				Settings s;
				bool mustSave = false;
				if (File.Exists(AppPaths.SettingsFile))
				{
					s = ReadFile();
				}
				else
				{
					s = new Settings();
					mustSave = true;
				}
				Normalize(s);
				if (string.IsNullOrWhiteSpace(s.Admin.PasswordHash))
				{
					string pass = PasswordHasher.GenerateRandomPassword();
					s.Admin.PasswordHash = PasswordHasher.Hash(pass);
					WriteInitialPasswordFile(s.Admin.Username, pass);
					mustSave = true;
				}
				List<string> errors = Validate(s);
				if (errors.Count > 0)
					throw new ApplicationException("settings.json is invalid:" + Environment.NewLine + string.Join(Environment.NewLine, errors.Select(e => "  * " + e)));
				if (mustSave)
					WriteFile(s);
				editableFingerprint = Fingerprint(s);
				RuntimeConfig rc = new RuntimeConfig(s);
				Activate(rc);
				return rc;
			}
		}

		/// <summary>
		/// Replaces the admin-editable parts of the configuration (<see cref="Settings.Site"/>, <see cref="Settings.Cameras"/>,
		/// <see cref="Settings.Ftp"/>, <see cref="Settings.Admin"/>), saves the file, and activates the change.  Sections that are only editable in the file
		/// are re-read from disk so that manual edits made while running are preserved (they take effect after a restart).
		/// </summary>
		/// <param name="mutate">Modifies a copy of the current settings.  Return an error message to abort, or null to proceed.</param>
		/// <returns>Null on success, otherwise a list of problems (nothing is saved).</returns>
		public static List<string> Update(Func<Settings, string> mutate)
		{
			lock (saveLock)
			{
				RuntimeConfig old = Current;
				Settings copy = Clone(old.Settings);
				string err = mutate(copy);
				if (err != null)
					return new List<string>() { err };
				Normalize(copy);
				List<string> errors = Validate(copy);
				if (errors.Count > 0)
					return errors;

				Settings onDisk;
				try
				{
					onDisk = File.Exists(AppPaths.SettingsFile) ? ReadFile() : Clone(old.Settings);
				}
				catch (Exception ex)
				{
					Logger.Debug(ex, "settings.json could not be re-read before saving");
					return new List<string>() { "settings.json could not be read (" + ex.Message + ").  Fix or remove the file, then restart the service." };
				}
				Normalize(onDisk);
				if (editableFingerprint != null && Fingerprint(onDisk) != editableFingerprint)
					return new List<string>() { "settings.json was edited outside the admin console while the service was running.  Restart the service to load those edits, then make your changes again." };
				onDisk.Site = copy.Site;
				onDisk.Cameras = copy.Cameras;
				onDisk.Admin = copy.Admin;
				onDisk.Ftp = copy.Ftp;
				WriteFile(onDisk);
				editableFingerprint = Fingerprint(onDisk);

				// The running server keeps the Server and Storage sections it started with.
				copy.Server = old.Settings.Server;
				copy.Storage = old.Settings.Storage;
				RuntimeConfig rc = new RuntimeConfig(copy);
				Activate(rc);
				try
				{
					Changed?.Invoke(rc);
				}
				catch (Exception ex)
				{
					Logger.Debug(ex);
				}
				return null;
			}
		}

		/// <summary>
		/// Adopts the Admin section from the settings file if it was changed outside the running service (e.g. by the
		/// "resetpassword" command), so that a password reset takes effect without a restart.  Called before logins and saves.
		/// </summary>
		public static void SyncAdminFromDisk()
		{
			lock (saveLock)
			{
				RuntimeConfig old = Current;
				Settings disk;
				try
				{
					if (!File.Exists(AppPaths.SettingsFile))
						return;
					disk = ReadFile();
				}
				catch (Exception ex)
				{
					Logger.Debug(ex, "Re-reading settings.json for admin credentials");
					return;
				}
				if (disk.Admin == null || string.IsNullOrWhiteSpace(disk.Admin.Username) || string.IsNullOrWhiteSpace(disk.Admin.PasswordHash))
					return;
				if (disk.Admin.Username.Trim() == old.Settings.Admin.Username && disk.Admin.PasswordHash == old.Settings.Admin.PasswordHash)
					return;
				Settings copy = Clone(old.Settings);
				copy.Admin = disk.Admin;
				Normalize(copy);
				Activate(new RuntimeConfig(copy));
				Logger.Info("Admin credentials were changed in settings.json and have been reloaded.");
			}
		}

		/// <summary>
		/// Edits every section of the settings file directly (used by command-line tools; a running service applies the
		/// change after a restart).  Returns null on success, otherwise a list of problems (nothing is saved).
		/// </summary>
		public static List<string> UpdateFileOffline(Action<Settings> mutate)
		{
			lock (saveLock)
			{
				Settings s = File.Exists(AppPaths.SettingsFile) ? ReadFile() : new Settings();
				Normalize(s);
				mutate(s);
				Normalize(s);
				List<string> errors = Validate(s);
				if (errors.Count > 0)
					return errors;
				WriteFile(s);
				Activate(new RuntimeConfig(s));
				return null;
			}
		}

		/// <summary>
		/// Sets a new admin password directly in the settings file.  Used by the command line, which may run while the service is stopped.
		/// </summary>
		public static void SetAdminPasswordInFile(string username, string password)
		{
			lock (saveLock)
			{
				Settings s = File.Exists(AppPaths.SettingsFile) ? ReadFile() : new Settings();
				Normalize(s);
				if (!string.IsNullOrWhiteSpace(username))
					s.Admin.Username = username.Trim();
				s.Admin.PasswordHash = PasswordHasher.Hash(password);
				WriteFile(s);
			}
		}

		private static Settings ReadFile()
		{
			string json = File.ReadAllText(AppPaths.SettingsFile, Encoding.UTF8);
			Settings s;
			try
			{
				s = JsonSerializer.Deserialize<Settings>(json, FileJsonOptions);
			}
			catch (JsonException ex)
			{
				throw new ApplicationException("settings.json could not be parsed: " + ex.Message, ex);
			}
			if (s == null)
				throw new ApplicationException("settings.json is empty.");
			return s;
		}

		private static void WriteFile(Settings s)
		{
			byte[] data = JsonSerializer.SerializeToUtf8Bytes(s, FileJsonOptions);
			AppPaths.WriteFileAtomic(AppPaths.SettingsFile, data);
		}

		private static void WriteInitialPasswordFile(string username, string password)
		{
			string text = "Timelapse admin console initial credentials" + Environment.NewLine
				+ "User: " + username + Environment.NewLine
				+ "Pass: " + password + Environment.NewLine
				+ Environment.NewLine
				+ "This file is deleted automatically when the password is changed in the admin console." + Environment.NewLine;
			AppPaths.WriteFileAtomic(AppPaths.InitialAdminPasswordFile, Encoding.UTF8.GetBytes(text));
		}

		/// <summary>Deletes the initial password file, if it exists.</summary>
		public static void DeleteInitialPasswordFile()
		{
			try
			{
				if (File.Exists(AppPaths.InitialAdminPasswordFile))
					File.Delete(AppPaths.InitialAdminPasswordFile);
			}
			catch (Exception ex)
			{
				Logger.Debug(ex);
			}
		}

		/// <summary>Deep copy via JSON.</summary>
		public static Settings Clone(Settings s)
		{
			return JsonSerializer.Deserialize<Settings>(JsonSerializer.SerializeToUtf8Bytes(s, FileJsonOptions), FileJsonOptions);
		}

		/// <summary>Fills in nulls and trims strings so validation and later code can rely on non-null values.</summary>
		public static void Normalize(Settings s)
		{
			s.Server ??= new ServerSettings();
			s.Storage ??= new StorageSettings();
			s.Site ??= new SiteSettings();
			s.Admin ??= new AdminSettings();
			s.Cameras ??= new List<CameraSettings>();
			s.Ftp ??= new FtpSettings();
			NormalizeFtp(s.Ftp);
			s.Server.PublicBindAddresses = CleanList(s.Server.PublicBindAddresses);
			s.Server.AdminBindAddresses = CleanList(s.Server.AdminBindAddresses);
			s.Server.AdminAllowedIpRanges = CleanList(s.Server.AdminAllowedIpRanges);
			s.Server.CertificatePath = (s.Server.CertificatePath ?? "").Trim();
			s.Server.CertificatePassword ??= "";
			s.Storage.ImageArchivePath = (s.Storage.ImageArchivePath ?? "").Trim();
			s.Storage.ImageDumpRoot = (s.Storage.ImageDumpRoot ?? "").Trim();
			s.Site.Title = (s.Site.Title ?? "").Trim();
			s.Site.Heading = (s.Site.Heading ?? "").Trim();
			s.Site.TrustedProxies = CleanList(s.Site.TrustedProxies);
			s.Site.ExportAllowedIpRanges = CleanList(s.Site.ExportAllowedIpRanges);
			s.Site.PublicOrigin = NormalizeOrigin(s.Site.PublicOrigin);
			s.Admin.Username = string.IsNullOrWhiteSpace(s.Admin.Username) ? "admin" : s.Admin.Username.Trim();
			s.Admin.PasswordHash ??= "";
			s.Cameras.RemoveAll(c => c == null);
			foreach (CameraSettings c in s.Cameras)
			{
				c.Id = (c.Id ?? "").Trim().ToLowerInvariant();
				c.Name = (c.Name ?? "").Trim();
				c.DumpFolder = (c.DumpFolder ?? "").Trim().Replace('\\', '/').Trim('/');
				c.TimeZone = (c.TimeZone ?? "").Trim();
				c.TimestampRegex ??= "";
				c.TimestampRegexGroups ??= new int[] { 1, 2, 3, 4, 5, 6 };
				c.StaleMessage = (c.StaleMessage ?? "").Trim();
				c.AllowedIpRanges = CleanList(c.AllowedIpRanges);
			}
		}

		private static void NormalizeFtp(FtpSettings f)
		{
			f.BindAddresses = CleanList(f.BindAddresses);
			f.PassiveAddress = (f.PassiveAddress ?? "").Trim();
			f.Lockout ??= new FtpLockoutSettings();
			f.Lockout.ExemptIpRanges = CleanList(f.Lockout.ExemptIpRanges);
			f.Users ??= new List<FtpUserSettings>();
			f.Users.RemoveAll(u => u == null);
			foreach (FtpUserSettings u in f.Users)
			{
				u.Username = (u.Username ?? "").Trim();
				u.PasswordHash ??= "";
				u.CameraId = (u.CameraId ?? "").Trim().ToLowerInvariant();
				u.AllowedIpRanges = CleanList(u.AllowedIpRanges);
				u.Notes = (u.Notes ?? "").Trim();
			}
		}

		private static List<string> CleanList(List<string> list)
		{
			if (list == null)
				return new List<string>();
			return list.Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x.Trim()).ToList();
		}

		/// <summary>Camera IDs that would collide with the site's own URL paths.</summary>
		public static readonly HashSet<string> ReservedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
		{
			"api", "img", "assets", "admin", "all", "camera", "static", "index", "default", "favicon", "robots", "testip"
		};

		/// <summary>Returns a list of human-readable problems with the settings (empty if valid).</summary>
		public static List<string> Validate(Settings s)
		{
			List<string> e = new List<string>();
			ValidatePort(e, "Server.HttpPort", s.Server.HttpPort);
			ValidatePort(e, "Server.HttpsPort", s.Server.HttpsPort);
			ValidatePort(e, "Server.AdminHttpsPort", s.Server.AdminHttpsPort);
			int[] ports = new int[] { s.Server.HttpPort, s.Server.HttpsPort, s.Server.AdminHttpsPort }.Where(p => p > 0).ToArray();
			if (ports.Distinct().Count() != ports.Length)
				e.Add("Server: HttpPort, HttpsPort and AdminHttpsPort must all be different.");
			foreach (string a in s.Server.PublicBindAddresses.Concat(s.Server.AdminBindAddresses))
				if (!System.Net.IPAddress.TryParse(a, out _))
					e.Add("Server: bind address \"" + a + "\" is not an IP address.");
			IpAllowList.Parse(s.Server.AdminAllowedIpRanges, out List<string> badAdmin);
			foreach (string b in badAdmin)
				e.Add("Server.AdminAllowedIpRanges: \"" + b + "\" is not a valid address, subnet or range.");
			if (s.Storage.ImageCacheMegabytes < 0 || s.Storage.ImageCacheMegabytes > 65536)
				e.Add("Storage.ImageCacheMegabytes must be between 0 and 65536.");
			if (s.Storage.IngestIntervalSeconds < 1 || s.Storage.IngestIntervalSeconds > 3600)
				e.Add("Storage.IngestIntervalSeconds must be between 1 and 3600.");
			if (s.Storage.MaxImageMegabytes < 1 || s.Storage.MaxImageMegabytes > 1024)
				e.Add("Storage.MaxImageMegabytes must be between 1 and 1024.");

			if (s.Site.Title.Length > 100)
				e.Add("Site title must be at most 100 characters.");
			if (s.Site.Heading.Length > 200)
				e.Add("Site heading must be at most 200 characters.");
			if (s.Site.PublicOrigin.Length > 0 && !TryParseOrigin(s.Site.PublicOrigin, out _))
				e.Add("Public address must be http:// or https:// followed by a host name and optional port, with no path (e.g. https://timelapse.example.com).");
			IpAllowList.Parse(s.Site.TrustedProxies, out List<string> badProxies);
			foreach (string b in badProxies)
				e.Add("Trusted proxies: \"" + b + "\" is not a valid address, subnet or range.");
			IpAllowList.Parse(s.Site.ExportAllowedIpRanges, out List<string> badExport);
			foreach (string b in badExport)
				e.Add("Video export: \"" + b + "\" is not a valid address, subnet or range.");

			if (s.Admin.Username.Length > 64 || s.Admin.Username.Any(char.IsControl))
				e.Add("Admin username must be at most 64 characters with no control characters.");

			HashSet<string> ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			foreach (CameraSettings c in s.Cameras)
			{
				string label = "Camera \"" + (c.Id.Length > 0 ? c.Id : c.Name) + "\": ";
				if (!IsValidCameraId(c.Id))
					e.Add(label + "ID must be 1 to 64 lowercase letters or digits.");
				else if (ReservedIds.Contains(c.Id))
					e.Add(label + "ID \"" + c.Id + "\" is reserved.");
				else if (!ids.Add(c.Id))
					e.Add(label + "ID is used by more than one camera.");
				if (c.Name.Length < 1 || c.Name.Length > 100 || c.Name.Any(char.IsControl))
					e.Add(label + "Name must be 1 to 100 characters with no control characters.");
				if (c.DumpFolder.Length > 0 && !IsSafeRelativePath(c.DumpFolder))
					e.Add(label + "Upload folder must be a relative path inside the image dump root (no \"..\", no drive letters).");
				if (!Enum.IsDefined(c.TimestampSource))
					e.Add(label + "Unknown timestamp source.");
				if (c.TimeZone.Length > 0 && TimeZones.Find(c.TimeZone) == null)
					e.Add(label + "Unknown time zone \"" + c.TimeZone + "\".");
				if (c.TimestampSource == TimestampSource.RegularExpression)
				{
					string rxErr = TimestampRules.ValidateRegex(c.TimestampRegex, c.TimestampRegexGroups);
					if (rxErr != null)
						e.Add(label + rxErr);
				}
				if (c.StaleMessage.Length > 100)
					e.Add(label + "Stale message must be at most 100 characters.");
				if (double.IsNaN(c.StaleAfterHours) || c.StaleAfterHours < 0 || c.StaleAfterHours > 24 * 365)
					e.Add(label + "Stale-after hours must be between 0 and 8760.");
				IpAllowList.Parse(c.AllowedIpRanges, out List<string> badCam);
				foreach (string b in badCam)
					e.Add(label + "\"" + b + "\" is not a valid address, subnet or range.");
			}
			ValidateFtp(e, s, ids);
			return e;
		}

		/// <summary>True for an FTP user name: 1-64 characters from letters, digits and <c>. _ - @</c>.</summary>
		public static bool IsValidFtpUsername(string name)
		{
			if (string.IsNullOrEmpty(name) || name.Length > 64)
				return false;
			foreach (char ch in name)
				if (!((ch >= 'a' && ch <= 'z') || (ch >= 'A' && ch <= 'Z') || (ch >= '0' && ch <= '9') || ch == '.' || ch == '_' || ch == '-' || ch == '@'))
					return false;
			return true;
		}

		private static void ValidateFtp(List<string> e, Settings s, HashSet<string> cameraIds)
		{
			FtpSettings f = s.Ftp;
			bool lowPortsForbidden = OperatingSystem.IsLinux();
			void CheckPort(string name, int port)
			{
				if (port < 1 || port > 65535)
					e.Add(name + " must be between 1 and 65535.");
				else if (lowPortsForbidden && port < 1024)
					e.Add(name + " must be 1024 or higher: the service runs without root privileges.  Forward a low port to it with your router or firewall instead.");
			}
			CheckPort("FTP port", f.Port);
			CheckPort("First passive port", f.PassivePortFirst);
			CheckPort("Last passive port", f.PassivePortLast);
			if (f.PassivePortLast < f.PassivePortFirst)
				e.Add("The last passive port must not be lower than the first.");
			else if (f.PassivePortLast - f.PassivePortFirst >= 1000)
				e.Add("The passive port range may contain at most 1000 ports.");
			List<(string name, int port)> others = new List<(string, int)>()
			{
				("the public HTTP port", s.Server.HttpPort), ("the public HTTPS port", s.Server.HttpsPort), ("the admin console port", s.Server.AdminHttpsPort),
			};
			foreach ((string name, int port) in others)
			{
				if (port <= 0)
					continue;
				if (f.Port == port)
					e.Add("The FTP port must differ from " + name + " (" + port + ").");
				if (port >= f.PassivePortFirst && port <= f.PassivePortLast)
					e.Add("The passive port range must not include " + name + " (" + port + ").");
			}
			if (f.Port >= f.PassivePortFirst && f.Port <= f.PassivePortLast)
				e.Add("The passive port range must not include the FTP port.");
			foreach (string a in f.BindAddresses)
				if (!System.Net.IPAddress.TryParse(a, out _))
					e.Add("FTP: bind address \"" + a + "\" is not an IP address.");
			if (f.PassiveAddress.Length > 0)
			{
				bool isIp = System.Net.IPAddress.TryParse(f.PassiveAddress, out System.Net.IPAddress pa);
				if (isIp ? pa.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork : (f.PassiveAddress.Length > 253 || Uri.CheckHostName(f.PassiveAddress) != UriHostNameType.Dns))
					e.Add("FTP passive address must be a host name or an IPv4 address (PASV replies cannot carry IPv6 addresses).");
			}
			if (!Enum.IsDefined(f.TlsMode))
				e.Add("FTP: unknown TLS mode.");
			void Range(string name, int v, int min, int max)
			{
				if (v < min || v > max)
					e.Add(name + " must be between " + min + " and " + max + ".");
			}
			Range("FTP maximum connections", f.MaxConnections, 1, 10000);
			Range("FTP maximum connections per address", f.MaxConnectionsPerIp, 1, 1000);
			Range("FTP idle timeout (seconds)", f.IdleTimeoutSeconds, 10, 3600);
			Range("FTP maximum file size (MB)", f.MaxFileMegabytes, 1, 1024);
			Range("FTP staging quota (MB)", f.StagingQuotaMegabytes, 1, 100000);
			Range("FTP log size limit (MB)", f.LogMaxMegabytes, 1, 100000);
			FtpLockoutSettings l = f.Lockout;
			Range("Lockout failure count", l.MaxFailures, 1, 1000);
			Range("Lockout window (minutes)", l.WindowMinutes, 1, 10080);
			Range("Lockout duration (minutes)", l.BanMinutes, 1, 525600);
			Range("Maximum lockout duration (minutes)", l.MaxBanMinutes, l.BanMinutes, 525600);
			IpAllowList.Parse(l.ExemptIpRanges, out List<string> badExempt);
			foreach (string b in badExempt)
				e.Add("Lockout exemptions: \"" + b + "\" is not a valid address, subnet or range.");

			HashSet<string> names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			if (f.Users.Count > 1000)
				e.Add("At most 1000 FTP accounts are allowed.");
			foreach (FtpUserSettings u in f.Users)
			{
				string label = "FTP account \"" + u.Username + "\": ";
				if (!IsValidFtpUsername(u.Username))
					e.Add(label + "user names must be 1 to 64 letters, digits, or . _ - @");
				else if (!names.Add(u.Username))
					e.Add(label + "the user name is used more than once (user names are not case-sensitive).");
				if (string.IsNullOrEmpty(u.PasswordHash))
					e.Add(label + "no password has been set.");
				if (!cameraIds.Contains(u.CameraId))
					e.Add(label + (u.CameraId.Length == 0 ? "no camera is selected." : "camera \"" + u.CameraId + "\" does not exist."));
				if (u.Notes.Length > 500)
					e.Add(label + "notes must be at most 500 characters.");
				IpAllowList.Parse(u.AllowedIpRanges, out List<string> badUser);
				foreach (string b in badUser)
					e.Add(label + "\"" + b + "\" is not a valid address, subnet or range.");
			}
		}

		private static void ValidatePort(List<string> e, string name, int port)
		{
			if (port != -1 && (port < 1 || port > 65535))
				e.Add(name + " must be between 1 and 65535, or -1 to disable.");
		}

		/// <summary>
		/// Parses a site origin: http or https, a host, an optional port, and nothing else (a lone trailing "/" is allowed).
		/// Returns it normalized (lowercase host, no default port, no trailing slash).
		/// </summary>
		public static bool TryParseOrigin(string s, out string origin)
		{
			origin = null;
			if (string.IsNullOrEmpty(s) || s.Length > 200 || s.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)))
				return false;
			if (!Uri.TryCreate(s, UriKind.Absolute, out Uri u) || (u.Scheme != Uri.UriSchemeHttps && u.Scheme != Uri.UriSchemeHttp))
				return false;
			if (u.UserInfo.Length > 0 || u.Query.Length > 0 || u.Fragment.Length > 0 || u.AbsolutePath != "/" || string.IsNullOrEmpty(u.Host))
				return false;
			// Reject anything after the authority other than one "/" (Uri would otherwise accept e.g. "https://h/?").
			string rest = s.Substring(s.IndexOf("//", StringComparison.Ordinal) + 2);
			int slash = rest.IndexOf('/');
			if (slash >= 0 && slash != rest.Length - 1)
				return false;
			if (rest.Contains('?') || rest.Contains('#') || rest.Contains('@') || rest.Contains('\\'))
				return false;
			origin = u.GetLeftPart(UriPartial.Authority);
			return true;
		}

		private static string NormalizeOrigin(string s)
		{
			s = (s ?? "").Trim();
			return TryParseOrigin(s, out string o) ? o : s;
		}

		/// <summary>True if the ID is 1-64 lowercase ASCII letters or digits.</summary>
		public static bool IsValidCameraId(string id)
		{
			if (string.IsNullOrEmpty(id) || id.Length > 64)
				return false;
			foreach (char ch in id)
				if (!((ch >= 'a' && ch <= 'z') || (ch >= '0' && ch <= '9')))
					return false;
			return true;
		}

		/// <summary>True for a relative path made of ordinary folder names (no "..", ".", drive letters, or rooted paths).</summary>
		public static bool IsSafeRelativePath(string p)
		{
			if (string.IsNullOrWhiteSpace(p) || p.Length > 400)
				return false;
			if (Path.IsPathRooted(p) || p.Contains(':') || p.StartsWith('/') || p.StartsWith('\\'))
				return false;
			foreach (string part in p.Split('/', '\\'))
			{
				if (part.Length == 0 || part == "." || part == ".." || part.Trim() != part)
					return false;
				if (part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || part.Any(char.IsControl))
					return false;
			}
			return true;
		}
	}
}
