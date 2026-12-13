using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using BPUtil;
using Timelapse.Config;
using Timelapse.Ingest;
using Timelapse.Security;

namespace Timelapse.Ftp
{
	/// <summary>
	/// <para>One FTP control connection.  Commands are processed one at a time; a transfer completes before the next command is read.</para>
	/// <para>Supported: USER PASS AUTH PBSZ PROT FEAT OPTS SYST NOOP HELP CLNT STAT QUIT PWD CWD CDUP MKD RMD DELE RNFR RNTO
	/// TYPE MODE STRU PASV EPSV STOR LIST NLST MLSD MLST SIZE MDTM REST(0) ALLO ABOR, plus the X* aliases.  Everything else,
	/// including active mode (PORT/EPRT), downloads (RETR), appends and SITE commands, is refused.</para>
	/// </summary>
	internal sealed class FtpSession
	{
		private const int MaxLineBytes = 2048;
		private const int MaxCommandsBeforeLogin = 30;
		private const int MaxFailedLoginsPerConnection = 3;
		private static readonly TimeSpan LoginDeadline = TimeSpan.FromSeconds(60);
		private static readonly TimeSpan DataConnectTimeout = TimeSpan.FromSeconds(20);
		private static readonly TimeSpan TlsHandshakeTimeout = TimeSpan.FromSeconds(15);
		private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, false);

		public readonly long Id;
		public readonly IPAddress Remote;
		public readonly string RemoteKey;
		private readonly FtpServer server;
		private readonly Socket socket;
		private readonly IPAddress local;
		private readonly CancellationTokenSource cts = new CancellationTokenSource();
		private readonly DateTime connectedUtc = DateTime.UtcNow;
		private Stream stream;
		private readonly byte[] buf = new byte[MaxLineBytes * 2];
		private int bufStart, bufEnd;

		private FtpUserSettings account;
		private FtpUserArea area;
		private string pendingUser;
		private string cwd = "/";
		private bool tls;
		private bool protectData;
		private bool pbszDone;
		private bool epsvAll;
		private string renameFrom;
		private PassivePortPool.Reservation reservation;
		private int failedLogins;
		private int commandsBeforeLogin;
		private bool closing;

		private volatile string lastCommand;
		private volatile string transferName;
		private long transferBytes;
		private DateTime lastActivityUtc = DateTime.UtcNow;

		/// <summary>Logged-in user name, or null.</summary>
		public string Username => account?.Username;

		public FtpSession(FtpServer server, long id, Socket socket, IPAddress remote)
		{
			this.server = server;
			Id = id;
			this.socket = socket;
			Remote = remote;
			RemoteKey = remote.ToString();
			local = IpRange.Normalize(((IPEndPoint)socket.LocalEndPoint).Address);
			socket.NoDelay = true;
			stream = new NetworkStream(socket, ownsSocket: false);
		}

		private static FtpSettings F => SettingsStore.Current.Settings.Ftp;

		private void Log(string message) => server.Log.Write(Id, Remote, account?.Username ?? pendingUser, message);

		/// <summary>Closes the connection (from another thread).</summary>
		public void Abort()
		{
			closing = true;
			try { cts.Cancel(); } catch { }
			FtpServer.CloseQuietly(socket);
		}

		/// <summary>For the admin console.</summary>
		public object Describe()
		{
			return new
			{
				id = Id,
				ip = RemoteKey,
				user = account?.Username,
				tls,
				connectedTime = FtpServer.ToMs(connectedUtc),
				lastActivityTime = FtpServer.ToMs(lastActivityUtc),
				lastCommand,
				transfer = transferName,
				transferBytes = Interlocked.Read(ref transferBytes),
			};
		}

		/// <summary>Returns a reason if the logged-in account may no longer use this session, else null.</summary>
		public string CheckAccountStillValid(FtpSettings f, IReadOnlyList<FtpUserSettings> previous)
		{
			FtpUserSettings a = account;
			if (a == null)
				return f.Enabled ? null : "the FTP server was disabled";
			FtpUserSettings now = f.Users.FirstOrDefault(u => u.Username.Equals(a.Username, StringComparison.OrdinalIgnoreCase));
			if (now == null)
				return "the account was deleted";
			if (!now.Enabled)
				return "the account was disabled";
			if (!now.CameraId.Equals(a.CameraId, StringComparison.Ordinal))
				return "the account's camera was changed";
			if ((now.RequireTls || f.TlsMode == FtpTlsMode.Required) && !tls)
				return "the account now requires TLS";
			if (now.AllowedIpRanges.Count > 0 && !IpAllowList.Parse(now.AllowedIpRanges).Contains(Remote))
				return "the account is no longer allowed from this address";
			if (now.PasswordHash != a.PasswordHash && !FtpAuth.IsLegacy(a.PasswordHash))
				return "the account's password was changed";
			account = now;
			return null;
		}

		#region Connection loop
		public async Task RunAsync(CancellationToken serverToken)
		{
			using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(serverToken, cts.Token);
			CancellationToken ct = linked.Token;
			Log("Connected (local " + local + ":" + ((IPEndPoint)socket.LocalEndPoint).Port + ").");
			try
			{
				await ReplyAsync("220 Timelapse FTP server ready.", ct).ConfigureAwait(false);
				while (!closing && !ct.IsCancellationRequested)
				{
					TimeSpan timeout = account == null ? (connectedUtc + LoginDeadline - DateTime.UtcNow) : TimeSpan.FromSeconds(F.IdleTimeoutSeconds);
					if (timeout <= TimeSpan.Zero)
					{
						await TimeoutAsync(ct).ConfigureAwait(false);
						break;
					}
					string line;
					try
					{
						line = await ReadLineAsync(timeout, ct).ConfigureAwait(false);
					}
					catch (TimeoutException)
					{
						await TimeoutAsync(ct).ConfigureAwait(false);
						break;
					}
					if (line == null)
						break;
					lastActivityUtc = DateTime.UtcNow;
					await HandleAsync(line, ct).ConfigureAwait(false);
				}
			}
			catch (Exception ex) when (ex is IOException || ex is SocketException || ex is OperationCanceledException || ex is ObjectDisposedException || ex is AuthenticationException)
			{
				// Connection dropped or closed.
			}
			catch (LineTooLongException)
			{
				Log("Closing: command line longer than " + MaxLineBytes + " bytes.");
				await TryReplyAsync("500 Command line too long.").ConfigureAwait(false);
			}
			finally
			{
				ReleaseReservation();
				try { stream.Dispose(); } catch { }
				FtpServer.CloseQuietly(socket);
				Log("Disconnected after " + Math.Round((DateTime.UtcNow - connectedUtc).TotalSeconds) + " s.");
			}
		}

		private async Task TimeoutAsync(CancellationToken ct)
		{
			Log(account == null ? "Closing: did not log in in time." : "Closing: idle timeout.");
			await TryReplyAsync("421 Timeout.").ConfigureAwait(false);
		}

