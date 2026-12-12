using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace Timelapse.Config
{
	/// <summary>
	/// <para>Root of <c>settings.json</c>.</para>
	/// <para>The <see cref="Server"/> and <see cref="Storage"/> sections can only be changed by editing the file (then restarting).
	/// <see cref="Site"/>, <see cref="Cameras"/> and <see cref="Ftp"/> are editable in the admin console.  <see cref="Admin"/> holds the admin
	/// credentials and is changed through the admin console or the command line.</para>
	/// </summary>
	public class Settings
	{
		public ServerSettings Server { get; set; } = new ServerSettings();
		public StorageSettings Storage { get; set; } = new StorageSettings();
		public SiteSettings Site { get; set; } = new SiteSettings();
		public List<CameraSettings> Cameras { get; set; } = new List<CameraSettings>();
		public AdminSettings Admin { get; set; } = new AdminSettings();
		public FtpSettings Ftp { get; set; } = new FtpSettings();
	}

	/// <summary>
	/// Network and TLS settings.  Editable only in the settings file.
	/// </summary>
	public class ServerSettings
	{
		/// <summary>Public website, plain HTTP.  -1 disables.</summary>
		public int HttpPort { get; set; } = 44456;
		/// <summary>Public website, HTTPS.  -1 disables.</summary>
		public int HttpsPort { get; set; } = 44457;
		/// <summary>Admin console, HTTPS only.  -1 disables the admin console.</summary>
		public int AdminHttpsPort { get; set; } = 44458;
		/// <summary>Addresses the public site listens on.  Empty = all interfaces (IPv4 and IPv6).</summary>
		public List<string> PublicBindAddresses { get; set; } = new List<string>();
		/// <summary>Addresses the admin console listens on.  Empty = all interfaces (IPv4 and IPv6).</summary>
		public List<string> AdminBindAddresses { get; set; } = new List<string>();
		/// <summary>Clients allowed to connect to the admin console (connections from elsewhere are closed without a response).  Proxy headers are never consulted for this check.</summary>
		public List<string> AdminAllowedIpRanges { get; set; } = new List<string>()
		{
			"127.0.0.0/8", "::1",
			"10.0.0.0/8", "172.16.0.0/12", "192.168.0.0/16", "169.254.0.0/16",
			"fc00::/7", "fe80::/10"
		};
		/// <summary>Path to a .pfx certificate used for HTTPS (public and admin).  Empty = use a generated self-signed certificate.</summary>
		public string CertificatePath { get; set; } = "";
		/// <summary>Password for <see cref="CertificatePath"/>, if any.</summary>
		public string CertificatePassword { get; set; } = "";
		/// <summary>True to log every public request to the request log.</summary>
		public bool LogRequests { get; set; } = false;
	}

	/// <summary>
	/// Storage locations and tuning.  Editable only in the settings file.
	/// </summary>
	public class StorageSettings
	{
		/// <summary>Root folder of the image archive (folders per camera containing yyyy/MM/dd.bdl bundles).  Empty = "ImageArchive" in the data directory.</summary>
		public string ImageArchivePath { get; set; } = "";
		/// <summary>Root folder under which each camera's upload ("dump") folder lives.  Cameras can only ingest from folders inside this root.  Empty = "ImageDump" in the data directory.</summary>
		public string ImageDumpRoot { get; set; } = "";
		/// <summary>Memory budget for cached image data, in megabytes.</summary>
		public int ImageCacheMegabytes { get; set; } = 512;
		/// <summary>How often to look for newly uploaded images, in seconds.</summary>
		public int IngestIntervalSeconds { get; set; } = 15;
		/// <summary>Uploaded files larger than this are not ingested (moved to a "_rejected" subfolder).</summary>
		public int MaxImageMegabytes { get; set; } = 40;
	}

	/// <summary>
	/// Public site options.  Editable in the admin console.
	/// </summary>
	public class SiteSettings
	{
		/// <summary>Name of the site, shown in the browser title and header.</summary>
		public string Title { get; set; } = "Timelapse";
		/// <summary>Optional heading shown above the camera overview.</summary>
		public string Heading { get; set; } = "";
		/// <summary>If false, the public site answers "503 Service Unavailable" (the admin console keeps working).</summary>
		public bool PublicServiceEnabled { get; set; } = true;
		/// <summary>Proxies (e.g. WebProxy, cloudflared, nginx) whose X-Forwarded-For headers are believed.</summary>
		public List<string> TrustedProxies { get; set; } = new List<string>();
		/// <summary>True to believe the CF-Connecting-IP header from trusted proxies (use when Cloudflare is in front).</summary>
		public bool UseCfConnectingIp { get; set; } = false;
		/// <summary>
		/// Address of the public site as visitors reach it (scheme, host and optional port, e.g. <c>https://timelapse.example.com</c>),
		/// used for links in the admin console.  Empty = the host name the admin console was opened with, and the public HTTPS port.
		/// </summary>
		public string PublicOrigin { get; set; } = "";
		/// <summary>
		/// Clients allowed to export videos in the camera viewer.  Their browser downloads every image in the chosen range and
		/// encodes the video itself, which costs this server bandwidth and disk reads.  Empty = no one.
		/// </summary>
		public List<string> ExportAllowedIpRanges { get; set; } = new List<string>();
	}

	/// <summary>
	/// Admin console credentials.
	/// </summary>
	public class AdminSettings
	{
		public string Username { get; set; } = "admin";
		/// <summary>PBKDF2 hash of the admin password.  Never the password itself.</summary>
		public string PasswordHash { get; set; } = "";
	}

	/// <summary>How an uploaded image's timestamp is determined.</summary>
	[JsonConverter(typeof(JsonStringEnumConverter<TimestampSource>))]
	public enum TimestampSource
	{
		/// <summary>The file's creation time.</summary>
		FileCreated,
		/// <summary>The file's last-modified time.</summary>
		FileModified,
		/// <summary>Parsed from the file name with a regular expression.</summary>
		RegularExpression,
		/// <summary>File name is <c>DateTime.ToBinary()</c>.</summary>
		DateTimeBinary,
		/// <summary>File name is <c>DateTime.ToBinary() + " " + temperatureF</c>.</summary>
		DateTimeBinaryWithTempF
	}

	/// <summary>
	/// One camera.  Editable in the admin console.
	/// </summary>
	public class CameraSettings
	{
		/// <summary>Unique lowercase alphanumeric ID.  Also the camera's folder name in the archive and its URL path.</summary>
		public string Id { get; set; } = "";
		/// <summary>Display name.</summary>
		public string Name { get; set; } = "";
		/// <summary>If false, the camera is hidden from the public site entirely.</summary>
		public bool Visible { get; set; } = true;
		/// <summary>If true, the camera appears on the overview page.  Unlisted (but visible) cameras are reachable by direct link.</summary>
		public bool Listed { get; set; } = true;
		/// <summary>Upload folder, relative to <see cref="StorageSettings.ImageDumpRoot"/>.  Empty = do not ingest.</summary>
		public string DumpFolder { get; set; } = "";
		public TimestampSource TimestampSource { get; set; } = TimestampSource.FileModified;
		/// <summary>Time zone used to file images by local date and time (IANA or Windows ID).</summary>
		public string TimeZone { get; set; } = "";
		/// <summary>For <see cref="TimestampSource.RegularExpression"/>: pattern matched against the file name.</summary>
		public string TimestampRegex { get; set; } = @"^(\d{4})(\d{2})(\d{2})(\d{2})(\d{2})(\d{2})\.jpg$";
		/// <summary>Capture group numbers for year, month, day, hour, minute, second.  -1 = take the value from the file's creation time.</summary>
		public int[] TimestampRegexGroups { get; set; } = new int[] { 1, 2, 3, 4, 5, 6 };
		/// <summary>Message shown over the camera's tile when its newest image is older than <see cref="StaleAfterHours"/>.</summary>
		public string StaleMessage { get; set; } = "Offline";
		/// <summary>Hours after which the newest image is considered stale.</summary>
		public double StaleAfterHours { get; set; } = 12;
		/// <summary>If not empty, only these clients may see the camera.  Others get the same 404 as for a camera that does not exist.</summary>
		public List<string> AllowedIpRanges { get; set; } = new List<string>();
	}
}
