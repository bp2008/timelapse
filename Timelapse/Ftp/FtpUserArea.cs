using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using BPUtil;

namespace Timelapse.Ftp
{
	/// <summary>
	/// <para>An FTP account's private file area, presented to the client as a virtual tree rooted at "/".</para>
	/// <para>Clients never see or supply real paths.  Every virtual path is rebuilt from validated components (no "..", no
	/// separators, no control or reserved characters, no device names, bounded length and depth), then mapped under
	/// <see cref="Root"/> and checked to still be inside it.  Symbolic links and other reparse points are never followed.</para>
	/// <para>Images are archived and removed as soon as they finish uploading, so the area normally holds only temporary files.
	/// To keep clients that check their work (SIZE, LIST, DELE after an upload) happy, archived files stay visible here for a few
	/// minutes as "recent" entries.</para>
	/// </summary>
	public sealed class FtpUserArea
	{
		/// <summary>Uploads in progress are written under this prefix, which clients cannot use or see.</summary>
		public const string PartialPrefix = ".tl-partial-";
		public const int MaxDepth = 8;
		public const int MaxNameLength = 128;
		public const int MaxPathLength = 400;
		public const int MaxDirectories = 100;
		private const int MaxRecent = 500;
		private static readonly TimeSpan RecentLifetime = TimeSpan.FromMinutes(10);
		private static readonly StringComparison PathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

		/// <summary>A directory entry.</summary>
		public sealed class Entry
		{
			public string Name;
			public bool IsDirectory;
			public long Size;
			public DateTime ModifiedUtc;
		}

		/// <summary>Real folder of this area, with a trailing separator.</summary>
		public readonly string Root;
		private readonly Dictionary<string, (Entry entry, DateTime expiresUtc)> recent = new Dictionary<string, (Entry, DateTime)>(StringComparer.Ordinal);
		private readonly object sync = new object();

		public FtpUserArea(string root)
		{
			Root = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
		}

		/// <summary>Creates the root folder if needed.</summary>
		public void EnsureRoot()
		{
			Directory.CreateDirectory(Root);
		}

		#region Paths
		/// <summary>
		/// Resolves a client-supplied path against the current virtual directory.  Returns the normalized virtual path ("/" or
		/// "/a/b"), or null if it is not allowed.  ".." never climbs above "/".
		/// </summary>
		public static string Resolve(string cwd, string arg)
		{
			if (arg == null)
				return null;
			if (arg.Length == 0)
				return cwd;
			if (arg.Length > MaxPathLength)
				return null;
			string combined = arg.StartsWith('/') ? arg : (cwd.TrimEnd('/') + "/" + arg);
			List<string> stack = new List<string>();
			foreach (string part in combined.Split('/'))
			{
				if (part.Length == 0 || part == ".")
					continue;
				if (part == "..")
				{
					if (stack.Count > 0)
						stack.RemoveAt(stack.Count - 1);
					continue;
				}
				if (!IsValidName(part))
					return null;
				stack.Add(part);
				if (stack.Count > MaxDepth)
					return null;
			}
			string v = "/" + string.Join("/", stack);
			return v.Length > MaxPathLength ? null : v;
		}

		/// <summary>True for a file or folder name a client may use.</summary>
		public static bool IsValidName(string name)
		{
			if (string.IsNullOrEmpty(name) || name.Length > MaxNameLength)
				return false;
			if (name == "." || name == ".." || name[0] == ' ' || name[^1] == ' ' || name[^1] == '.')
				return false;
			if (name.StartsWith(".tl-", StringComparison.OrdinalIgnoreCase))
				return false;
			foreach (char c in name)
			{
				if (c < 0x20 || c == 0x7F || (c >= 0x80 && c < 0xA0))
					return false;
				switch (c)
				{
					case '/': case '\\': case ':': case '*': case '?': case '"': case '<': case '>': case '|':
						return false;
				}
				if (char.IsSurrogate(c) || c == '\uFFFE' || c == '\uFFFF')
					return false;
			}
			// Windows device names are refused everywhere so behavior does not depend on the server's OS.
			string stem = name.Split('.')[0].TrimEnd(' ').ToUpperInvariant();
			if (stem is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$" or "CLOCK$")
				return false;
			if (stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) || stem.StartsWith("LPT", StringComparison.Ordinal)) && char.IsDigit(stem[3]))
				return false;
			return true;
		}