		private sealed class LineTooLongException : Exception { }

		/// <summary>Reads one command line (CRLF or LF terminated).  Returns null at end of stream.  Telnet IAC sequences are removed.</summary>
		private async Task<string> ReadLineAsync(TimeSpan timeout, CancellationToken ct)
		{
			using CancellationTokenSource tcs = CancellationTokenSource.CreateLinkedTokenSource(ct);
			tcs.CancelAfter(timeout);
			while (true)
			{
				int nl = Array.IndexOf(buf, (byte)'\n', bufStart, bufEnd - bufStart);
				if (nl >= 0)
				{
					int end = nl;
					if (end > bufStart && buf[end - 1] == '\r')
						end--;
					string line = Decode(buf, bufStart, end - bufStart);
					bufStart = nl + 1;
					return line;
				}
				if (bufEnd - bufStart >= MaxLineBytes)
					throw new LineTooLongException();
				if (bufStart > 0)
				{
					Buffer.BlockCopy(buf, bufStart, buf, 0, bufEnd - bufStart);
					bufEnd -= bufStart;
					bufStart = 0;
				}
				int n;
				try
				{
					n = await stream.ReadAsync(buf.AsMemory(bufEnd, buf.Length - bufEnd), tcs.Token).ConfigureAwait(false);
				}
				catch (OperationCanceledException) when (!ct.IsCancellationRequested)
				{
					throw new TimeoutException();
				}
				if (n == 0)
					return null;
				bufEnd += n;
			}
		}

		private static string Decode(byte[] b, int offset, int count)
		{
			// Strip Telnet IAC command sequences (0xFF xx); valid UTF-8 never contains 0xFF.
			if (Array.IndexOf(b, (byte)0xFF, offset, count) < 0)
				return Utf8.GetString(b, offset, count);
			List<byte> clean = new List<byte>(count);
			for (int i = offset; i < offset + count; i++)
			{
				if (b[i] == 0xFF)
				{
					i++;
					continue;
				}
				clean.Add(b[i]);
			}
			return Utf8.GetString(clean.ToArray());
		}

		private async Task ReplyAsync(string reply, CancellationToken ct)
		{
			if (F.LogCommands)
				Log("< " + FtpLog.Clean(reply.Replace("\r\n", " | "), 500));
			byte[] data = Utf8.GetBytes(reply + "\r\n");
			using CancellationTokenSource tcs = CancellationTokenSource.CreateLinkedTokenSource(ct);
			tcs.CancelAfter(TimeSpan.FromSeconds(Math.Max(30, F.IdleTimeoutSeconds)));
			await stream.WriteAsync(data, tcs.Token).ConfigureAwait(false);
			await stream.FlushAsync(tcs.Token).ConfigureAwait(false);
		}

		private async Task TryReplyAsync(string reply)
		{
			try
			{
				using CancellationTokenSource t = new CancellationTokenSource(TimeSpan.FromSeconds(5));
				byte[] data = Utf8.GetBytes(reply + "\r\n");
				await stream.WriteAsync(data, t.Token).ConfigureAwait(false);
				await stream.FlushAsync(t.Token).ConfigureAwait(false);
			}
			catch { }
		}
		#endregion

		#region Dispatch
		private async Task HandleAsync(string line, CancellationToken ct)
		{
			int sp = line.IndexOf(' ');
			string verb = (sp < 0 ? line : line.Substring(0, sp)).Trim().ToUpperInvariant();
			string arg = sp < 0 ? "" : line.Substring(sp + 1);
			if (verb.Length > 8)
				verb = verb.Substring(0, 8);
			string shown = verb == "PASS" ? "PASS ****" : FtpLog.Clean(line, 300);
			lastCommand = shown;
			if (F.LogCommands)
				Log("> " + shown);

			if (account == null)
			{
				if (++commandsBeforeLogin > MaxCommandsBeforeLogin)
				{
					Log("Closing: too many commands without logging in.");
					await ReplyAsync("421 Too many commands without logging in.", ct).ConfigureAwait(false);
					closing = true;
					return;
				}
				switch (verb)
				{
					case "USER": await UserAsync(arg.Trim(), ct).ConfigureAwait(false); return;
					case "PASS": await PassAsync(arg, ct).ConfigureAwait(false); return;
					case "AUTH": await AuthAsync(arg.Trim(), ct).ConfigureAwait(false); return;
					case "PBSZ": await PbszAsync(arg.Trim(), ct).ConfigureAwait(false); return;
					case "PROT": await ProtAsync(arg.Trim(), ct).ConfigureAwait(false); return;
					case "FEAT": await FeatAsync(ct).ConfigureAwait(false); return;
					case "OPTS": await OptsAsync(arg.Trim(), ct).ConfigureAwait(false); return;
					case "SYST": await ReplyAsync("215 UNIX Type: L8", ct).ConfigureAwait(false); return;
					case "NOOP": await ReplyAsync("200 OK.", ct).ConfigureAwait(false); return;
					case "CLNT": await ReplyAsync("200 OK.", ct).ConfigureAwait(false); return;
					case "HELP": await HelpAsync(ct).ConfigureAwait(false); return;
					case "QUIT": await QuitAsync(ct).ConfigureAwait(false); return;
					case "PORT":
					case "EPRT":
					case "LPRT":
						await ReplyAsync("502 Active mode is not supported.  Use passive mode.", ct).ConfigureAwait(false);
						return;
					default:
						await ReplyAsync("530 Please log in with USER and PASS.", ct).ConfigureAwait(false);
						return;
				}
			}

			switch (verb)
			{
				case "USER": await ReplyAsync("503 Already logged in.", ct).ConfigureAwait(false); break;
				case "PASS": await ReplyAsync("503 Already logged in.", ct).ConfigureAwait(false); break;
				case "AUTH": await ReplyAsync("503 AUTH must be sent before logging in.", ct).ConfigureAwait(false); break;
				case "PBSZ": await PbszAsync(arg.Trim(), ct).ConfigureAwait(false); break;
				case "PROT": await ProtAsync(arg.Trim(), ct).ConfigureAwait(false); break;
				case "FEAT": await FeatAsync(ct).ConfigureAwait(false); break;
				case "OPTS": await OptsAsync(arg.Trim(), ct).ConfigureAwait(false); break;
				case "SYST": await ReplyAsync("215 UNIX Type: L8", ct).ConfigureAwait(false); break;
				case "NOOP": await ReplyAsync("200 OK.", ct).ConfigureAwait(false); break;
				case "CLNT": await ReplyAsync("200 OK.", ct).ConfigureAwait(false); break;
				case "HELP": await HelpAsync(ct).ConfigureAwait(false); break;
				case "QUIT": await QuitAsync(ct).ConfigureAwait(false); break;
				case "STAT": await StatAsync(arg, ct).ConfigureAwait(false); break;
				case "PWD":
				case "XPWD": await ReplyAsync("257 " + Quote(cwd) + " is the current directory.", ct).ConfigureAwait(false); break;
				case "CWD":
				case "XCWD": await CwdAsync(arg, ct).ConfigureAwait(false); break;
				case "CDUP":
				case "XCUP": await CwdAsync("..", ct).ConfigureAwait(false); break;
				case "MKD":
				case "XMKD": await MkdAsync(arg, ct).ConfigureAwait(false); break;
				case "RMD":
				case "XRMD": await RmdAsync(arg, ct).ConfigureAwait(false); break;
				case "DELE": await DeleAsync(arg, ct).ConfigureAwait(false); break;
				case "RNFR": await RnfrAsync(arg, ct).ConfigureAwait(false); return; // Keeps renameFrom.
				case "RNTO": await RntoAsync(arg, ct).ConfigureAwait(false); break;
				case "TYPE": await TypeAsync(arg.Trim(), ct).ConfigureAwait(false); break;
				case "MODE": await ReplyAsync(arg.Trim().Equals("S", StringComparison.OrdinalIgnoreCase) ? "200 Mode set to S." : "504 Only stream mode is supported.", ct).ConfigureAwait(false); break;
				case "STRU": await ReplyAsync(arg.Trim().Equals("F", StringComparison.OrdinalIgnoreCase) ? "200 Structure set to F." : "504 Only file structure is supported.", ct).ConfigureAwait(false); break;
				case "PASV": await PasvAsync(ct).ConfigureAwait(false); break;
				case "EPSV": await EpsvAsync(arg.Trim(), ct).ConfigureAwait(false); break;
				case "PORT":
				case "EPRT":
				case "LPRT":
				case "LPSV":
					await ReplyAsync("502 Active mode is not supported.  Use passive mode.", ct).ConfigureAwait(false); break;
				case "STOR": await StorAsync(arg, ct).ConfigureAwait(false); break;
				case "LIST": await ListAsync(arg, ListKind.List, ct).ConfigureAwait(false); break;
				case "NLST": await ListAsync(arg, ListKind.Names, ct).ConfigureAwait(false); break;
				case "MLSD": await ListAsync(arg, ListKind.Machine, ct).ConfigureAwait(false); break;
				case "MLST": await MlstAsync(arg, ct).ConfigureAwait(false); break;
				case "SIZE": await SizeAsync(arg, ct).ConfigureAwait(false); break;
				case "MDTM": await MdtmAsync(arg, ct).ConfigureAwait(false); break;
				case "REST": await ReplyAsync(arg.Trim() == "0" ? "350 Restarting at 0." : "504 Resuming transfers is not supported.", ct).ConfigureAwait(false); break;
				case "ALLO": await ReplyAsync("202 No storage allocation necessary.", ct).ConfigureAwait(false); break;
				case "ABOR": await ReplyAsync("226 No transfer to abort.", ct).ConfigureAwait(false); break;
				case "RETR": await ReplyAsync("550 Downloading is not permitted.", ct).ConfigureAwait(false); break;
				case "APPE":
				case "STOU":
					await ReplyAsync("502 Not supported.  Use STOR.", ct).ConfigureAwait(false); break;
				default:
					await ReplyAsync("502 Command not implemented.", ct).ConfigureAwait(false); break;
			}
			renameFrom = null; // RNTO must immediately follow RNFR.
		}

