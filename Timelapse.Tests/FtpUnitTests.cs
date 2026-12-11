using System.Net;
using System.Security.Cryptography;
using System.Text;
using Timelapse.Config;
using Timelapse.Ftp;
using Xunit;

namespace Timelapse.Tests
{
	public class FtpPathTests
	{
		[Theory]
		[InlineData("/", "a.jpg", "/a.jpg")]
		[InlineData("/sub", "a.jpg", "/sub/a.jpg")]
		[InlineData("/sub", "/a.jpg", "/a.jpg")]
		[InlineData("/sub", "..", "/")]
		[InlineData("/", "../../../../etc/passwd", "/etc/passwd")] // clamped at the virtual root
		[InlineData("/", "./x/./y/../z", "/x/z")]
		[InlineData("/", "", "/")]
		[InlineData("/", "a//b", "/a/b")]
		public void Resolves(string cwd, string arg, string expected) => Assert.Equal(expected, FtpUserArea.Resolve(cwd, arg));

		[Theory]
		[InlineData("a\\..\\b")]
		[InlineData("C:x")]
		[InlineData("con.jpg")]
		[InlineData("NUL")]
		[InlineData("com1.txt")]
		[InlineData("a\u0000b")]
		[InlineData("a\nb")]
		[InlineData("trailingdot.")]
		[InlineData("trailingspace ")]
		[InlineData(".tl-partial-x")]
		[InlineData("a*b")]
		[InlineData("a|b")]
		public void RejectsBadNames(string arg) => Assert.Null(FtpUserArea.Resolve("/", arg));

		[Fact]
		public void RejectsDeepAndLongPaths()
		{
			Assert.Null(FtpUserArea.Resolve("/", string.Join("/", Enumerable.Repeat("d", FtpUserArea.MaxDepth + 1))));
			Assert.Null(FtpUserArea.Resolve("/", new string('a', FtpUserArea.MaxNameLength + 1)));
		}

		[Fact]
		public void RealPathsStayInsideTheRoot()
		{
			string root = Path.Combine(Path.GetTempPath(), "tl-area-" + Guid.NewGuid().ToString("N"));
			try
			{
				FtpUserArea area = new FtpUserArea(root);
				area.EnsureRoot();
				Assert.Equal(area.Root, area.ToReal("/"));
				string real = area.ToReal("/x/y.jpg");
				Assert.StartsWith(area.Root, real);
				Assert.Null(area.ToReal("/../x")); // only resolved paths are accepted
				Assert.Null(area.ToReal("relative"));
			}
			finally
			{
				try { Directory.Delete(root, true); } catch { }
			}
		}

		[Fact]
		public void ListLineFormat()
		{
			DateTime now = new DateTime(2026, 12, 11, 12, 0, 0, DateTimeKind.Utc);
			string line = FtpUserArea.FormatList(new FtpUserArea.Entry() { Name = "a.jpg", Size = 1234, ModifiedUtc = now.AddHours(-1) }, now);
			Assert.Equal("-rw-r--r-- 1 ftp ftp          1234 Dec 11 11:00 a.jpg", line);
			Assert.Equal("type=dir;modify=20261211110000;", FtpUserArea.FormatFacts(new FtpUserArea.Entry() { Name = "d", IsDirectory = true, ModifiedUtc = now.AddHours(-1) }));
		}
	}

	public class FtpLogRetentionTests
	{
		[Fact]
		public void DeletesOldestButNeverTheNewestTwo()
		{
			string dir = Path.Combine(Path.GetTempPath(), "tl-ftplog-" + Guid.NewGuid().ToString("N"));
			Directory.CreateDirectory(dir);
			try
			{
				void Make(string date, int kb) => File.WriteAllBytes(Path.Combine(dir, "ftp-" + date + ".log"), new byte[kb * 1024]);
				Make("2026-12-07", 100);
				Make("2026-12-08", 100);
				Make("2026-12-09", 100);
				Make("2026-12-10", 500);
				Make("2026-12-11", 500);
				File.WriteAllText(Path.Combine(dir, "unrelated.txt"), "keep me");

				List<string> deleted = FtpLog.DeleteOldest(dir, 250 * 1024);
				// The newest two alone exceed the limit, but must survive.
				Assert.Equal(new[] { "ftp-2026-12-07.log", "ftp-2026-12-08.log", "ftp-2026-12-09.log" }, deleted);
				Assert.True(File.Exists(Path.Combine(dir, "ftp-2026-12-10.log")));
				Assert.True(File.Exists(Path.Combine(dir, "ftp-2026-12-11.log")));
				Assert.True(File.Exists(Path.Combine(dir, "unrelated.txt")));
			}
			finally
			{
				Directory.Delete(dir, true);
			}
		}

		[Fact]
		public void StopsDeletingOnceUnderTheLimit()
		{
			string dir = Path.Combine(Path.GetTempPath(), "tl-ftplog-" + Guid.NewGuid().ToString("N"));
			Directory.CreateDirectory(dir);
			try
			{
				foreach (string d in new[] { "2026-12-01", "2026-12-02", "2026-12-03", "2026-12-04" })
					File.WriteAllBytes(Path.Combine(dir, "ftp-" + d + ".log"), new byte[100 * 1024]);
				Assert.Equal(new[] { "ftp-2026-12-01.log" }, FtpLog.DeleteOldest(dir, 300 * 1024));
			}
			finally
			{
				Directory.Delete(dir, true);
			}
		}

