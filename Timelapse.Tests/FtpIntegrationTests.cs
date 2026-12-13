using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using Timelapse.Config;
using Timelapse.Ftp;
using Timelapse.Ingest;
using Timelapse.Security;
using Timelapse.Storage;
using Xunit;

namespace Timelapse.Tests
{
	/// <summary>Runs the real FTP server on loopback with a temporary data directory.</summary>
	public sealed class FtpFixture : IDisposable
	{
		public readonly string Dir = Path.Combine(Path.GetTempPath(), "tl-ftp-" + Guid.NewGuid().ToString("N"));
		public readonly int Port;
		public const int PassivePorts = 2;
		public readonly ArchiveManager Archives;
		public readonly Ingestor Ingestor;
		public readonly FtpServer Server;
		public const string Password = "correct-horse-battery";

		public FtpFixture()
		{
			Directory.CreateDirectory(Dir);
			Environment.SetEnvironmentVariable(AppPaths.DataDirEnvironmentVariable, Dir);
			AppPaths.Initialize();
			SettingsStore.Load();
			Port = FindFreePortBlock(1 + PassivePorts);
			string hash = PasswordHasher.Hash(Password);
			List<string> errors = SettingsStore.Update(s =>
			{
				s.Cameras = new List<CameraSettings>() { new CameraSettings() { Id = "cam1", Name = "Cam 1", TimeZone = "UTC", TimestampSource = TimestampSource.RegularExpression } };
				s.Ftp.Enabled = true;
				s.Ftp.Port = Port;
				s.Ftp.PassivePortFirst = Port + 1;
				s.Ftp.PassivePortLast = Port + PassivePorts;
				s.Ftp.MaxFileMegabytes = 1;
				s.Ftp.LogCommands = true;
				s.Ftp.Lockout = new FtpLockoutSettings() { MaxFailures = 4, WindowMinutes = 10, BanMinutes = 5, ExemptIpRanges = new List<string>() };
				s.Ftp.Users = new List<FtpUserSettings>()
				{
					new FtpUserSettings() { Username = "bi", PasswordHash = hash, CameraId = "cam1" },
					new FtpUserSettings() { Username = "secure", PasswordHash = hash, CameraId = "cam1", RequireTls = true },
					new FtpUserSettings() { Username = "lanonly", PasswordHash = hash, CameraId = "cam1", AllowedIpRanges = new List<string>() { "10.0.0.0/8" } },
				};
				return null;
			});
			if (errors != null)
				throw new Exception(string.Join("; ", errors));
			Archives = new ArchiveManager(SettingsStore.Current);
			Archives.Start();
			Ingestor = new Ingestor(Archives);
			Server = new FtpServer(Ingestor, Timelapse.Web.Certificates.CreateSelector());
			Server.Start();
		}

		/// <summary>Finds <paramref name="count"/> consecutive free TCP ports.</summary>
		private static int FindFreePortBlock(int count)
		{
			Random rnd = new Random();
			for (int attempt = 0; attempt < 200; attempt++)
			{
				int start = rnd.Next(20000, 60000);
				List<TcpListener> held = new List<TcpListener>();
				try
				{
					for (int i = 0; i < count; i++)
					{
						TcpListener l = new TcpListener(IPAddress.IPv6Any, start + i);
						l.Server.DualMode = true;
						l.Start();
						held.Add(l);
					}
					return start;
				}
				catch (SocketException) { }
				finally
				{
					foreach (TcpListener l in held)
						l.Stop();
				}
			}
			throw new Exception("No free ports.");
		}

		public async Task<byte[]> ArchivedAsync(string timestamp)
		{
			CameraArchive a = Archives.Get(SettingsStore.Current.GetCamera("cam1"));
			(string path, BundleIndex.Entry entry) = await a.FindImageAsync(timestamp);
			return entry == null ? null : await a.ReadImageAsync(path, entry);
		}

		public void Dispose()
		{
			Server.Stop();
			Ingestor.Stop();
			Archives.Stop();
			try { Directory.Delete(Dir, true); } catch { }
		}
	}

	/// <summary>A tiny FTP client for tests.</summary>
	internal sealed class TestFtpClient : IDisposable
	{
		private readonly TcpClient tcp;
		private Stream stream;
		private readonly string localIp;
		private readonly int serverPort;
		public bool Tls;

		private TestFtpClient(TcpClient tcp, string localIp, int port)
		{
			this.tcp = tcp;
			this.localIp = localIp;
			serverPort = port;
			stream = tcp.GetStream();
		}

