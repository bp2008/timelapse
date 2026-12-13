using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using BPUtil;
using Microsoft.Win32.SafeHandles;

namespace Timelapse.Storage
{
	/// <summary>
	/// <para>Reads and writes bundle files, with caching tuned for archives on slow (spinning or network) disks:</para>
	/// <list type="bullet">
	/// <item>Parsed indexes are cached and revalidated with a cheap file stat at most every few seconds.</item>
	/// <item>Image data is kept in a memory-bounded LRU cache.</item>
	/// <item>A day can be "warmed" for playback: starting at the playback position, a window of the bundle is read in large
	/// sequential reads (one seek instead of one per image), filling the image cache ahead of the viewer.  While playback
	/// continues through the window, the next window is read automatically (read-ahead), so even very large days stream
	/// from the disk sequentially.</item>
	/// </list>
	/// <para>Bundle data before an index position is never rewritten, so readers holding an older index can keep reading
	/// while new items are appended.</para>
	/// </summary>
	public sealed class BundleStore
	{
		private sealed class CachedIndex
		{
			public BundleIndex Index;
			public long Length;
			public DateTime LastWriteUtc;
			public long ValidatedAt;
		}

		/// <summary>Image bytes keyed by "bundlePath|key".</summary>
		private readonly LruCache<string, byte[]> images;
		private readonly LruCache<string, CachedIndex> indexes;
		private readonly SemaphoreSlim[] stripes = new SemaphoreSlim[64];
		private readonly Channel<WarmRequest> warmQueue = Channel.CreateBounded<WarmRequest>(new BoundedChannelOptions(16) { FullMode = BoundedChannelFullMode.DropWrite, SingleReader = true });
		private readonly ConcurrentDictionary<string, byte> warmPending = new ConcurrentDictionary<string, byte>(PathComparer);
		/// <summary>Read-ahead state of bundles being played.</summary>
		private readonly ConcurrentDictionary<string, WarmState> warmStates = new ConcurrentDictionary<string, WarmState>(PathComparer);

		private sealed class WarmRequest
		{
			public string Path;
			/// <summary>Start at this item (14-digit timestamp), or null.</summary>
			public string FromTimestamp;
			/// <summary>Start at this file position, or -1.</summary>
			public long FromPosition = -1;
		}

		private sealed class WarmState
		{
			/// <summary>File position up to which the bundle has been read ahead.</summary>
			public long Until;
			public long DataEnd;
			/// <summary>When playback last asked for this bundle (ticks); read-ahead stops after <see cref="WarmSessionTicks"/>.</summary>
			public long TouchedAt;
		}
		/// <summary>Maximum bytes read by one warm request.</summary>
		private const long WarmWindowBytes = 64L * 1024 * 1024;
		private static readonly long WarmSessionTicks = TimeSpan.FromMinutes(10).Ticks;
		private readonly CancellationTokenSource cts = new CancellationTokenSource();
		/// <summary>Damaged bundles whose repair was started (each is tried once per run).</summary>
		private readonly ConcurrentDictionary<string, byte> repairs = new ConcurrentDictionary<string, byte>(PathComparer);
		/// <summary>False to never repair bundles when reading them (they are still repaired when images are added).</summary>
		public bool RepairOnRead = true;
		private static readonly long RevalidateTicks = TimeSpan.FromSeconds(3).Ticks;

		/// <summary>Path comparer appropriate for the OS.</summary>
		public static StringComparer PathComparer => OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

		public BundleStore(long imageCacheBytes)
		{
			images = new LruCache<string, byte[]>(imageCacheBytes, b => b.Length + 64, PathComparer);
			indexes = new LruCache<string, CachedIndex>(8192, c => 1, PathComparer);
			for (int i = 0; i < stripes.Length; i++)
				stripes[i] = new SemaphoreSlim(1, 1);
			_ = Task.Run(WarmWorker);
		}

		/// <summary>Image cache statistics.</summary>
		public (long bytes, long capacity, int count, long hits, long misses) ImageCacheStats => (images.TotalWeight, images.Capacity, images.Count, images.Hits, images.Misses);

		/// <summary>Empties the image and index caches (the next request for anything reads the disk again).</summary>
		public void ClearCaches()
		{
			images.Clear();
			indexes.Clear();
		}

