using Timelapse.Storage;
using Xunit;

namespace Timelapse.Tests
{
	/// <summary>
	/// The per-camera list of days with images is cached in a file so a restart doesn't walk the whole archive; periodic
	/// rescans only cover recent months, and a rebuild (Clear caches) walks everything again.
	/// </summary>
	public class DayCacheTests : IDisposable
	{
		private readonly string root = Path.Combine(Path.GetTempPath(), "timelapse-daycache-" + Guid.NewGuid().ToString("N"));
		private readonly string camDir;
		private readonly string cacheFile;
		private readonly BundleStore store = new BundleStore(1024 * 1024);

		public DayCacheTests()
		{
			camDir = Path.Combine(root, "archive", "cam1") + Path.DirectorySeparatorChar;
			cacheFile = Path.Combine(root, "data", "cache", "days", "cam1.txt");
			Directory.CreateDirectory(camDir);
		}

		public void Dispose()
		{
			store.Stop();
			try { Directory.Delete(root, true); } catch { }
		}

		private void AddBundle(DateOnly d)
		{
			string dir = Path.Combine(camDir, d.Year.ToString("0000"), d.Month.ToString("00"));
			Directory.CreateDirectory(dir);
			File.WriteAllBytes(Path.Combine(dir, d.Day.ToString("00") + ".bdl"), new byte[] { 1 });
		}

		private void DeleteBundle(DateOnly d)
		{
			File.Delete(Path.Combine(camDir, d.Year.ToString("0000"), d.Month.ToString("00"), d.Day.ToString("00") + ".bdl"));
		}

		private CameraArchive NewArchive(string dir = null) => new CameraArchive("cam1", dir ?? camDir, store, cacheFile);

		private static DateOnly Today => DateOnly.FromDateTime(DateTime.UtcNow);
		private static readonly DateOnly Old1 = new DateOnly(2015, 3, 4);
		private static readonly DateOnly Old2 = new DateOnly(2016, 7, 8);

		[Fact]
		public async Task FirstStartScansDiskAndWritesCache()
		{
			AddBundle(Old1);
			AddBundle(Old2);
			CameraArchive a = NewArchive();
			await a.InitializeAsync();
			Assert.False(a.LoadedFromCache);
			Assert.Equal(new[] { Old1, Old2 }, a.Days);
			string[] lines = File.ReadAllLines(cacheFile);
			Assert.Equal(new[] { "timelapse-days 1", camDir, "20150304", "20160708" }, lines);
		}

		[Fact]
		public async Task RestartTrustsCacheForOldMonthsButRescansRecentOnes()
		{
			AddBundle(Old1);
			await NewArchive().InitializeAsync();
			// Changes outside Timelapse while it was stopped: an old day added, and a day added in the current month.
			AddBundle(Old2);
			AddBundle(Today);
			CameraArchive a = NewArchive();
			await a.InitializeAsync();
			Assert.True(a.LoadedFromCache);
			Assert.Equal(new[] { Old1, Today }, a.Days);
			Assert.Contains(Today.ToString("yyyyMMdd"), File.ReadAllLines(cacheFile));
		}

		[Fact]
		public async Task PartialRescanDropsRemovedRecentDaysAndKeepsOldOnes()
		{
			AddBundle(Old1);
			AddBundle(Today);
			CameraArchive a = NewArchive();
			await a.InitializeAsync();
			DeleteBundle(Today);
			DeleteBundle(Old1);
			await a.ScanAsync(false);
			Assert.Equal(new[] { Old1 }, a.Days);
		}

		[Fact]
		public async Task RebuildWalksEverythingAgain()
		{
			AddBundle(Old1);
			CameraArchive a = NewArchive();
			await a.InitializeAsync();
			DeleteBundle(Old1);
			AddBundle(Old2);
			await a.RebuildAsync();
			Assert.False(a.Rebuilding);
			Assert.Equal(new[] { Old2 }, a.Days);
			Assert.Equal(new[] { "timelapse-days 1", camDir, "20160708" }, File.ReadAllLines(cacheFile));
		}

		[Fact]
		public async Task CacheForAnotherFolderIsIgnored()
		{
			AddBundle(Old1);
			await NewArchive().InitializeAsync();
			string otherDir = Path.Combine(root, "archive2", "cam1") + Path.DirectorySeparatorChar;
			Directory.CreateDirectory(otherDir);
			CameraArchive a = NewArchive(otherDir);
			await a.InitializeAsync();
			Assert.False(a.LoadedFromCache);
			Assert.Empty(a.Days);
		}

		[Theory]
		[InlineData("not a cache file")]
		[InlineData("timelapse-days 1\n{dir}\n20160708\n20150304\n")] // not ascending
		[InlineData("timelapse-days 1\n{dir}\n2015-03-04\n")]
		[InlineData("timelapse-days 1\n{dir}\n20150231\n")]          // no such date
		public async Task UnusableCacheFallsBackToFullScan(string content)
		{
			AddBundle(Old2);
			Directory.CreateDirectory(Path.GetDirectoryName(cacheFile));
			File.WriteAllText(cacheFile, content.Replace("{dir}", camDir));
			CameraArchive a = NewArchive();
			await a.InitializeAsync();
			Assert.False(a.LoadedFromCache);
			Assert.Equal(new[] { Old2 }, a.Days);
		}

		[Fact]
		public async Task NoteAndForgetDayUpdateTheCacheFile()
		{
			AddBundle(Old1);
			CameraArchive a = NewArchive();
			await a.InitializeAsync();
			a.NoteDay(Old2);
			Assert.Contains("20160708", File.ReadAllLines(cacheFile));
			a.ForgetDay(Old1);
			Assert.Equal(new[] { Old2 }, a.Days);
			Assert.DoesNotContain("20150304", File.ReadAllLines(cacheFile));
		}

