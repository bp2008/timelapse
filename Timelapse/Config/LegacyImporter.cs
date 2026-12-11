using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Xml;
using System.Xml.Linq;

namespace Timelapse.Config
{
	/// <summary>
	/// <para>Converts the XML "Config.cfg" of the previous version of Timelapse (TimelapseService) into new settings.</para>
	/// <para>Imported: site title and heading, trusted proxies, and every camera that stored its own images (type FTP): name,
	/// ID, upload folder, time stamp rules, time zone, visibility, stale message and IP allow-list.</para>
	/// <para>Not imported: user accounts and passwords (the new admin console has a single administrator with a hashed password),
	/// third-party-hosted cameras, per-camera styling, URL redirects and bandwidth throttling (all removed features).</para>
	/// </summary>
	public static class LegacyImporter
	{
		/// <summary>The result of converting a legacy configuration.</summary>
		public sealed class Result
		{
			public string Title;
			public string Heading;
			public List<string> TrustedProxies = new List<string>();
			public List<CameraSettings> Cameras = new List<CameraSettings>();
			/// <summary>The old image archive path (Storage settings are file-only, so this is informational unless imported from the command line).</summary>
			public string ImageArchivePath;
			public List<string> Warnings = new List<string>();
		}

		/// <summary>Maximum accepted size of a legacy configuration file.</summary>
		public const int MaxBytes = 4 * 1024 * 1024;

		/// <summary>Parses legacy XML.  DTDs and external entities are prohibited.</summary>
		public static Result Convert(string xml)
		{
			if (xml == null)
				throw new ArgumentNullException(nameof(xml));
			if (xml.Length > MaxBytes)
				throw new ArgumentException("The configuration file is too large.");
			XmlReaderSettings rs = new XmlReaderSettings()
			{
				DtdProcessing = DtdProcessing.Prohibit,
				XmlResolver = null,
				MaxCharactersInDocument = MaxBytes,
				MaxCharactersFromEntities = 0,
				IgnoreComments = true,
				IgnoreProcessingInstructions = true,
			};
			XDocument doc;
			using (StringReader sr = new StringReader(xml))
			using (XmlReader xr = XmlReader.Create(sr, rs))
				doc = XDocument.Load(xr, LoadOptions.None);

			XElement root = doc.Root;
			if (root == null || root.Name.LocalName != "TimelapseConfig")
				throw new ArgumentException("This does not look like a Timelapse Config.cfg file (expected a <TimelapseConfig> root element).");

			Result r = new Result();
			r.ImageArchivePath = Str(root, "imgArchivePath");
			XElement options = root.Element("options");
			r.Title = Str(options, "systemName");
			r.Heading = Str(options, "allPageHeading");
			foreach (string p in SplitList(Str(options, "TrustedProxyServers")))
				r.TrustedProxies.Add(p);
			if (!string.IsNullOrWhiteSpace(Str(options, "UrlRedirectList")))
				r.Warnings.Add("URL redirections were not imported (feature removed).");

			List<(int order, CameraSettings cam)> cams = new List<(int, CameraSettings)>();
			HashSet<string> ids = new HashSet<string>(StringComparer.Ordinal);
			XElement camerasEl = root.Element("cameras");
			if (camerasEl != null)
			{
				int index = 0;
				foreach (XElement c in camerasEl.Elements("CameraSpec"))
				{
					index++;
					string id = (Str(c, "id") ?? "").Trim().ToLowerInvariant();
					string name = (Str(c, "name") ?? "").Trim();
					string label = "Camera '" + (id.Length > 0 ? id : "#" + index) + "'";
					if (!string.Equals(Str(c, "type"), "FTP", StringComparison.OrdinalIgnoreCase))
					{
						r.Warnings.Add(label + " was skipped: third-party-hosted cameras are no longer supported.");
						continue;
					}
					if (!SettingsStore.IsValidCameraId(id))
					{
						r.Warnings.Add(label + " was skipped: camera IDs must be 1-64 lowercase letters or digits.");
						continue;
					}
					if (SettingsStore.ReservedIds.Contains(id))
					{
						r.Warnings.Add(label + " was skipped: the ID is reserved by the new web site's URL scheme.");
						continue;
					}
					if (!ids.Add(id))
					{
						r.Warnings.Add(label + " was skipped: duplicate ID.");
						continue;
					}
					bool enabled = Bool(c, "enabled", false);
					CameraSettings cs = new CameraSettings()
					{
						Id = id,
						Name = name.Length > 0 ? (name.Length > 100 ? name.Substring(0, 100) : name) : id,
						Visible = true,
						Listed = Bool(c, "showOnAllPage", true),
						TimestampSource = MapTimestampType(Str(c, "timestampType")),
						TimeZone = TimeZones.ToIana(Str(c, "timezone") ?? "") ?? "",
						StaleMessage = Truncate(Str(c, "allPageOverlayMessage"), 100),
						AllowedIpRanges = SplitList(Str(c, "ipWhitelist")).ToList(),
					};
					if (string.IsNullOrWhiteSpace(cs.StaleMessage))
						cs.StaleMessage = "Offline";
					if (TimeZones.Find(cs.TimeZone) == null)
					{
						r.Warnings.Add(label + ": time zone '" + Str(c, "timezone") + "' was not recognized; the server's time zone will be used.");
						cs.TimeZone = "";
					}
					if (cs.TimestampSource == TimestampSource.RegularExpression)
					{
						cs.TimestampRegex = Str(c, "timestamp_regex_input") ?? cs.TimestampRegex;
						cs.TimestampRegexGroups = new int[]
						{
							Group(c, "timestamp_regex_capture_year"), Group(c, "timestamp_regex_capture_month"), Group(c, "timestamp_regex_capture_day"),
							Group(c, "timestamp_regex_capture_hour"), Group(c, "timestamp_regex_capture_minute"), Group(c, "timestamp_regex_capture_second"),
						};
						string err = TimestampRules.ValidateRegex(cs.TimestampRegex, cs.TimestampRegexGroups);
						if (err != null)
						{
							r.Warnings.Add(label + ": the timestamp regular expression could not be used (" + err + "); switched to the file's modified time.");
							cs.TimestampSource = TimestampSource.FileModified;
						}
					}
					if (enabled)
					{
						cs.DumpFolder = ConvertDumpFolder(Str(c, "path_imgdump"));
						if (cs.DumpFolder.Length == 0)
							r.Warnings.Add(label + ": upload folder '" + Str(c, "path_imgdump") + "' could not be converted to a folder under the image dump root; set it manually.");
					}
					else
						r.Warnings.Add(label + " was disabled, so it was imported without an upload folder (its archive remains viewable).");
					cams.Add((Int(c, "order", index), cs));
				}
			}
			r.Cameras = cams.OrderBy(t => t.order).Select(t => t.cam).ToList();
			return r;
		}

