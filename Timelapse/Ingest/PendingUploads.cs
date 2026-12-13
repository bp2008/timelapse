using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using BPUtil;
using Timelapse.Storage;

namespace Timelapse.Ingest
{
	/// <summary>
	/// <para>Images that were received but could not be written to the image archive yet (for example because the archive is on
	/// a network share that is offline).  They are kept on the local disk, in <c>{data}/PendingUploads/{camera}/</c>, until the
	/// <see cref="Ingestor"/> manages to archive them, and are only deleted after that (or when the disk is nearly full, see
	/// <see cref="FreeSpace"/>).</para>
	/// <para>Each file is named after its archive key, so archiving it later needs none of the camera's timestamp rules.</para>
	/// </summary>
	public sealed class PendingUploads
	{
		/// <summary>The folder holding one subfolder per camera, with a trailing separator.</summary>
		public readonly string Root;
		private const string TempPrefix = ".tl-pending-";

		public PendingUploads(string root)
		{
			Root = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
		}

		/// <summary>The folder of a camera's pending images.</summary>
		public string DirOf(string cameraId) => Root + cameraId + Path.DirectorySeparatorChar;

		/// <summary>
		/// The file name for an archive key: the key itself when it is a plain timestamp with an optional simple temperature,
		/// otherwise "x" and the key's UTF-8 bytes in hex.
		/// </summary>
		public static string FileNameOf(string key)
		{
			bool plain = BundleKey.TimestampOf(key) != null && key.Length <= 14 + 1 + 16;
			for (int i = 15; plain && i < key.Length; i++)
				plain = char.IsAsciiDigit(key[i]) || key[i] == '.' || key[i] == '-' || key[i] == '+';
			return (plain ? key : "x" + Convert.ToHexString(Encoding.UTF8.GetBytes(key))) + ".jpg";
		}

		/// <summary>The archive key of a pending file name, or null if the name is not one of ours.</summary>
		public static string KeyOf(string fileName)
		{
			if (!fileName.EndsWith(".jpg", StringComparison.Ordinal) || fileName.StartsWith(TempPrefix, StringComparison.Ordinal))
				return null;
			string n = fileName.Substring(0, fileName.Length - 4);
			if (n.StartsWith('x'))
			{
				try { n = Encoding.UTF8.GetString(Convert.FromHexString(n.Substring(1))); }
				catch (FormatException) { return null; }
			}
			return BundleKey.TimestampOf(n) != null && FileNameOf(n) == fileName ? n : null;
		}

		/// <summary>
		/// Stores an image to be archived later.  If an image with the same key is already waiting, the new one is discarded
		/// (the archive keeps the first image of a timestamp).  Returns false in that case.  Throws if it can't be stored.
		/// </summary>
		public bool Add(string cameraId, string key, byte[] data)
		{
			string dir = DirOf(cameraId);
			Directory.CreateDirectory(dir);
			string path = dir + FileNameOf(key);
			if (File.Exists(path))
				return false;
			FreeSpace.MakeRoom(dir, data.Length);
			string temp = dir + TempPrefix + Convert.ToHexString(RandomNumberGenerator.GetBytes(8)) + ".tmp";
			try
			{
				using (FileStream fs = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
				{
					fs.Write(data);
					fs.Flush(true);
				}
				File.Move(temp, path, overwrite: false);
				return true;
			}
			catch (IOException) when (File.Exists(path))
			{
				return false; // the same image was queued meanwhile
			}
			finally
			{
				try { if (File.Exists(temp)) File.Delete(temp); }
				catch (Exception ex) { Logger.Debug(ex, "Deleting " + temp); }
			}
		}

		/// <summary>The cameras that have a pending-images folder.</summary>
		public List<string> CameraIds()
		{
			try
			{
				return Directory.Exists(Root) ? new DirectoryInfo(Root).EnumerateDirectories().Select(d => d.Name).ToList() : new List<string>();
			}
			catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
			{
				Logger.Debug(ex, "Listing " + Root);
				return new List<string>();
			}
		}

		/// <summary>A camera's pending images (oldest key first), and abandoned temporary files removed.</summary>
		public List<(FileInfo file, string key)> List(string cameraId)
		{
			List<(FileInfo, string)> list = new List<(FileInfo, string)>();
			DirectoryInfo dir = new DirectoryInfo(DirOf(cameraId));
			if (!dir.Exists)
				return list;
			foreach (FileInfo f in dir.EnumerateFiles())
			{
				if (f.Name.StartsWith(TempPrefix, StringComparison.Ordinal))
				{
					// Left by a crash while storing; the upload was answered with an error, or will be retried from its source.
					if (DateTime.UtcNow - f.LastWriteTimeUtc > TimeSpan.FromHours(1))
						try { f.Delete(); } catch (Exception ex) { Logger.Debug(ex, "Deleting " + f.FullName); }
					continue;
				}
				string key = KeyOf(f.Name);
				if (key != null)
					list.Add((f, key));
			}
			list.Sort((a, b) => string.CompareOrdinal(a.Item2, b.Item2));
			return list;
		}
	}
}
