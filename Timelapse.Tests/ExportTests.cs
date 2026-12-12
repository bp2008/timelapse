using System.Net;
using Timelapse.Config;
using Timelapse.Web;
using Xunit;

namespace Timelapse.Tests
{
	public class FrameSelectionTests
	{
		private static readonly string[] Day = { "000500", "001000", "013900", "014100", "015900", "021500", "134000", "134300", "235900" };

		private static string[] Pick(string[] hms, string step, string at) =>
			FrameSelection.Select(hms, step, FrameSelection.SecondsOf(at)).Select(i => hms[i]).ToArray();

		[Fact]
		public void AllKeepsEveryFrame() => Assert.Equal(Day, Pick(Day, FrameSelection.All, "134000"));

		[Fact]
		public void DailyTakesTheNearestToTheTimeOfDay()
		{
			Assert.Equal(new[] { "134000" }, Pick(Day, FrameSelection.Day, "134000"));
			Assert.Equal(new[] { "134300" }, Pick(Day, FrameSelection.Day, "134200"));
			Assert.Equal(new[] { "021500" }, Pick(Day, FrameSelection.Day, "060000"));
			Assert.Equal(new[] { "235900" }, Pick(Day, FrameSelection.Day, "235959"));
		}

		[Fact]
		public void DailyPrefersTheEarlierOfTwoEquallyNearFrames() => Assert.Equal(new[] { "013900" }, Pick(Day, FrameSelection.Day, "014000"));

		[Fact]
		public void HourlyTakesOnePerClockHourNearestToTheMinutes()
		{
			// Hours 00, 01, 02, 13 and 23 have frames; the target is 40 minutes past each hour (01:39 and 01:41 tie: the earlier wins).
			Assert.Equal(new[] { "001000", "013900", "021500", "134000", "235900" }, Pick(Day, FrameSelection.Hour, "134000"));
			// Only the minutes and seconds of the target count.
			Assert.Equal(Pick(Day, FrameSelection.Hour, "054000"), Pick(Day, FrameSelection.Hour, "134000"));
			Assert.Equal(new[] { "000500", "013900", "021500", "134000", "235900" }, Pick(Day, FrameSelection.Hour, "000000"));
		}

		[Fact]
		public void EmptyDaySelectsNothing()
		{
			Assert.Empty(FrameSelection.Select(Array.Empty<string>(), FrameSelection.Day, 0));
			Assert.Empty(FrameSelection.Select(Array.Empty<string>(), FrameSelection.Hour, 0));
		}

		[Theory]
		[InlineData("all", true)]
		[InlineData("hour", true)]
		[InlineData("day", true)]
		[InlineData("Day", false)]
		[InlineData("week", false)]
		[InlineData(null, false)]
		public void Steps(string step, bool valid) => Assert.Equal(valid, FrameSelection.IsValidStep(step));
	}

	public class ExportPermissionTests
	{
		[Fact]
		public void NoOneByDefault()
		{
			RuntimeConfig rc = new RuntimeConfig(Normalized(_ => { }));
			Assert.False(rc.ExportAllowed.Contains(IPAddress.Parse("192.168.1.5")));
			Assert.False(rc.ExportAllowed.Contains(IPAddress.Loopback));
		}

		[Fact]
		public void OnlyListedRanges()
		{
			RuntimeConfig rc = new RuntimeConfig(Normalized(s => s.Site.ExportAllowedIpRanges = new List<string> { " 192.168.1.0/24 ", "", "2001:db8::/32" }));
			Assert.True(rc.ExportAllowed.Contains(IPAddress.Parse("192.168.1.5")));
			Assert.True(rc.ExportAllowed.Contains(IPAddress.Parse("2001:db8::1")));
			Assert.False(rc.ExportAllowed.Contains(IPAddress.Parse("192.168.2.5")));
		}

		[Fact]
		public void InvalidRangesAreReported()
		{
			List<string> errors = SettingsStore.Validate(Normalized(s => s.Site.ExportAllowedIpRanges = new List<string> { "192.168.1.0/24", "not-an-ip" }));
			Assert.Contains(errors, e => e.StartsWith("Video export: \"not-an-ip\"", StringComparison.Ordinal));
		}

		private static Settings Normalized(Action<Settings> configure)
		{
			Settings s = new Settings();
			s.Storage.ImageArchivePath = Path.GetTempPath();
			configure(s);
			SettingsStore.Normalize(s);
			return s;
		}
	}
}
