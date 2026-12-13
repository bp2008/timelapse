using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BPUtil;
using Timelapse.Config;
using Timelapse.Storage;

namespace Timelapse.Ingest
{
	/// <summary>
	/// Moves newly uploaded images from each camera's upload ("dump") folder into the archive (for uploads made by any other
	/// program, such as a separate FTP server), and archives images handed over directly by the built-in FTP server.
	/// Folder files are grouped by day so each bundle is rewritten once per pass, not once per image.
	/// <para>No upload is deleted before it is in the archive.  Folder uploads stay where they are until archived; images
	/// handed over by the FTP server that can't be archived right away (the archive is offline) are kept in
	/// <see cref="PendingUploads"/> and archived by a later pass.  The only exception is a nearly full disk (see
	/// <see cref="FreeSpace"/>).</para>
	/// </summary>
	public sealed class Ingestor
	{
		/// <summary>Per-camera ingestion statistics, for the admin console.</summary>
		public sealed class CameraStats
		{
			public long FilesIngested;
			public long DuplicatesDiscarded;
			public long FilesRejected;
			public DateTime? LastIngestUtc;
			public DateTime? LastPassUtc;
			public int PendingFiles;
			/// <summary>Images received by FTP that wait in <see cref="PendingUploads"/> for the archive.</summary>
			public int QueuedFiles;
			public string LastError;
			public DateTime? LastErrorUtc;
		}

		private readonly ArchiveManager archives;
		private readonly CancellationTokenSource cts = new CancellationTokenSource();
		private readonly ConcurrentDictionary<string, CameraStats> stats = new ConcurrentDictionary<string, CameraStats>(StringComparer.OrdinalIgnoreCase);
		private readonly SemaphoreSlim wake = new SemaphoreSlim(0, 1);
		/// <summary>Files modified more recently than this may still be uploading and are left for the next pass.</summary>
		private static readonly TimeSpan SettleTime = TimeSpan.FromSeconds(5);
		/// <summary>Bound on one pass per camera, so a large backlog does not starve the other cameras.</summary>
		private static readonly TimeSpan PassBudget = TimeSpan.FromSeconds(20);
		private const int MaxBatchBytes = 64 * 1024 * 1024;

		/// <summary>Images received but not archived yet.</summary>
		public readonly PendingUploads Pending;

		public Ingestor(ArchiveManager archives, PendingUploads pending = null)
		{
			this.archives = archives;
			Pending = pending ?? new PendingUploads(Path.Combine(AppPaths.DataDir ?? Path.Combine(Path.GetTempPath(), "timelapse"), "PendingUploads"));
		}

		/// <summary>Gets statistics for a camera.</summary>
		public CameraStats GetStats(string cameraId) => stats.GetOrAdd(cameraId, _ => new CameraStats());

		/// <summary>Starts the background loop.</summary>
		public void Start()
		{
			_ = Task.Run(Loop);
		}

		/// <summary>Stops the background loop.</summary>
		public void Stop() => cts.Cancel();

		/// <summary>Runs a pass soon instead of waiting for the next interval.</summary>
		public void Wake()
		{
			try { wake.Release(); } catch (SemaphoreFullException) { }
		}

		private async Task Loop()
		{
			while (!cts.IsCancellationRequested)
			{
				RuntimeConfig rc = SettingsStore.Current;
				try
				{
					FreeSpace.SetUploadDirs(rc.Cameras.Select(c => c.DumpDir).Concat(Pending.CameraIds().Select(Pending.DirOf)));
					FreeSpace.Enforce();
				}
				catch (Exception ex)
				{
					Logger.Debug(ex, "Checking free disk space");
				}
				foreach (CameraRuntime cam in rc.Cameras)
				{
					if (cts.IsCancellationRequested)
						return;
					foreach (bool queue in new[] { true, false })
					{
						try
						{
							if (queue)
								await IngestPendingAsync(cam, cts.Token).ConfigureAwait(false);
							else if (cam.DumpDir != null)
								await IngestCameraAsync(rc, cam, cts.Token).ConfigureAwait(false);
						}
						catch (OperationCanceledException) when (cts.IsCancellationRequested)
						{
							return;
						}
						catch (Exception ex)
						{
							CameraStats st = GetStats(cam.Id);
							st.LastError = ex.Message;
							st.LastErrorUtc = DateTime.UtcNow;
							Logger.Debug(ex, (queue ? "Archiving queued images for camera " : "Ingesting images for camera ") + cam.Id);
						}
					}
				}
				try
				{
					await wake.WaitAsync(TimeSpan.FromSeconds(rc.Settings.Storage.IngestIntervalSeconds), cts.Token).ConfigureAwait(false);
				}
				catch (OperationCanceledException)
				{
					return;
				}
			}
		}

