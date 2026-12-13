using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using BPUtil;

namespace Timelapse.Storage
{
	/// <summary>
	/// <para>One camera's folder in the image archive: <c>{archive}/{cameraId}/{yyyy}/{MM}/{dd}.bdl</c>, one bundle per day.</para>
	/// <para>Keeps a sorted list of the days that have bundles so that "previous/next day" and "latest image" never require
	/// walking the directory tree during a request.</para>
	/// <para>The list is saved to a cache file in the data folder, so after a restart the archive does not have to be walked
	/// again.  Periodic rescans only look at recent months (ingested images are added as they arrive); a full rescan happens
	/// when there is no usable cache file or when caches are cleared (after files were changed outside Timelapse).</para>
	/// <para>While the image archive can't be read (an offline network share or disk, see <see cref="ArchiveAvailability"/>),
	/// the day list never loses days: scans are skipped (a skipped full scan runs once the archive is back) and bundles that
	/// can't be found are not forgotten.</para>
	/// </summary>
	public sealed class CameraArchive
	{
		/// <summary>Camera ID.</summary>
		public readonly string CameraId;
		/// <summary>Absolute path of the camera's archive folder, with a trailing separator.</summary>
		public readonly string Dir;
		private readonly BundleStore store;
		/// <summary>Path of the day-list cache file, or null to not cache.</summary>
		private readonly string cacheFile;
		private readonly object cacheFileLock = new object();
		private const string CacheHeader = "timelapse-days 1";
		private volatile DateOnly[] days = Array.Empty<DateOnly>();
		private readonly object daysLock = new object();
		private readonly SemaphoreSlim scanLock = new SemaphoreSlim(1, 1);
		/// <summary>True once the first scan has completed.</summary>
		public bool Scanned { get; private set; }
		/// <summary>When the last scan completed (UTC).</summary>
		public DateTime LastScanUtc { get; private set; }
		private readonly TaskCompletionSource firstScan = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		/// <summary>Completes when the first scan has finished (successfully or not).</summary>
		public Task FirstScan => firstScan.Task;
		/// <summary>Whether the image archive folder can be read (shared by the cameras of one archive).</summary>
		public readonly ArchiveAvailability Availability;
		/// <summary>True when a full scan was skipped because the archive couldn't be read: the next scan is a full one.</summary>
		private volatile bool fullScanPending;
		/// <summary>The newest image last found, shown while the archive can't be read.</summary>
		private volatile LatestImage lastLatest;

		private sealed class LatestImage
		{
			public DateOnly Day;
			public BundleIndex.Entry Entry;
		}

		public CameraArchive(string cameraId, string dir, BundleStore store, string cacheFile = null, ArchiveAvailability availability = null)
		{
			CameraId = cameraId;
			Dir = dir;
			this.store = store;
			this.cacheFile = cacheFile;
			Availability = availability ?? ArchiveAvailability.ForCameraDir(dir);
		}

		/// <summary>Path of the bundle for a day.</summary>
		public string BundlePath(DateOnly day)
		{
			return Dir + day.Year.ToString("0000", CultureInfo.InvariantCulture) + Path.DirectorySeparatorChar
				+ day.Month.ToString("00", CultureInfo.InvariantCulture) + Path.DirectorySeparatorChar
				+ day.Day.ToString("00", CultureInfo.InvariantCulture) + ".bdl";
		}

		/// <summary>Snapshot of days that have a bundle, ascending.</summary>
		public DateOnly[] Days => days;

		/// <summary>True if the most recent full scan came from the cache file rather than the disk.</summary>
		public bool LoadedFromCache { get; private set; }

		/// <summary>
		/// Makes the day list available: from the cache file if it is usable (then rescans recent months), otherwise by walking
		/// the whole camera folder.
		/// </summary>
		public async Task InitializeAsync(CancellationToken ct = default)
		{
			DateOnly[] cached = null;
			try
			{
				cached = await Task.Run(ReadCacheFile, ct).ConfigureAwait(false);
			}
			catch (OperationCanceledException) { throw; }
			catch (Exception ex)
			{
				Logger.Debug(ex, "Reading the day cache of camera " + CameraId);
			}
			if (cached == null)
			{
				await ScanAsync(true, ct).ConfigureAwait(false);
				return;
			}
			lock (daysLock)
				days = cached;
			LoadedFromCache = true;
			Scanned = true;
			LastScanUtc = DateTime.UtcNow;
			firstScan.TrySetResult();
			await ScanAsync(false, ct).ConfigureAwait(false);
		}

