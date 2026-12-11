using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BPUtil;

namespace Timelapse.Storage
{
	/// <summary>
	/// <para>One camera's folder in the image archive: <c>{archive}/{cameraId}/{yyyy}/{MM}/{dd}.bdl</c>, one bundle per day.</para>
	/// <para>Keeps a sorted list of the days that have bundles so that "previous/next day" and "latest image" never require
	/// walking the directory tree during a request.</para>
	/// </summary>
	public sealed class CameraArchive
	{
		/// <summary>Camera ID.</summary>
		public readonly string CameraId;
		/// <summary>Absolute path of the camera's archive folder, with a trailing separator.</summary>
		public readonly string Dir;
		private readonly BundleStore store;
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

		public CameraArchive(string cameraId, string dir, BundleStore store)
		{
			CameraId = cameraId;
			Dir = dir;
			this.store = store;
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

		/// <summary>Walks the camera's folder and rebuilds the day list.</summary>
		public async Task ScanAsync(CancellationToken ct = default)
		{
			await scanLock.WaitAsync(ct).ConfigureAwait(false);
			try
			{
				DateOnly[] found = await Task.Run(() => ScanDisk(ct), ct).ConfigureAwait(false);
				lock (daysLock)
					days = found;
				Scanned = true;
				LastScanUtc = DateTime.UtcNow;
			}
			finally
			{
				firstScan.TrySetResult();
				scanLock.Release();
			}
		}

		private DateOnly[] ScanDisk(CancellationToken ct)
		{
			List<DateOnly> list = new List<DateOnly>();
			DirectoryInfo root = new DirectoryInfo(Dir);
			if (!root.Exists)
				return Array.Empty<DateOnly>();
			foreach (DirectoryInfo yd in root.EnumerateDirectories())
			{
				ct.ThrowIfCancellationRequested();
				if (!IsDigits(yd.Name, 4) || !int.TryParse(yd.Name, NumberStyles.None, CultureInfo.InvariantCulture, out int y) || y < 1)
					continue;
				foreach (DirectoryInfo md in yd.EnumerateDirectories())
				{
					if (!IsDigits(md.Name, 2) || !int.TryParse(md.Name, NumberStyles.None, CultureInfo.InvariantCulture, out int m) || m < 1 || m > 12)
						continue;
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
			}
			list.Sort();
			return list.ToArray();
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
		/// bundles).  Returns (null, null) if none found.
		/// </summary>
		public async Task<(DateOnly? day, BundleIndex.Entry entry)> GetLatestAsync(int maxDaysToSearch = 10, CancellationToken ct = default)
		{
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
					return (null, null);
				}
				BundleIndex.Entry last = idx?.Last;
				if (last != null)
					return (d[i], last);
			}
			return (null, null);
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
			BundleIndex.Entry e = idx?.FindByTimestamp(timestamp);
			return e == null ? (null, null) : (path, e);
		}

		/// <summary>Reads an image's bytes (cached).</summary>
		public Task<byte[]> ReadImageAsync(string path, BundleIndex.Entry entry, CancellationToken ct = default)
		{
			return store.GetItemAsync(path, entry, ct);
		}

		/// <summary>Appends images to a day's bundle.  Returns names that were skipped because they already existed.</summary>
		public Task<List<string>> AppendAsync(string path, IReadOnlyList<KeyValuePair<string, byte[]>> items, CancellationToken ct = default)
		{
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