		/// <summary>The last component of a virtual path ("" for the root).</summary>
		public static string NameOf(string virtualPath) => virtualPath.Substring(virtualPath.LastIndexOf('/') + 1);

		/// <summary>The parent of a virtual path ("/" for top-level items and the root).</summary>
		public static string ParentOf(string virtualPath)
		{
			int i = virtualPath.LastIndexOf('/');
			return i <= 0 ? "/" : virtualPath.Substring(0, i);
		}

		/// <summary>
		/// Maps a virtual path (from <see cref="Resolve"/>) to a real path inside <see cref="Root"/>.  Returns null if the result
		/// would leave the root or passes through a symbolic link or other reparse point.
		/// </summary>
		public string ToReal(string virtualPath)
		{
			if (virtualPath == null || !virtualPath.StartsWith('/'))
				return null;
			string[] parts = virtualPath.Split('/', StringSplitOptions.RemoveEmptyEntries);
			string real = Root;
			foreach (string part in parts)
			{
				if (!IsValidName(part))
					return null;
				real = Path.Combine(real, part);
				// Refuse to traverse links, even ones placed by someone with shell access.
				try
				{
					FileAttributes attr = File.GetAttributes(real);
					if ((attr & FileAttributes.ReparsePoint) != 0)
						return null;
				}
				catch (FileNotFoundException) { }
				catch (DirectoryNotFoundException) { }
			}
			string full = Path.GetFullPath(real);
			if (parts.Length == 0)
				return Root;
			return full.StartsWith(Root, PathComparison) && full.Length > Root.Length ? full : null;
		}
		#endregion

		#region Recent (already archived) files
		/// <summary>Shows an archived upload at its virtual path for a few minutes.</summary>
		public void AddRecent(string virtualPath, long size, DateTime modifiedUtc)
		{
			lock (sync)
			{
				PruneRecentLocked();
				if (recent.Count >= MaxRecent)
				{
					string oldest = recent.OrderBy(kv => kv.Value.expiresUtc).First().Key;
					recent.Remove(oldest);
				}
				recent[virtualPath] = (new Entry() { Name = NameOf(virtualPath), Size = size, ModifiedUtc = modifiedUtc }, DateTime.UtcNow + RecentLifetime);
			}
		}

		/// <summary>Finds a recent entry.</summary>
		public Entry GetRecent(string virtualPath)
		{
			lock (sync)
			{
				PruneRecentLocked();
				return recent.TryGetValue(virtualPath, out var v) ? v.entry : null;
			}
		}

		/// <summary>Removes a recent entry (the client deleted it).  Returns false if there was none.</summary>
		public bool RemoveRecent(string virtualPath)
		{
			lock (sync)
				return recent.Remove(virtualPath);
		}

		private void PruneRecentLocked()
		{
			DateTime now = DateTime.UtcNow;
			foreach (string k in recent.Where(kv => kv.Value.expiresUtc < now).Select(kv => kv.Key).ToList())
				recent.Remove(k);
		}
		#endregion

		#region Listing and accounting
		/// <summary>Lists a directory: real entries (minus in-progress uploads) plus recent archived files.  Null if it does not exist.</summary>
		public List<Entry> List(string virtualDir)
		{
			string real = ToReal(virtualDir);
			if (real == null || !Directory.Exists(real))
				return null;
			Dictionary<string, Entry> result = new Dictionary<string, Entry>(StringComparer.Ordinal);
			DirectoryInfo di = new DirectoryInfo(real);
			int n = 0;
			foreach (FileSystemInfo fsi in di.EnumerateFileSystemInfos())
			{
				if (++n > 5000)
					break;
				if (!IsValidName(fsi.Name) || (fsi.Attributes & FileAttributes.ReparsePoint) != 0)
					continue;
				bool isDir = (fsi.Attributes & FileAttributes.Directory) != 0;
				result[fsi.Name] = new Entry() { Name = fsi.Name, IsDirectory = isDir, Size = isDir ? 0 : ((FileInfo)fsi).Length, ModifiedUtc = fsi.LastWriteTimeUtc };
			}
			string prefix = virtualDir == "/" ? "/" : virtualDir + "/";
			lock (sync)
			{
				PruneRecentLocked();
				foreach (var kv in recent)
					if (kv.Key.StartsWith(prefix, StringComparison.Ordinal) && kv.Key.IndexOf('/', prefix.Length) < 0 && !result.ContainsKey(kv.Value.entry.Name))
						result[kv.Value.entry.Name] = kv.Value.entry;
			}
			return result.Values.OrderBy(e => e.Name, StringComparer.Ordinal).ToList();
		}

