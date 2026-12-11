using System;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using BPUtil;

namespace Timelapse.Config
{
	/// <summary>
	/// Determines the camera-local timestamp of an uploaded image file, according to the camera's <see cref="TimestampSource"/>.
	/// </summary>
	public static class TimestampRules
	{
		/// <summary>Regex options for admin-supplied timestamp patterns.  NonBacktracking rules out catastrophic backtracking.</summary>
		private const RegexOptions RxOptions = RegexOptions.NonBacktracking | RegexOptions.CultureInvariant;
		private static readonly TimeSpan RxTimeout = TimeSpan.FromMilliseconds(250);

		/// <summary>Compiles a timestamp regex.  Throws if invalid.</summary>
		public static Regex Compile(string pattern)
		{
			return new Regex(pattern, RxOptions, RxTimeout);
		}

		/// <summary>Returns an error message, or null if the pattern and group numbers are usable.</summary>
		public static string ValidateRegex(string pattern, int[] groups)
		{
			if (string.IsNullOrEmpty(pattern))
				return "A timestamp regular expression is required.";
			if (pattern.Length > 1000)
				return "The timestamp regular expression is too long.";
			Regex rx;
			try
			{
				rx = Compile(pattern);
			}
			catch (NotSupportedException ex)
			{
				return "The timestamp regular expression uses an unsupported construct (backreferences, lookarounds and atomic groups are not allowed): " + ex.Message;
			}
			catch (ArgumentException ex)
			{
				return "The timestamp regular expression is invalid: " + ex.Message;
			}
			if (groups == null || groups.Length != 6)
				return "Six capture group numbers are required (year, month, day, hour, minute, second).";
			int[] valid = rx.GetGroupNumbers();
			string[] names = { "year", "month", "day", "hour", "minute", "second" };
			for (int i = 0; i < 6; i++)
			{
				if (groups[i] == -1)
					continue;
				if (groups[i] < 1 || !valid.Contains(groups[i]))
					return "The capture group for the " + names[i] + " (" + groups[i] + ") does not exist in the regular expression.  Use -1 to take the value from the file time instead.";
			}
			return null;
		}

		/// <summary>
		/// Computes the camera-local timestamp for an uploaded file.
		/// </summary>
		/// <param name="cam">Camera.</param>
		/// <param name="fileName">File name (no directory).</param>
		/// <param name="creationUtc">File creation time (UTC).</param>
		/// <param name="modifiedUtc">File modified time (UTC).</param>
		/// <param name="tempF">(Output) Temperature embedded in the file name, or null.</param>
		public static DateTime GetLocalTimestamp(CameraRuntime cam, string fileName, DateTime creationUtc, DateTime modifiedUtc, out string tempF)
		{
			tempF = null;
			DateTime fallback = cam.ToCameraTime(creationUtc);
			switch (cam.Settings.TimestampSource)
			{
				case TimestampSource.FileCreated:
					return fallback;
				case TimestampSource.FileModified:
					return cam.ToCameraTime(modifiedUtc);
				case TimestampSource.DateTimeBinary:
				case TimestampSource.DateTimeBinaryWithTempF:
					{
						string name = StripExtension(fileName);
						if (cam.Settings.TimestampSource == TimestampSource.DateTimeBinaryWithTempF)
						{
							string[] parts = name.Split(' ');
							if (parts.Length >= 2)
							{
								name = parts[0];
								tempF = SanitizeTemperature(parts[1]);
							}
						}
						if (long.TryParse(name, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long binary))
						{
							try
							{
								DateTime dt = DateTime.FromBinary(binary);
								if (dt.Kind == DateTimeKind.Local)
									return cam.ToCameraTime(dt.ToUniversalTime());
								if (dt.Kind == DateTimeKind.Utc)
									return cam.ToCameraTime(dt);
								return DateTime.SpecifyKind(dt, DateTimeKind.Unspecified); // Already camera-local.
							}
							catch (ArgumentException) { }
						}
						Logger.Info("Camera '" + cam.Id + "': could not read a DateTime.ToBinary() timestamp from file name '" + fileName + "'. Using the file creation time.");
						return fallback;
					}
				case TimestampSource.RegularExpression:
					{
						Match m;
						try
						{
							m = cam.TimestampRegex?.Match(fileName);
						}
						catch (RegexMatchTimeoutException)
						{
							m = null;
						}
						if (m == null || !m.Success)
						{
							Logger.Info("Camera '" + cam.Id + "': timestamp regex did not match file name '" + fileName + "'. Using the file creation time.");
							return fallback;
						}
						int[] g = cam.Settings.TimestampRegexGroups;
						int[] v = { fallback.Year, fallback.Month, fallback.Day, fallback.Hour, fallback.Minute, fallback.Second };
						for (int i = 0; i < 6; i++)
						{
							if (g[i] == -1)
								continue;
							if (!int.TryParse(m.Groups[g[i]].Value, NumberStyles.None, CultureInfo.InvariantCulture, out v[i]))
							{
								Logger.Info("Camera '" + cam.Id + "': timestamp regex capture group " + g[i] + " is not a number in file name '" + fileName + "'. Using the file creation time.");
								return fallback;
							}
						}
						try
						{
							return new DateTime(v[0], v[1], v[2], v[3], v[4], v[5], DateTimeKind.Unspecified);
						}
						catch (ArgumentOutOfRangeException)
						{
							Logger.Info("Camera '" + cam.Id + "': file name '" + fileName + "' produced an invalid date. Using the file creation time.");
							return fallback;
						}
					}
				default:
					return fallback;
			}
		}

		private static string StripExtension(string fileName)
		{
			int dot = fileName.LastIndexOf('.');
			return dot > 0 ? fileName.Substring(0, dot) : fileName;
		}

		/// <summary>Returns the temperature string if it looks like a number (at most 8 characters of digits, '-' and '.'), otherwise null.</summary>
		public static string SanitizeTemperature(string t)
		{
			if (string.IsNullOrEmpty(t) || t.Length > 8)
				return null;
			foreach (char c in t)
				if (!((c >= '0' && c <= '9') || c == '-' || c == '.'))
					return null;
			return double.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out _) ? t : null;
		}
	}
}
