using System.Buffers.Binary;
using System.Text;
using Timelapse.Storage;
using Xunit;

namespace Timelapse.Tests
{
	/// <summary>
	/// The .bdl format must stay byte-compatible with the previous TimelapseService so existing archives keep working
	/// and can still be read by the old version.  These tests write and parse bundles with an independent
	/// implementation of the old format.
	/// </summary>
	public class BundleFormatTests : IDisposable
	{
		private readonly string dir = Path.Combine(Path.GetTempPath(), "timelapse-tests-" + Guid.NewGuid().ToString("N"));
		public BundleFormatTests() { Directory.CreateDirectory(dir); }
		public void Dispose() { try { Directory.Delete(dir, true); } catch { } }

		/// <summary>Writes a bundle exactly as the old FileBundle code did.</summary>
		internal static byte[] WriteOldFormat(IList<(string name, byte[] data)> items)
		{
			MemoryStream ms = new MemoryStream();
			List<(string, long)> positions = new List<(string, long)>();
			foreach ((string name, byte[] data) in items)
			{
				positions.Add((name, ms.Position));
				byte[] n = Encoding.UTF8.GetBytes(name);
				WriteInt16(ms, (short)n.Length);
				ms.Write(n);
				WriteInt32(ms, data.Length);
				ms.Write(data);
			}
			long indexPos = ms.Position;
			WriteInt16(ms, -12345);
			foreach ((string name, long pos) in positions)
			{
				byte[] n = Encoding.UTF8.GetBytes(name);
				WriteInt16(ms, (short)n.Length);
				ms.Write(n);
				WriteInt64(ms, pos);
			}
			WriteInt64(ms, indexPos);
			return ms.ToArray();
		}

		/// <summary>Reads a bundle the way the old FileBundle code did: trailer → index → items.</summary>
		internal static Dictionary<string, byte[]> ReadOldFormat(byte[] file)
		{
			Dictionary<string, byte[]> result = new Dictionary<string, byte[]>();
			long indexPos = BinaryPrimitives.ReadInt64BigEndian(file.AsSpan(file.Length - 8));
			int p = (int)indexPos;
			Assert.Equal(-12345, BinaryPrimitives.ReadInt16BigEndian(file.AsSpan(p)));
			p += 2;
			while (p < file.Length - 8)
			{
				short nl = BinaryPrimitives.ReadInt16BigEndian(file.AsSpan(p)); p += 2;
				string name = Encoding.UTF8.GetString(file, p, nl); p += nl;
				long pos = BinaryPrimitives.ReadInt64BigEndian(file.AsSpan(p)); p += 8;
				int q = (int)pos;
				short nl2 = BinaryPrimitives.ReadInt16BigEndian(file.AsSpan(q)); q += 2;
				Assert.Equal(name, Encoding.UTF8.GetString(file, q, nl2)); q += nl2;
				int len = BinaryPrimitives.ReadInt32BigEndian(file.AsSpan(q)); q += 4;
				result[name] = file.AsSpan(q, len).ToArray();
			}
			Assert.Equal(file.Length - 8, p);
			return result;
		}

		private static void WriteInt16(Stream s, short v) { Span<byte> b = stackalloc byte[2]; BinaryPrimitives.WriteInt16BigEndian(b, v); s.Write(b); }
		private static void WriteInt32(Stream s, int v) { Span<byte> b = stackalloc byte[4]; BinaryPrimitives.WriteInt32BigEndian(b, v); s.Write(b); }
		private static void WriteInt64(Stream s, long v) { Span<byte> b = stackalloc byte[8]; BinaryPrimitives.WriteInt64BigEndian(b, v); s.Write(b); }

		private static byte[] Jpeg(int seed, int size = 1000)
		{
			byte[] b = new byte[size];
			new Random(seed).NextBytes(b);
			b[0] = 0xFF; b[1] = 0xD8;
			b[^2] = 0xFF; b[^1] = 0xD9;
			return b;
		}

		[Fact]
		public async Task ReadsBundlesWrittenByTheOldVersion()
		{
			string path = Path.Combine(dir, "11.bdl");
			var items = new List<(string, byte[])> { ("20241211000000", Jpeg(1)), ("20241211000100 -4.5", Jpeg(2, 5000)), ("20241211000200", Jpeg(3, 2)) };
			File.WriteAllBytes(path, WriteOldFormat(items));

			BundleStore store = new BundleStore(16 * 1024 * 1024);
			try
			{
				BundleIndex idx = await store.GetIndexAsync(path);
				Assert.Equal(3, idx.Count);
				Assert.False(idx.WasRebuilt);
				BundleIndex.Entry e = idx.FindByTimestamp("20241211000100");
				Assert.NotNull(e);
				Assert.Equal("-4.5", BundleKey.TemperatureOf(e.Key));
				Assert.Equal(Jpeg(2, 5000), await store.GetItemAsync(path, e));
				Assert.Equal("20241211000200", idx.Last.Timestamp);
			}
			finally { store.Stop(); }
		}