		/// <summary>Ingests whatever is waiting in one camera's upload folder.</summary>
		public async Task IngestCameraAsync(RuntimeConfig rc, CameraRuntime cam, CancellationToken ct)
		{
			CameraStats st = GetStats(cam.Id);
			st.LastPassUtc = DateTime.UtcNow;
			DirectoryInfo dir = new DirectoryInfo(cam.DumpDir);
			if (!dir.Exists)
			{
				st.PendingFiles = 0;
				return;
			}
			Stopwatch sw = Stopwatch.StartNew();
			long maxBytes = (long)rc.Settings.Storage.MaxImageMegabytes * 1024 * 1024;
			DateTime settledBefore = DateTime.UtcNow - SettleTime;

			List<FileInfo> files = dir.EnumerateFiles()
				.Where(f => f.Extension.Equals(".jpg", StringComparison.OrdinalIgnoreCase) || f.Extension.Equals(".jpeg", StringComparison.OrdinalIgnoreCase))
				.OrderBy(f => f.Name, StringComparer.Ordinal)
				.ToList();
			st.PendingFiles = files.Count;
			if (files.Count == 0)
				return;

			CameraArchive archive = archives.Get(cam);
			// Group into batches per day, bounded in size.
			Dictionary<DateOnly, List<(FileInfo file, string key, byte[] data)>> byDay = new Dictionary<DateOnly, List<(FileInfo, string, byte[])>>();
			long batchBytes = 0;
			int processed = 0;
			foreach (FileInfo f in files)
			{
				if (ct.IsCancellationRequested || sw.Elapsed > PassBudget)
					break;
				f.Refresh();
				if (!f.Exists || f.LastWriteTimeUtc > settledBefore)
					continue;
				if (f.Length > maxBytes)
				{
					Reject(cam, f, "larger than " + rc.Settings.Storage.MaxImageMegabytes + " MB");
					st.FilesRejected++;
					continue;
				}
				byte[] data;
				try
				{
					data = await File.ReadAllBytesAsync(f.FullName, ct).ConfigureAwait(false);
				}
				catch (IOException)
				{
					continue; // Probably still being written; try again next pass.
				}
				catch (UnauthorizedAccessException ex)
				{
					st.LastError = "Cannot read " + f.Name + ": " + ex.Message;
					st.LastErrorUtc = DateTime.UtcNow;
					continue;
				}
				if (!LooksLikeJpeg(data))
				{
					Reject(cam, f, "not a JPEG image");
					st.FilesRejected++;
					continue;
				}
				DateTime ts = TimestampRules.GetLocalTimestamp(cam, f.Name, f.CreationTimeUtc, f.LastWriteTimeUtc, out string tempF);
				if (ts.Year < 1000)
				{
					Reject(cam, f, "timestamp year " + ts.Year + " is out of range");
					st.FilesRejected++;
					continue;
				}
				DateOnly day = DateOnly.FromDateTime(ts);
				if (!byDay.TryGetValue(day, out var list))
					byDay[day] = list = new List<(FileInfo, string, byte[])>();
				list.Add((f, BundleKey.Make(ts, tempF), data));
				batchBytes += data.Length;
				processed++;
				if (batchBytes >= MaxBatchBytes)
				{
					await FlushAsync(archive, byDay, st, ct).ConfigureAwait(false);
					batchBytes = 0;
				}
			}
			await FlushAsync(archive, byDay, st, ct).ConfigureAwait(false);
			st.PendingFiles = Math.Max(0, files.Count - processed);
		}