		/// <summary>Changes the image cache budget.</summary>
		public void SetImageCacheBytes(long bytes) => images.Capacity = bytes;

		/// <summary>Stops background work.</summary>
		public void Stop()
		{
			cts.Cancel();
			warmQueue.Writer.TryComplete();
		}

		private SemaphoreSlim LockFor(string path)
		{
			int h = PathComparer.GetHashCode(path) & 0x7fffffff;
			return stripes[h % stripes.Length];
		}

		private static SafeFileHandle OpenRead(string path)
		{
			return File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, FileOptions.Asynchronous);
		}

		/// <summary>
		/// Gets the index of a bundle, or null if the file does not exist.  I/O errors are retried a few times (the file may be
		/// briefly locked by a writer in another process) before being thrown.
		/// </summary>
		public async Task<BundleIndex> GetIndexAsync(string path, CancellationToken ct = default)
		{
			long now = Environment.TickCount64 * TimeSpan.TicksPerMillisecond;
			if (indexes.TryGet(path, out CachedIndex ci) && now - ci.ValidatedAt < RevalidateTicks)
				return ci.Index;
			FileInfo fi = new FileInfo(path);
			if (!fi.Exists)
			{
				indexes.Remove(path);
				return null;
			}
			if (ci != null && ci.Length == fi.Length && ci.LastWriteUtc == fi.LastWriteTimeUtc)
			{
				ci.ValidatedAt = now;
				return ci.Index;
			}
			SemaphoreSlim sem = LockFor(path);
			await sem.WaitAsync(ct).ConfigureAwait(false);
			try
			{
				// Another caller may have loaded it while we waited.
				if (indexes.TryGet(path, out ci) && now - ci.ValidatedAt < RevalidateTicks && ci.Length == fi.Length)
					return ci.Index;
				for (int attempt = 1; ; attempt++)
				{
					try
					{
						fi.Refresh();
						if (!fi.Exists)
							return null;
						using SafeFileHandle h = OpenRead(path);
						long len = RandomAccess.GetLength(h);
						BundleIndex idx = await BundleIndex.ReadAsync(h, ct).ConfigureAwait(false);
						indexes.Set(path, new CachedIndex() { Index = idx, Length = len, LastWriteUtc = fi.LastWriteTimeUtc, ValidatedAt = now });
						if (idx.WasRebuilt && len > 0 && RepairOnRead && repairs.TryAdd(path, 0))
							_ = Task.Run(() => RepairAsync(path));
						return idx;
					}
					catch (IOException) when (attempt < 4 && !ct.IsCancellationRequested)
					{
						await Task.Delay(250 * attempt, ct).ConfigureAwait(false);
					}
				}
			}
			finally
			{
				sem.Release();
			}
		}

		/// <summary>
		/// Gets the data of one item, from cache or disk.  Returns null if the item does not exist or is unreadable.
		/// </summary>
		public async Task<byte[]> GetItemAsync(string path, BundleIndex.Entry entry, CancellationToken ct = default)
		{
			string cacheKey = path + "|" + entry.Key;
			ContinueReadAhead(path, entry);
			if (images.TryGet(cacheKey, out byte[] data))
				return data;
			for (int attempt = 1; ; attempt++)
			{
				try
				{
					using SafeFileHandle h = OpenRead(path);
					data = await BundleIndex.ReadItemAsync(h, entry, ct).ConfigureAwait(false);
					break;
				}
				catch (FileNotFoundException)
				{
					return null;
				}
				catch (DirectoryNotFoundException)
				{
					return null;
				}
				catch (IOException) when (attempt < 4 && !ct.IsCancellationRequested)
				{
					await Task.Delay(250 * attempt, ct).ConfigureAwait(false);
				}
			}
			if (data == null)
			{
				Logger.Info("Bundle item \"" + entry.Key + "\" could not be read from " + path + " (index and data disagree).");
				indexes.Remove(path);
				return null;
			}
			images.Set(cacheKey, data);
			return data;
		}

		/// <summary>True if the item's data is in the memory cache.</summary>
		public bool IsCached(string path, BundleIndex.Entry entry) => images.Contains(path + "|" + entry.Key);

