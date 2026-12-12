using Timelapse.Config;
using Timelapse.Storage;
using Xunit;

namespace Timelapse.Tests
{
	public class TimestampTests
	{
		private static CameraRuntime Cam(Action<CameraSettings> configure)
		{
			Settings s = new Settings();
			s.Storage.ImageArchivePath = Path.GetTempPath();
			s.Storage.ImageDumpRoot = Path.GetTempPath();
			CameraSettings c = new CameraSettings() { Id = "cam", Name = "Cam", TimeZone = "UTC" };
			configure(c);
			s.Cameras.Add(c);
			return new RuntimeConfig(s).GetCamera("cam");
		}

		private static readonly DateTime Created = new DateTime(2020, 5, 6, 7, 8, 9, DateTimeKind.Utc);
		private static readonly DateTime Modified = new DateTime(2021, 1, 2, 3, 4, 5, DateTimeKind.Utc);

		[Fact]
		public void RegexDefault()
		{
			CameraRuntime cam = Cam(c => c.TimestampSource = TimestampSource.RegularExpression);
			Assert.Equal(new DateTime(2024, 12, 11, 13, 45, 59), TimestampRules.GetLocalTimestamp(cam, "20241211134559.jpg", Created, Modified, out string t));
			Assert.Null(t);
		}

		[Fact]
		public void RegexNoMatchFallsBackToCreationTime()
		{
			CameraRuntime cam = Cam(c => c.TimestampSource = TimestampSource.RegularExpression);
			Assert.Equal(new DateTime(2020, 5, 6, 7, 8, 9), TimestampRules.GetLocalTimestamp(cam, "snapshot.jpg", Created, Modified, out _));
		}

		[Fact]
		public void RegexGroupMinusOneTakesCreationTimePart()
		{
			CameraRuntime cam = Cam(c =>
			{
				c.TimestampSource = TimestampSource.RegularExpression;
				c.TimestampRegex = @"^cam_(\d{2})(\d{2})(\d{2})\.jpg$";
				c.TimestampRegexGroups = new[] { -1, -1, -1, 1, 2, 3 };
			});
			Assert.Equal(new DateTime(2020, 5, 6, 23, 59, 1), TimestampRules.GetLocalTimestamp(cam, "cam_235901.jpg", Created, Modified, out _));
		}

		[Fact]
		public void InvalidDateFallsBack()
		{
			CameraRuntime cam = Cam(c => c.TimestampSource = TimestampSource.RegularExpression);
			Assert.Equal(new DateTime(2020, 5, 6, 7, 8, 9), TimestampRules.GetLocalTimestamp(cam, "20241341134559.jpg", Created, Modified, out _));
		}

		[Fact]
		public void FileTimesConvertToCameraZone()
		{
			CameraRuntime cam = Cam(c => { c.TimestampSource = TimestampSource.FileModified; c.TimeZone = "America/Denver"; });
			Assert.Equal(new DateTime(2021, 1, 1, 20, 4, 5), TimestampRules.GetLocalTimestamp(cam, "x.jpg", Created, Modified, out _));
		}

		[Fact]
		public void DateTimeBinaryWithTemperature()
		{
			DateTime local = new DateTime(2019, 7, 4, 12, 0, 0, DateTimeKind.Unspecified);
			CameraRuntime cam = Cam(c => c.TimestampSource = TimestampSource.DateTimeBinaryWithTempF);
			Assert.Equal(local, TimestampRules.GetLocalTimestamp(cam, local.ToBinary() + " 72.5.jpg", Created, Modified, out string t));
			Assert.Equal("72.5", t);
			Assert.Equal(local, TimestampRules.GetLocalTimestamp(cam, local.ToBinary() + " <script>.jpg", Created, Modified, out t));
			Assert.Null(t);
		}