		/// <summary>
		/// Archives the images of a camera that wait in <see cref="Pending"/> (received while the archive was unavailable), and
		/// deletes each once it is in the archive (or already was).
		/// </summary>
		public async Task IngestPendingAsync(CameraRuntime cam, CancellationToken ct)
		{
			CameraStats st = GetStats(cam.Id);
			List<(FileInfo file, string key)> files = Pending.List(cam.Id);
			st.QueuedFiles = files.Count;
			if (files.Count == 0)
				return;
			CameraArchive archive = archives.Get(cam);
			if (!archive.Availability.CanWrite())
				return;
			Stopwatch sw = Stopwatch.StartNew();
			Dictionary<DateOnly, List<(FileInfo file, string key, byte[] data)>> byDay = new Dictionary<DateOnly, List<(FileInfo, string, byte[])>>();
			long batchBytes = 0;
			long before = st.FilesIngested;
			foreach ((FileInfo f, string key) in files)
			{
				if (ct.IsCancellationRequested || sw.Elapsed > PassBudget)
					break;
				byte[] data;
				try
				{
					data = await File.ReadAllBytesAsync(f.FullName, ct).ConfigureAwait(false);
				}
				catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
				{
					Logger.Debug(ex, "Reading queued image " + f.FullName);
					continue;
				}
				if (!LooksLikeJpeg(data) || !BundleKey.TryParseTimestamp(BundleKey.TimestampOf(key), out DateTime ts))
				{
					Logger.Info("Camera '" + cam.Id + "': deleted the queued image " + f.Name + " because it is not a valid image.");
					try { f.Delete(); } catch (Exception ex) { Logger.Debug(ex, "Deleting " + f.FullName); }
					continue;
				}
				DateOnly day = DateOnly.FromDateTime(ts);
				if (!byDay.TryGetValue(day, out var list))
					byDay[day] = list = new List<(FileInfo, string, byte[])>();
				list.Add((f, key, data));
				batchBytes += data.Length;
				if (batchBytes >= MaxBatchBytes)
				{
					await FlushAsync(archive, byDay, st, ct).ConfigureAwait(false);
					batchBytes = 0;
				}
			}
			await FlushAsync(archive, byDay, st, ct).ConfigureAwait(false);
			long archived = st.FilesIngested - before;
			if (archived > 0)
				Logger.Info("Camera '" + cam.Id + "': archived " + archived + " queued image" + (archived == 1 ? "" : "s") + " received while the image archive was unavailable.");
			st.QueuedFiles = Pending.List(cam.Id).Count;
		}

		private static async Task FlushAsync(CameraArchive archive, Dictionary<DateOnly, List<(FileInfo file, string key, byte[] data)>> byDay, CameraStats st, CancellationToken ct)
		{
			foreach (KeyValuePair<DateOnly, List<(FileInfo file, string key, byte[] data)>> kv in byDay)
			{
				// Within one batch, the first file with a given timestamp wins (the archive cannot hold two images with the same name).
				List<KeyValuePair<string, byte[]>> items = new List<KeyValuePair<string, byte[]>>();
				HashSet<string> seen = new HashSet<string>(StringComparer.Ordinal);
				foreach (var x in kv.Value)
					if (seen.Add(x.key))
						items.Add(new KeyValuePair<string, byte[]>(x.key, x.data));
				string path = archive.BundlePath(kv.Key);
				List<string> skipped;
				try
				{
					skipped = await archive.AppendAsync(path, items, ct).ConfigureAwait(false);
				}
				catch (Exception ex) when (!(ex is OperationCanceledException && ct.IsCancellationRequested))
				{
					// The uploads stay, to be tried again by the next pass; other days go ahead.
					st.LastError = "Could not write to " + path + " (the images are kept and tried again): " + ex.Message;
					st.LastErrorUtc = DateTime.UtcNow;
					Logger.Debug(ex, "Appending to " + path);
					continue;
				}
				archive.NoteDay(kv.Key);
				st.FilesIngested += items.Count - skipped.Count;
				st.DuplicatesDiscarded += kv.Value.Count - (items.Count - skipped.Count);
				if (items.Count > skipped.Count)
					st.LastIngestUtc = DateTime.UtcNow;
				// The data is safely on disk (flushed), so the uploads can go.  Duplicates are discarded, as before.
				foreach (var x in kv.Value)
				{
					try
					{
						x.file.Delete();
					}
					catch (Exception ex)
					{
						st.LastError = "Could not delete " + x.file.Name + " after archiving it: " + ex.Message;
						st.LastErrorUtc = DateTime.UtcNow;
					}
				}
			}
			byDay.Clear();
		}

		/// <summary>Outcome of <see cref="IngestUploadAsync"/>.</summary>
		public enum UploadOutcome
		{
			/// <summary>Stored in the archive.</summary>
			Archived,
			/// <summary>An image with the same timestamp was already archived; this one was discarded.</summary>
			Duplicate,
			/// <summary>The archive can't be written now: the image is kept in <see cref="Pending"/> and archived later.</summary>
			Queued,
			/// <summary>Refused (see the reason).</summary>
			Rejected
		}