		private static string Quote(string path) => "\"" + path.Replace("\"", "\"\"") + "\"";
		#endregion

		#region Login and TLS
		private async Task UserAsync(string name, CancellationToken ct)
		{
			pendingUser = name.Length > 64 ? name.Substring(0, 64) : name;
			FtpSettings f = F;
			if (f.TlsMode == FtpTlsMode.Required && !tls)
			{
				Log("Refused USER: this server requires TLS.");
				await ReplyAsync("530 This server requires TLS.  Use AUTH TLS before logging in.", ct).ConfigureAwait(false);
				pendingUser = null;
				return;
			}
			FtpUserSettings u = f.Users.FirstOrDefault(x => x.Username.Equals(pendingUser, StringComparison.OrdinalIgnoreCase));
			if (u != null && u.RequireTls && !tls)
			{
				// Refusing before the password is sent keeps it off the wire.
				Log("Refused USER: this account requires TLS.");
				await ReplyAsync("530 This account requires TLS.  Use AUTH TLS before logging in.", ct).ConfigureAwait(false);
				pendingUser = null;
				return;
			}
			await ReplyAsync("331 Password required.", ct).ConfigureAwait(false);
		}

		private async Task PassAsync(string password, CancellationToken ct)
		{
			if (pendingUser == null)
			{
				await ReplyAsync("503 Send USER first.", ct).ConfigureAwait(false);
				return;
			}
			string user = pendingUser;
			pendingUser = null;
			RuntimeConfig rc = SettingsStore.Current;
			FtpSettings f = rc.Settings.Ftp;
			FtpUserSettings u = f.Users.FirstOrDefault(x => x.Username.Equals(user, StringComparison.OrdinalIgnoreCase));
			// Always do the (slow) check, even for unknown users, so timing does not reveal which accounts exist.
			FtpAuth.Result r = await FtpAuth.VerifyAsync(u?.Username ?? user, password, u?.PasswordHash, ct).ConfigureAwait(false);
			string failure = null;
			if (u == null)
				failure = "unknown user";
			else if (!r.Ok)
				failure = "wrong password";
			else if (!u.Enabled)
				failure = "account disabled";
			else if (u.AllowedIpRanges.Count > 0 && !IpAllowList.Parse(u.AllowedIpRanges).Contains(Remote))
				failure = "address not allowed for this account";
			else if (rc.GetCamera(u.CameraId) == null)
				failure = "the account's camera does not exist";
			else if ((u.RequireTls || f.TlsMode == FtpTlsMode.Required) && !tls)
				failure = "TLS required";

			if (failure != null)
			{
				failedLogins++;
				Interlocked.Increment(ref server.TotalFailedLogins);
				if (u != null)
				{
					FtpServer.UserStats st = server.GetUserStats(u.Username);
					Interlocked.Increment(ref st.FailedLogins);
					st.LastFailureUtc = DateTime.UtcNow;
					st.LastFailureIp = RemoteKey;
				}
				server.Log.Write(Id, Remote, user, "LOGIN FAILED for \"" + FtpLog.Clean(user, 64) + "\": " + failure + ".");
				FtpLockout.Ban ban = server.Lockout.RecordFailure(Remote, FtpLog.Clean(user, 64), failure);
				// Slow down guessing on this connection.
				await Task.Delay(TimeSpan.FromSeconds(1), ct).ConfigureAwait(false);
				if (ban != null)
				{
					await ReplyAsync("421 Too many failed logins from your address.  Try again later.", ct).ConfigureAwait(false);
					closing = true;
				}
				else if (failedLogins >= MaxFailedLoginsPerConnection)
				{
					await ReplyAsync("421 Too many failed logins.", ct).ConfigureAwait(false);
					closing = true;
				}
				else
					await ReplyAsync("530 Login incorrect.", ct).ConfigureAwait(false);
				return;
			}

			server.Lockout.RecordSuccess(Remote);
			account = u;
			area = server.GetArea(u.Username);
			try
			{
				area.EnsureRoot();
			}
			catch (Exception ex)
			{
				Log("Cannot create the upload area: " + ex.Message);
				account = null;
				await ReplyAsync("421 Server storage is unavailable.", ct).ConfigureAwait(false);
				closing = true;
				return;
			}
			cwd = "/";
			Interlocked.Increment(ref server.TotalLogins);
			FtpServer.UserStats stats = server.GetUserStats(u.Username);
			Interlocked.Increment(ref stats.Logins);
			stats.LastLoginUtc = DateTime.UtcNow;
			stats.LastLoginIp = RemoteKey;
			server.Log.Write(Id, Remote, u.Username, "LOGIN OK" + (tls ? " (TLS)" : " (no TLS)") + ", camera " + u.CameraId + ".");
			if (r.NeedsUpgrade)
				server.UpgradeLegacyHash(u.Username, password);
			await ReplyAsync("230 Login successful.", ct).ConfigureAwait(false);
		}