		/// <summary>Repairs a damaged bundle (see <see cref="AppendAsync"/>); errors are logged.</summary>
		public async Task RepairAsync(string path)
		{
			try
			{
				await AppendAsync(path, Array.Empty<KeyValuePair<string, byte[]>>(), cts.Token).ConfigureAwait(false);
			}
			catch (OperationCanceledException) { }
			catch (Exception ex)
			{
				Logger.Debug(ex, "Repairing bundle " + path);
			}
		}

		/// <summary>
		/// <para>Appends items to a bundle (creating it and its folder if needed) and flushes to disk.  Items whose names already
		/// exist are skipped.  Returns the names that were skipped.</para>
		/// <para>If the bundle's index is damaged (a crash while writing it), the bundle is repaired: the items are found by
		/// scanning, and the new items and a new index are written after everything in the file, so no byte of it is lost.
		/// Images that were cut short are left out of the index, so a good copy of them can still be added.  With no items,
		/// only repairs.</para>
		/// </summary>
		public async Task<List<string>> AppendAsync(string path, IReadOnlyList<KeyValuePair<string, byte[]>> items, CancellationToken ct = default)
		{
			SemaphoreSlim sem = LockFor(path);
			await sem.WaitAsync(ct).ConfigureAwait(false);
			try
			{
				Directory.CreateDirectory(Path.GetDirectoryName(path));
				List<string> skipped;
				BundleIndex newIndex;
				using (FileStream fs = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read, 1, FileOptions.None))
				{
					BundleIndex idx = await BundleIndex.ReadAsync(fs.SafeFileHandle, ct).ConfigureAwait(false);
					bool repair = idx.WasRebuilt && fs.Length > 0;
					if (items.Count == 0 && !repair)
						return new List<string>();
					long writeAt = repair ? fs.Length : idx.DataEnd;
					newIndex = idx.Append(items, writeAt, out byte[] tail, out skipped);
					if (repair)
						Logger.Info("Repaired the damaged bundle " + path + ": " + idx.Count + " images found and indexed again"
							+ (idx.DroppedKeys.Count > 0 ? "; left out " + idx.DroppedKeys.Count + " that were cut short (" + string.Join(", ", idx.DroppedKeys) + "), so a good copy can be added" : "")
							+ (idx.UnindexedBytes > 0 ? "; " + idx.UnindexedBytes + " bytes that are not part of an image were kept in the file" : "") + ".");
					fs.Position = writeAt;
					await fs.WriteAsync(tail, ct).ConfigureAwait(false);
					if (fs.Length != fs.Position)
						fs.SetLength(fs.Position);
					fs.Flush(true);
				}
				FileInfo fi = new FileInfo(path);
				indexes.Set(path, new CachedIndex()
				{
					Index = newIndex,
					Length = fi.Length,
					LastWriteUtc = fi.LastWriteTimeUtc,
					ValidatedAt = Environment.TickCount64 * TimeSpan.TicksPerMillisecond
				});
				return skipped;
			}
			finally
			{
				sem.Release();
			}
		}

		private long WindowBytes => Math.Max(4L * 1024 * 1024, Math.Min(WarmWindowBytes, images.Capacity / 4));

		/// <summary>
		/// Requests that a bundle be read into the image cache in the background, starting at the item with the given timestamp
		/// (or the beginning), and keeps reading ahead while the bundle's items are requested.  Cheap to call repeatedly;
		/// requests are de-duplicated and dropped when the queue is full.
		/// </summary>
		public void RequestWarm(string path, string fromTimestamp = null)
		{
			WarmState st = warmStates.GetOrAdd(path, _ => new WarmState());
			st.TouchedAt = DateTime.UtcNow.Ticks;
			Enqueue(new WarmRequest() { Path = path, FromTimestamp = fromTimestamp });
			if (warmStates.Count > 256)
				PruneWarmStates();
		}

		private void Enqueue(WarmRequest r)
		{
			if (images.Capacity <= 0)
				return;
			if (warmPending.TryAdd(r.Path, 0))
			{
				if (!warmQueue.Writer.TryWrite(r))
					warmPending.TryRemove(r.Path, out _);
			}
		}

		/// <summary>If the bundle is being played and the request is approaching the end of the read-ahead window, reads the next window.</summary>
		private void ContinueReadAhead(string path, BundleIndex.Entry entry)
		{
			if (!warmStates.TryGetValue(path, out WarmState st))
				return;
			long now = DateTime.UtcNow.Ticks;
			if (now - st.TouchedAt > WarmSessionTicks)
			{
				warmStates.TryRemove(path, out _);
				return;
			}
			st.TouchedAt = now;
			if (st.Until >= st.DataEnd || st.Until == 0)
				return;
			if (entry.Position + WindowBytes / 2 >= st.Until)
				Enqueue(new WarmRequest() { Path = path, FromPosition = Math.Max(st.Until, entry.Position) });
		}

		private void PruneWarmStates()
		{
			long now = DateTime.UtcNow.Ticks;
			foreach (KeyValuePair<string, WarmState> kv in warmStates)
				if (now - kv.Value.TouchedAt > WarmSessionTicks)
					warmStates.TryRemove(kv.Key, out _);
		}

		private async Task WarmWorker()
		{
			try
			{
				await foreach (WarmRequest r in warmQueue.Reader.ReadAllAsync(cts.Token).ConfigureAwait(false))
				{
					try
					{
						await WarmAsync(r, cts.Token).ConfigureAwait(false);
					}
					catch (OperationCanceledException) when (cts.IsCancellationRequested)
					{
						return;
					}
					catch (Exception ex)
					{
						if (ex is not FileNotFoundException && ex is not DirectoryNotFoundException)
							Logger.Debug(ex, "Warming " + r.Path);
					}
					finally
					{
						warmPending.TryRemove(r.Path, out _);
					}
				}
			}
			catch (OperationCanceledException) { }
		}

		private async Task WarmAsync(WarmRequest r, CancellationToken ct)
		{
			string path = r.Path;
			BundleIndex idx = await GetIndexAsync(path, ct).ConfigureAwait(false);
			if (idx == null || idx.Count == 0)
				return;
			IReadOnlyList<BundleIndex.Entry> entries = idx.EntriesByPosition;
			long startPos = 0;
			if (r.FromPosition >= 0)
				startPos = r.FromPosition;
			else if (r.FromTimestamp != null)
				startPos = idx.FindByTimestamp(r.FromTimestamp)?.Position ?? 0;
			int first = 0;
			while (first < entries.Count && entries[first].Position < startPos)
				first++;
			long windowEnd = (first < entries.Count ? entries[first].Position : startPos) + WindowBytes;
			// Skip leading entries that are already cached (e.g. playback resumed inside a window that was read before).
			while (first < entries.Count && entries[first].Position < windowEnd && IsCached(path, entries[first]))
				first++;
			int last = first;
			while (last < entries.Count && entries[last].Position + entries[last].Span <= windowEnd)
				last++;
			if (last == first && first < entries.Count)
				last = first + 1; // Always make progress, even if one item is larger than the window.
			WarmState st = warmStates.GetOrAdd(path, _ => new WarmState() { TouchedAt = DateTime.UtcNow.Ticks });
			st.DataEnd = idx.DataEnd;
			long until = last < entries.Count ? entries[last].Position : idx.DataEnd;
			if (first >= last)
			{
				st.Until = Math.Max(st.Until, until);
				return;
			}
			using SafeFileHandle h = OpenRead(path);
			const int chunkSize = 8 * 1024 * 1024;
			int i = first;
			while (i < last)
			{
				// Gather consecutive entries that fit in one chunk (always at least one).
				long start = entries[i].Position;
				int j = i;
				long end = start;
				while (j < last && (j == i || entries[j].Position + entries[j].Span - start <= chunkSize))
				{
					end = entries[j].Position + entries[j].Span;
					j++;
				}
				long size = end - start;
				if (size <= 0 || size > BundleIndex.MaxItemLength * 2L)
					return;
				byte[] buf = new byte[size];
				int total = 0;
				while (total < buf.Length)
				{
					int n = await RandomAccess.ReadAsync(h, buf.AsMemory(total), start + total, ct).ConfigureAwait(false);
					if (n <= 0)
						return;
					total += n;
				}
				for (int k = i; k < j; k++)
				{
					BundleIndex.Entry e = entries[k];
					string cacheKey = path + "|" + e.Key;
					if (images.Contains(cacheKey))
						continue;
					byte[] data = BundleIndex.ParseItem(buf, (int)(e.Position - start), (int)e.Span, e.Key);
					if (data != null)
						images.Set(cacheKey, data);
				}
				i = j;
				st.Until = Math.Max(st.Until, end);
			}
			st.Until = Math.Max(st.Until, until);
		}
	}
}
