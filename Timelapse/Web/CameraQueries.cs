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

		/// <summary>Lists the frames of a day.  Returns an empty list if the day has no bundle.</summary>
		public static async Task<DayFrames> GetDayFramesAsync(CameraArchive a, DateOnly day, CancellationToken ct)
		{
			DayFrames r = new DayFrames();
			if (!a.HasDay(day))
				return r;
			BundleIndex idx = await a.GetDayIndexAsync(day, ct).ConfigureAwait(false);
			if (idx == null)
			{
				a.ForgetDay(day); // the bundle was removed outside Timelapse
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
}