		public static async Task<(TestFtpClient client, string greeting)> ConnectAsync(int port, string localIp = "127.0.0.1")
		{
			TcpClient tcp = new TcpClient(new IPEndPoint(IPAddress.Parse(localIp), 0));
			await tcp.ConnectAsync(IPAddress.Loopback, port);
			TestFtpClient c = new TestFtpClient(tcp, localIp, port);
			return (c, await c.ReadReplyAsync());
		}

		private async Task<string> ReadLineAsync()
		{
			List<byte> line = new List<byte>();
			byte[] one = new byte[1];
			using CancellationTokenSource t = new CancellationTokenSource(TimeSpan.FromSeconds(20));
			while (true)
			{
				int n = await stream.ReadAsync(one, t.Token);
				if (n == 0)
					return line.Count == 0 ? null : Encoding.UTF8.GetString(line.ToArray());
				if (one[0] == '\n')
					return Encoding.UTF8.GetString(line.ToArray()).TrimEnd('\r');
				line.Add(one[0]);
			}
		}

		/// <summary>Reads a (possibly multi-line) reply.  Returns null if the server closed the connection.</summary>
		public async Task<string> ReadReplyAsync()
		{
			string first = await ReadLineAsync();
			if (first == null || first.Length < 4 || first[3] != '-')
				return first;
			StringBuilder sb = new StringBuilder(first);
			string code = first.Substring(0, 3);
			while (true)
			{
				string l = await ReadLineAsync();
				if (l == null)
					return sb.ToString();
				sb.Append('\n').Append(l);
				if (l.StartsWith(code + " ", StringComparison.Ordinal))
					return sb.ToString();
			}
		}

		public async Task SendAsync(string line)
		{
			byte[] b = Encoding.UTF8.GetBytes(line + "\r\n");
			await stream.WriteAsync(b);
			await stream.FlushAsync();
		}

		public async Task<string> CmdAsync(string line)
		{
			await SendAsync(line);
			return await ReadReplyAsync();
		}

		public async Task<string> LoginAsync(string user, string pass)
		{
			string r = await CmdAsync("USER " + user);
			if (!r.StartsWith("331"))
				return r;
			return await CmdAsync("PASS " + pass);
		}

		public async Task<string> AuthTlsAsync()
		{
			string r = await CmdAsync("AUTH TLS");
			if (!r.StartsWith("234"))
				return r;
			SslStream ssl = new SslStream(stream, false, (_, _, _, _) => true);
			await ssl.AuthenticateAsClientAsync("localhost");
			stream = ssl;
			Tls = true;
			return r;
		}

		/// <summary>Sends EPSV and connects the data channel (TCP only; TLS starts after the 150 reply).</summary>
		public async Task<Stream> OpenDataAsync()
		{
			string r = await CmdAsync("EPSV");
			Match m = Regex.Match(r ?? "", @"\(\|\|\|(\d+)\|\)");
			if (!m.Success)
				throw new Exception("EPSV failed: " + r);
			return await ConnectDataAsync(int.Parse(m.Groups[1].Value));
		}

		public async Task<Stream> ConnectDataAsync(int port)
		{
			TcpClient d = new TcpClient(new IPEndPoint(IPAddress.Parse(localIp), 0));
			await d.ConnectAsync(IPAddress.Loopback, port);
			return d.GetStream();
		}

		/// <summary>Like a real client: the data channel TLS handshake happens after the server's 150 reply.</summary>
		private static async Task<Stream> ProtectAsync(Stream s, bool protect)
		{
			if (!protect)
				return s;
			SslStream ssl = new SslStream(s, false, (_, _, _, _) => true);
			await ssl.AuthenticateAsClientAsync("localhost");
			return ssl;
		}

		/// <summary>Uploads a file and returns the final reply.</summary>
		public async Task<string> StoreAsync(string name, byte[] data, bool protect = false)
		{
			Stream d = await OpenDataAsync();
			await SendAsync("STOR " + name);
			string prelim = await ReadReplyAsync();
			if (!prelim.StartsWith("150"))
			{
				d.Dispose();
				return prelim;
			}
			d = await ProtectAsync(d, protect);
			try
			{
				await d.WriteAsync(data);
				await d.FlushAsync();
				if (d is SslStream ssl)
					await ssl.ShutdownAsync();
			}
			catch (IOException) { }
			d.Dispose();
			return await ReadReplyAsync();
		}

