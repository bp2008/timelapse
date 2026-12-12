using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Text.RegularExpressions;
using BPUtil;
using Timelapse.Security;

namespace Timelapse.Config
{
	/// <summary>
	/// An immutable, pre-processed view of <see cref="Config.Settings"/> (parsed IP lists, compiled regexes, resolved paths).
	/// A new instance replaces the old one whenever settings change.
	/// </summary>
	public sealed class RuntimeConfig
	{
		/// <summary>The settings this snapshot was built from.  Treat as read-only.</summary>
		public readonly Settings Settings;
		/// <summary>Increments each time the active configuration is replaced (used to detect conflicting edits in the admin console).</summary>
		public long Revision { get; internal set; }
		/// <summary>Cameras in display order.</summary>
		public readonly IReadOnlyList<CameraRuntime> Cameras;
		private readonly Dictionary<string, CameraRuntime> camerasById;
		/// <summary>Proxies allowed to supply forwarding headers.</summary>
		public readonly IpAllowList TrustedProxies;
		/// <summary>Clients allowed to reach the admin console.</summary>
		public readonly IpAllowList AdminAllowed;
		/// <summary>Clients allowed to export videos on the public site.</summary>
		public readonly IpAllowList ExportAllowed;
		/// <summary>Absolute path of the image archive root, with a trailing separator.</summary>
		public readonly string ArchiveRoot;
		/// <summary>Absolute path of the image dump root, with a trailing separator.</summary>
		public readonly string DumpRoot;

		public RuntimeConfig(Settings s)
		{
			Settings = s;
			TrustedProxies = IpAllowList.Parse(s.Site.TrustedProxies);
			AdminAllowed = IpAllowList.Parse(s.Server.AdminAllowedIpRanges);
			ExportAllowed = IpAllowList.Parse(s.Site.ExportAllowedIpRanges);
			ArchiveRoot = WithSeparator(string.IsNullOrWhiteSpace(s.Storage.ImageArchivePath) ? AppPaths.DefaultImageArchiveDir : s.Storage.ImageArchivePath);
			DumpRoot = WithSeparator(string.IsNullOrWhiteSpace(s.Storage.ImageDumpRoot) ? AppPaths.DefaultImageDumpRoot : s.Storage.ImageDumpRoot);
			List<CameraRuntime> cams = new List<CameraRuntime>();
			camerasById = new Dictionary<string, CameraRuntime>(StringComparer.OrdinalIgnoreCase);
			foreach (CameraSettings c in s.Cameras)
			{
				CameraRuntime cr = new CameraRuntime(c, this);
				cams.Add(cr);
				camerasById[c.Id] = cr;
			}
			Cameras = cams;
		}

		/// <summary>Finds a camera by ID (case-insensitive).  Returns null if not found.</summary>
		public CameraRuntime GetCamera(string id)
		{
			if (string.IsNullOrEmpty(id) || id.Length > 64)
				return null;
			camerasById.TryGetValue(id, out CameraRuntime c);
			return c;
		}

		/// <summary>
		/// Finds a camera that the given client may see on the public site.  Returns null for unknown, hidden and forbidden
		/// cameras alike, so restricted cameras cannot be discovered by probing.
		/// </summary>
		public CameraRuntime GetPublicCamera(string id, IPAddress client)
		{
			CameraRuntime c = GetCamera(id);
			if (c == null || !c.Settings.Visible || !c.IsAllowed(client))
				return null;
			return c;
		}

		private static string WithSeparator(string path)
		{
			string full = Path.GetFullPath(path);
			if (!full.EndsWith(Path.DirectorySeparatorChar) && !full.EndsWith(Path.AltDirectorySeparatorChar))
				full += Path.DirectorySeparatorChar;
			return full;
		}
	}

	/// <summary>
	/// A camera's settings plus pre-processed values.
	/// </summary>
	public sealed class CameraRuntime
	{
		public readonly CameraSettings Settings;
		/// <summary>Lowercase camera ID.</summary>
		public string Id => Settings.Id;
		/// <summary>Client allow-list, or null if the camera is public.</summary>
		public readonly IpAllowList Allowed;
		/// <summary>True if the camera has an IP allow-list.</summary>
		public bool IsRestricted => Allowed != null;
		/// <summary>Compiled timestamp regex (only for <see cref="TimestampSource.RegularExpression"/>).</summary>
		public readonly Regex TimestampRegex;
		/// <summary>The camera's time zone.</summary>
		public readonly TimeZoneInfo TimeZone;
		/// <summary>Absolute path of the camera's upload folder, or null if the camera does not ingest.</summary>
		public readonly string DumpDir;
		/// <summary>Absolute path of the camera's archive folder, with a trailing separator.</summary>
		public readonly string ArchiveDir;

		public CameraRuntime(CameraSettings s, RuntimeConfig rc)
		{
			Settings = s;
			if (s.AllowedIpRanges.Count > 0)
				Allowed = IpAllowList.Parse(s.AllowedIpRanges);
			TimeZone = TimeZones.Find(s.TimeZone) ?? TimeZoneInfo.Local;
			if (s.TimestampSource == TimestampSource.RegularExpression)
			{
				try
				{
					TimestampRegex = TimestampRules.Compile(s.TimestampRegex);
				}
				catch (Exception ex)
				{
					Logger.Debug(ex, "Camera " + s.Id + " timestamp regex");
				}
			}
			ArchiveDir = rc.ArchiveRoot + s.Id + Path.DirectorySeparatorChar;
			if (s.DumpFolder.Length > 0 && SettingsStore.IsSafeRelativePath(s.DumpFolder))
			{
				string full = Path.GetFullPath(Path.Combine(rc.DumpRoot, s.DumpFolder));
				// Defense in depth: the folder must be inside the dump root.
				if (full.StartsWith(rc.DumpRoot, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
					DumpDir = full;
			}
		}

		/// <summary>True if the client may view this camera.</summary>
		public bool IsAllowed(IPAddress client)
		{
			return Allowed == null || Allowed.Contains(client);
		}

		/// <summary>Converts a UTC time to the camera's local wall-clock time (Kind = Unspecified).</summary>
		public DateTime ToCameraTime(DateTime utc)
		{
			if (utc.Kind != DateTimeKind.Utc)
				utc = DateTime.SpecifyKind(utc, DateTimeKind.Utc);
			return DateTime.SpecifyKind(TimeZoneInfo.ConvertTimeFromUtc(utc, TimeZone), DateTimeKind.Unspecified);
		}

		/// <summary>The camera's current local time.</summary>
		public DateTime Now => ToCameraTime(DateTime.UtcNow);
	}
}
