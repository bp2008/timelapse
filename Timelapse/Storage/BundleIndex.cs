using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

namespace Timelapse.Storage
{
	/// <summary>
	/// <para>The table of contents of a bundle (<c>.bdl</c>) file.  Immutable.</para>
	/// <para>Bundle file format (all integers big-endian), unchanged since the original Timelapse:</para>
	/// <code>
	/// item*   : int16 nameLength, byte[nameLength] name (UTF-8), int32 dataLength, byte[dataLength] data
	/// index   : int16 -12345 (magic), then per item: int16 nameLength, byte[nameLength] name, int64 itemPosition
	/// trailer : int64 indexPosition
	/// </code>
	/// </summary>
	public sealed class BundleIndex
	{
		/// <summary>Marks the start of the index.</summary>
		public const short Magic = -12345;
		/// <summary>Longest item name accepted when reading.</summary>
		public const int MaxNameLength = 1024;
		/// <summary>Largest item accepted when reading.</summary>
		public const int MaxItemLength = 256 * 1024 * 1024;
		/// <summary>Largest index accepted when reading.</summary>
		private const int MaxIndexLength = 64 * 1024 * 1024;

		/// <summary>One item in a bundle.</summary>
		public sealed class Entry
		{
			/// <summary>Item name (see <see cref="BundleKey"/>).</summary>
			public string Key;
			/// <summary>The 14-digit timestamp prefix of the key, or null if the key is not timestamp-shaped.</summary>
			public string Timestamp;
			/// <summary>File offset of the item's header.</summary>
			public long Position;
			/// <summary>Bytes from <see cref="Position"/> to the start of the next item (header + data + any slack).</summary>
			public long Span;
		}

		/// <summary>Entries sorted by key (ordinal).</summary>
		public readonly IReadOnlyList<Entry> Entries;
		/// <summary>Entries sorted by file position.</summary>
		public readonly IReadOnlyList<Entry> EntriesByPosition;
		/// <summary>Offset where item data ends and the index begins (where new items are appended).</summary>
		public readonly long DataEnd;
		/// <summary>True if the stored index was unreadable and this index was rebuilt by scanning the items.</summary>
		public readonly bool WasRebuilt;
		private readonly Dictionary<string, Entry> byTimestamp;
		private readonly HashSet<string> keys;

		/// <summary>An index with no items.</summary>
		public static readonly BundleIndex Empty = new BundleIndex(new List<(string, long)>(), 0, false);

		private BundleIndex(List<(string key, long pos)> items, long dataEnd, bool rebuilt)
		{
			DataEnd = dataEnd;
			WasRebuilt = rebuilt;
			keys = new HashSet<string>(StringComparer.Ordinal);
			List<Entry> list = new List<Entry>(items.Count);
			foreach ((string key, long pos) in items)
			{
				if (!keys.Add(key))
					continue; // Duplicate name: keep the first.
				list.Add(new Entry() { Key = key, Timestamp = BundleKey.TimestampOf(key), Position = pos });
			}
			List<Entry> byPos = list.OrderBy(e => e.Position).ToList();
			for (int i = 0; i < byPos.Count; i++)
				byPos[i].Span = (i + 1 < byPos.Count ? byPos[i + 1].Position : dataEnd) - byPos[i].Position;
			list.Sort((a, b) => string.CompareOrdinal(a.Key, b.Key));
			Entries = list;
			EntriesByPosition = byPos;
			byTimestamp = new Dictionary<string, Entry>(StringComparer.Ordinal);
			foreach (Entry e in list)
				if (e.Timestamp != null && !byTimestamp.ContainsKey(e.Timestamp))
					byTimestamp[e.Timestamp] = e;
		}

		/// <summary>Number of items.</summary>
		public int Count => Entries.Count;

		/// <summary>Finds an item by its 14-digit timestamp.  Returns null if not present.</summary>
		public Entry FindByTimestamp(string timestamp)
		{
			if (timestamp == null)
				return null;
			byTimestamp.TryGetValue(timestamp, out Entry e);
			return e;
		}

		/// <summary>True if an item with this exact name exists.</summary>
		public bool ContainsKey(string key) => keys.Contains(key);