		/// <summary>Runs a listing command and returns (data, final reply).</summary>
		public async Task<(string data, string reply)> ListAsync(string command, bool protect = false)
		{
			Stream d = await OpenDataAsync();
			await SendAsync(command);
			string prelim = await ReadReplyAsync();
			if (!prelim.StartsWith("150"))
			{
				d.Dispose();
				return (null, prelim);
			}
			d = await ProtectAsync(d, protect);
			MemoryStream ms = new MemoryStream();
			await d.CopyToAsync(ms);
			d.Dispose();
			return (Encoding.UTF8.GetString(ms.ToArray()), await ReadReplyAsync());
		}

		public void Dispose()
		{
			try { stream.Dispose(); } catch { }
			tcp.Dispose();
		}
	}

	public class FtpIntegrationTests : IClassFixture<FtpFixture>
	{
		private readonly FtpFixture fx;
		public FtpIntegrationTests(FtpFixture fx) { this.fx = fx; }

		private static byte[] Jpeg(int seed, int size = 5000)
		{
			byte[] b = new byte[size];
			new Random(seed).NextBytes(b);
			b[0] = 0xFF; b[1] = 0xD8; b[2] = 0xFF; b[3] = 0xE0;
			return b;
		}

		private async Task<TestFtpClient> LoggedInAsync(string user = "bi", string ip = "127.0.0.1")
		{
			(TestFtpClient c, string greeting) = await TestFtpClient.ConnectAsync(fx.Port, ip);
			Assert.StartsWith("220", greeting);
			Assert.StartsWith("230", await c.LoginAsync(user, FtpFixture.Password));
			return c;
		}

		[Fact]
		public async Task UploadIsArchivedImmediately()
		{
			using TestFtpClient c = await LoggedInAsync();
			Assert.StartsWith("200", await c.CmdAsync("TYPE I"));
			byte[] img = Jpeg(1);
			Assert.StartsWith("226", await c.StoreAsync("20261211120000.jpg", img));
			Assert.Equal(img, await fx.ArchivedAsync("20261211120000"));
			// The archived file stays visible for a while, so clients that check their work are satisfied.
			Assert.Equal("213 " + img.Length, await c.CmdAsync("SIZE 20261211120000.jpg"));
			(string list, string reply) = await c.ListAsync("LIST");
			Assert.StartsWith("226", reply);
			Assert.Contains("20261211120000.jpg", list);
			// Nothing is left in the staging folder.
			Assert.Empty(Directory.EnumerateFiles(Path.Combine(FtpServer.StagingRoot, "bi"), "*", SearchOption.AllDirectories));
		}

		[Fact]
		public async Task TemporaryNameThenRename()
		{
			using TestFtpClient c = await LoggedInAsync();
			byte[] img = Jpeg(2);
			Assert.StartsWith("226", await c.StoreAsync("upload.tmp", img));
			Assert.Null(await fx.ArchivedAsync("20261211120100"));
			(string list, _) = await c.ListAsync("MLSD");
			Assert.Contains("type=file;size=" + img.Length + ";", list);
			Assert.Contains(" upload.tmp", list);
			Assert.StartsWith("350", await c.CmdAsync("RNFR upload.tmp"));
			Assert.StartsWith("250", await c.CmdAsync("RNTO 20261211120100.jpg"));
			Assert.Equal(img, await fx.ArchivedAsync("20261211120100"));
			Assert.StartsWith("550", await c.CmdAsync("SIZE upload.tmp"));
		}

		[Fact]
		public async Task FoldersAndTraversalStayInTheSandbox()
		{
			using TestFtpClient c = await LoggedInAsync();
			Assert.StartsWith("257", await c.CmdAsync("MKD sub"));
			Assert.StartsWith("250", await c.CmdAsync("CWD sub"));
			Assert.StartsWith("257 \"/sub\"", await c.CmdAsync("PWD"));
			Assert.StartsWith("250", await c.CmdAsync("CWD ../../../.."));
			Assert.StartsWith("257 \"/\"", await c.CmdAsync("PWD"));
			Assert.StartsWith("553", await c.CmdAsync("MKD a\\b"));
			Assert.StartsWith("553", await c.CmdAsync("MKD con"));
			Assert.StartsWith("226", await c.StoreAsync("../../../escape.tmp", Jpeg(3)));
			string root = Path.GetFullPath(Path.Combine(FtpServer.StagingRoot, "bi"));
			Assert.True(File.Exists(Path.Combine(root, "escape.tmp")));
			Assert.False(File.Exists(Path.Combine(FtpServer.StagingRoot, "escape.tmp")));
			Assert.False(File.Exists(Path.Combine(fx.Dir, "escape.tmp")));
			Assert.StartsWith("250", await c.CmdAsync("DELE escape.tmp"));
			Assert.StartsWith("250", await c.CmdAsync("RMD sub"));
		}