		[Theory]
		[InlineData(@"^(\d{4})(\d{2})(\d{2})(\d{2})(\d{2})(\d{2})", new[] { 1, 2, 3, 4, 5, 6 }, true)]
		[InlineData(@"^(\d{4})", new[] { 1, 2, 3, 4, 5, 6 }, false)]   // group 2 does not exist
		[InlineData(@"(a+)+$", new[] { 1, -1, -1, -1, -1, -1 }, true)] // fine: non-backtracking engine
		[InlineData(@"(?<=x)(\d+)", new[] { 1, -1, -1, -1, -1, -1 }, false)] // lookbehind unsupported
		[InlineData(@"(", new[] { 1, -1, -1, -1, -1, -1 }, false)]
		public void ValidateRegex(string pattern, int[] groups, bool ok) => Assert.Equal(ok, TimestampRules.ValidateRegex(pattern, groups) == null);

		[Fact]
		public void BundleKeys()
		{
			DateTime t = new DateTime(2024, 2, 3, 4, 5, 6);
			Assert.Equal("20240203040506", BundleKey.Make(t, null));
			Assert.Equal("20240203040506 -3", BundleKey.Make(t, "-3"));
			Assert.Equal("20240203040506", BundleKey.TimestampOf("20240203040506 -3"));
			Assert.Equal("-3", BundleKey.TemperatureOf("20240203040506 -3"));
			Assert.Null(BundleKey.TimestampOf("hello"));
			Assert.False(BundleKey.TryParseDay("2024-02-30", out _));
			Assert.True(BundleKey.TryParseDay("2024-02-29", out DateOnly d));
			Assert.Equal("2024-02-29", BundleKey.FormatDay(d));
		}
	}

	public class LegacyImporterTests
	{
		private const string Sample = @"<?xml version=""1.0""?>
<TimelapseConfig>
  <imgArchivePath>D:\Timelapse\ImageArchive</imgArchivePath>
  <options>
    <systemName>Example Cams</systemName>
    <allPageHeading>Our Cameras</allPageHeading>
    <TrustedProxyServers>127.0.0.1, 10.0.0.2</TrustedProxyServers>
  </options>
  <users><User><name>admin</name><pass>hunter2-should-never-be-imported</pass></User></users>
  <cameras>
    <CameraSpec>
      <type>FTP</type><id>Barn</id><name>The Barn</name><enabled>true</enabled><order>2</order>
      <showOnAllPage>true</showOnAllPage><timestampType>Regular_Expression</timestampType>
      <timestamp_regex_input>^(\d{4})(\d{2})(\d{2})(\d{2})(\d{2})(\d{2})</timestamp_regex_input>
      <timestamp_regex_capture_year>1</timestamp_regex_capture_year><timestamp_regex_capture_month>2</timestamp_regex_capture_month>
      <timestamp_regex_capture_day>3</timestamp_regex_capture_day><timestamp_regex_capture_hour>4</timestamp_regex_capture_hour>
      <timestamp_regex_capture_minute>5</timestamp_regex_capture_minute><timestamp_regex_capture_second>6</timestamp_regex_capture_second>
      <timezone>Mountain Standard Time</timezone>
      <path_imgdump>Images/imgdump/barn</path_imgdump>
      <ipWhitelist>192.168.0.0/16, 10.0.0.5</ipWhitelist>
    </CameraSpec>
    <CameraSpec>
      <type>FTP</type><id>gate</id><name>Gate</name><enabled>false</enabled><order>1</order>
      <showOnAllPage>false</showOnAllPage><timestampType>File_Created</timestampType>
      <path_imgdump>Images/imgdump/gate</path_imgdump>
    </CameraSpec>
    <CameraSpec><type>ThirdParty</type><id>other</id><name>Other</name></CameraSpec>
    <CameraSpec><type>FTP</type><id>bad id</id><name>Bad</name></CameraSpec>
    <CameraSpec><type>FTP</type><id>api</id><name>Reserved</name></CameraSpec>
    <CameraSpec><type>FTP</type><id>BARN</id><name>Dup</name></CameraSpec>
  </cameras>
</TimelapseConfig>";