		/// <summary>The newest timestamped entry, or null.</summary>
		public Entry Last
		{
			get
			{
				for (int i = Entries.Count - 1; i >= 0; i--)
					if (Entries[i].Timestamp != null)
						return Entries[i];
				return null;
			}
		}

		#region Reading
		/// <summary>
		/// Reads the index of an open bundle.  If the stored index is missing or corrupt, the items are scanned instead
		/// (nothing is written).  Throws only for I/O errors.
		/// </summary>
		public static async Task<BundleIndex> ReadAsync(SafeFileHandle handle, CancellationToken ct = default)
		{
			long len = RandomAccess.GetLength(handle);
			if (len == 0)
				return Empty;
			BundleIndex idx = await TryReadStoredIndexAsync(handle, len, ct).ConfigureAwait(false);
			if (idx != null)
				return idx;
			return await ScanAsync(handle, len, ct).ConfigureAwait(false);
		}

		private static async Task<BundleIndex> TryReadStoredIndexAsync(SafeFileHandle handle, long len, CancellationToken ct)
		{
			if (len < 10)
				return null;
			byte[] trailer = new byte[8];
			if (!await ReadExactAsync(handle, trailer, len - 8, ct).ConfigureAwait(false))
				return null;
			long indexPos = BinaryPrimitives.ReadInt64BigEndian(trailer);
			long indexEnd = len - 8;
			if (indexPos < 0 || indexPos + 2 > indexEnd || indexEnd - indexPos > MaxIndexLength)
				return null;
			byte[] buf = new byte[indexEnd - indexPos];
			if (!await ReadExactAsync(handle, buf, indexPos, ct).ConfigureAwait(false))
				return null;
			if (BinaryPrimitives.ReadInt16BigEndian(buf) != Magic)
				return null;
			List<(string, long)> items = new List<(string, long)>();
			int p = 2;
			while (p < buf.Length)
			{
				if (p + 2 > buf.Length)
					return null;
				int nameLen = BinaryPrimitives.ReadInt16BigEndian(buf.AsSpan(p));
				p += 2;
				if (nameLen < 1 || nameLen > MaxNameLength || p + nameLen + 8 > buf.Length)
					return null;
				string name = Encoding.UTF8.GetString(buf, p, nameLen);
				p += nameLen;
				long pos = BinaryPrimitives.ReadInt64BigEndian(buf.AsSpan(p));
				p += 8;
				if (pos < 0 || pos >= indexPos)
					return null;
				items.Add((name, pos));
			}
			return new BundleIndex(items, indexPos, false);
		}

		/// <summary>
		/// Rebuilds an index by walking the items from the start of the file, stopping at the first thing that is not a
		/// complete item (normally the stored index, whose magic number reads as a negative name length).
		/// </summary>
		private static async Task<BundleIndex> ScanAsync(SafeFileHandle handle, long len, CancellationToken ct)
		{
			List<(string, long)> items = new List<(string, long)>();
			long pos = 0;
			byte[] head = new byte[2 + MaxNameLength + 4];
			while (pos + 6 <= len)
			{
				int want = (int)Math.Min(head.Length, len - pos);
				int got = await RandomAccess.ReadAsync(handle, head.AsMemory(0, want), pos, ct).ConfigureAwait(false);
				if (got < 6)
					break;
				int nameLen = BinaryPrimitives.ReadInt16BigEndian(head);
				if (nameLen < 1 || nameLen > MaxNameLength || 2 + nameLen + 4 > got)
					break;
				int dataLen = BinaryPrimitives.ReadInt32BigEndian(head.AsSpan(2 + nameLen));
				long itemEnd = pos + 2 + nameLen + 4 + (long)dataLen;
				if (dataLen < 0 || dataLen > MaxItemLength || itemEnd > len)
					break;
				items.Add((Encoding.UTF8.GetString(head, 2, nameLen), pos));
				pos = itemEnd;
			}
			return new BundleIndex(items, pos, true);
		}

		/// <summary>
		/// Reads one item's data.  Returns null if the item at the entry's position does not match the entry.
		/// </summary>
		public static async Task<byte[]> ReadItemAsync(SafeFileHandle handle, Entry entry, CancellationToken ct = default)
		{
			if (entry.Span < 7 || entry.Span > MaxItemLength + 2 + MaxNameLength + 4)
				return null;
			byte[] buf = new byte[entry.Span];
			if (!await ReadExactAsync(handle, buf, entry.Position, ct).ConfigureAwait(false))
				return null;
			return ParseItem(buf, 0, buf.Length, entry.Key);
		}