		private async Task AuthAsync(string mech, CancellationToken ct)
		{
			if (tls)
			{
				await ReplyAsync("503 TLS is already active.", ct).ConfigureAwait(false);
				return;
			}
			if (!mech.Equals("TLS", StringComparison.OrdinalIgnoreCase) && !mech.Equals("SSL", StringComparison.OrdinalIgnoreCase) && !mech.Equals("TLS-C", StringComparison.OrdinalIgnoreCase))
			{
				await ReplyAsync("504 Only AUTH TLS is supported.", ct).ConfigureAwait(false);
				return;
			}
			if (F.TlsMode == FtpTlsMode.Disabled)
			{
				await ReplyAsync("502 TLS is not enabled on this server.", ct).ConfigureAwait(false);
				return;
			}
			X509Certificate cert = await server.GetCertificateAsync().ConfigureAwait(false);
			if (cert == null)
			{
				Log("AUTH TLS refused: no certificate is available.");
				await ReplyAsync("431 TLS is unavailable.", ct).ConfigureAwait(false);
				return;
			}
			await ReplyAsync("234 Proceed with TLS negotiation.", ct).ConfigureAwait(false);
			if (bufEnd > bufStart)
			{
				// Bytes sent after AUTH but before the handshake would be treated as if they came over TLS (command injection).
				Log("Closing: data was sent after AUTH TLS before the TLS handshake.");
				closing = true;
				return;
			}
			SslStream ssl = new SslStream(stream, leaveInnerStreamOpen: false);
			using (CancellationTokenSource t = CancellationTokenSource.CreateLinkedTokenSource(ct))
			{
				t.CancelAfter(TlsHandshakeTimeout);
				try
				{
					await ssl.AuthenticateAsServerAsync(ServerOptions(cert), t.Token).ConfigureAwait(false);
				}
				catch (Exception ex) when (ex is AuthenticationException || ex is IOException || ex is OperationCanceledException)
				{
					Log("TLS handshake failed: " + FtpLog.Clean(ex.Message, 200));
					closing = true;
					return;
				}
			}
			stream = ssl;
			tls = true;
			Log("TLS established (" + ssl.SslProtocol + ", " + ssl.NegotiatedCipherSuite + ").");
		}

		private static SslServerAuthenticationOptions ServerOptions(X509Certificate cert)
		{
			return new SslServerAuthenticationOptions()
			{
				ServerCertificate = cert,
				ClientCertificateRequired = false,
				EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
				CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
			};
		}

		private async Task PbszAsync(string arg, CancellationToken ct)
		{
			if (!tls)
			{
				await ReplyAsync("503 PBSZ requires AUTH TLS first.", ct).ConfigureAwait(false);
				return;
			}
			pbszDone = true;
			await ReplyAsync("200 PBSZ=0", ct).ConfigureAwait(false);
		}

		private async Task ProtAsync(string arg, CancellationToken ct)
		{
			if (!tls)
			{
				await ReplyAsync("503 PROT requires AUTH TLS first.", ct).ConfigureAwait(false);
				return;
			}
			if (!pbszDone)
			{
				await ReplyAsync("503 Send PBSZ first.", ct).ConfigureAwait(false);
				return;
			}
			if (arg.Equals("P", StringComparison.OrdinalIgnoreCase))
			{
				protectData = true;
				await ReplyAsync("200 Data connections will be encrypted.", ct).ConfigureAwait(false);
			}
			else if (arg.Equals("C", StringComparison.OrdinalIgnoreCase))
			{
				protectData = false;
				await ReplyAsync("200 Data connections will not be encrypted.", ct).ConfigureAwait(false);
			}
			else
				await ReplyAsync("536 Only PROT P and PROT C are supported.", ct).ConfigureAwait(false);
		}
		#endregion

		#region Informational
		private async Task FeatAsync(CancellationToken ct)
		{
			StringBuilder sb = new StringBuilder("211-Features:\r\n");
			if (F.TlsMode != FtpTlsMode.Disabled)
				sb.Append(" AUTH TLS\r\n PBSZ\r\n PROT\r\n");
			sb.Append(" UTF8\r\n EPSV\r\n PASV\r\n SIZE\r\n MDTM\r\n MLST type*;size*;modify*;\r\n211 End");
			await ReplyAsync(sb.ToString(), ct).ConfigureAwait(false);
		}

		private async Task OptsAsync(string arg, CancellationToken ct)
		{
			string[] parts = arg.Split(' ', 2);
			string opt = parts[0].ToUpperInvariant();
			if (opt == "UTF8" || opt == "UTF-8")
				await ReplyAsync("200 UTF-8 is always on.", ct).ConfigureAwait(false);
			else if (opt == "MLST")
				await ReplyAsync("200 MLST OPTS type;size;modify;", ct).ConfigureAwait(false);
			else
				await ReplyAsync("501 Option not supported.", ct).ConfigureAwait(false);
		}

		private Task HelpAsync(CancellationToken ct)
		{
			return ReplyAsync("214-Supported commands:\r\n USER PASS AUTH PBSZ PROT FEAT OPTS SYST NOOP STAT QUIT PWD CWD CDUP MKD RMD DELE\r\n RNFR RNTO TYPE MODE STRU PASV EPSV STOR LIST NLST MLSD MLST SIZE MDTM REST ALLO ABOR\r\n214 Uploads only, passive mode only.", ct);
		}

		private async Task QuitAsync(CancellationToken ct)
		{
			await ReplyAsync("221 Goodbye.", ct).ConfigureAwait(false);
			closing = true;
		}