		/// <summary>Bytes stored in the area (files waiting to be renamed, non-image files, uploads in progress).</summary>
		public long UsedBytes()
		{
			if (!Directory.Exists(Root))
				return 0;
			long total = 0;
			foreach (FileInfo f in new DirectoryInfo(Root).EnumerateFiles("*", new EnumerationOptions() { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = true }))
				total += f.Length;
			return total;
		}

		/// <summary>Number of folders in the area.</summary>
		public int CountDirectories()
		{
			if (!Directory.Exists(Root))
				return 0;
			return new DirectoryInfo(Root).EnumerateDirectories("*", new EnumerationOptions() { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = true }).Count();
		}

		/// <summary>One line of a Unix-style "LIST" reply.</summary>
		public static string FormatList(Entry e, DateTime nowUtc)
		{
			DateTime t = e.ModifiedUtc;
			string date = Math.Abs((nowUtc - t).TotalDays) < 180
				? t.ToString("MMM dd HH:mm", CultureInfo.InvariantCulture)
				: t.ToString("MMM dd  yyyy", CultureInfo.InvariantCulture);
			return (e.IsDirectory ? "drwxr-xr-x" : "-rw-r--r--") + " 1 ftp ftp " + e.Size.ToString(CultureInfo.InvariantCulture).PadLeft(13) + " " + date + " " + e.Name;
		}

		/// <summary>The facts of an "MLSD"/"MLST" line (without the name).</summary>
		public static string FormatFacts(Entry e)
		{
			StringBuilder sb = new StringBuilder();
			sb.Append("type=").Append(e.IsDirectory ? "dir" : "file").Append(';');
			if (!e.IsDirectory)
				sb.Append("size=").Append(e.Size.ToString(CultureInfo.InvariantCulture)).Append(';');
			sb.Append("modify=").Append(e.ModifiedUtc.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture)).Append(';');
			return sb.ToString();
		}
		#endregion

		/// <summary>
		/// Housekeeping for the staging root: removes the areas of accounts that no longer exist, files older than a day,
		/// abandoned partial uploads, and empty folders older than a day.  Images are kept however old they are (they were
		/// not archived yet; see <see cref="FtpServer.RecoverStagedImagesAsync"/>) unless the disk is nearly full.
		/// </summary>
		public static void Cleanup(string stagingRoot, ISet<string> activeAreaNames, DateTime nowUtc)
		{
			if (!Directory.Exists(stagingRoot))
				return;
			bool lowOnSpace = Ingest.FreeSpace.FreeBytesOf(stagingRoot) is long free && free < Ingest.FreeSpace.MinFreeBytes;
			EnumerationOptions opts = new EnumerationOptions() { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = true };
			foreach (DirectoryInfo area in new DirectoryInfo(stagingRoot).EnumerateDirectories())
			{
				try
				{
					if ((area.Attributes & FileAttributes.ReparsePoint) != 0)
						continue;
					if (!activeAreaNames.Contains(area.Name))
					{
						if (nowUtc - area.LastWriteTimeUtc > TimeSpan.FromHours(1))
							area.Delete(true);
						continue;
					}
					foreach (FileInfo f in area.EnumerateFiles("*", opts).ToList())
					{
						TimeSpan age = nowUtc - f.LastWriteTimeUtc;
						bool partial = f.Name.StartsWith(PartialPrefix, StringComparison.Ordinal);
						bool image = !partial && (f.Extension.Equals(".jpg", StringComparison.OrdinalIgnoreCase) || f.Extension.Equals(".jpeg", StringComparison.OrdinalIgnoreCase));
						if ((age > TimeSpan.FromDays(1) && (!image || lowOnSpace)) || (partial && age > TimeSpan.FromHours(1)))
						{
							f.Delete();
							if (image)
								Logger.Info("Low disk space: deleted the FTP upload " + f.FullName + ", which could not be archived for over a day.");
						}
					}
					foreach (DirectoryInfo d in area.EnumerateDirectories("*", opts).OrderByDescending(d => d.FullName.Length).ToList())
						if (nowUtc - d.LastWriteTimeUtc > TimeSpan.FromDays(1) && !d.EnumerateFileSystemInfos().Any())
							d.Delete();
				}
				catch (Exception ex)
				{
					Logger.Debug(ex, "Cleaning FTP staging area " + area.FullName);
				}
			}
		}
	}
}