		[Fact]
		public async Task AppendedBundlesAreReadableByTheOldAlgorithm()
		{
			string path = Path.Combine(dir, "12.bdl");
			File.WriteAllBytes(path, WriteOldFormat(new List<(string, byte[])> { ("20241212080000", Jpeg(10)) }));

			BundleStore store = new BundleStore(16 * 1024 * 1024);
			try
			{
				await store.GetIndexAsync(path);
				await store.AppendAsync(path, new List<KeyValuePair<string, byte[]>> {
					new("20241212080100 12", Jpeg(11, 3000)),
					new("20241212080000", Jpeg(99)), // Duplicate: must be skipped, not overwrite.
				});
				await store.AppendAsync(path, new List<KeyValuePair<string, byte[]>> { new("20241212080200", Jpeg(12)) });
			}
			finally { store.Stop(); }

			Dictionary<string, byte[]> old = ReadOldFormat(File.ReadAllBytes(path));
			Assert.Equal(3, old.Count);
			Assert.Equal(Jpeg(10), old["20241212080000"]);
			Assert.Equal(Jpeg(11, 3000), old["20241212080100 12"]);
			Assert.Equal(Jpeg(12), old["20241212080200"]);
		}

		[Fact]
		public async Task NewBundleHasOldFormat()
		{
			string path = Path.Combine(dir, "new.bdl");
			BundleStore store = new BundleStore(1024 * 1024);
			try
			{
				await store.AppendAsync(path, new List<KeyValuePair<string, byte[]>> { new("20240101000000", Jpeg(5)) });
			}
			finally { store.Stop(); }
			byte[] expected = WriteOldFormat(new List<(string, byte[])> { ("20240101000000", Jpeg(5)) });
			Assert.Equal(expected, File.ReadAllBytes(path));
		}

		[Fact]
		public async Task CorruptIndexIsRebuiltFromItems()
		{
			string path = Path.Combine(dir, "corrupt.bdl");
			byte[] good = WriteOldFormat(new List<(string, byte[])> { ("20240101000000", Jpeg(1)), ("20240101000100", Jpeg(2)) });
			// Simulate a crash during an old-version append: item data written, index truncated.
			int itemsEnd = (int)BinaryPrimitives.ReadInt64BigEndian(good.AsSpan(good.Length - 8));
			File.WriteAllBytes(path, good.AsSpan(0, itemsEnd + 5).ToArray());

			BundleStore store = new BundleStore(1024 * 1024);
			try
			{
				BundleIndex idx = await store.GetIndexAsync(path);
				Assert.True(idx.WasRebuilt);
				Assert.Equal(2, idx.Count);
				Assert.Equal(Jpeg(2), await store.GetItemAsync(path, idx.FindByTimestamp("20240101000100")));
			}
			finally { store.Stop(); }
		}

		[Fact]
		public async Task HostileLengthsDoNotCrash()
		{
			string path = Path.Combine(dir, "hostile.bdl");
			byte[] b = new byte[64];
			BinaryPrimitives.WriteInt16BigEndian(b, 30000); // name length far past end of file
			BinaryPrimitives.WriteInt64BigEndian(b.AsSpan(56), long.MaxValue - 3); // bogus index position
			File.WriteAllBytes(path, b);
			BundleStore store = new BundleStore(1024 * 1024);
			try
			{
				BundleIndex idx = await store.GetIndexAsync(path);
				Assert.Equal(0, idx.Count);
			}
			finally { store.Stop(); }
		}

		[Fact]
		public async Task ReadsRealArchiveCopyIfPresent()
		{
			// Optional: the developer's local copy of real archive data (gitignored).
			string root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../temp/testdata/ImageArchive"));
			if (!Directory.Exists(root))
				return;
			BundleStore store = new BundleStore(64 * 1024 * 1024);
			try
			{
				foreach (string f in Directory.EnumerateFiles(root, "*.bdl", SearchOption.AllDirectories).Take(10))
				{
					BundleIndex idx = await store.GetIndexAsync(f);
					Assert.False(idx.WasRebuilt, f);
					Assert.True(idx.Count > 0, f);
					byte[] img = await store.GetItemAsync(f, idx.Last);
					Assert.True(img.Length > 2 && img[0] == 0xFF && img[1] == 0xD8, f + " last item is not a JPEG");
				}
			}
			finally { store.Stop(); }
		}
	}
}