		private Task StatAsync(string arg, CancellationToken ct)
		{
			if (arg.Trim().Length > 0)
				return ReplyAsync("502 STAT with an argument is not supported.", ct);
			return ReplyAsync("211-Status:\r\n Connected from " + RemoteKey + "\r\n Logged in as " + account.Username + "\r\n TLS: " + (tls ? "yes" : "no") + ", data protection: " + (protectData ? "private" : "clear") + "\r\n211 End of status.", ct);
		}

		private Task TypeAsync(string arg, CancellationToken ct)
		{
			string t = arg.ToUpperInvariant();
			// Files are always stored byte for byte; ASCII mode is accepted for compatibility but not translated.
			if (t == "I" || t == "L 8" || t == "A" || t == "A N")
				return ReplyAsync("200 Type set to " + (t[0] == 'A' ? "A" : "I") + ".", ct);
			return ReplyAsync("504 Type not supported.", ct);
		}
		#endregion

		#region Files and folders
		/// <summary>Resolves a path argument; replies with an error and returns null if it is not allowed.</summary>
		private async Task<string> PathArgAsync(string arg, CancellationToken ct)
		{
			string v = FtpUserArea.Resolve(cwd, arg);
			if (v == null)
				await ReplyAsync("553 File name not allowed.", ct).ConfigureAwait(false);
			return v;
		}

		private async Task CwdAsync(string arg, CancellationToken ct)
		{
			string v = await PathArgAsync(arg.Length == 0 ? "/" : arg, ct).ConfigureAwait(false);
			if (v == null)
				return;
			string real = area.ToReal(v);
			if (real == null || !Directory.Exists(real))
			{
				await ReplyAsync("550 No such directory.", ct).ConfigureAwait(false);
				return;
			}
			cwd = v;
			await ReplyAsync("250 Directory changed to " + Quote(cwd) + ".", ct).ConfigureAwait(false);
		}

		private async Task MkdAsync(string arg, CancellationToken ct)
		{
			string v = await PathArgAsync(arg, ct).ConfigureAwait(false);
			if (v == null)
				return;
			string real = area.ToReal(v);
			string parent = area.ToReal(FtpUserArea.ParentOf(v));
			if (v == "/" || real == null || parent == null || !Directory.Exists(parent))
			{
				await ReplyAsync("550 Cannot create that directory.", ct).ConfigureAwait(false);
				return;
			}
			if (Directory.Exists(real) || File.Exists(real))
			{
				await ReplyAsync("550 Already exists.", ct).ConfigureAwait(false);
				return;
			}
			if (area.CountDirectories() >= FtpUserArea.MaxDirectories)
			{
				Log("MKD refused: directory limit reached.");
				await ReplyAsync("552 Too many directories.", ct).ConfigureAwait(false);
				return;
			}
			Directory.CreateDirectory(real);
			Log("Created directory " + FtpLog.Clean(v));
			await ReplyAsync("257 " + Quote(v) + " created.", ct).ConfigureAwait(false);
		}

		private async Task RmdAsync(string arg, CancellationToken ct)
		{
			string v = await PathArgAsync(arg, ct).ConfigureAwait(false);
			if (v == null)
				return;
			string real = area.ToReal(v);
			if (v == "/" || real == null || !Directory.Exists(real))
			{
				await ReplyAsync("550 No such directory.", ct).ConfigureAwait(false);
				return;
			}
			if (Directory.EnumerateFileSystemEntries(real).Any())
			{
				await ReplyAsync("550 Directory not empty.", ct).ConfigureAwait(false);
				return;
			}
			Directory.Delete(real);
			if (cwd == v || cwd.StartsWith(v + "/", StringComparison.Ordinal))
				cwd = FtpUserArea.ParentOf(v);
			Log("Removed directory " + FtpLog.Clean(v));
			await ReplyAsync("250 Directory removed.", ct).ConfigureAwait(false);
		}

		private async Task DeleAsync(string arg, CancellationToken ct)
		{
			string v = await PathArgAsync(arg, ct).ConfigureAwait(false);
			if (v == null)
				return;
			string real = area.ToReal(v);
			if (real != null && File.Exists(real))
			{
				File.Delete(real);
				area.RemoveRecent(v);
				Log("Deleted " + FtpLog.Clean(v));
				await ReplyAsync("250 File deleted.", ct).ConfigureAwait(false);
			}
			else if (area.RemoveRecent(v))
			{
				// Already archived; deleting the upload does not remove the archived image.
				Log("Deleted " + FtpLog.Clean(v) + " (already archived; the archive is unchanged).");
				await ReplyAsync("250 File deleted.", ct).ConfigureAwait(false);
			}
			else
				await ReplyAsync("550 No such file.", ct).ConfigureAwait(false);
		}

		private async Task RnfrAsync(string arg, CancellationToken ct)
		{
			renameFrom = null;
			string v = await PathArgAsync(arg, ct).ConfigureAwait(false);
			if (v == null)
				return;
			string real = area.ToReal(v);
			if (v == "/" || real == null || (!File.Exists(real) && !Directory.Exists(real)))
			{
				await ReplyAsync(area.GetRecent(v) != null ? "550 That file was already archived and cannot be renamed." : "550 No such file or directory.", ct).ConfigureAwait(false);
				return;
			}
			renameFrom = v;
			await ReplyAsync("350 Ready for RNTO.", ct).ConfigureAwait(false);
		}

		private async Task RntoAsync(string arg, CancellationToken ct)
		{
			string from = renameFrom;
			renameFrom = null;
			if (from == null)
			{
				await ReplyAsync("503 Send RNFR first.", ct).ConfigureAwait(false);
				return;
			}
			string to = await PathArgAsync(arg, ct).ConfigureAwait(false);
			if (to == null)
				return;
			string realFrom = area.ToReal(from);
			string realTo = area.ToReal(to);
			string parentTo = area.ToReal(FtpUserArea.ParentOf(to));
			if (to == "/" || realFrom == null || realTo == null || parentTo == null || !Directory.Exists(parentTo) || to.StartsWith(from + "/", StringComparison.Ordinal))
			{
				await ReplyAsync("553 Cannot rename to that name.", ct).ConfigureAwait(false);
				return;
			}
			if (Directory.Exists(realFrom))
			{
				if (Directory.Exists(realTo) || File.Exists(realTo))
				{
					await ReplyAsync("553 The destination already exists.", ct).ConfigureAwait(false);
					return;
				}
				Directory.Move(realFrom, realTo);
				Log("Renamed directory " + FtpLog.Clean(from) + " to " + FtpLog.Clean(to));
				await ReplyAsync("250 Renamed.", ct).ConfigureAwait(false);
				return;
			}
			if (!File.Exists(realFrom) || Directory.Exists(realTo))
			{
				await ReplyAsync("553 Cannot rename to that name.", ct).ConfigureAwait(false);
				return;
			}
			File.Move(realFrom, realTo, overwrite: true);
			Log("Renamed " + FtpLog.Clean(from) + " to " + FtpLog.Clean(to));
			if (IsImageName(to))
			{
				FileInfo fi = new FileInfo(realTo);
				string reply = await ArchiveAsync(to, realTo, fi.CreationTimeUtc, fi.LastWriteTimeUtc, "250 Renamed and archived.", ct).ConfigureAwait(false);
				await ReplyAsync(reply, ct).ConfigureAwait(false);
				return;
			}
			await ReplyAsync("250 Renamed.", ct).ConfigureAwait(false);
		}

