using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BPUtil;
using BPUtil.SimpleHttp;
using Timelapse.Config;
using Timelapse.Ingest;
using Timelapse.Security;

namespace Timelapse.Ftp
{
	/// <summary>
	/// <para>The built-in FTP upload server.  Passive mode only (no active-mode connections from the server, so no FTP bounce),
	/// uploads only (no downloads), optional explicit TLS (AUTH TLS) using the same certificate as the web ports.</para>
	/// <para>Each account uploads into a private staging area; finished JPEG files are archived for the account's camera
	/// immediately and removed from staging.  Network settings are applied live: changing them restarts the listeners.</para>
	/// </summary>
	public sealed class FtpServer
	{
		/// <summary>Per-account activity since the service started.</summary>
		public sealed class UserStats
		{
			public long Logins;
			public long FailedLogins;
			public long Uploads;
			public long UploadBytes;
			public long Rejected;
			public DateTime? LastLoginUtc;
			public string LastLoginIp;
			public DateTime? LastUploadUtc;
			public string LastUploadName;
			public DateTime? LastFailureUtc;
			public string LastFailureIp;
		}

		public readonly FtpLog Log;
		public readonly FtpLockout Lockout;
		internal readonly Ingestor Ingestor;
		/// <summary>Staging files being archived by a session right now (housekeeping leaves them alone).</summary>
		internal readonly ConcurrentDictionary<string, byte> Archiving = new ConcurrentDictionary<string, byte>(StringComparer.Ordinal);
		/// <summary>Staging images at least this old that are still there were not archived (see <see cref="RecoverStagedImagesAsync"/>).</summary>
		private static readonly TimeSpan StagedImageAge = TimeSpan.FromMinutes(2);
		private int recovering;
		private readonly ICertificateSelector certificates;
		private readonly object sync = new object();
		private readonly ConcurrentDictionary<long, FtpSession> sessions = new ConcurrentDictionary<long, FtpSession>();
		private readonly ConcurrentDictionary<string, FtpUserArea> areas = new ConcurrentDictionary<string, FtpUserArea>(StringComparer.Ordinal);
		private readonly ConcurrentDictionary<string, UserStats> userStats = new ConcurrentDictionary<string, UserStats>(StringComparer.OrdinalIgnoreCase);
		private readonly ConcurrentDictionary<string, DateTime> refusalLogged = new ConcurrentDictionary<string, DateTime>(StringComparer.Ordinal);
		private List<Socket> controlListeners = new List<Socket>();
		private CancellationTokenSource runCts;
		private string networkKey;
		private long nextSessionId;
		private Timer housekeeping;
		private readonly DateTime startedUtc = DateTime.UtcNow;
		private IReadOnlyList<FtpUserSettings> lastUsers = new List<FtpUserSettings>();

		/// <summary>Passive data ports (null while stopped).</summary>
		internal PassivePortPool Passive { get; private set; }
		/// <summary>Where the listeners are bound, for display.</summary>
		public List<string> Endpoints { get; private set; } = new List<string>();
		/// <summary>Problems starting the listeners, for display.</summary>
		public List<string> Errors { get; private set; } = new List<string>();

		public long TotalConnections, TotalLogins, TotalFailedLogins, TotalUploads, TotalUploadBytes, TotalRejected, TotalRefused;

		/// <summary>Root folder of the per-account staging areas.</summary>
		public static string StagingRoot => Path.Combine(AppPaths.DataDir, "FtpStaging");