		/// <summary>
		/// Rescans the camera folder and updates the day list (and its cache file).  A full scan walks every year and month;
		/// otherwise only the months around today are listed and the rest of the list is kept.  Nothing changes while the
		/// archive can't be read; a full scan skipped for that reason is done by the next scan instead.
		/// </summary>
		public async Task ScanAsync(bool full, CancellationToken ct = default)
		{
			await scanLock.WaitAsync(ct).ConfigureAwait(false);
			try
			{
				full |= fullScanPending;
				if (!Availability.IsAvailable(true))
				{
					if (full)
						fullScanPending = true;
					Availability.NoteHeldBack((full ? "full" : "recent months") + " rescan of camera " + CameraId);
					return;
				}
				if (full)
				{
					DateOnly[] found = await Task.Run(() => ScanDisk(null, ct), ct).ConfigureAwait(false);
					if (!StillAvailable(true))
						return;
					lock (daysLock)
						days = found;
					LoadedFromCache = false;
					fullScanPending = false;
				}
				else
				{
					List<(int y, int m)> months = RecentMonths(DateTime.UtcNow);
					DateOnly[] found = await Task.Run(() => ScanDisk(months, ct), ct).ConfigureAwait(false);
					if (!StillAvailable(false))
						return;
					lock (daysLock)
					{
						// Days already known outside the rescanned months are kept; inside them, the disk is authoritative.
						List<DateOnly> merged = days.Where(d => !months.Contains((d.Year, d.Month))).Concat(found).ToList();
						merged.Sort();
						days = merged.ToArray();
					}
				}
				Scanned = true;
				LastScanUtc = DateTime.UtcNow;
				WriteCacheFile();
			}
			finally
			{
				firstScan.TrySetResult();
				scanLock.Release();
			}
		}

		/// <summary>
		/// After a scan: false if the archive became unreadable meanwhile (folders that vanished mid-scan would look empty), in
		/// which case the result must be discarded.
		/// </summary>
		private bool StillAvailable(bool full)
		{
			if (Availability.IsAvailable(true))
				return true;
			if (full)
				fullScanPending = true;
			Availability.NoteHeldBack("the result of a rescan of camera " + CameraId);
			return false;
		}

		/// <summary>True while <see cref="RebuildAsync"/> is running.</summary>
		public bool Rebuilding => rebuilding > 0;
		private int rebuilding;

		/// <summary>
		/// Deletes the cache file and walks the whole camera folder again.  While the archive can't be read, the cache file is
		/// kept and the walk happens once it is back.
		/// </summary>
		public async Task RebuildAsync(CancellationToken ct = default)
		{
			Interlocked.Increment(ref rebuilding);
			try
			{
				if (Availability.IsAvailable(true))
					DeleteCacheFile();
				await ScanAsync(true, ct).ConfigureAwait(false);
			}
			finally
			{
				Interlocked.Decrement(ref rebuilding);
			}
		}

		/// <summary>The months a partial rescan covers: from about a month before <paramref name="utcNow"/> to a couple of days after it.</summary>
		public static List<(int y, int m)> RecentMonths(DateTime utcNow)
		{
			// Camera dates are local to each camera, so allow a margin of a couple of days on both sides of today (UTC).
			List<(int y, int m)> list = new List<(int y, int m)>();
			for (DateTime t = utcNow.Date.AddDays(-35); t <= utcNow.Date.AddDays(2); t = t.AddDays(1))
				if (!list.Contains((t.Year, t.Month)))
					list.Add((t.Year, t.Month));
			return list;
		}

		/// <summary>Lists days with non-empty bundles, either everywhere or only in the given months.</summary>
		private DateOnly[] ScanDisk(List<(int y, int m)> onlyMonths, CancellationToken ct)
		{
			List<DateOnly> list = new List<DateOnly>();
			DirectoryInfo root = new DirectoryInfo(Dir);
			if (!root.Exists)
				return Array.Empty<DateOnly>();
			if (onlyMonths != null)
			{
				foreach ((int y, int m) in onlyMonths)
				{
					ct.ThrowIfCancellationRequested();
					DirectoryInfo md = new DirectoryInfo(Path.Combine(Dir, y.ToString("0000", CultureInfo.InvariantCulture), m.ToString("00", CultureInfo.InvariantCulture)));
					if (md.Exists)
						ScanMonth(md, y, m, list);
				}
			}
			else
			{
				foreach (DirectoryInfo yd in root.EnumerateDirectories())
				{
					ct.ThrowIfCancellationRequested();
					if (!IsDigits(yd.Name, 4) || !int.TryParse(yd.Name, NumberStyles.None, CultureInfo.InvariantCulture, out int y) || y < 1)
						continue;
					foreach (DirectoryInfo md in yd.EnumerateDirectories())
					{
						if (!IsDigits(md.Name, 2) || !int.TryParse(md.Name, NumberStyles.None, CultureInfo.InvariantCulture, out int m) || m < 1 || m > 12)
							continue;
						ScanMonth(md, y, m, list);
					}
				}
			}
			list.Sort();
			return list.ToArray();
		}

