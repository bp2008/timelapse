using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace Timelapse.Config
{
	/// <summary>
	/// The built-in FTP upload server.  Editable in the admin console.  Off by default: cameras can also upload with any
	/// other FTP server into the per-camera upload folders, which are watched as before.
	/// </summary>
	public class FtpSettings
	{
		/// <summary>True to run the FTP server.</summary>
		public bool Enabled { get; set; } = false;
		/// <summary>Control connection port.</summary>
		public int Port { get; set; } = 2121;
		/// <summary>Addresses to listen on.  Empty = all interfaces (IPv4 and IPv6).</summary>
		public List<string> BindAddresses { get; set; } = new List<string>();
		/// <summary>First port of the passive data connection range.</summary>
		public int PassivePortFirst { get; set; } = 50000;
		/// <summary>Last port of the passive data connection range (inclusive).  Each port allows one transfer at a time per client address.</summary>
		public int PassivePortLast { get; set; } = 50009;
		/// <summary>Host name or IPv4 address sent in PASV replies, e.g. your public DNS name when behind NAT.  Empty = the address the client connected to.  (EPSV replies carry no address.)</summary>
		public string PassiveAddress { get; set; } = "";
		/// <summary>True to send the address the client connected to (instead of <see cref="PassiveAddress"/>) to clients on private, loopback or VPN-style addresses.</summary>
		public bool LocalPassiveAddressForPrivateClients { get; set; } = true;
		/// <summary>Whether clients may (or must) protect the session with TLS ("AUTH TLS").</summary>
		public FtpTlsMode TlsMode { get; set; } = FtpTlsMode.Optional;
		/// <summary>Most simultaneous connections in total.</summary>
		public int MaxConnections { get; set; } = 100;
		/// <summary>Most simultaneous control connections from one client address.</summary>
		public int MaxConnectionsPerIp { get; set; } = 10;
		/// <summary>Connections with no activity for this long are closed.</summary>
		public int IdleTimeoutSeconds { get; set; } = 120;
		/// <summary>Largest file accepted.</summary>
		public int MaxFileMegabytes { get; set; } = 40;
		/// <summary>Most disk space one account may use for files that are not (yet) images, such as temporary upload names.</summary>
		public int StagingQuotaMegabytes { get; set; } = 200;
		/// <summary>True to log every command and reply (passwords are never logged).  Logins, uploads and errors are always logged.</summary>
		public bool LogCommands { get; set; } = true;
		/// <summary>FTP logs (one file per day) are deleted oldest first when their total size exceeds this, except the newest two.  A single day's log also stops growing at this size.</summary>
		public int LogMaxMegabytes { get; set; } = 100;
		/// <summary>Automatic blocking of addresses that fail to log in.</summary>
		public FtpLockoutSettings Lockout { get; set; } = new FtpLockoutSettings();
		/// <summary>Accounts.  Managed in the admin console; each one uploads to one camera.</summary>
		public List<FtpUserSettings> Users { get; set; } = new List<FtpUserSettings>();
	}

	/// <summary>TLS policy for the FTP server.</summary>
	[JsonConverter(typeof(JsonStringEnumConverter<FtpTlsMode>))]
	public enum FtpTlsMode
	{
		/// <summary>AUTH TLS is refused.</summary>
		Disabled,
		/// <summary>Clients may use AUTH TLS.  Individual accounts can still require it.</summary>
		Optional,
		/// <summary>Every client must use AUTH TLS before logging in.</summary>
		Required
	}

	/// <summary>Automatic blocking of addresses that repeatedly fail to log in (similar to fail2ban).</summary>
	public class FtpLockoutSettings
	{
		public bool Enabled { get; set; } = true;
		/// <summary>Failed logins within <see cref="WindowMinutes"/> that trigger a block.</summary>
		public int MaxFailures { get; set; } = 5;
		public int WindowMinutes { get; set; } = 15;
		/// <summary>Length of the first block.  Each further block within 24 hours doubles, up to <see cref="MaxBanMinutes"/>.</summary>
		public int BanMinutes { get; set; } = 60;
		public int MaxBanMinutes { get; set; } = 7 * 24 * 60;
		/// <summary>Addresses that are never blocked (failures are still logged).</summary>
		public List<string> ExemptIpRanges { get; set; } = new List<string>();
	}

	/// <summary>An FTP account.  Everything it uploads belongs to one camera.</summary>
	public class FtpUserSettings
	{
		public string Username { get; set; } = "";
		/// <summary>Password hash (see <see cref="Timelapse.Ftp.FtpAuth"/>).  Never the password itself, and never sent to the browser.</summary>
		public string PasswordHash { get; set; } = "";
		public bool Enabled { get; set; } = true;
		/// <summary>The camera whose archive receives this account's images.</summary>
		public string CameraId { get; set; } = "";
		/// <summary>True to refuse this account unless the session uses TLS.</summary>
		public bool RequireTls { get; set; } = false;
		/// <summary>If not empty, the account can only log in from these addresses.</summary>
		public List<string> AllowedIpRanges { get; set; } = new List<string>();
		/// <summary>Free-form note for the administrator.</summary>
		public string Notes { get; set; } = "";
	}
}