		[Fact]
		public async Task RefusedCommands()
		{
			using TestFtpClient c = await LoggedInAsync();
			Assert.StartsWith("502", await c.CmdAsync("PORT 127,0,0,1,4,1"));
			Assert.StartsWith("502", await c.CmdAsync("EPRT |1|127.0.0.1|1025|"));
			Assert.StartsWith("550", await c.CmdAsync("RETR anything.jpg"));
			Assert.StartsWith("502", await c.CmdAsync("SITE CHMOD 777 x"));
			Assert.StartsWith("502", await c.CmdAsync("APPE x"));
			Assert.StartsWith("504", await c.CmdAsync("REST 100"));
			Assert.StartsWith("425", await c.CmdAsync("STOR nopasv.jpg"));
		}

		[Fact]
		public async Task CommandsNeedLogin()
		{
			(TestFtpClient c, _) = await TestFtpClient.ConnectAsync(fx.Port);
			using (c)
			{
				Assert.StartsWith("530", await c.CmdAsync("PWD"));
				Assert.StartsWith("530", await c.CmdAsync("EPSV"));
				Assert.StartsWith("211", await c.CmdAsync("FEAT"));
			}
		}

		private static string StagingDir => Path.Combine(FtpServer.StagingRoot, "bi");

		[Fact]
		public async Task UploadIsKeptWhileTheArchiveIsOfflineAndArchivedOnceItIsBack()
		{
			CameraRuntime cam = SettingsStore.Current.GetCamera("cam1");
			CameraArchive a = fx.Archives.Get(cam);
			string root = a.Availability.Root, away = root + "-away";
			Directory.CreateDirectory(root);
			byte[] img = Jpeg(20);
			// The archive can't be written: something that is not a folder is in its place.
			Directory.Move(root, away);
			File.WriteAllBytes(root, Array.Empty<byte>());
			try
			{
				using TestFtpClient c = await LoggedInAsync();
				Assert.StartsWith("226", await c.StoreAsync("20261212095500.jpg", img));
				Assert.Empty(Directory.EnumerateFiles(StagingDir, "*", SearchOption.AllDirectories));
				Assert.Equal(new[] { "20261212095500" }, fx.Ingestor.Pending.List("cam1").Select(x => x.key));
				Assert.Equal(1, fx.Ingestor.GetStats("cam1").QueuedFiles);
				// Still offline: the next pass keeps it.
				await fx.Ingestor.IngestPendingAsync(cam, default);
				Assert.Single(fx.Ingestor.Pending.List("cam1"));
			}
			finally
			{
				File.Delete(root);
				Directory.Move(away, root);
			}
			await fx.Ingestor.IngestPendingAsync(cam, default);
			Assert.Empty(fx.Ingestor.Pending.List("cam1"));
			Assert.Equal(0, fx.Ingestor.GetStats("cam1").QueuedFiles);
			Assert.Equal(img, await fx.ArchivedAsync("20261212095500"));
		}

		[Fact]
		public async Task ImagesLeftInStagingAreArchivedByHousekeeping()
		{
			// As after a restart while an upload was being archived: the image is still in the staging folder.
			Directory.CreateDirectory(StagingDir);
			byte[] left = Jpeg(21), dup = Jpeg(22), fresh = Jpeg(23);
			string leftPath = Path.Combine(StagingDir, "20261212100000.jpg");
			string dupPath = Path.Combine(StagingDir, "20261212100500.jpg");
			string freshPath = Path.Combine(StagingDir, "20261212101000.jpg");
			string partial = Path.Combine(StagingDir, FtpUserArea.PartialPrefix + "0123.tmp");
			try
			{
				using (TestFtpClient c = await LoggedInAsync())
					Assert.StartsWith("226", await c.StoreAsync("20261212100500.jpg", Jpeg(24)));
				File.WriteAllBytes(leftPath, left);
				File.WriteAllBytes(dupPath, dup);
				File.WriteAllBytes(freshPath, fresh);
				File.WriteAllBytes(partial, left);
				foreach (string f in new[] { leftPath, dupPath, partial })
					File.SetLastWriteTimeUtc(f, DateTime.UtcNow.AddMinutes(-10));
				await fx.Server.RecoverStagedImagesAsync();
				Assert.Equal(left, await fx.ArchivedAsync("20261212100000"));
				Assert.False(File.Exists(leftPath));
				// The same timestamp twice: the first image stays, and the second is removed so nothing tries it again.
				Assert.Equal(Jpeg(24), await fx.ArchivedAsync("20261212100500"));
				Assert.False(File.Exists(dupPath));
				// A file that may still be on its way, and a partial upload, are left alone.
				Assert.True(File.Exists(freshPath));
				Assert.True(File.Exists(partial));
				Assert.Null(await fx.ArchivedAsync("20261212101000"));
			}
			finally
			{
				foreach (string f in new[] { leftPath, dupPath, freshPath, partial })
					File.Delete(f);
			}
		}