		private static void ScanMonth(DirectoryInfo md, int y, int m, List<DateOnly> list)
		{
			foreach (FileInfo f in md.EnumerateFiles("*.bdl"))
			{
				string n = Path.GetFileNameWithoutExtension(f.Name);
				if (!IsDigits(n, 2) || !int.TryParse(n, NumberStyles.None, CultureInfo.InvariantCulture, out int d))
					continue;
				if (d < 1 || d > DateTime.DaysInMonth(y, m) || f.Length == 0)
					continue;
				list.Add(new DateOnly(y, m, d));
			}
		}

		/// <summary>Reads the cache file.  Returns null if there is none, or it is unreadable or was made for another folder.</summary>
		private DateOnly[] ReadCacheFile()
		{
			if (cacheFile == null || !File.Exists(cacheFile))
				return null;
			string[] lines = File.ReadAllLines(cacheFile);
			if (lines.Length < 2 || lines[0] != CacheHeader || lines[1] != Dir)
				return null;
			DateOnly[] list = new DateOnly[lines.Length - 2];
			for (int i = 2; i < lines.Length; i++)
			{
				string l = lines[i];
				if (!IsDigits(l, 8) || !DateOnly.TryParseExact(l, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out list[i - 2]))
					return null;
				if (i > 2 && list[i - 2] <= list[i - 3])
					return null;
			}
			return list;
		}

		/// <summary>Saves the current day list to the cache file (errors are logged, not thrown).</summary>
		private void WriteCacheFile()
		{
			if (cacheFile == null)
				return;
			try
			{
				lock (cacheFileLock)
				{
					DateOnly[] d = days;
					StringBuilder sb = new StringBuilder(CacheHeader.Length + Dir.Length + d.Length * 9 + 4);
					sb.Append(CacheHeader).Append('\n').Append(Dir).Append('\n');
					foreach (DateOnly day in d)
						sb.Append(day.ToString("yyyyMMdd", CultureInfo.InvariantCulture)).Append('\n');
					Directory.CreateDirectory(Path.GetDirectoryName(cacheFile));
					AppPaths.WriteFileAtomic(cacheFile, Encoding.UTF8.GetBytes(sb.ToString()));
				}
			}
			catch (Exception ex)
			{
				Logger.Debug(ex, "Writing the day cache of camera " + CameraId);
			}
		}

		private void DeleteCacheFile()
		{
			if (cacheFile == null)
				return;
			try
			{
				lock (cacheFileLock)
					File.Delete(cacheFile);
			}
			catch (Exception ex)
			{
				Logger.Debug(ex, "Deleting the day cache of camera " + CameraId);
			}
		}

		private static bool IsDigits(string s, int len)
		{
			if (s.Length != len)
				return false;
			foreach (char c in s)
				if (c < '0' || c > '9')
					return false;
			return true;
		}

		/// <summary>Records that a day now has a bundle (called after ingesting).</summary>
		public void NoteDay(DateOnly day)
		{
			lock (daysLock)
			{
				DateOnly[] d = days;
				int i = Array.BinarySearch(d, day);
				if (i >= 0)
					return;
				i = ~i;
				DateOnly[] n = new DateOnly[d.Length + 1];
				Array.Copy(d, 0, n, 0, i);
				n[i] = day;
				Array.Copy(d, i, n, i + 1, d.Length - i);
				days = n;
			}
			WriteCacheFile();
		}

		/// <summary>
		/// Called when a day's bundle could not be found: forgets the day if the bundle was really removed (e.g. deleted outside
		/// Timelapse), which is only believed while the archive and the camera's folder can be read and the file is still
		/// absent.  Returns true if the day was forgotten.
		/// </summary>
		public bool ForgetIfMissing(DateOnly day)
		{
			if (!Availability.IsAvailable(true) || !Directory.Exists(Dir))
			{
				Availability.NoteHeldBack("the day " + day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + " of camera " + CameraId);
				return false;
			}
			if (File.Exists(BundlePath(day)))
				return false;
			ForgetDay(day);
			return true;
		}

		/// <summary>Removes a day from the list (see <see cref="ForgetIfMissing"/>).</summary>
		public void ForgetDay(DateOnly day)
		{
			lock (daysLock)
			{
				DateOnly[] d = days;
				int i = Array.BinarySearch(d, day);
				if (i < 0)
					return;
				DateOnly[] n = new DateOnly[d.Length - 1];
				Array.Copy(d, 0, n, 0, i);
				Array.Copy(d, i + 1, n, i, d.Length - i - 1);
				days = n;
			}
			Logger.Info("The bundle for " + day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + " of camera " + CameraId + " is missing; removed it from the day list.");
			WriteCacheFile();
		}

