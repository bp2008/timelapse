using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Timelapse.Config;
using Timelapse.Storage;

namespace Timelapse.Web
{
	/// <summary>
	/// Read-only queries about camera archives, shared by the public and admin APIs.
	/// </summary>
	public sealed class CameraQueries
	{
		private readonly ArchiveManager archives;
		/// <summary>How long a request will wait for a camera's first archive scan to finish.</summary>
		private static readonly TimeSpan FirstScanWait = TimeSpan.FromSeconds(20);

		public CameraQueries(ArchiveManager archives)
		{
			this.archives = archives;
		}

		/// <summary>Gets a camera's archive, waiting (briefly) for its first scan.  Returns null if the scan has not finished in time.</summary>
		public async Task<CameraArchive> GetArchiveAsync(CameraRuntime cam, CancellationToken ct)
		{
			CameraArchive a = archives.Get(cam);
			if (!a.FirstScan.IsCompleted)
			{
				Task done = await Task.WhenAny(a.FirstScan, Task.Delay(FirstScanWait, ct)).ConfigureAwait(false);
				if (done != a.FirstScan)
					return null;
			}
			return a;
		}

		/// <summary>Information about a camera's newest image.</summary>
		public sealed class LatestInfo
		{
			/// <summary>14-digit camera-local timestamp, or null if the camera has no images.</summary>
			public string Timestamp;
			/// <summary>Temperature recorded with the image, or null.</summary>
			public string Temperature;
			/// <summary>Image time in UTC, or null.</summary>
			public DateTime? Utc;
			/// <summary>True if the newest image is older than the camera's stale threshold (or there is none).</summary>
			public bool Stale;
		}

		/// <summary>Gets a camera's newest image.</summary>
		public async Task<LatestInfo> GetLatestAsync(CameraRuntime cam, CancellationToken ct)
		{
			LatestInfo info = new LatestInfo();
			CameraArchive a = await GetArchiveAsync(cam, ct).ConfigureAwait(false);
			if (a != null)
			{
				(DateOnly? _, BundleIndex.Entry e) = await a.GetLatestAsync(10, ct).ConfigureAwait(false);
				if (e != null && BundleKey.TryParseTimestamp(e.Timestamp, out DateTime local))
				{
					info.Timestamp = e.Timestamp;
					info.Temperature = BundleKey.TemperatureOf(e.Key);
					info.Utc = CameraLocalToUtc(cam, local);
				}
			}
			double staleHours = cam.Settings.StaleAfterHours;
			if (info.Utc == null)
				info.Stale = true;
			else if (staleHours > 0)
				info.Stale = DateTime.UtcNow - info.Utc.Value > TimeSpan.FromHours(staleHours);
			return info;
		}

		/// <summary>Converts a camera-local wall-clock time to UTC, tolerating times that fall in a DST gap.</summary>
		public static DateTime CameraLocalToUtc(CameraRuntime cam, DateTime local)
		{
			local = DateTime.SpecifyKind(local, DateTimeKind.Unspecified);
			if (cam.TimeZone.IsInvalidTime(local))
				local = local.AddHours(1);
			try
			{
				return TimeZoneInfo.ConvertTimeToUtc(local, cam.TimeZone);
			}
			catch (ArgumentException)
			{
				return DateTime.SpecifyKind(local, DateTimeKind.Utc);
			}
		}

		/// <summary>
		/// Days with images as a map of "yyyy-MM" to a bitmask where bit (d-1) is set if day d has images.
		/// </summary>
		public static SortedDictionary<string, int> GetMonthMasks(CameraArchive a)
		{
			SortedDictionary<string, int> months = new SortedDictionary<string, int>(StringComparer.Ordinal);
			foreach (DateOnly d in a.Days)
			{
				string k = d.ToString("yyyy-MM", CultureInfo.InvariantCulture);
				months.TryGetValue(k, out int m);
				months[k] = m | (1 << (d.Day - 1));
			}
			return months;
		}