		[Fact]
		public async Task SecondUploadOfATimestampIsDiscarded()
		{
			using TestFtpClient c = await LoggedInAsync();
			byte[] first = Jpeg(25), second = Jpeg(26);
			Assert.StartsWith("226", await c.StoreAsync("20261212102000.jpg", first));
			Assert.StartsWith("226", await c.StoreAsync("20261212102000.jpg", second));
			Assert.Equal(first, await fx.ArchivedAsync("20261212102000"));
			Assert.Empty(Directory.EnumerateFiles(StagingDir, "*", SearchOption.AllDirectories));
		}

		[Fact]
		public async Task NonJpegIsRejected()
		{
			using TestFtpClient c = await LoggedInAsync();
			Assert.StartsWith("550", await c.StoreAsync("20261211120200.jpg", Encoding.ASCII.GetBytes("<html>not an image</html>")));
			Assert.Null(await fx.ArchivedAsync("20261211120200"));
		}

		[Fact]
		public async Task OversizedUploadIsRefused()
		{
			using TestFtpClient c = await LoggedInAsync();
			byte[] big = Jpeg(4, 1024 * 1024 + 10);
			string r = await c.StoreAsync("20261211120300.jpg", big);
			Assert.StartsWith("552", r);
			Assert.Null(await fx.ArchivedAsync("20261211120300"));
		}

		[Fact]
		public async Task DataConnectionFromAnotherAddressIsRefused()
		{
			using TestFtpClient c = await LoggedInAsync();
			string r = await c.CmdAsync("EPSV");
			int port = int.Parse(Regex.Match(r, @"\|\|\|(\d+)\|").Groups[1].Value);
			// An attacker at another address races to the data port first.
			using (TcpClient thief = new TcpClient(new IPEndPoint(IPAddress.Parse("127.0.0.2"), 0)))
			{
				await thief.ConnectAsync(IPAddress.Loopback, port);
				byte[] one = new byte[1];
				using CancellationTokenSource t = new CancellationTokenSource(TimeSpan.FromSeconds(5));
				int n;
				try { n = await thief.GetStream().ReadAsync(one, t.Token); } catch (IOException) { n = 0; }
				Assert.Equal(0, n); // closed by the server
			}
			// The real client's transfer still works.
			Stream d = await c.ConnectDataAsync(port);
			await c.SendAsync("STOR 20261211120400.jpg");
			Assert.StartsWith("150", await c.ReadReplyAsync());
			byte[] img = Jpeg(5);
			await d.WriteAsync(img);
			d.Dispose();
			Assert.StartsWith("226", await c.ReadReplyAsync());
			Assert.Equal(img, await fx.ArchivedAsync("20261211120400"));
		}

		[Fact]
		public async Task TransfersPerAddressAreLimitedToThePassiveRange()
		{
			List<TestFtpClient> clients = new List<TestFtpClient>();
			try
			{
				for (int i = 0; i <= FtpFixture.PassivePorts; i++)
					clients.Add(await LoggedInAsync(ip: "127.0.0.4"));
				for (int i = 0; i < FtpFixture.PassivePorts; i++)
					Assert.StartsWith("229", await clients[i].CmdAsync("EPSV"));
				Assert.StartsWith("425", await clients[FtpFixture.PassivePorts].CmdAsync("EPSV"));
				// Another address is unaffected.
				using TestFtpClient other = await LoggedInAsync(ip: "127.0.0.5");
				Assert.StartsWith("229", await other.CmdAsync("EPSV"));
				// Finishing one transfer frees a port.
				clients[0].Dispose();
				clients.RemoveAt(0);
				await Task.Delay(300);
				Assert.StartsWith("229", await clients[^1].CmdAsync("EPSV"));
			}
			finally
			{
				foreach (TestFtpClient c in clients)
					c.Dispose();
			}
		}

