using System;
using System.Globalization;

namespace Timelapse.Storage
{
	/// <summary>
	/// Helpers for bundle item names ("keys").  A key is <c>yyyyMMddHHmmss</c>, optionally followed by a space and a temperature
	/// in degrees Fahrenheit (e.g. <c>20261211102000 41.5</c>).  The 14-digit prefix is called the "timestamp" here.
	/// </summary>
	public static class BundleKey
	{
		/// <summary>Builds a key from a camera-local timestamp and optional temperature.</summary>
		public static string Make(DateTime t, string tempF)
		{
			string k = t.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture);
			if (!string.IsNullOrWhiteSpace(tempF))
				k += " " + tempF;
			return k;
		}

		/// <summary>Returns the 14-character timestamp prefix of a key, or null if the key does not start with 14 digits.</summary>
		public static string TimestampOf(string key)
		{
			if (key == null || key.Length < 14)
				return null;
			for (int i = 0; i < 14; i++)
				if (key[i] < '0' || key[i] > '9')
					return null;
			if (key.Length > 14 && key[14] != ' ')
				return null;
			return key.Substring(0, 14);
		}

		/// <summary>Returns the temperature part of a key, or null.</summary>
		public static string TemperatureOf(string key)
		{
			if (key == null || key.Length <= 15 || key[14] != ' ')
				return null;
			return key.Substring(15);
		}

		/// <summary>Returns true if the string is exactly 14 digits forming a valid date and time.</summary>
		public static bool TryParseTimestamp(string ts, out DateTime value)
		{
			value = default;
			if (ts == null || ts.Length != 14)
				return false;
			return DateTime.TryParseExact(ts, "yyyyMMddHHmmss", CultureInfo.InvariantCulture, DateTimeStyles.None, out value);
		}

		/// <summary>Returns true if the string is exactly 8 digits forming a valid date (yyyyMMdd).</summary>
		public static bool TryParseDay(string s, out DateOnly day)
		{
			day = default;
			if (s == null)
				return false;
			if (s.Length == 10 && s[4] == '-' && s[7] == '-')
				s = s.Substring(0, 4) + s.Substring(5, 2) + s.Substring(8, 2);
			if (s.Length != 8)
				return false;
			foreach (char c in s)
				if (c < '0' || c > '9')
					return false;
			return DateOnly.TryParseExact(s, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out day);
		}

		/// <summary>Formats a day as yyyy-MM-dd.</summary>
		public static string FormatDay(DateOnly d) => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
	}
}
