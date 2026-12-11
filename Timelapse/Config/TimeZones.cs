using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;

namespace Timelapse.Config
{
	/// <summary>Time zone lookup that accepts IANA and Windows IDs on every platform.</summary>
	public static class TimeZones
	{
		private static readonly ConcurrentDictionary<string, TimeZoneInfo> cache = new ConcurrentDictionary<string, TimeZoneInfo>(StringComparer.Ordinal);

		/// <summary>Finds a time zone by IANA or Windows ID.  Returns null if not found.</summary>
		public static TimeZoneInfo Find(string id)
		{
			if (string.IsNullOrWhiteSpace(id) || id.Length > 100)
				return null;
			if (cache.TryGetValue(id, out TimeZoneInfo tz))
				return tz;
			try
			{
				tz = TimeZoneInfo.FindSystemTimeZoneById(id);
			}
			catch
			{
				tz = null;
				if (TimeZoneInfo.TryConvertWindowsIdToIanaId(id, out string iana))
					try { tz = TimeZoneInfo.FindSystemTimeZoneById(iana); } catch { }
				else if (TimeZoneInfo.TryConvertIanaIdToWindowsId(id, out string win))
					try { tz = TimeZoneInfo.FindSystemTimeZoneById(win); } catch { }
			}
			if (tz != null)
				cache[id] = tz;
			return tz;
		}

		/// <summary>Converts a Windows time zone ID to IANA if possible, otherwise returns the input.</summary>
		public static string ToIana(string id)
		{
			if (!string.IsNullOrWhiteSpace(id) && TimeZoneInfo.TryConvertWindowsIdToIanaId(id, out string iana))
				return iana;
			return id;
		}

		/// <summary>The IANA ID of the server's local time zone (or its native ID if no IANA equivalent is known).</summary>
		public static string LocalIanaId
		{
			get
			{
				TimeZoneInfo local = TimeZoneInfo.Local;
				if (local.HasIanaId)
					return local.Id;
				return ToIana(local.Id);
			}
		}

		/// <summary>Sorted IANA time zone IDs for the admin console's picker.</summary>
		public static List<string> ListIanaIds()
		{
			SortedSet<string> ids = new SortedSet<string>(StringComparer.Ordinal);
			foreach (TimeZoneInfo tz in TimeZoneInfo.GetSystemTimeZones())
			{
				string id = tz.HasIanaId ? tz.Id : ToIana(tz.Id);
				if (!string.IsNullOrWhiteSpace(id))
					ids.Add(id);
			}
			return ids.ToList();
		}
	}
}