		public FtpServer(Ingestor ingestor, ICertificateSelector certificates)
		{
			Ingestor = ingestor;
			this.certificates = certificates;
			Log = FtpLog.CreateDefault();
			Lockout = new FtpLockout(Path.Combine(AppPaths.DataDir, "ftp-bans.json"), () => SettingsStore.Current.Settings.Ftp.Lockout);
			Lockout.Banned += b => Log.Write(0, null, b.LastUser, "BLOCKED " + b.Key + " until " + b.UntilUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss") + ": " + b.Reason);
		}

		/// <summary>Starts (if enabled) according to the current settings, and starts housekeeping.</summary>
		public void Start()
		{
			ApplySettings(SettingsStore.Current);
			housekeeping = new Timer(_ => Housekeeping(), null, TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(2));
		}

		/// <summary>Stops listening, closes every session, and flushes the log.</summary>
		public void Stop()
		{
			housekeeping?.Dispose();
			lock (sync)
			{
				StopListeningLocked();
				networkKey = null;
			}
			Log.Stop();
		}

		/// <summary>Applies changed settings: restarts listeners if network settings changed, and ends sessions of accounts that were removed, disabled or restricted.</summary>
		public void ApplySettings(RuntimeConfig rc)
		{
			FtpSettings f = rc.Settings.Ftp;
			string key = JsonSerializer.Serialize(new { f.Enabled, f.Port, f.BindAddresses, f.PassivePortFirst, f.PassivePortLast });
			lock (sync)
			{
				if (key != networkKey)
				{
					StopListeningLocked();
					networkKey = key;
					if (f.Enabled)
						StartListeningLocked(f);
					else
						Log.Write(0, null, null, "FTP server is disabled.");
				}
				foreach (FtpUserSettings old in lastUsers)
				{
					FtpUserSettings now = f.Users.FirstOrDefault(u => u.Username.Equals(old.Username, StringComparison.OrdinalIgnoreCase));
					if (now == null || now.PasswordHash != old.PasswordHash)
						FtpAuth.Forget(old.Username);
				}
				foreach (FtpSession s in sessions.Values)
				{
					string why = s.CheckAccountStillValid(f, lastUsers);
					if (why != null)
					{
						Log.Write(s.Id, s.Remote, s.Username, "Disconnecting: " + why);
						s.Abort();
					}
				}
				lastUsers = f.Users.Select(u => new FtpUserSettings() { Username = u.Username, PasswordHash = u.PasswordHash }).ToList();
			}
		}

		private void StartListeningLocked(FtpSettings f)
		{
			runCts = new CancellationTokenSource();
			List<IPAddress> binds = f.BindAddresses.Select(IPAddress.Parse).ToList();
			List<string> errors = new List<string>();
			List<string> endpoints = new List<string>();
			controlListeners = OpenListeners(binds, f.Port, 128, out string err);
			if (err != null)
				errors.Add(err);
			foreach (Socket l in controlListeners)
			{
				endpoints.Add(l.LocalEndPoint.ToString());
				_ = AcceptLoop(l, runCts.Token);
			}
			Passive = new PassivePortPool(f.PassivePortFirst, f.PassivePortLast, binds, (ip, msg) => LogRateLimited("data:" + ip, ip, msg));
			errors.AddRange(Passive.Errors);
			Endpoints = endpoints;
			Errors = errors;
			string summary = controlListeners.Count > 0
				? "FTP server listening on port " + f.Port + " (" + string.Join(", ", endpoints) + "), passive ports " + f.PassivePortFirst + "-" + f.PassivePortLast + ", TLS " + f.TlsMode + "."
				: "FTP server could not listen on port " + f.Port + ".";
			Log.Write(0, null, null, summary);
			Logger.Info(summary);
			foreach (string e in errors)
			{
				Log.Write(0, null, null, "Error: " + e);
				Logger.Info("FTP: " + e);
			}
		}

		private void StopListeningLocked()
		{
			runCts?.Cancel();
			foreach (Socket l in controlListeners)
				CloseQuietly(l);
			controlListeners = new List<Socket>();
			Passive?.Stop();
			Passive = null;
			foreach (FtpSession s in sessions.Values)
				s.Abort();
			Endpoints = new List<string>();
			Errors = new List<string>();
		}

		/// <summary>
		/// Opens listening sockets on a port: on each given address, or on all interfaces (dual-stack where IPv6 is available).
		/// Sets <paramref name="error"/> if any address could not be used.
		/// </summary>
		internal static List<Socket> OpenListeners(IReadOnlyList<IPAddress> addresses, int port, int backlog, out string error)
		{
			error = null;
			List<Socket> result = new List<Socket>();
			if (addresses.Count == 0)
			{
				Socket s = null;
				try
				{
					if (Socket.OSSupportsIPv6)
					{
						s = new Socket(AddressFamily.InterNetworkV6, SocketType.Stream, ProtocolType.Tcp) { DualMode = true };
						s.Bind(new IPEndPoint(IPAddress.IPv6Any, port));
					}
					else
					{
						s = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
						s.Bind(new IPEndPoint(IPAddress.Any, port));
					}
					s.Listen(backlog);
					result.Add(s);
				}
				catch (Exception ex)
				{
					CloseQuietly(s);
					error = "Port " + port + ": " + ex.Message;
				}
				return result;
			}
			foreach (IPAddress a in addresses)
			{
				Socket s = null;
				try
				{
					s = new Socket(a.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
					if (a.AddressFamily == AddressFamily.InterNetworkV6)
						s.DualMode = false;
					s.Bind(new IPEndPoint(a, port));
					s.Listen(backlog);
					result.Add(s);
				}
				catch (Exception ex)
				{
					CloseQuietly(s);
					error = (error == null ? "" : error + "; ") + a + " port " + port + ": " + ex.Message;
				}
			}
			return result;
		}

		internal static void CloseQuietly(Socket s)
		{
			if (s == null)
				return;
			try { s.Shutdown(SocketShutdown.Both); } catch { }
			try { s.Dispose(); } catch { }
		}

		private async Task AcceptLoop(Socket listener, CancellationToken ct)
		{
			while (!ct.IsCancellationRequested)
			{
				Socket s;
				try
				{
					s = await listener.AcceptAsync(ct).ConfigureAwait(false);
				}
				catch (OperationCanceledException)
				{
					return;
				}
				catch (ObjectDisposedException)
				{
					return;
				}
				catch (SocketException ex)
				{
					if (ct.IsCancellationRequested)
						return;
					Logger.Debug(ex, "FTP accept");
					await Task.Delay(100).ConfigureAwait(false);
					continue;
				}
				try
				{
					Admit(s, ct);
				}
				catch (Exception ex)
				{
					Logger.Debug(ex, "FTP connection setup");
					CloseQuietly(s);
				}
			}
		}

		private void Admit(Socket s, CancellationToken ct)
		{
			FtpSettings f = SettingsStore.Current.Settings.Ftp;
			IPAddress remote = IpRange.Normalize(((IPEndPoint)s.RemoteEndPoint).Address);
			Interlocked.Increment(ref TotalConnections);
			if (Lockout.IsBanned(remote, out FtpLockout.Ban ban))
			{
				Interlocked.Increment(ref TotalRefused);
				LogRateLimited("ban:" + ban.Key, remote, "Refused connection: address is blocked until " + ban.UntilUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss") + " (" + ban.Refused + " connections refused so far).");
				_ = RefuseAsync(s, "421 Too many failed logins from your address.  Try again later.");
				return;
			}
			string remoteKey = remote.ToString();
			int fromThisIp = sessions.Values.Count(x => x.RemoteKey == remoteKey);
			if (fromThisIp >= f.MaxConnectionsPerIp)
			{
				Interlocked.Increment(ref TotalRefused);
				LogRateLimited("perip:" + remoteKey, remote, "Refused connection: already " + fromThisIp + " connections from this address (limit " + f.MaxConnectionsPerIp + ").");
				_ = RefuseAsync(s, "421 Too many connections from your address.");
				return;
			}
			if (sessions.Count >= f.MaxConnections)
			{
				Interlocked.Increment(ref TotalRefused);
				LogRateLimited("total", remote, "Refused connection: the server is at its connection limit (" + f.MaxConnections + ").");
				_ = RefuseAsync(s, "421 Too many connections.  Try again later.");
				return;
			}
			long id = Interlocked.Increment(ref nextSessionId);
			FtpSession session = new FtpSession(this, id, s, remote);
			sessions[id] = session;
			_ = RunSessionAsync(session, ct);
		}

		private async Task RunSessionAsync(FtpSession session, CancellationToken ct)
		{
			try
			{
				await session.RunAsync(ct).ConfigureAwait(false);
			}
			catch (Exception ex)
			{
				Logger.Debug(ex, "FTP session");
			}
			finally
			{
				sessions.TryRemove(session.Id, out _);
			}
		}

		private static async Task RefuseAsync(Socket s, string reply)
		{
			try
			{
				using (CancellationTokenSource timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
					await s.SendAsync(System.Text.Encoding.ASCII.GetBytes(reply + "\r\n"), SocketFlags.None, timeout.Token).ConfigureAwait(false);
			}
			catch { }
			CloseQuietly(s);
		}

		/// <summary>Logs a message at most once a minute per key, so floods cannot fill the log with identical lines.</summary>
		internal void LogRateLimited(string key, IPAddress ip, string message)
		{
			DateTime now = DateTime.UtcNow;
			if (refusalLogged.TryGetValue(key, out DateTime last) && now - last < TimeSpan.FromMinutes(1))
				return;
			if (refusalLogged.Count > 10_000)
				refusalLogged.Clear();
			refusalLogged[key] = now;
			Log.Write(0, ip, null, message);
		}

		/// <summary>The staging area of an account (shared by its sessions).</summary>
		internal FtpUserArea GetArea(string username)
		{
			string name = username.ToLowerInvariant();
			return areas.GetOrAdd(name, n => new FtpUserArea(Path.Combine(StagingRoot, n)));
		}

		/// <summary>Statistics of an account.</summary>
		internal UserStats GetUserStats(string username) => userStats.GetOrAdd(username, _ => new UserStats());

		/// <summary>The certificate for AUTH TLS, or null if none is available.</summary>
		internal async Task<X509Certificate> GetCertificateAsync()
		{
			try
			{
				return await certificates.GetCertificate(null, null).ConfigureAwait(false);
			}
			catch (Exception ex)
			{
				Logger.Debug(ex, "FTP TLS certificate");
				return null;
			}
		}

		/// <summary>Replaces an imported legacy password hash with PBKDF2 after a successful login.</summary>
		internal void UpgradeLegacyHash(string username, string password)
		{
			_ = Task.Run(() =>
			{
				try
				{
					string hash = PasswordHasher.Hash(password);
					List<string> errors = SettingsStore.Update(s =>
					{
						FtpUserSettings u = s.Ftp.Users.FirstOrDefault(x => x.Username.Equals(username, StringComparison.OrdinalIgnoreCase));
						if (u == null || !FtpAuth.IsLegacy(u.PasswordHash))
							return "unchanged";
						u.PasswordHash = hash;
						return null;
					});
					if (errors == null)
						Log.Write(0, null, username, "The imported password hash was upgraded to PBKDF2.");
					else if (errors[0] != "unchanged")
						Log.Write(0, null, username, "Could not upgrade the imported password hash: " + string.Join(" ", errors));
				}
				catch (Exception ex)
				{
					Logger.Debug(ex, "Upgrading FTP password hash");
				}
			});
		}

		/// <summary>Ends a session.  Returns false if it does not exist.</summary>
		public bool Disconnect(long id)
		{
			if (!sessions.TryGetValue(id, out FtpSession s))
				return false;
			Log.Write(s.Id, s.Remote, s.Username, "Disconnected by the administrator.");
			s.Abort();
			return true;
		}

		private void Housekeeping()
		{
			try
			{
				Lockout.Prune();
				_ = RecoverStagedImagesAsync();
				RuntimeConfig rc = SettingsStore.Current;
				HashSet<string> active = new HashSet<string>(rc.Settings.Ftp.Users.Select(u => u.Username.ToLowerInvariant()), StringComparer.Ordinal);
				FtpUserArea.Cleanup(StagingRoot, active, DateTime.UtcNow);
				foreach (string gone in areas.Keys.Where(k => !active.Contains(k)).ToList())
					areas.TryRemove(gone, out _);
				Log.EnforceRetention();
			}
			catch (Exception ex)
			{
				Logger.Debug(ex, "FTP housekeeping");
			}
		}

		/// <summary>
		/// Archives (or queues) image files left in the accounts' staging areas: normally an image is archived and removed the
		/// moment its upload finishes, so one that is still there a while later was not, because archiving failed or the
		/// service stopped in between.  Each is removed once it is archived, queued, found to be a duplicate or rejected.
		/// </summary>
		internal async Task RecoverStagedImagesAsync(CancellationToken ct = default)
		{
			if (Interlocked.Exchange(ref recovering, 1) == 1)
				return;
			try
			{
				RuntimeConfig rc = SettingsStore.Current;
				EnumerationOptions opts = new EnumerationOptions() { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = true };
				foreach (FtpUserSettings u in rc.Settings.Ftp.Users)
				{
					CameraRuntime cam = rc.GetCamera(u.CameraId);
					string root = Path.Combine(StagingRoot, u.Username.ToLowerInvariant());
					if (cam == null || !Directory.Exists(root))
						continue;
					foreach (FileInfo f in new DirectoryInfo(root).EnumerateFiles("*", opts).ToList())
					{
						if (ct.IsCancellationRequested)
							return;
						if (f.Name.StartsWith(FtpUserArea.PartialPrefix, StringComparison.Ordinal)
							|| !(f.Extension.Equals(".jpg", StringComparison.OrdinalIgnoreCase) || f.Extension.Equals(".jpeg", StringComparison.OrdinalIgnoreCase))
							|| DateTime.UtcNow - f.LastWriteTimeUtc < StagedImageAge || !Archiving.TryAdd(f.FullName, 0))
							continue;
						try
						{
							byte[] data = await File.ReadAllBytesAsync(f.FullName, ct).ConfigureAwait(false);
							(Ingestor.UploadOutcome outcome, string key, string reason) r = await Ingestor.IngestUploadAsync(cam, f.Name, data, f.CreationTimeUtc, f.LastWriteTimeUtc, ct).ConfigureAwait(false);
							f.Delete();
							Log.Write(0, null, u.Username, "Staged image " + FtpLog.Clean(f.Name) + " that was not archived earlier: "
								+ (r.outcome == Ingestor.UploadOutcome.Rejected ? "rejected (" + r.reason + ")" : r.outcome.ToString().ToLowerInvariant() + " as " + cam.Id + " " + r.key) + ".");
						}
						catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
						{
							Logger.Debug(ex, "Archiving staged image " + f.FullName);
						}
						finally
						{
							Archiving.TryRemove(f.FullName, out _);
						}
					}
				}
			}
			catch (Exception ex)
			{
				Logger.Debug(ex, "Archiving staged images");
			}
			finally
			{
				Interlocked.Exchange(ref recovering, 0);
			}
		}

		/// <summary>State for the admin console.</summary>
		public object GetStatus()
		{
			RuntimeConfig rc = SettingsStore.Current;
			FtpSettings f = rc.Settings.Ftp;
			DateTime now = DateTime.UtcNow;
			return new
			{
				enabled = f.Enabled,
				running = controlListeners.Count > 0,
				endpoints = Endpoints,
				errors = Errors,
				startedTime = ToMs(startedUtc),
				passiveReservations = Passive?.ActiveCount ?? 0,
				totals = new { connections = TotalConnections, logins = TotalLogins, failedLogins = TotalFailedLogins, uploads = TotalUploads, uploadBytes = TotalUploadBytes, rejected = TotalRejected, refused = TotalRefused },
				sessions = sessions.Values.OrderBy(s => s.Id).Select(s => s.Describe()).ToList(),
				users = f.Users.Select(u =>
				{
					UserStats st = GetUserStats(u.Username);
					return new
					{
						username = u.Username,
						logins = st.Logins,
						failedLogins = st.FailedLogins,
						uploads = st.Uploads,
						uploadBytes = st.UploadBytes,
						rejected = st.Rejected,
						lastLoginTime = ToMs(st.LastLoginUtc),
						lastLoginIp = st.LastLoginIp,
						lastUploadTime = ToMs(st.LastUploadUtc),
						lastUploadName = st.LastUploadName,
						lastFailureTime = ToMs(st.LastFailureUtc),
						lastFailureIp = st.LastFailureIp,
						connected = sessions.Values.Count(s => s.Username != null && s.Username.Equals(u.Username, StringComparison.OrdinalIgnoreCase)),
					};
				}).ToList(),
				bans = Lockout.GetBans().Select(b => new { key = b.Key, startTime = ToMs(b.StartUtc), untilTime = ToMs(b.UntilUtc), b.Failures, b.LastUser, b.Reason, b.Manual, b.Refused }).ToList(),
				recentFailures = Lockout.GetRecentFailures(50).Select(x => new { x.key, x.failures, x.lastUser, lastFailureTime = ToMs(x.lastFailureUtc), x.banCount }).ToList(),
			};
		}

		internal static long? ToMs(DateTime? utc) => utc == null ? null : (long)(utc.Value - DateTime.UnixEpoch).TotalMilliseconds;
	}
}