		/// <summary>
		/// Parses an item from a buffer which begins at the item's header.  Returns null if the name does not match
		/// <paramref name="expectedKey"/> or the item does not fit within <paramref name="count"/> bytes.
		/// </summary>
		public static byte[] ParseItem(byte[] buf, int offset, int count, string expectedKey)
		{
			if (count < 6)
				return null;
			int nameLen = BinaryPrimitives.ReadInt16BigEndian(buf.AsSpan(offset));
			if (nameLen < 1 || nameLen > MaxNameLength || 2 + nameLen + 4 > count)
				return null;
			string name = Encoding.UTF8.GetString(buf, offset + 2, nameLen);
			if (expectedKey != null && name != expectedKey)
				return null;
			int dataLen = BinaryPrimitives.ReadInt32BigEndian(buf.AsSpan(offset + 2 + nameLen));
			int dataStart = 2 + nameLen + 4;
			if (dataLen < 0 || (long)dataStart + dataLen > count)
				return null;
			return buf.AsSpan(offset + dataStart, dataLen).ToArray();
		}

		private static async Task<bool> ReadExactAsync(SafeFileHandle handle, byte[] buf, long offset, CancellationToken ct)
		{
			int total = 0;
			while (total < buf.Length)
			{
				int n = await RandomAccess.ReadAsync(handle, buf.AsMemory(total), offset + total, ct).ConfigureAwait(false);
				if (n <= 0)
					return false;
				total += n;
			}
			return true;
		}
		#endregion

		#region Writing
		/// <summary>
		/// Returns a new index that also contains the given items, which will be written starting at <see cref="DataEnd"/>.
		/// Also returns the bytes to write at <see cref="DataEnd"/> (the items, the new index and the trailer), which
		/// together form the new end of the file.  Items whose names already exist are skipped and reported.
		/// </summary>
		public BundleIndex Append(IEnumerable<KeyValuePair<string, byte[]>> newItems, out byte[] tail, out List<string> skipped)
		{
			skipped = new List<string>();
			List<(string, long)> all = Entries.Select(e => (e.Key, e.Position)).ToList();
			HashSet<string> names = new HashSet<string>(keys, StringComparer.Ordinal);
			using MemoryStream ms = new MemoryStream();
			long pos = DataEnd;
			foreach (KeyValuePair<string, byte[]> item in newItems)
			{
				if (string.IsNullOrEmpty(item.Key) || item.Value == null)
					continue;
				byte[] nameBytes = Encoding.UTF8.GetBytes(item.Key);
				if (nameBytes.Length > MaxNameLength || item.Value.Length > MaxItemLength || !names.Add(item.Key))
				{
					skipped.Add(item.Key);
					continue;
				}
				all.Add((item.Key, pos));
				WriteInt16(ms, (short)nameBytes.Length);
				ms.Write(nameBytes);
				WriteInt32(ms, item.Value.Length);
				ms.Write(item.Value);
				pos = DataEnd + ms.Length;
			}
			BundleIndex result = new BundleIndex(all, pos, false);
			// Index entries are written in key order, like the original implementation.
			WriteInt16(ms, Magic);
			foreach (Entry e in result.Entries)
			{
				byte[] nameBytes = Encoding.UTF8.GetBytes(e.Key);
				WriteInt16(ms, (short)nameBytes.Length);
				ms.Write(nameBytes);
				WriteInt64(ms, e.Position);
			}
			WriteInt64(ms, pos);
			tail = ms.ToArray();
			return result;
		}

		private static void WriteInt16(Stream s, short v)
		{
			Span<byte> b = stackalloc byte[2];
			BinaryPrimitives.WriteInt16BigEndian(b, v);
			s.Write(b);
		}
		private static void WriteInt32(Stream s, int v)
		{
			Span<byte> b = stackalloc byte[4];
			BinaryPrimitives.WriteInt32BigEndian(b, v);
			s.Write(b);
		}
		private static void WriteInt64(Stream s, long v)
		{
			Span<byte> b = stackalloc byte[8];
			BinaryPrimitives.WriteInt64BigEndian(b, v);
			s.Write(b);
		}
		#endregion
	}
}