		[Fact]
		public void ConvertsCamerasAndSite()
		{
			LegacyImporter.Result r = LegacyImporter.Convert(Sample);
			Assert.Equal("Example Cams", r.Title);
			Assert.Equal("Our Cameras", r.Heading);
			Assert.Equal(new[] { "127.0.0.1", "10.0.0.2" }, r.TrustedProxies);
			Assert.Equal(@"D:\Timelapse\ImageArchive", r.ImageArchivePath);
			Assert.Equal(new[] { "gate", "barn" }, r.Cameras.Select(c => c.Id)); // ordered by <order>

			CameraSettings barn = r.Cameras[1];
			Assert.Equal("The Barn", barn.Name);
			Assert.Equal(TimestampSource.RegularExpression, barn.TimestampSource);
			Assert.Equal("America/Denver", barn.TimeZone);
			Assert.Equal("barn", barn.DumpFolder);
			Assert.Equal(new[] { "192.168.0.0/16", "10.0.0.5" }, barn.AllowedIpRanges);

			CameraSettings gate = r.Cameras[0];
			Assert.False(gate.Listed);
			Assert.Equal("", gate.DumpFolder); // disabled: imported without uploads
			Assert.Equal(TimestampSource.FileCreated, gate.TimestampSource);

			Assert.Contains(r.Warnings, w => w.Contains("'other'") && w.Contains("third-party"));
			Assert.Contains(r.Warnings, w => w.Contains("'bad id'"));
			Assert.Contains(r.Warnings, w => w.Contains("'api'") && w.Contains("reserved"));
			Assert.Contains(r.Warnings, w => w.Contains("duplicate"));
		}

		[Fact]
		public void NeverImportsCredentials()
		{
			LegacyImporter.Result r = LegacyImporter.Convert(Sample);
			string json = System.Text.Json.JsonSerializer.Serialize(r, new System.Text.Json.JsonSerializerOptions { IncludeFields = true });
			Assert.DoesNotContain("hunter2", json);
		}

		[Fact]
		public void RejectsDtdAndExternalEntities()
		{
			string xxe = @"<?xml version=""1.0""?><!DOCTYPE x [<!ENTITY e SYSTEM ""file:///etc/passwd"">]><TimelapseConfig><options><systemName>&e;</systemName></options></TimelapseConfig>";
			Assert.ThrowsAny<System.Xml.XmlException>(() => LegacyImporter.Convert(xxe));
		}

		[Fact]
		public void RejectsOtherDocuments() => Assert.Throws<ArgumentException>(() => LegacyImporter.Convert("<html/>"));

		[Theory]
		[InlineData("Images/imgdump/cam1", "cam1")]
		[InlineData("/Images/imgdump/cam1/sub", "cam1/sub")]
		[InlineData(@"C:\Timelapse\Images\imgdump\cam2", "cam2")]
		[InlineData("Images/imgdump/../../etc", "")]
		[InlineData("", "")]
		public void DumpFolders(string old, string expected) => Assert.Equal(expected, LegacyImporter.ConvertDumpFolder(old));
	}

	public class PublicOriginTests
	{
		[Theory]
		[InlineData("https://timelapse.example.com", "https://timelapse.example.com")]
		[InlineData("https://timelapse.example.com/", "https://timelapse.example.com")]
		[InlineData("HTTPS://Timelapse.Example.COM", "https://timelapse.example.com")]
		[InlineData("https://timelapse.example.com:443", "https://timelapse.example.com")]
		[InlineData("https://timelapse.example.com:8443", "https://timelapse.example.com:8443")]
		[InlineData("http://192.168.1.5:44455", "http://192.168.1.5:44455")]
		[InlineData("https://[2001:db8::1]:8443", "https://[2001:db8::1]:8443")]
		public void Accepted(string input, string expected)
		{
			Assert.True(SettingsStore.TryParseOrigin(input, out string o));
			Assert.Equal(expected, o);
		}