		[Fact]
		public async Task MissingBundleIsForgottenWhenRequested()
		{
			AddBundle(Old1);
			AddBundle(Old2);
			CameraArchive a = NewArchive();
			await a.InitializeAsync();
			DeleteBundle(Old2);
			(string path, BundleIndex.Entry entry) = await a.FindImageAsync("20160708120000");
			Assert.Null(entry);
			Assert.Equal(new[] { Old1 }, a.Days);
		}

		private string ArchiveRoot => Path.Combine(root, "archive");
		private string AwayRoot => Path.Combine(root, "archive-away");

		/// <summary>Simulates a network share going offline: the archive folder can no longer be found.</summary>
		private void TakeArchiveOffline() => Directory.Move(ArchiveRoot, AwayRoot);
		private void BringArchiveBack() => Directory.Move(AwayRoot, ArchiveRoot);

		private async Task AddImage(DateOnly d, string time)
		{
			string path = Path.Combine(camDir, d.Year.ToString("0000"), d.Month.ToString("00"), d.Day.ToString("00") + ".bdl");
			await store.AppendAsync(path, new[] { new KeyValuePair<string, byte[]>(d.ToString("yyyyMMdd") + time, new byte[] { 0xFF, 0xD8, 0xFF, 0xD9 }) });
		}

		[Fact]
		public async Task OfflineArchiveKeepsTheDayListThroughScansAndRebuilds()
		{
			AddBundle(Old1);
			AddBundle(Today);
			CameraArchive a = NewArchive();
			await a.InitializeAsync();
			string[] cache = File.ReadAllLines(cacheFile);
			TakeArchiveOffline();
			await a.ScanAsync(false);
			await a.ScanAsync(true);
			await a.RebuildAsync();
			Assert.Equal(new[] { Old1, Today }, a.Days);
			Assert.Equal(cache, File.ReadAllLines(cacheFile));
			Assert.False(a.Availability.IsAvailable(true));

			// Back online: the skipped full rescan happens at the next periodic (partial) rescan, finding an old day added meanwhile.
			BringArchiveBack();
			AddBundle(Old2);
			await a.ScanAsync(false);
			Assert.Equal(new[] { Old1, Old2, Today }, a.Days);
			Assert.True(a.Availability.LastKnown);
		}

		[Fact]
		public async Task EmptyMountPointCountsAsOffline()
		{
			AddBundle(Old1);
			CameraArchive a = NewArchive();
			await a.InitializeAsync();
			// The share is unmounted: its mount point is an empty local folder.
			Directory.Move(camDir, Path.Combine(root, "cam1-away"));
			Assert.Empty(Directory.EnumerateFileSystemEntries(ArchiveRoot));
			await a.ScanAsync(true);
			Assert.Equal(new[] { Old1 }, a.Days);
			Assert.False(a.ForgetIfMissing(Old1));
			Assert.Equal(new[] { Old1 }, a.Days);
		}

		[Fact]
		public async Task OfflineArchiveDoesNotForgetDaysAndKeepsShowingTheLatestImage()
		{
			await AddImage(Old1, "080000");
			await AddImage(Old2, "090000");
			await AddImage(Today, "100000");
			CameraArchive a = NewArchive();
			await a.InitializeAsync();
			(DateOnly? day, BundleIndex.Entry e) = await a.GetLatestAsync();
			Assert.Equal(Today, day);
			store.ClearCaches();
			TakeArchiveOffline();
			// Every request finds nothing, as on an offline share; none of it may remove days.
			for (int i = 0; i < 3; i++)
			{
				(day, e) = await a.GetLatestAsync();
				Assert.Equal(Today, day);
				Assert.Equal(Today.ToString("yyyyMMdd") + "100000", e.Timestamp);
				(_, BundleIndex.Entry found) = await a.FindImageAsync(Old2.ToString("yyyyMMdd") + "090000");
				Assert.Null(found);
			}
			Assert.Equal(new[] { Old1, Old2, Today }, a.Days);
			BringArchiveBack();
			(_, BundleIndex.Entry back) = await a.FindImageAsync(Old2.ToString("yyyyMMdd") + "090000");
			Assert.NotNull(back);
		}

		[Fact]
		public async Task DeletedNewestDayIsStillForgottenWhileTheArchiveIsOnline()
		{
			await AddImage(Old1, "080000");
			await AddImage(Old2, "090000");
			CameraArchive a = NewArchive();
			await a.InitializeAsync();
			store.ClearCaches();
			DeleteBundle(Old2);
			(DateOnly? day, _) = await a.GetLatestAsync();
			Assert.Equal(Old1, day);
			Assert.Equal(new[] { Old1 }, a.Days);
		}

		[Fact]
		public void RecentMonthsCoverAboutAMonthBackAndTwoDaysAhead()
		{
			Assert.Equal(new List<(int, int)>() { (2026, 2), (2026, 3) }, CameraArchive.RecentMonths(new DateTime(2026, 3, 20, 12, 0, 0, DateTimeKind.Utc)));
			Assert.Equal(new List<(int, int)>() { (2026, 11), (2026, 12), (2027, 1) }, CameraArchive.RecentMonths(new DateTime(2026, 12, 31, 0, 0, 0, DateTimeKind.Utc)));
			Assert.Equal(new List<(int, int)>() { (2026, 1), (2026, 2), (2026, 3) }, CameraArchive.RecentMonths(new DateTime(2026, 3, 1, 0, 0, 0, DateTimeKind.Utc)));
		}
	}
}