		[Theory]
		[InlineData("a\r\nFAKE LINE", "a\\x0D\\x0AFAKE LINE")]
		[InlineData("tab\there", "tab\\x09here")]
		[InlineData("plain", "plain")]
		public void CleanEscapesControlCharacters(string input, string expected) => Assert.Equal(expected, FtpLog.Clean(input));
	}

	public class FtpLockoutTests
	{
		private static FtpLockout Make(FtpLockoutSettings s) => new FtpLockout(null, () => s);

		[Fact]
		public void BansAfterMaxFailures()
		{
			FtpLockout l = Make(new FtpLockoutSettings() { MaxFailures = 3, WindowMinutes = 10, BanMinutes = 10, MaxBanMinutes = 25 });
			IPAddress ip = IPAddress.Parse("203.0.113.9");
			Assert.Null(l.RecordFailure(ip, "u", "wrong password"));
			Assert.Null(l.RecordFailure(ip, "u", "wrong password"));
			FtpLockout.Ban b = l.RecordFailure(ip, "u", "wrong password");
			Assert.NotNull(b);
			Assert.InRange((b.UntilUtc - b.StartUtc).TotalMinutes, 9.9, 10.1);
			Assert.True(l.IsBanned(ip, out _));
			Assert.False(l.IsBanned(IPAddress.Parse("203.0.113.10"), out _));
			Assert.True(l.Unban(b.Key));
			Assert.False(l.IsBanned(ip, out _));
		}

		[Fact]
		public void SecondBanWithin24HoursDoublesUpToTheCap()
		{
			FtpLockoutSettings s = new FtpLockoutSettings() { MaxFailures = 2, WindowMinutes = 10, BanMinutes = 10, MaxBanMinutes = 15 };
			FtpLockout l = Make(s);
			IPAddress ip = IPAddress.Parse("198.51.100.1");
			l.RecordFailure(ip, "u", "x");
			FtpLockout.Ban b1 = l.RecordFailure(ip, "u", "x");
			Assert.NotNull(b1);
			// While banned, further failures don't create new bans.
			Assert.Null(l.RecordFailure(ip, "u", "x"));
			// Lift the ban without clearing history by pruning a ban that has ended.
			b1.UntilUtc = DateTime.UtcNow.AddSeconds(-1);
			l.Prune();
			Assert.False(l.IsBanned(ip, out _));
			l.RecordFailure(ip, "u", "x");
			FtpLockout.Ban b2 = l.RecordFailure(ip, "u", "x");
			Assert.NotNull(b2);
			Assert.InRange((b2.UntilUtc - b2.StartUtc).TotalMinutes, 14.9, 15.1); // 20 capped to 15
		}

		[Fact]
		public void SuccessResetsTheCount()
		{
			FtpLockout l = Make(new FtpLockoutSettings() { MaxFailures = 2 });
			IPAddress ip = IPAddress.Parse("192.0.2.5");
			l.RecordFailure(ip, "u", "x");
			l.RecordSuccess(ip);
			Assert.Null(l.RecordFailure(ip, "u", "x"));
		}

		[Fact]
		public void ExemptAndDisabled()
		{
			FtpLockout l = Make(new FtpLockoutSettings() { MaxFailures = 1, ExemptIpRanges = new List<string>() { "10.0.0.0/8" } });
			Assert.Null(l.RecordFailure(IPAddress.Parse("10.1.2.3"), "u", "x"));
			FtpLockout off = Make(new FtpLockoutSettings() { Enabled = false, MaxFailures = 1 });
			Assert.Null(off.RecordFailure(IPAddress.Parse("192.0.2.1"), "u", "x"));
		}

		[Fact]
		public void Ipv6IsTrackedPer64()
		{
			Assert.Equal("2001:db8:1:2::/64", FtpLockout.KeyFor(IPAddress.Parse("2001:db8:1:2:aaaa:bbbb:cccc:dddd")));
			Assert.Equal("192.0.2.7", FtpLockout.KeyFor(IPAddress.Parse("::ffff:192.0.2.7")));
			FtpLockout l = Make(new FtpLockoutSettings() { MaxFailures = 2 });
			l.RecordFailure(IPAddress.Parse("2001:db8:1:2::1"), "u", "x");
			Assert.NotNull(l.RecordFailure(IPAddress.Parse("2001:db8:1:2::ffff"), "u", "x"));
			Assert.True(l.IsBanned(IPAddress.Parse("2001:db8:1:2:1:2:3:4"), out _));
			Assert.False(l.IsBanned(IPAddress.Parse("2001:db8:1:3::1"), out _));
		}

