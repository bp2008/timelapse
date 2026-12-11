using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using BPUtil;
using Timelapse.Config;

namespace Timelapse.Ftp
{
	/// <summary>
	/// <para>The FTP server's activity log: one file per day (<c>Logs/ftp/ftp-yyyy-MM-dd.log</c>, server local date).</para>
	/// <para>Retention: when the files together exceed <see cref="FtpSettings.LogMaxMegabytes"/>, the oldest are deleted, but
	/// never the newest two, so the record of a recent attack survives.  To keep a flood from filling the disk, one day's file
	/// also stops growing at that size; the number of dropped lines is recorded when the day ends.</para>
	/// <para>Text that came from clients is sanitized (control characters escaped, length capped) so it cannot forge log lines.</para>
	/// </summary>
	public sealed class FtpLog
	{
		/// <summary>Matches the log file names this class creates.</summary>
		public static readonly Regex FileNamePattern = new Regex(@"^ftp-\d{4}-\d{2}-\d{2}\.log$", RegexOptions.CultureInvariant);
		private const int MaxQueuedLines = 20000;
		private const int MaxFieldLength = 300;
		private const int MaxLineLength = 2000;

		private readonly string dir;
		private readonly Func<long> maxBytes;
		private readonly Channel<string> queue = Channel.CreateBounded<string>(new BoundedChannelOptions(MaxQueuedLines) { FullMode = BoundedChannelFullMode.DropWrite, SingleReader = true });
		private readonly Task writerTask;
		private long droppedWhileQueueFull;

		/// <param name="dir">Folder for the log files.</param>
		/// <param name="maxBytes">Returns the current size limit, in bytes.</param>
		public FtpLog(string dir, Func<long> maxBytes)
		{
			this.dir = dir;
			this.maxBytes = maxBytes;
			Directory.CreateDirectory(dir);
			writerTask = Task.Run(WriterLoop);
		}

		/// <summary>The folder containing the log files.</summary>
		public string Folder => dir;

		/// <summary>Creates the log in the data directory, sized from the current settings.</summary>
		public static FtpLog CreateDefault()
		{
			return new FtpLog(Path.Combine(AppPaths.DataDir, "Logs", "ftp"), () => (long)SettingsStore.Current.Settings.Ftp.LogMaxMegabytes * 1024 * 1024);
		}

		/// <summary>Writes one entry.  Never blocks; if the writer falls far behind, entries are counted and dropped.</summary>
		/// <param name="session">Session number, or 0 for server-wide events.</param>
		/// <param name="ip">Client address, or null.</param>
		/// <param name="user">User name (logged in or attempted), or null.</param>
		/// <param name="message">The event.  Include client-supplied text only through <see cref="Clean"/>.</param>
		public void Write(long session, IPAddress ip, string user, string message)
		{
			StringBuilder sb = new StringBuilder(128);
			sb.Append(DateTimeOffset.Now.ToString("yyyy-MM-dd'T'HH:mm:ss.fffzzz", CultureInfo.InvariantCulture));
			sb.Append(' ').Append(session > 0 ? "S" + session.ToString(CultureInfo.InvariantCulture) : "-");
			sb.Append(' ').Append(ip?.ToString() ?? "-");
			sb.Append(' ').Append(string.IsNullOrEmpty(user) ? "-" : Clean(user, 64));
			sb.Append(' ').Append(message);
			string line = sb.Length > MaxLineLength ? sb.ToString(0, MaxLineLength) + "…" : sb.ToString();
			// Final guard: no line breaks can reach the file except the terminator.
			line = line.Replace('\r', ' ').Replace('\n', ' ');
			if (!queue.Writer.TryWrite(line))
				Interlocked.Increment(ref droppedWhileQueueFull);
		}

		/// <summary>Makes client-supplied text safe to log: control and non-printing characters become escapes, and long text is cut.</summary>
		public static string Clean(string s, int maxLength = MaxFieldLength)
		{
			if (s == null)
				return "";
			StringBuilder sb = new StringBuilder(Math.Min(s.Length, maxLength) + 8);
			foreach (char c in s)
			{
				if (sb.Length >= maxLength)
				{
					sb.Append('…');
					break;
				}
				if (c < 0x20 || c == 0x7F || (c >= 0x80 && c < 0xA0) || c == '\u2028' || c == '\u2029')
					sb.Append("\\x").Append(((int)c).ToString("X2", CultureInfo.InvariantCulture));
				else
					sb.Append(c);
			}
			return sb.ToString();
		}

		/// <summary>Flushes and stops the writer.</summary>
		public void Stop()
		{
			queue.Writer.TryComplete();
			try
			{
				writerTask.Wait(TimeSpan.FromSeconds(5));
			}
			catch (Exception ex)
			{
				Logger.Debug(ex);
			}
		}

		private static string FileNameFor(DateTime localDate) => "ftp-" + localDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + ".log";