		[Theory]
		[InlineData("timelapse.example.com")]
		[InlineData("ftp://timelapse.example.com")]
		[InlineData("javascript:alert(1)")]
		[InlineData("https://timelapse.example.com/cams")]
		[InlineData("https://timelapse.example.com/?x=1")]
		[InlineData("https://timelapse.example.com/#top")]
		[InlineData("https://user:pw@timelapse.example.com")]
		[InlineData("https://timelapse.example.com\\evil.com")]
		[InlineData("https://time lapse.example.com")]
		[InlineData("https://")]
		public void Rejected(string input) => Assert.False(SettingsStore.TryParseOrigin(input, out _));

		[Fact]
		public void InvalidValueIsReportedWhenSaving()
		{
			List<string> errors = SettingsStore.Validate(Normalized(s => s.Site.PublicOrigin = "https://example.com/path"));
			Assert.Contains(errors, e => e.StartsWith("Public address", StringComparison.Ordinal));
			Assert.DoesNotContain(SettingsStore.Validate(Normalized(s => s.Site.PublicOrigin = " https://Example.com/ ")), e => e.StartsWith("Public address", StringComparison.Ordinal));
		}

		private static Settings Normalized(Action<Settings> configure)
		{
			Settings s = new Settings();
			configure(s);
			SettingsStore.Normalize(s);
			return s;
		}
	}

	public class PrivilegedPortTests
	{
		[Fact]
		public void DefaultsNeedNoPermission()
		{
			Settings s = new Settings();
			Assert.Empty(PrivilegedPorts.Find(s));
			Assert.True(PrivilegedPorts.CanBind(s));
		}

		[Fact]
		public void FindsPublicPortsBelow1024()
		{
			Settings s = new Settings();
			s.Server.HttpPort = 80;
			s.Server.HttpsPort = 443;
			Assert.Equal(new[] { "the public HTTP port (80)", "the public HTTPS port (443)" }, PrivilegedPorts.Find(s));
		}

		[Fact]
		public void DisabledListenersDoNotCount()
		{
			Settings s = new Settings();
			s.Server.HttpPort = -1;
			s.Ftp.Enabled = false;
			s.Ftp.Port = 21;
			Assert.Empty(PrivilegedPorts.Find(s));
		}

		[Fact]
		public void FtpPortsCountWhenEnabled()
		{
			Settings s = new Settings();
			s.Ftp.Enabled = true;
			s.Ftp.Port = 21;
			s.Ftp.PassivePortFirst = 1000;
			s.Ftp.PassivePortLast = 1010;
			Assert.Equal(new[] { "the FTP port (21)", "the FTP passive ports (1000-1010)" }, PrivilegedPorts.Find(s));
		}
	}

	public class InstallerUnitFileTests
	{
		private static string Unit(params string[] lowPorts) => LinuxInstaller.BuildUnitFile("/opt/timelapse/Timelapse", "/var/lib/timelapse", "/usr/lib/dotnet", new[] { "/mnt/archive" }, lowPorts);

		[Fact]
		public void NoCapabilitiesByDefault()
		{
			string u = Unit();
			Assert.Contains("\nCapabilityBoundingSet=\n", u);
			Assert.Contains("\nAmbientCapabilities=\n", u);
			Assert.DoesNotContain("CAP_", u);
			Assert.Contains("NoNewPrivileges=yes\n", u);
		}

		[Fact]
		public void OnlyBindCapabilityForLowPorts()
		{
			string u = Unit("the public HTTP port (80)", "the public HTTPS port (443)");
			Assert.Contains("\nCapabilityBoundingSet=CAP_NET_BIND_SERVICE\n", u);
			Assert.Contains("\nAmbientCapabilities=CAP_NET_BIND_SERVICE\n", u);
			Assert.Contains("# Listening on the public HTTP port (80), the public HTTPS port (443)\n", u);
			Assert.Single(System.Text.RegularExpressions.Regex.Matches(u, "^CapabilityBoundingSet=", System.Text.RegularExpressions.RegexOptions.Multiline));
			Assert.DoesNotContain("CAP_SYS", u);
			Assert.Contains("NoNewPrivileges=yes\n", u);
			Assert.Contains("ReadWritePaths=-\"/mnt/archive\"\n", u);
		}
	}
}