		[Fact]
		public void BansPersist()
		{
			string file = Path.Combine(Path.GetTempPath(), "tl-bans-" + Guid.NewGuid().ToString("N") + ".json");
			try
			{
				FtpLockoutSettings s = new FtpLockoutSettings();
				FtpLockout a = new FtpLockout(file, () => s);
				a.BanManually(IPAddress.Parse("192.0.2.99"), 60, "test");
				FtpLockout b = new FtpLockout(file, () => s);
				Assert.True(b.IsBanned(IPAddress.Parse("192.0.2.99"), out FtpLockout.Ban ban));
				Assert.True(ban.Manual);
			}
			finally
			{
				File.Delete(file);
			}
		}
	}

	public class FtpAuthTests
	{
		[Fact]
		public async Task Pbkdf2AndCache()
		{
			string hash = Timelapse.Security.PasswordHasher.Hash("pw-correct-123");
			FtpAuth.Result r = await FtpAuth.VerifyAsync("cacheuser", "pw-correct-123", hash, default);
			Assert.True(r.Ok);
			Assert.False(r.NeedsUpgrade);
			Assert.True((await FtpAuth.VerifyAsync("cacheuser", "pw-correct-123", hash, default)).Ok); // cached path
			Assert.False((await FtpAuth.VerifyAsync("cacheuser", "pw-wrong", hash, default)).Ok);
			Assert.False((await FtpAuth.VerifyAsync("cacheuser", "pw-correct-123", null, default)).Ok); // unknown user
		}

		[Fact]
		public void FileZillaLegacyFormats()
		{
			string salt = "s@lt!";
			string sha = Convert.ToHexString(SHA512.HashData(Encoding.UTF8.GetBytes("secret" + salt)));
			Assert.True(FtpAuth.VerifySlow("secret", "fz-sha512$" + salt + "$" + sha));
			Assert.True(FtpAuth.VerifySlow("secret", "fz-sha512$" + salt + "$" + sha.ToLowerInvariant()));
			Assert.False(FtpAuth.VerifySlow("Secret", "fz-sha512$" + salt + "$" + sha));
			string md5 = Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes("secret")));
			Assert.True(FtpAuth.VerifySlow("secret", "fz-md5$" + md5));
			Assert.True(FtpAuth.IsLegacy("fz-md5$" + md5));
			Assert.False(FtpAuth.VerifySlow("secret", "fz-sha512$bad"));
			string dollarSalt = "a$b$$c";
			string sha2 = Convert.ToHexString(SHA512.HashData(Encoding.UTF8.GetBytes("secret" + dollarSalt)));
			Assert.True(FtpAuth.VerifySlow("secret", "fz-sha512$" + dollarSalt + "$" + sha2));
			Assert.False(FtpAuth.VerifySlow("secret", "fz-sha512$" + sha2));
		}
	}

	public class FtpSettingsValidationTests
	{
		private static List<string> Validate(Action<Settings> change)
		{
			Settings s = new Settings();
			s.Cameras.Add(new CameraSettings() { Id = "cam", Name = "Cam" });
			change(s);
			SettingsStore.Normalize(s);
			return SettingsStore.Validate(s);
		}

		[Fact]
		public void DefaultsAreValid() => Assert.Empty(Validate(_ => { }));

		[Fact]
		public void PassiveRangeMustNotOverlapOtherPorts()
		{
			Assert.Contains(Validate(s => { s.Ftp.PassivePortFirst = 44450; s.Ftp.PassivePortLast = 44460; }), e => e.Contains("passive port range must not include the public HTTP port"));
			Assert.Contains(Validate(s => { s.Ftp.Port = 50005; }), e => e.Contains("must not include the FTP port"));
			Assert.Contains(Validate(s => { s.Ftp.Port = 44458; }), e => e.Contains("FTP port must differ from the admin console port"));
			Assert.Contains(Validate(s => { s.Ftp.PassivePortFirst = 50010; s.Ftp.PassivePortLast = 50000; }), e => e.Contains("must not be lower"));
		}

		[Fact]
		public void UsersAreChecked()
		{
			List<string> e = Validate(s =>
			{
				s.Ftp.Users.Add(new FtpUserSettings() { Username = "bad name", PasswordHash = "x", CameraId = "cam" });
				s.Ftp.Users.Add(new FtpUserSettings() { Username = "dup", PasswordHash = "x", CameraId = "nope" });
				s.Ftp.Users.Add(new FtpUserSettings() { Username = "DUP", PasswordHash = "", CameraId = "cam" });
			});
			Assert.Contains(e, x => x.Contains("\"bad name\"") && x.Contains("letters"));
			Assert.Contains(e, x => x.Contains("camera \"nope\" does not exist"));
			Assert.Contains(e, x => x.Contains("used more than once"));
			Assert.Contains(e, x => x.Contains("no password"));
		}

		[Fact]
		public void PassiveAddressMustBeHostOrIpv4()
		{
			Assert.Empty(Validate(s => s.Ftp.PassiveAddress = "cams.example.com"));
			Assert.Empty(Validate(s => s.Ftp.PassiveAddress = "203.0.113.5"));
			Assert.NotEmpty(Validate(s => s.Ftp.PassiveAddress = "2001:db8::1"));
			Assert.NotEmpty(Validate(s => s.Ftp.PassiveAddress = "bad host!"));
		}
	}
}
