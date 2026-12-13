using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using BPUtil;

namespace Timelapse.Storage
{
	/// <summary>
	/// <para>Tells whether the image archive's folder can be read: it exists and lists at least one entry.</para>
	/// <para>When the archive is on a network share or a separate disk that goes offline, every bundle looks deleted (the
	/// share's folders report "not found"), and when the share is not mounted at all, its mount point is an empty local folder.
	/// While the archive can't be read, camera day lists must not lose days: a missing bundle then means "unreachable", not
	/// "deleted".</para>
	/// </summary>
	public sealed class ArchiveAvailability
	{
		/// <summary>The archive folder, without a trailing separator.</summary>
		public readonly string Root;
		private static readonly long CacheTicks = TimeSpan.FromSeconds(2).Ticks;
		private readonly object sync = new object();
		private long checkedAt;
		private bool hasChecked;
		private bool available = true;
		/// <summary>True when an outage was logged, so that its end is logged too.</summary>
		private bool reported;

		public ArchiveAvailability(string root)
		{
			Root = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
			if (Root.Length == 0)
				Root = root;
		}

		/// <summary>The availability of the archive folder that holds a camera folder.</summary>
		public static ArchiveAvailability ForCameraDir(string cameraDir)
		{
			string d = cameraDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
			return new ArchiveAvailability(Path.GetDirectoryName(d) ?? d);
		}

		/// <summary>
		/// True if Timelapse may create the archive folder itself (it is inside the data folder).  Otherwise a missing archive
		/// folder means an unmounted share or disk, and nothing is written there: images would land on the wrong disk.
		/// </summary>
		public bool MayCreateRoot = true;

		/// <summary>
		/// True if images may be written to the archive now: its folder exists, or may be created (it is in the data folder, or
		/// its parent folder exists and is not empty, which an unmounted share's mount point is).
		/// </summary>
		public bool CanWrite()
		{
			if (MayCreateRoot || Directory.Exists(Root))
				return true;
			try
			{
				string parent = Path.GetDirectoryName(Root);
				return parent != null && Directory.Exists(parent) && Directory.EnumerateFileSystemEntries(parent).Any();
			}
			catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
			{
				return false;
			}
		}

		/// <summary>The result of the last check (true before the first one).</summary>
		public bool LastKnown => available;

		/// <summary>
		/// True if the archive folder can be read.  The result is reused for a couple of seconds unless <paramref name="fresh"/>
		/// is set, so that busy pages don't probe a dead share on every request.
		/// </summary>
		public bool IsAvailable(bool fresh = false)
		{
			long now = Environment.TickCount64 * TimeSpan.TicksPerMillisecond;
			lock (sync)
			{
				if (!fresh && hasChecked && now - checkedAt < CacheTicks)
					return available;
			}
			bool ok = Probe(Root);
			lock (sync)
			{
				hasChecked = true;
				checkedAt = now;
				if (ok && !available && reported)
				{
					reported = false;
					Logger.Info("The image archive folder " + Root + " can be read again.");
				}
				available = ok;
			}
			return ok;
		}

		/// <summary>
		/// Records that a change to a day list was held back because the archive can't be read.  The first one of an outage is
		/// logged.
		/// </summary>
		public void NoteHeldBack(string what)
		{
			lock (sync)
			{
				if (reported)
					return;
				reported = true;
			}
			Logger.Info("The image archive folder " + Root + " can't be read (it is missing, empty or offline).  Camera day lists are kept as they are until it is back (first held back: " + what + ").");
		}

		private static bool Probe(string root)
		{
			try
			{
				using IEnumerator<string> e = Directory.EnumerateFileSystemEntries(root).GetEnumerator();
				return e.MoveNext();
			}
			catch (Exception)
			{
				return false;
			}
		}
	}
}