		/// <summary>True if the day has a bundle.</summary>
		public bool HasDay(DateOnly day) => Array.BinarySearch(days, day) >= 0;

		/// <summary>The nearest day with a bundle strictly before <paramref name="day"/>, or null.</summary>
		public DateOnly? PreviousDay(DateOnly day)
		{
			DateOnly[] d = days;
			int i = Array.BinarySearch(d, day);
			i = i >= 0 ? i - 1 : ~i - 1;
			return i >= 0 ? d[i] : null;
		}

		/// <summary>The nearest day with a bundle strictly after <paramref name="day"/>, or null.</summary>
		public DateOnly? NextDay(DateOnly day)
		{
			DateOnly[] d = days;
			int i = Array.BinarySearch(d, day);
			i = i >= 0 ? i + 1 : ~i;
			return i < d.Length ? d[i] : null;
		}

		/// <summary>Gets the index of a day's bundle, or null if there is none.</summary>
		public Task<BundleIndex> GetDayIndexAsync(DateOnly day, CancellationToken ct = default)
		{
			return store.GetIndexAsync(BundlePath(day), ct);
		}

		/// <summary>
		/// Finds the newest image.  Looks back through at most <paramref name="maxDaysToSearch"/> days with bundles (skipping empty
		/// bundles).  Returns (null, null) if none found.  While the archive can't be read, returns the newest image found
		/// before.
		/// </summary>
		public async Task<(DateOnly? day, BundleIndex.Entry entry)> GetLatestAsync(int maxDaysToSearch = 10, CancellationToken ct = default)
		{
			if (!Availability.IsAvailable())
				return LastLatest();
			DateOnly[] d = days;
			for (int i = d.Length - 1, n = 0; i >= 0 && n < maxDaysToSearch; i--, n++)
			{
				BundleIndex idx;
				try
				{
					idx = await GetDayIndexAsync(d[i], ct).ConfigureAwait(false);
				}
				catch (IOException ex)
				{
					Logger.Debug(ex, "Reading latest image of camera " + CameraId);
					return LastLatest();
				}
				if (idx == null)
				{
					if (!ForgetIfMissing(d[i]))
						return LastLatest(); // unreachable rather than deleted
					continue;
				}
				BundleIndex.Entry last = idx.Last;
				if (last != null)
				{
					lastLatest = new LatestImage() { Day = d[i], Entry = last };
					return (d[i], last);
				}
			}
			return (null, null);
		}

		private (DateOnly? day, BundleIndex.Entry entry) LastLatest()
		{
			LatestImage l = lastLatest;
			return l != null && HasDay(l.Day) ? (l.Day, l.Entry) : (null, null);
		}

		/// <summary>Finds the image with the given 14-digit timestamp.  Returns null if not found.</summary>
		public async Task<(string path, BundleIndex.Entry entry)> FindImageAsync(string timestamp, CancellationToken ct = default)
		{
			if (!BundleKey.TryParseTimestamp(timestamp, out DateTime t))
				return (null, null);
			DateOnly day = DateOnly.FromDateTime(t);
			if (!HasDay(day))
				return (null, null);
			string path = BundlePath(day);
			BundleIndex idx = await store.GetIndexAsync(path, ct).ConfigureAwait(false);
			if (idx == null)
				ForgetIfMissing(day);
			BundleIndex.Entry e = idx?.FindByTimestamp(timestamp);
			return e == null ? (null, null) : (path, e);
		}

		/// <summary>Reads an image's bytes (cached).</summary>
		public Task<byte[]> ReadImageAsync(string path, BundleIndex.Entry entry, CancellationToken ct = default)
		{
			return store.GetItemAsync(path, entry, ct);
		}

		/// <summary>
		/// Appends images to a day's bundle.  Returns names that were skipped because they already existed.  Throws an
		/// <see cref="IOException"/> if the archive folder is missing and must not be created (see
		/// <see cref="ArchiveAvailability.MayCreateRoot"/>).
		/// </summary>
		public Task<List<string>> AppendAsync(string path, IReadOnlyList<KeyValuePair<string, byte[]>> items, CancellationToken ct = default)
		{
			if (!Availability.CanWrite())
				throw new DirectoryNotFoundException("The image archive folder " + Availability.Root + " is unavailable.");
			return store.AppendAsync(path, items, ct);
		}

		/// <summary>
		/// Asks the store to pre-load a day into the image cache in the background, starting at the given 14-digit timestamp
		/// (or the start of the day), and to keep reading ahead as playback continues.
		/// </summary>
		public void WarmDay(DateOnly day, string fromTimestamp = null)
		{
			if (HasDay(day))
				store.RequestWarm(BundlePath(day), fromTimestamp);
		}
	}
}