		private async Task SizeAsync(string arg, CancellationToken ct)
		{
			string v = await PathArgAsync(arg, ct).ConfigureAwait(false);
			if (v == null)
				return;
			FtpUserArea.Entry e = FindFile(v);
			await ReplyAsync(e == null ? "550 No such file." : "213 " + e.Size.ToString(CultureInfo.InvariantCulture), ct).ConfigureAwait(false);
		}

		private async Task MdtmAsync(string arg, CancellationToken ct)
		{
			string v = await PathArgAsync(arg, ct).ConfigureAwait(false);
			if (v == null)
				return;
			FtpUserArea.Entry e = FindFile(v);
			await ReplyAsync(e == null ? "550 No such file." : "213 " + e.ModifiedUtc.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture), ct).ConfigureAwait(false);
		}

		/// <summary>A file at the virtual path (stored, or recently archived), or null.</summary>
		private FtpUserArea.Entry FindFile(string v)
		{
			string real = area.ToReal(v);
			if (real != null && File.Exists(real))
			{
				FileInfo fi = new FileInfo(real);
				return new FtpUserArea.Entry() { Name = fi.Name, Size = fi.Length, ModifiedUtc = fi.LastWriteTimeUtc };
			}
			return area.GetRecent(v);
		}

		private async Task MlstAsync(string arg, CancellationToken ct)
		{
			string v = await PathArgAsync(arg, ct).ConfigureAwait(false);
			if (v == null)
				return;
			FtpUserArea.Entry e = FindFile(v);
			if (e == null)
			{
				string real = area.ToReal(v);
				if (real != null && Directory.Exists(real))
					e = new FtpUserArea.Entry() { Name = FtpUserArea.NameOf(v), IsDirectory = true, ModifiedUtc = Directory.GetLastWriteTimeUtc(real) };
			}
			if (e == null)
			{
				await ReplyAsync("550 No such file or directory.", ct).ConfigureAwait(false);
				return;
			}
			await ReplyAsync("250-Listing " + v + "\r\n " + FtpUserArea.FormatFacts(e) + " " + v + "\r\n250 End.", ct).ConfigureAwait(false);
		}

		private static bool IsImageName(string virtualPath)
		{
			string n = FtpUserArea.NameOf(virtualPath);
			return n.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) || n.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase);
		}
		#endregion

		#region Passive mode and transfers
		private void ReleaseReservation()
		{
			PassivePortPool.Reservation r = reservation;
			reservation = null;
			server.Passive?.Release(r);
		}

		private async Task<bool> ReserveAsync(CancellationToken ct)
		{
			ReleaseReservation();
			PassivePortPool pool = server.Passive;
			reservation = pool?.Reserve(Remote, Id);
			if (reservation == null)
			{
				Log("Passive mode refused: " + (pool == null ? "no passive ports are open" : "already " + pool.Size + " transfers pending from this address (one per passive port)") + ".");
				await ReplyAsync("425 Too many simultaneous transfers from your address.", ct).ConfigureAwait(false);
				return false;
			}
			return true;
		}

		private async Task PasvAsync(CancellationToken ct)
		{
			if (epsvAll)
			{
				await ReplyAsync("503 PASV is not allowed after EPSV ALL.", ct).ConfigureAwait(false);
				return;
			}
			IPAddress addr = await PassiveAddressAsync().ConfigureAwait(false);
			if (addr == null || addr.AddressFamily != AddressFamily.InterNetwork)
			{
				await ReplyAsync("425 PASV needs IPv4.  Use EPSV.", ct).ConfigureAwait(false);
				return;
			}
			if (!await ReserveAsync(ct).ConfigureAwait(false))
				return;
			byte[] a = addr.GetAddressBytes();
			int port = reservation.Port;
			await ReplyAsync("227 Entering Passive Mode (" + a[0] + "," + a[1] + "," + a[2] + "," + a[3] + "," + (port >> 8) + "," + (port & 0xFF) + ").", ct).ConfigureAwait(false);
		}

		private async Task EpsvAsync(string arg, CancellationToken ct)
		{
			if (arg.Equals("ALL", StringComparison.OrdinalIgnoreCase))
			{
				epsvAll = true;
				await ReplyAsync("200 EPSV ALL accepted.", ct).ConfigureAwait(false);
				return;
			}
			if (arg.Length > 0 && arg != "1" && arg != "2")
			{
				await ReplyAsync("522 Network protocol not supported, use (1,2)", ct).ConfigureAwait(false);
				return;
			}
			if (!await ReserveAsync(ct).ConfigureAwait(false))
				return;
			await ReplyAsync("229 Entering Extended Passive Mode (|||" + reservation.Port + "|)", ct).ConfigureAwait(false);
		}

		private static readonly IpAllowList PrivateRanges = IpAllowList.Parse(new[]
		{
			"127.0.0.0/8", "10.0.0.0/8", "172.16.0.0/12", "192.168.0.0/16", "169.254.0.0/16", "100.64.0.0/10", "::1", "fc00::/7", "fe80::/10"
		});
		private static readonly object resolveLock = new object();
		private static string resolvedName;
		private static IPAddress resolvedAddress;
		private static DateTime resolvedAtUtc;

		/// <summary>The IPv4 address to put in a PASV reply.</summary>
		private async Task<IPAddress> PassiveAddressAsync()
		{
			FtpSettings f = F;
			if (f.PassiveAddress.Length == 0 || (f.LocalPassiveAddressForPrivateClients && PrivateRanges.Contains(Remote)))
				return local;
			if (IPAddress.TryParse(f.PassiveAddress, out IPAddress literal))
				return literal;
			lock (resolveLock)
			{
				if (resolvedName == f.PassiveAddress && DateTime.UtcNow - resolvedAtUtc < TimeSpan.FromMinutes(1) && resolvedAddress != null)
					return resolvedAddress;
			}
			try
			{
				using CancellationTokenSource t = new CancellationTokenSource(TimeSpan.FromSeconds(5));
				IPAddress[] all = await Dns.GetHostAddressesAsync(f.PassiveAddress, AddressFamily.InterNetwork, t.Token).ConfigureAwait(false);
				IPAddress a = all.FirstOrDefault();
				if (a != null)
				{
					lock (resolveLock)
					{
						resolvedName = f.PassiveAddress;
						resolvedAddress = a;
						resolvedAtUtc = DateTime.UtcNow;
					}
					return a;
				}
			}
			catch (Exception ex)
			{
				Log("Could not resolve the passive address \"" + f.PassiveAddress + "\": " + FtpLog.Clean(ex.Message, 200));
			}
			lock (resolveLock)
				return resolvedName == f.PassiveAddress && resolvedAddress != null ? resolvedAddress : local;
		}

		/// <summary>Sends 150, waits for the data connection, and wraps it in TLS if PROT P.  Returns null (after replying) on failure.</summary>
		private async Task<Stream> OpenDataAsync(string preliminary, CancellationToken ct)
		{
			if (reservation == null)
			{
				await ReplyAsync("425 Use PASV or EPSV first.", ct).ConfigureAwait(false);
				return null;
			}
			await ReplyAsync(preliminary, ct).ConfigureAwait(false);
			Socket ds = await reservation.WaitAsync(DataConnectTimeout, ct).ConfigureAwait(false);
			if (ds == null)
			{
				ReleaseReservation();
				Log("The client did not open the data connection.");
				await ReplyAsync("425 Cannot open data connection.", ct).ConfigureAwait(false);
				return null;
			}
			ds.NoDelay = true;
			Stream s = new NetworkStream(ds, ownsSocket: true);
			if (protectData)
			{
				X509Certificate cert = await server.GetCertificateAsync().ConfigureAwait(false);
				SslStream ssl = new SslStream(s, leaveInnerStreamOpen: false);
				using CancellationTokenSource t = CancellationTokenSource.CreateLinkedTokenSource(ct);
				t.CancelAfter(TlsHandshakeTimeout);
				try
				{
					if (cert == null)
						throw new AuthenticationException("no certificate");
					await ssl.AuthenticateAsServerAsync(ServerOptions(cert), t.Token).ConfigureAwait(false);
				}
				catch (Exception ex) when (ex is AuthenticationException || ex is IOException || ex is OperationCanceledException)
				{
					ct.ThrowIfCancellationRequested();
					try { ssl.Dispose(); } catch { }
					ReleaseReservation();
					Log("Data connection TLS handshake failed: " + FtpLog.Clean(ex.Message, 200));
					await ReplyAsync("425 TLS negotiation on the data connection failed.", ct).ConfigureAwait(false);
					return null;
				}
				s = ssl;
			}
			return s;
		}

		private async Task CloseDataAsync(Stream data)
		{
			try
			{
				if (data is SslStream ssl)
				{
					using CancellationTokenSource t = new CancellationTokenSource(TimeSpan.FromSeconds(5));
					await ssl.ShutdownAsync().WaitAsync(t.Token).ConfigureAwait(false);
				}
			}
			catch { }
			try { data.Dispose(); } catch { }
			ReleaseReservation();
		}

		private enum ListKind { List, Names, Machine }

		private async Task ListAsync(string arg, ListKind kind, CancellationToken ct)
		{
			// Ignore "ls"-style options such as "-la".
			string a = arg.Trim();
			while (kind != ListKind.Machine && a.StartsWith('-'))
			{
				int sp = a.IndexOf(' ');
				a = sp < 0 ? "" : a.Substring(sp + 1).TrimStart();
			}
			string v = FtpUserArea.Resolve(cwd, a);
			if (v == null)
			{
				await ReplyAsync("553 File name not allowed.", ct).ConfigureAwait(false);
				return;
			}
			List<FtpUserArea.Entry> entries = area.List(v);
			if (entries == null)
			{
				FtpUserArea.Entry single = kind == ListKind.Machine ? null : FindFile(v);
				if (single == null)
				{
					ReleaseReservation();
					await ReplyAsync(kind == ListKind.Machine ? "501 Not a directory." : "550 No such file or directory.", ct).ConfigureAwait(false);
					return;
				}
				entries = new List<FtpUserArea.Entry>() { single };
			}
			Stream data = await OpenDataAsync("150 Here comes the directory listing.", ct).ConfigureAwait(false);
			if (data == null)
				return;
			StringBuilder sb = new StringBuilder();
			DateTime now = DateTime.UtcNow;
			foreach (FtpUserArea.Entry e in entries)
			{
				if (kind == ListKind.List)
					sb.Append(FtpUserArea.FormatList(e, now));
				else if (kind == ListKind.Machine)
					sb.Append(FtpUserArea.FormatFacts(e)).Append(' ').Append(e.Name);
				else
					sb.Append(e.Name);
				sb.Append("\r\n");
			}
			bool ok = true;
			try
			{
				using CancellationTokenSource t = CancellationTokenSource.CreateLinkedTokenSource(ct);
				t.CancelAfter(TimeSpan.FromSeconds(F.IdleTimeoutSeconds));
				await data.WriteAsync(Utf8.GetBytes(sb.ToString()), t.Token).ConfigureAwait(false);
				await data.FlushAsync(t.Token).ConfigureAwait(false);
			}
			catch (Exception ex) when (ex is IOException || ex is OperationCanceledException || ex is SocketException)
			{
				ct.ThrowIfCancellationRequested();
				ok = false;
			}
			await CloseDataAsync(data).ConfigureAwait(false);
			await ReplyAsync(ok ? "226 Directory listing sent." : "426 Connection closed; transfer aborted.", ct).ConfigureAwait(false);
		}

		private async Task StorAsync(string arg, CancellationToken ct)
		{
			if (reservation == null)
			{
				await ReplyAsync("425 Use PASV or EPSV first.", ct).ConfigureAwait(false);
				return;
			}
			string v = FtpUserArea.Resolve(cwd, arg);
			string real = v == null || v == "/" ? null : area.ToReal(v);
			string parent = real == null ? null : area.ToReal(FtpUserArea.ParentOf(v));
			if (real == null || parent == null)
			{
				ReleaseReservation();
				Log("STOR refused: name not allowed: " + FtpLog.Clean(arg));
				await ReplyAsync("553 File name not allowed.", ct).ConfigureAwait(false);
				return;
			}
			if (!Directory.Exists(parent) || Directory.Exists(real))
			{
				ReleaseReservation();
				await ReplyAsync(Directory.Exists(real) ? "553 A directory has that name." : "553 The directory does not exist.", ct).ConfigureAwait(false);
				return;
			}
			FtpSettings f = F;
			long maxFile = (long)f.MaxFileMegabytes * 1024 * 1024;
			long quotaLeft = (long)f.StagingQuotaMegabytes * 1024 * 1024 - area.UsedBytes();
			if (quotaLeft <= 0)
			{
				ReleaseReservation();
				Log("STOR refused: staging quota is full.");
				await ReplyAsync("552 Storage quota exceeded.", ct).ConfigureAwait(false);
				return;
			}
			long limit = Math.Min(maxFile, quotaLeft);
			string partial = Path.Combine(parent, FtpUserArea.PartialPrefix + Convert.ToHexString(RandomNumberGenerator.GetBytes(8)) + ".tmp");

			Stream data = await OpenDataAsync("150 Ok to send data.", ct).ConfigureAwait(false);
			if (data == null)
				return;
			DateTime startUtc = DateTime.UtcNow;
			transferName = v;
			Interlocked.Exchange(ref transferBytes, 0);
			string failure = null;
			bool tooBig = false;
			try
			{
				using (FileStream fs = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024, FileOptions.Asynchronous))
				{
					byte[] chunk = new byte[64 * 1024];
					TimeSpan idle = TimeSpan.FromSeconds(f.IdleTimeoutSeconds);
					while (true)
					{
						int n;
						using (CancellationTokenSource t = CancellationTokenSource.CreateLinkedTokenSource(ct))
						{
							t.CancelAfter(idle);
							try
							{
								n = await data.ReadAsync(chunk, t.Token).ConfigureAwait(false);
							}
							catch (OperationCanceledException) when (!ct.IsCancellationRequested)
							{
								failure = "data connection timed out";
								break;
							}
						}
						if (n == 0)
							break;
						if (Interlocked.Add(ref transferBytes, n) > limit)
						{
							tooBig = true;
							break;
						}
						await fs.WriteAsync(chunk.AsMemory(0, n), ct).ConfigureAwait(false);
						lastActivityUtc = DateTime.UtcNow;
					}
				}
			}
			catch (Exception ex) when (ex is IOException || ex is SocketException || ex is AuthenticationException)
			{
				failure = ex.Message;
			}
			finally
			{
				transferName = null;
				await CloseDataAsync(data).ConfigureAwait(false);
			}
			long size = Interlocked.Read(ref transferBytes);
			if (ct.IsCancellationRequested)
			{
				TryDelete(partial);
				ct.ThrowIfCancellationRequested();
			}
			if (tooBig || failure != null)
			{
				TryDelete(partial);
				if (tooBig)
				{
					bool quota = limit < maxFile;
					Log("UPLOAD REFUSED " + FtpLog.Clean(v) + ": " + (quota ? "staging quota exceeded" : "larger than " + f.MaxFileMegabytes + " MB") + ".");
					await ReplyAsync(quota ? "552 Storage quota exceeded." : "552 The file exceeds the size limit of " + f.MaxFileMegabytes + " MB.", ct).ConfigureAwait(false);
				}
				else
				{
					Log("Upload of " + FtpLog.Clean(v) + " failed after " + size + " bytes: " + FtpLog.Clean(failure, 200));
					await ReplyAsync("426 Connection closed; transfer aborted.", ct).ConfigureAwait(false);
				}
				return;
			}
			DateTime endUtc = DateTime.UtcNow;
			try
			{
				File.Move(partial, real, overwrite: true);
			}
			catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
			{
				TryDelete(partial);
				Log("Could not store " + FtpLog.Clean(v) + ": " + FtpLog.Clean(ex.Message, 200));
				await ReplyAsync("451 Local error; the file was not stored.", ct).ConfigureAwait(false);
				return;
			}
			if (IsImageName(v))
			{
				string reply = await ArchiveAsync(v, real, startUtc, endUtc, "226 Transfer complete.", ct).ConfigureAwait(false);
				await ReplyAsync(reply, ct).ConfigureAwait(false);
				return;
			}
			Log("Stored " + FtpLog.Clean(v) + " (" + size + " bytes; not an image name, kept until renamed or deleted).");
			await ReplyAsync("226 Transfer complete.", ct).ConfigureAwait(false);
		}

		/// <summary>
		/// Archives an image file from the staging area (or queues it, if the archive is unavailable) and removes it.  If it can
		/// be neither archived nor queued, it stays in the staging area, and housekeeping tries again later.  Returns the reply
		/// to send.
		/// </summary>
		private async Task<string> ArchiveAsync(string v, string real, DateTime startUtc, DateTime endUtc, string successReply, CancellationToken ct)
		{
			if (!server.Archiving.TryAdd(real, 0))
				return "451 The file is being archived; try again later.";
			try
			{
				return await ArchiveFileAsync(v, real, startUtc, endUtc, successReply, ct).ConfigureAwait(false);
			}
			finally
			{
				server.Archiving.TryRemove(real, out _);
			}
		}

		private async Task<string> ArchiveFileAsync(string v, string real, DateTime startUtc, DateTime endUtc, string successReply, CancellationToken ct)
		{
			FtpUserSettings a = account;
			CameraRuntime cam = SettingsStore.Current.GetCamera(a.CameraId);
			FtpServer.UserStats stats = server.GetUserStats(a.Username);
			if (cam == null)
			{
				Log("Not archived: camera " + a.CameraId + " no longer exists.");
				return "451 The camera for this account no longer exists.";
			}
			byte[] bytes;
			try
			{
				bytes = await File.ReadAllBytesAsync(real, ct).ConfigureAwait(false);
			}
			catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
			{
				Log("Not archived: could not read the upload: " + FtpLog.Clean(ex.Message, 200));
				return "451 Local error; the image was not archived.";
			}
			(Ingestor.UploadOutcome outcome, string key, string reason) result;
			try
			{
				result = await server.Ingestor.IngestUploadAsync(cam, FtpUserArea.NameOf(v), bytes, startUtc, endUtc, ct).ConfigureAwait(false);
			}
			catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
			{
				// Kept in the staging area: housekeeping archives it once that works again.
				Log("Not archived yet (kept for a later attempt): " + FtpLog.Clean(ex.Message, 200));
				return "451 Local error; the image was not archived yet.";
			}
			TryDelete(real);
			if (result.outcome == Ingestor.UploadOutcome.Rejected)
			{
				Interlocked.Increment(ref server.TotalRejected);
				Interlocked.Increment(ref stats.Rejected);
				Log("UPLOAD REJECTED " + FtpLog.Clean(v) + " (" + bytes.Length + " bytes): " + result.reason + ".");
				return "550 Upload rejected: " + result.reason + ".";
			}
			area.AddRecent(v, bytes.Length, endUtc);
			Interlocked.Increment(ref server.TotalUploads);
			Interlocked.Add(ref server.TotalUploadBytes, bytes.Length);
			Interlocked.Increment(ref stats.Uploads);
			Interlocked.Add(ref stats.UploadBytes, bytes.Length);
			stats.LastUploadUtc = DateTime.UtcNow;
			stats.LastUploadName = FtpUserArea.NameOf(v);
			Log("UPLOAD " + FtpLog.Clean(v) + " (" + bytes.Length + " bytes) -> " + cam.Id + " " + result.key
				+ (result.outcome == Ingestor.UploadOutcome.Duplicate ? " (duplicate timestamp; discarded)"
				: result.outcome == Ingestor.UploadOutcome.Queued ? " (queued: the image archive is unavailable: " + FtpLog.Clean(result.reason, 200) + ")" : "") + ".");
			return successReply;
		}

		private static void TryDelete(string path)
		{
			try
			{
				if (File.Exists(path))
					File.Delete(path);
			}
			catch (Exception ex)
			{
				Logger.Debug(ex, "Deleting " + path);
			}
		}
		#endregion
	}
}