		private async Task WriterLoop()
		{
			FileStream fs = null;
			string currentName = null;
			long droppedToday = 0;
			bool limitNoticeWritten = false;
			DateTime lastRetention = DateTime.MinValue;
			ChannelReader<string> reader = queue.Reader;
			try
			{
				while (await reader.WaitToReadAsync().ConfigureAwait(false))
				{
					while (reader.TryRead(out string line))
					{
						string name = FileNameFor(DateTime.Now);
						if (name != currentName)
						{
							fs?.Dispose();
							fs = null;
							string previousName = currentName;
							long previousDropped = droppedToday;
							currentName = name;
							droppedToday = 0;
							limitNoticeWritten = false;
							fs = Open(name);
							if (previousName != null && previousDropped > 0)
								Append(fs, Stamp() + " - - - " + previousDropped + " entries were not written to " + previousName + " because it reached the size limit.");
							EnforceRetention();
							lastRetention = DateTime.UtcNow;
						}
						if (fs == null)
							continue;
						long dropped = Interlocked.Exchange(ref droppedWhileQueueFull, 0);
						if (dropped > 0)
							Append(fs, Stamp() + " - - - " + dropped + " entries were dropped because the log writer fell behind.");
						long limit = Math.Max(1024 * 1024, maxBytes());
						if (fs.Length >= limit)
						{
							if (!limitNoticeWritten)
							{
								Append(fs, Stamp() + " - - - This log reached its size limit (" + (limit / (1024 * 1024)) + " MB); further entries for today are counted but not written.");
								limitNoticeWritten = true;
							}
							droppedToday++;
							continue;
						}
						Append(fs, line);
					}
					fs?.Flush();
					if (DateTime.UtcNow - lastRetention > TimeSpan.FromMinutes(10))
					{
						EnforceRetention();
						lastRetention = DateTime.UtcNow;
					}
				}
			}
			catch (Exception ex)
			{
				Logger.Debug(ex, "FTP log writer stopped");
			}
			finally
			{
				if (fs != null && droppedToday > 0)
				{
					try { Append(fs, Stamp() + " - - - " + droppedToday + " entries were not written because this log reached its size limit."); } catch { }
				}
				fs?.Dispose();
			}
		}

		private static string Stamp() => DateTimeOffset.Now.ToString("yyyy-MM-dd'T'HH:mm:ss.fffzzz", CultureInfo.InvariantCulture);

		private FileStream Open(string name)
		{
			try
			{
				Directory.CreateDirectory(dir);
				return new FileStream(Path.Combine(dir, name), FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete, 64 * 1024);
			}
			catch (Exception ex)
			{
				Logger.Debug(ex, "Opening FTP log " + name);
				return null;
			}
		}

		private static void Append(FileStream fs, string line)
		{
			byte[] b = Encoding.UTF8.GetBytes(line + "\n");
			fs.Write(b, 0, b.Length);
		}

		/// <summary>Deletes the oldest log files while the total exceeds the limit, never touching the newest two.</summary>
		public void EnforceRetention()
		{
			try
			{
				DeleteOldest(dir, Math.Max(1024 * 1024, maxBytes()));
			}
			catch (Exception ex)
			{
				Logger.Debug(ex, "FTP log retention");
			}
		}

		/// <summary>Retention rule, separated for testing.  Returns the names of deleted files.</summary>
		internal static List<string> DeleteOldest(string dir, long limitBytes)
		{
			List<string> deleted = new List<string>();
			if (!Directory.Exists(dir))
				return deleted;
			List<FileInfo> files = new DirectoryInfo(dir).EnumerateFiles("ftp-*.log")
				.Where(f => FileNamePattern.IsMatch(f.Name))
				.OrderByDescending(f => f.Name, StringComparer.Ordinal) // Names sort by date.
				.ToList();
			long total = files.Sum(f => f.Length);
			for (int i = files.Count - 1; i >= 2 && total > limitBytes; i--)
			{
				try
				{
					long len = files[i].Length;
					files[i].Delete();
					total -= len;
					deleted.Add(files[i].Name);
				}
				catch (Exception ex)
				{
					Logger.Debug(ex, "Deleting old FTP log " + files[i].Name);
				}
			}
			return deleted;
		}

		/// <summary>Lists the log files, newest first.</summary>
		public List<(string name, long size, DateTime modifiedUtc)> ListFiles()
		{
			if (!Directory.Exists(dir))
				return new List<(string, long, DateTime)>();
			return new DirectoryInfo(dir).EnumerateFiles("ftp-*.log")
				.Where(f => FileNamePattern.IsMatch(f.Name))
				.OrderByDescending(f => f.Name, StringComparer.Ordinal)
				.Select(f => (f.Name, f.Length, f.LastWriteTimeUtc))
				.ToList();
		}

		/// <summary>Full path of a log file, or null if the name is not one of ours or it does not exist.</summary>
		public string GetPath(string name)
		{
			if (name == null || !FileNamePattern.IsMatch(name))
				return null;
			string path = Path.Combine(dir, name);
			return File.Exists(path) ? path : null;
		}

		/// <summary>
		/// Returns the last <paramref name="maxLines"/> lines of a log file that contain <paramref name="filter"/> (case-insensitive;
		/// null or empty = all lines), plus the number of matching lines in the whole file.
		/// </summary>
		public (List<string> lines, long matched) Read(string name, string filter, int maxLines)
		{
			string path = GetPath(name);
			List<string> result = new List<string>();
			if (path == null)
				return (result, 0);
			Queue<string> tail = new Queue<string>(Math.Min(maxLines, 10000) + 1);
			long matched = 0;
			using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 64 * 1024))
			using (StreamReader sr = new StreamReader(fs, Encoding.UTF8))
			{
				string line;
				while ((line = sr.ReadLine()) != null)
				{
					if (!string.IsNullOrEmpty(filter) && line.IndexOf(filter, StringComparison.OrdinalIgnoreCase) < 0)
						continue;
					matched++;
					tail.Enqueue(line);
					if (tail.Count > maxLines)
						tail.Dequeue();
				}
			}
			result.AddRange(tail);
			return (result, matched);
		}
	}
}