		[Fact]
		public async Task PasvReplyCarriesAnIpv4Address()
		{
			using TestFtpClient c = await LoggedInAsync();
			string r = await c.CmdAsync("PASV");
			Match m = Regex.Match(r, @"^227 .*\((\d+),(\d+),(\d+),(\d+),(\d+),(\d+)\)");
			Assert.True(m.Success, r);
			Assert.Equal("127.0.0.1", string.Join(".", m.Groups[1].Value, m.Groups[2].Value, m.Groups[3].Value, m.Groups[4].Value));
			int port = int.Parse(m.Groups[5].Value) * 256 + int.Parse(m.Groups[6].Value);
			Assert.InRange(port, fx.Port + 1, fx.Port + FtpFixture.PassivePorts);
		}

		[Fact]
		public async Task TlsSessionWithProtectedData()
		{
			(TestFtpClient c, _) = await TestFtpClient.ConnectAsync(fx.Port);
			using (c)
			{
				Assert.StartsWith("530", await c.CmdAsync("USER secure")); // requires TLS: refused before the password is sent
				Assert.StartsWith("234", await c.AuthTlsAsync());
				Assert.StartsWith("200", await c.CmdAsync("PBSZ 0"));
				Assert.StartsWith("200", await c.CmdAsync("PROT P"));
				Assert.StartsWith("230", await c.LoginAsync("secure", FtpFixture.Password));
				byte[] img = Jpeg(6);
				Assert.StartsWith("226", await c.StoreAsync("20261211120500.jpg", img, protect: true));
				Assert.Equal(img, await fx.ArchivedAsync("20261211120500"));
				(string list, string reply) = await c.ListAsync("NLST", protect: true);
				Assert.StartsWith("226", reply);
				Assert.Contains("20261211120500.jpg", list);
			}
		}

		[Fact]
		public async Task PipelinedDataAfterAuthTlsClosesTheConnection()
		{
			(TestFtpClient c, _) = await TestFtpClient.ConnectAsync(fx.Port);
			using (c)
			{
				await c.SendAsync("AUTH TLS\r\nUSER injected");
				Assert.StartsWith("234", await c.ReadReplyAsync());
				Assert.Null(await c.ReadReplyAsync());
			}
		}

		[Fact]
		public async Task AccountAddressRestriction()
		{
			(TestFtpClient c, _) = await TestFtpClient.ConnectAsync(fx.Port, "127.0.0.6");
			using (c)
				Assert.StartsWith("530", await c.LoginAsync("lanonly", FtpFixture.Password));
		}

		[Fact]
		public async Task RepeatedFailuresBlockTheAddress()
		{
			const string ip = "127.0.0.9";
			int failures = 0;
			while (failures < 4)
			{
				(TestFtpClient c, string greeting) = await TestFtpClient.ConnectAsync(fx.Port, ip);
				using (c)
				{
					Assert.StartsWith("220", greeting);
					for (int i = 0; i < 3 && failures < 4; i++)
					{
						string r = await c.LoginAsync("bi", "wrong-password-" + failures);
						failures++;
						if (r == null || r.StartsWith("421"))
							break;
						Assert.StartsWith("530", r);
					}
				}
			}
			(TestFtpClient blocked, string g) = await TestFtpClient.ConnectAsync(fx.Port, ip);
			using (blocked)
				Assert.StartsWith("421", g);
			Assert.Contains(fx.Server.Lockout.GetBans(), b => b.Key == ip);
			// Other addresses can still log in.
			using TestFtpClient ok = await LoggedInAsync(ip: "127.0.0.10");
			fx.Server.Lockout.Unban(ip);
		}

		[Fact]
		public async Task ActivityIsLogged()
		{
			using (TestFtpClient c = await LoggedInAsync())
				await c.CmdAsync("QUIT");
			await Task.Delay(1500);
			string name = fx.Server.Log.ListFiles()[0].name;
			(List<string> lines, _) = fx.Server.Log.Read(name, "LOGIN OK", 100);
			Assert.NotEmpty(lines);
			(List<string> pass, _) = fx.Server.Log.Read(name, FtpFixture.Password, 100);
			Assert.Empty(pass); // passwords never reach the log
		}
	}
}