		/// <summary>
		/// Archives one image received directly (by the built-in FTP server), without going through an upload folder.
		/// Applies the same checks as folder ingestion: size limit, JPEG signature, and the camera's timestamp rules.
		/// </summary>
		/// <param name="cam">Destination camera.</param>
		/// <param name="fileName">File name as uploaded (used by file-name timestamp rules).</param>
		/// <param name="data">The file contents.</param>
		/// <param name="createdUtc">When the upload started (stands in for the file creation time).</param>
		/// <param name="modifiedUtc">When the upload finished (stands in for the file modified time).</param>
		/// <param name="ct">Cancellation.</param>
		/// <returns>The outcome, the archive key (unless rejected), and a reason (when rejected or queued).</returns>
		/// <exception cref="IOException">The image could neither be archived nor queued.</exception>
		public async Task<(UploadOutcome outcome, string key, string reason)> IngestUploadAsync(CameraRuntime cam, string fileName, byte[] data, DateTime createdUtc, DateTime modifiedUtc, CancellationToken ct)
		{
			CameraStats st = GetStats(cam.Id);
			RuntimeConfig rc = SettingsStore.Current;
			long maxBytes = (long)rc.Settings.Storage.MaxImageMegabytes * 1024 * 1024;
			string reason = null;
			if (data.Length > maxBytes)
				reason = "larger than " + rc.Settings.Storage.MaxImageMegabytes + " MB";
			else if (!LooksLikeJpeg(data))
				reason = "not a JPEG image";
			DateTime ts = default;
			string tempF = null;
			if (reason == null)
			{
				ts = TimestampRules.GetLocalTimestamp(cam, fileName, createdUtc, modifiedUtc, out tempF);
				if (ts.Year < 1000)
					reason = "timestamp year " + ts.Year + " is out of range";
			}
			if (reason != null)
			{
				st.FilesRejected++;
				return (UploadOutcome.Rejected, null, reason);
			}
			string key = BundleKey.Make(ts, tempF);
			DateOnly day = DateOnly.FromDateTime(ts);
			CameraArchive archive = archives.Get(cam);
			List<string> skipped;
			try
			{
				skipped = await archive.AppendAsync(archive.BundlePath(day), new List<KeyValuePair<string, byte[]>>() { new KeyValuePair<string, byte[]>(key, data) }, ct).ConfigureAwait(false);
			}
			catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
			{
				// Keep it on the local disk until the archive can take it.
				bool added = Pending.Add(cam.Id, key, data);
				st.LastError = "Could not write to the image archive (images are queued until it works again): " + ex.Message;
				st.LastErrorUtc = DateTime.UtcNow;
				if (!added)
				{
					st.DuplicatesDiscarded++;
					return (UploadOutcome.Duplicate, key, null);
				}
				st.QueuedFiles++;
				return (UploadOutcome.Queued, key, ex.Message);
			}
			archive.NoteDay(day);
			if (skipped.Count > 0)
			{
				st.DuplicatesDiscarded++;
				return (UploadOutcome.Duplicate, key, null);
			}
			st.FilesIngested++;
			st.LastIngestUtc = DateTime.UtcNow;
			return (UploadOutcome.Archived, key, null);
		}

		/// <summary>True if the data starts with a JPEG SOI marker.</summary>
		public static bool LooksLikeJpeg(byte[] data)
		{
			return data != null && data.Length >= 4 && data[0] == 0xFF && data[1] == 0xD8 && data[2] == 0xFF;
		}

		private static void Reject(CameraRuntime cam, FileInfo f, string reason)
		{
			try
			{
				string rejectDir = Path.Combine(f.DirectoryName, "_rejected");
				Directory.CreateDirectory(rejectDir);
				string dest = Path.Combine(rejectDir, f.Name);
				if (File.Exists(dest))
					dest = Path.Combine(rejectDir, Path.GetFileNameWithoutExtension(f.Name) + "-" + DateTime.UtcNow.Ticks + f.Extension);
				f.MoveTo(dest);
				Logger.Info("Camera '" + cam.Id + "': upload '" + f.Name + "' was moved to _rejected because it is " + reason + ".");
			}
			catch (Exception ex)
			{
				Logger.Debug(ex, "Rejecting upload " + f.FullName);
			}
		}
	}
}