		/// <summary>The frames of one day.</summary>
		public sealed class DayFrames
		{
			/// <summary>Times of day ("HHmmss"), ascending, without duplicates.</summary>
			public List<string> Frames = new List<string>();
			/// <summary>Temperatures aligned with <see cref="Frames"/>, or null if no frame has one.</summary>
			public List<string> Temps;
		}

		/// <summary>One page of a frame list for video export: see <see cref="GetExportFramesAsync"/>.</summary>
		public sealed class ExportFrames
		{
			/// <summary>14-digit timestamps, ascending.</summary>
			public List<string> Frames = new List<string>();
			/// <summary>Approximate total size of the listed images in bytes.</summary>
			public long Bytes;
			/// <summary>Where the next page starts (a 14-digit timestamp to pass as the next "from"), or null if this was the last page.</summary>
			public string Next;
		}

		/// <summary>
		/// A page holds at least one day, then stops before the day that would exceed either limit, or once reading has taken
		/// <see cref="ExportPageMilliseconds"/> (day indexes not yet in memory are read from disk, which can be slow), so the
		/// visitor sees the count grow while a long range is listed.
		/// </summary>
		public const int ExportPageFrames = 20000, ExportPageDays = 400, ExportPageMilliseconds = 500;

		/// <summary>
		/// Lists the frames from <paramref name="from"/> to <paramref name="to"/> (inclusive) that a video export shows: all of
		/// them, or one per hour or day (see <see cref="FrameSelection"/>).  Long ranges are split into pages.
		/// </summary>
		public static async Task<ExportFrames> GetExportFramesAsync(CameraArchive a, DateTime from, DateTime to, string step, int atSeconds, CancellationToken ct)
		{
			ExportFrames r = new ExportFrames();
			string fromTs = from.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture), toTs = to.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture);
			DateOnly fromDay = DateOnly.FromDateTime(from), toDay = DateOnly.FromDateTime(to);
			DateOnly[] days = a.Days;
			int i = Array.BinarySearch(days, fromDay);
			if (i < 0)
				i = ~i;
			int daysRead = 0;
			long started = Environment.TickCount64;
			List<string> hms = new List<string>();
			List<long> spans = new List<long>();
			for (; i < days.Length && days[i] <= toDay; i++)
			{
				if (daysRead > 0 && (r.Frames.Count >= ExportPageFrames || daysRead >= ExportPageDays
					|| Environment.TickCount64 - started >= ExportPageMilliseconds))
				{
					r.Next = days[i].ToString("yyyyMMdd", CultureInfo.InvariantCulture) + "000000";
					break;
				}
				daysRead++;
				BundleIndex idx = await a.GetDayIndexAsync(days[i], ct).ConfigureAwait(false);
				if (idx == null)
					continue;
				string prefix = days[i].ToString("yyyyMMdd", CultureInfo.InvariantCulture);
				hms.Clear();
				spans.Clear();
				foreach (BundleIndex.Entry e in idx.Entries)
				{
					string ts = e.Timestamp;
					if (ts == null || ts.Length != 14 || !ts.StartsWith(prefix, StringComparison.Ordinal)
						|| string.CompareOrdinal(ts, fromTs) < 0 || string.CompareOrdinal(ts, toTs) > 0)
						continue;
					string t = ts.Substring(8, 6);
					if (hms.Count > 0 && hms[^1] == t)
						continue; // same time stored twice (e.g. with and without a temperature): the viewer shows the first
					hms.Add(t);
					spans.Add(e.Span);
				}
				foreach (int k in FrameSelection.Select(hms, step, atSeconds))
				{
					r.Frames.Add(prefix + hms[k]);
					r.Bytes += spans[k];
				}
			}
			return r;
		}

		/// <summary>Lists the frames of a day.  Returns an empty list if the day has no bundle.</summary>
		public static async Task<DayFrames> GetDayFramesAsync(CameraArchive a, DateOnly day, CancellationToken ct)
		{
			DayFrames r = new DayFrames();
			if (!a.HasDay(day))
				return r;
			BundleIndex idx = await a.GetDayIndexAsync(day, ct).ConfigureAwait(false);
			if (idx == null)
			{
				a.ForgetIfMissing(day); // the bundle was removed outside Timelapse, or the archive is offline
				return r;
			}
			string prefix = day.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
			List<string> temps = new List<string>();
			bool anyTemp = false;
			string last = null;
			foreach (BundleIndex.Entry e in idx.Entries)
			{
				string ts = e.Timestamp;
				if (ts == null || ts.Length != 14 || !ts.StartsWith(prefix, StringComparison.Ordinal))
					continue;
				string hms = ts.Substring(8, 6);
				if (hms == last)
					continue;
				last = hms;
				r.Frames.Add(hms);
				string t = BundleKey.TemperatureOf(e.Key);
				if (t != null)
					anyTemp = true;
				temps.Add(t);
			}
			if (anyTemp)
				r.Temps = temps;
			return r;
		}
	}

	/// <summary>
	/// Chooses the frames of one day that hourly or daily playback (or a video export) shows.  The same rules are in the
	/// public viewer's script (viewer.js): keep them in step.
	/// </summary>
	public static class FrameSelection
	{
		/// <summary>Every frame.</summary>
		public const string All = "all";
		/// <summary>One frame per clock hour: the one nearest to the target's minutes and seconds past the hour.</summary>
		public const string Hour = "hour";
		/// <summary>One frame per calendar day: the one nearest to the target time of day.</summary>
		public const string Day = "day";

		public static bool IsValidStep(string step) => step == All || step == Hour || step == Day;

		/// <summary>
		/// Indices of the chosen frames.  <paramref name="hms"/>: the day's times ("HHmmss"), ascending.
		/// <paramref name="atSeconds"/>: the target time as seconds since midnight (for hourly, only its minutes and seconds
		/// count).  Of two frames equally near the target, the earlier one is chosen.
		/// </summary>
		public static List<int> Select(IReadOnlyList<string> hms, string step, int atSeconds)
		{
			List<int> r = new List<int>();
			if (hms.Count == 0)
				return r;
			if (step == Day)
			{
				r.Add(Nearest(hms, 0, hms.Count, atSeconds));
				return r;
			}
			if (step == Hour)
			{
				int offset = ((atSeconds % 3600) + 3600) % 3600;
				for (int j = 0; j < hms.Count;)
				{
					int k = j;
					while (k < hms.Count && string.CompareOrdinal(hms[k], 0, hms[j], 0, 2) == 0)
						k++;
					r.Add(Nearest(hms, j, k, int.Parse(hms[j].AsSpan(0, 2), CultureInfo.InvariantCulture) * 3600 + offset));
					j = k;
				}
				return r;
			}
			for (int j = 0; j < hms.Count; j++)
				r.Add(j);
			return r;
		}

		private static int Nearest(IReadOnlyList<string> hms, int start, int end, int target)
		{
			int best = start, bestDiff = int.MaxValue;
			for (int k = start; k < end; k++)
			{
				int diff = Math.Abs(SecondsOf(hms[k]) - target);
				if (diff < bestDiff)
				{
					best = k;
					bestDiff = diff;
				}
			}
			return best;
		}

		/// <summary>Seconds since midnight of "HHmmss".</summary>
		public static int SecondsOf(string hms)
		{
			return int.Parse(hms.AsSpan(0, 2), CultureInfo.InvariantCulture) * 3600 + int.Parse(hms.AsSpan(2, 2), CultureInfo.InvariantCulture) * 60 + int.Parse(hms.AsSpan(4, 2), CultureInfo.InvariantCulture);
		}
	}
}