		/// <summary>
		/// Old upload paths were relative to the old program folder, typically "Images/imgdump/{name}".  Returns the part
		/// below "imgdump" (to be placed under the new image dump root), or "" if the path can not be converted.
		/// </summary>
		internal static string ConvertDumpFolder(string oldPath)
		{
			if (string.IsNullOrWhiteSpace(oldPath))
				return "";
			string p = oldPath.Trim().Replace('\\', '/').TrimStart('/');
			const string prefix = "Images/imgdump/";
			if (p.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
				p = p.Substring(prefix.Length);
			else
			{
				int i = p.IndexOf("/imgdump/", StringComparison.OrdinalIgnoreCase);
				if (i >= 0)
					p = p.Substring(i + "/imgdump/".Length);
			}
			p = p.Trim('/');
			return SettingsStore.IsSafeRelativePath(p) ? p : "";
		}

		private static TimestampSource MapTimestampType(string s)
		{
			switch (s)
			{
				case "File_Created": return TimestampSource.FileCreated;
				case "File_Modified": return TimestampSource.FileModified;
				case "Regular_Expression": return TimestampSource.RegularExpression;
				case "DateTime_FromBinary": return TimestampSource.DateTimeBinary;
				case "DateTime_FromBinary_With_Temp_F": return TimestampSource.DateTimeBinaryWithTempF;
				default: return TimestampSource.FileCreated; // The old default.
			}
		}

		private static IEnumerable<string> SplitList(string s)
		{
			if (string.IsNullOrWhiteSpace(s))
				return Enumerable.Empty<string>();
			return s.Split(new char[] { ',', ';', '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
		}

		private static string Str(XElement parent, string name)
		{
			return parent?.Element(name)?.Value;
		}

		private static bool Bool(XElement parent, string name, bool dflt)
		{
			string s = Str(parent, name);
			return bool.TryParse(s?.Trim(), out bool b) ? b : dflt;
		}

		private static int Int(XElement parent, string name, int dflt)
		{
			string s = Str(parent, name);
			return int.TryParse(s?.Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int i) ? i : dflt;
		}

		private static int Group(XElement parent, string name)
		{
			int g = Int(parent, name, -1);
			return g < 1 ? -1 : g;
		}

		private static string Truncate(string s, int max)
		{
			if (s == null)
				return null;
			s = s.Trim();
			return s.Length > max ? s.Substring(0, max) : s;
		}
	}
}
