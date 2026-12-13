using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using BPUtil;

namespace Timelapse.Ingest
{
	/// <summary>
	/// <para>Keeps the disks that hold not-yet-archived uploads from filling up.  Uploads are normally deleted only once they are
	/// in the image archive, but if the archive stays unreachable they pile up; when a disk holding them has less than
	/// <see cref="MinFreeBytes"/> free, the oldest of them on that disk are deleted until it has enough again.</para>
	/// </summary>
	public static class FreeSpace
	{
		/// <summary>Uploads are deleted, oldest first, while a disk holding them has less free space than this.</summary>
		public const long MinFreeBytes = 1024L * 1024 * 1024;
		/// <summary>The folders of uploads that wait to be archived (set by the <see cref="Ingestor"/> each pass).</summary>
		private static volatile string[] uploadDirs = Array.Empty<string>();

		private static readonly object sync = new object();

		/// <summary>Sets the folders of uploads that wait to be archived.</summary>
		public static void SetUploadDirs(IEnumerable<string> dirs) => uploadDirs = dirs.Where(d => d != null).Distinct().ToArray();

		/// <summary>Free bytes on the disk holding a folder (or its nearest existing parent), or null if unknown.</summary>
		public static long? FreeBytesOf(string dir)
		{
			try
			{
				string d = dir;
				while (!Directory.Exists(d))
				{
					d = Path.GetDirectoryName(d.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
					if (string.IsNullOrEmpty(d))
						return null;
				}
				return new DriveInfo(d).AvailableFreeSpace;
			}
			catch (Exception ex) when (ex is IOException || ex is ArgumentException || ex is UnauthorizedAccessException)
			{
				return null;
			}
		}

		/// <summary>Before writing <paramref name="bytes"/> into <paramref name="dir"/>: frees space if the disk is nearly full.</summary>
		public static void MakeRoom(string dir, long bytes)
		{
			long? free = FreeBytesOf(dir);
			if (free != null && free.Value - bytes < MinFreeBytes)
				Enforce(uploadDirs.Append(dir));
		}

		/// <summary>Frees space on nearly full disks holding the known upload folders.  Returns the number of files deleted.</summary>
		public static int Enforce() => Enforce(uploadDirs);

		/// <summary>
		/// Deletes the oldest images in <paramref name="dirs"/> (not in subfolders) that are on a disk with less than
		/// <see cref="MinFreeBytes"/> free, until each such disk has enough or has no more of them.  Returns the number deleted.
		/// </summary>
		public static int Enforce(IEnumerable<string> dirs) => Enforce(dirs, FreeBytesOf, MinFreeBytes);

		/// <summary>See <see cref="Enforce(IEnumerable{string})"/>; with the free space measure and threshold given (for tests).</summary>
		internal static int Enforce(IEnumerable<string> dirs, Func<string, long?> freeBytesOf, long minFreeBytes)
		{
			lock (sync)
			{
				List<string> low = dirs.Distinct().Where(d => freeBytesOf(d) is long f && f < minFreeBytes).ToList();
				if (low.Count == 0)
					return 0;
				List<FileInfo> files = new List<FileInfo>();
				foreach (string d in low)
				{
					try
					{
						DirectoryInfo di = new DirectoryInfo(d);
						if (di.Exists)
							files.AddRange(di.EnumerateFiles().Where(f => f.Extension.Equals(".jpg", StringComparison.OrdinalIgnoreCase) || f.Extension.Equals(".jpeg", StringComparison.OrdinalIgnoreCase)));
					}
					catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
					{
						Logger.Debug(ex, "Listing " + d);
					}
				}
				files.Sort((a, b) => a.LastWriteTimeUtc.CompareTo(b.LastWriteTimeUtc));
				int deleted = 0;
				Dictionary<string, int> perDir = new Dictionary<string, int>(StringComparer.Ordinal);
				foreach (FileInfo f in files)
				{
					string d = f.DirectoryName;
					if (!(freeBytesOf(d) is long free && free < minFreeBytes))
						continue; // this disk has enough again
					try
					{
						f.Delete();
						deleted++;
						perDir[d] = perDir.GetValueOrDefault(d) + 1;
					}
					catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
					{
						Logger.Debug(ex, "Deleting " + f.FullName);
					}
				}
				foreach (KeyValuePair<string, int> kv in perDir)
					Logger.Info("Low disk space (less than " + (minFreeBytes / (1024 * 1024)) + " MiB free): deleted the " + kv.Value + " oldest images in " + kv.Key + " that were not archived yet.");
				return deleted;
			}
		}
	}
}
