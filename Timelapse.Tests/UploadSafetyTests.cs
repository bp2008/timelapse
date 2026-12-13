using System.Buffers.Binary;
using System.Text;
using Timelapse.Ingest;
using Timelapse.Storage;
using Xunit;

namespace Timelapse.Tests
{
	/// <summary>
	/// Uploads must not be lost: bundles damaged by a crash are repaired without destroying anything, images that can't be
	/// archived wait on the local disk, and only a nearly full disk may cost the oldest of them.
	/// </summary>
	public class UploadSafetyTests : IDisposable
	{
		private readonly string root = Path.Combine(Path.GetTempPath(), "tl-safety-" + Guid.NewGuid().ToString("N"));
		private readonly BundleStore store = new BundleStore(16 * 1024 * 1024) { RepairOnRead = false };

		public UploadSafetyTests()
		{
			Directory.CreateDirectory(root);
		}

		public void Dispose()
		{
			store.Stop();
			try { Directory.Delete(root, true); } catch { }
		}

		/// <summary>A JPEG-shaped image: start marker, random bytes, end marker.</summary>
		private static byte[] Jpeg(int seed, int size = 5000)
		{
			byte[] b = new byte[size];
			new Random(seed).NextBytes(b);
			b[0] = 0xFF; b[1] = 0xD8; b[2] = 0xFF; b[3] = 0xE0;
			// No accidental end markers before the real one, so "cut short" is unambiguous.
			for (int i = 4; i < size - 2; i++)
				if (b[i] == 0xFF)
					b[i] = 0xFE;
			b[^2] = 0xFF; b[^1] = 0xD9;
			return b;
		}

		private static string Key(int i) => "20261213" + (90000 + i).ToString("000000");

		private static byte[] Item(string key, byte[] data)
		{
			byte[] name = Encoding.UTF8.GetBytes(key);
			byte[] b = new byte[2 + name.Length + 4 + data.Length];
			BinaryPrimitives.WriteInt16BigEndian(b, (short)name.Length);
			name.CopyTo(b, 2);
			BinaryPrimitives.WriteInt32BigEndian(b.AsSpan(2 + name.Length), data.Length);
			data.CopyTo(b, 2 + name.Length + 4);
			return b;
		}

		private async Task<BundleIndex> ReadFreshAsync(string path)
		{
			BundleStore s = new BundleStore(1024 * 1024) { RepairOnRead = false };
			try { return await s.GetIndexAsync(path); }
			finally { s.Stop(); }
		}

		private async Task<byte[]> ReadAsync(string path, string key)
		{
			BundleIndex idx = await ReadFreshAsync(path);
			BundleIndex.Entry e = idx.Entries.FirstOrDefault(x => x.Key == key);
			if (e == null)
				return null;
			using Microsoft.Win32.SafeHandles.SafeFileHandle h = File.OpenHandle(path);
			return await BundleIndex.ReadItemAsync(h, e);
		}

		[Fact]
		public async Task CrashWhileAppendingLeavesAHalfImageThatIsLeftOutAndReplacedByTheGoodCopy()
		{
			string path = Path.Combine(root, "13.bdl");
			// Many images, so the stored index is bigger than what the interrupted write got through.
			List<KeyValuePair<string, byte[]>> items = Enumerable.Range(0, 300).Select(i => new KeyValuePair<string, byte[]>(Key(i), Jpeg(i, 600))).ToList();
			await store.AppendAsync(path, items);
			byte[] before = File.ReadAllBytes(path);
			BundleIndex idx = await ReadFreshAsync(path);

			// The process dies after writing the start of the next image over the old index.
			byte[] good = Jpeg(1000, 5000);
			idx.Append(new[] { new KeyValuePair<string, byte[]>(Key(300), good) }, out byte[] tail, out _);
			using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Write))
			{
				fs.Position = idx.DataEnd;
				fs.Write(tail, 0, 2 + 14 + 4 + 3000);
			}
			Assert.Equal(before.Length, new FileInfo(path).Length); // the old index was longer than what was written

			BundleIndex damaged = await ReadFreshAsync(path);
			Assert.True(damaged.WasRebuilt);
			Assert.Equal(300, damaged.Count);
			Assert.Equal(new[] { Key(300) }, damaged.DroppedKeys);

			// The good copy (still in the upload folder or the queue) is archived again, and the bundle is repaired.
			List<string> skipped = await store.AppendAsync(path, new[] { new KeyValuePair<string, byte[]>(Key(300), good) });
			Assert.Empty(skipped);
			BundleIndex repaired = await ReadFreshAsync(path);
			Assert.False(repaired.WasRebuilt);
			Assert.Equal(301, repaired.Count);
			Assert.Equal(good, await ReadAsync(path, Key(300)));
			for (int i = 0; i < 300; i += 37)
				Assert.Equal(items[i].Value, await ReadAsync(path, Key(i)));
		}

		[Fact]
		public async Task CrashWhileWritingTheIndexKeepsTheImageAndTheRetryIsADuplicate()
		{
			string path = Path.Combine(root, "14.bdl");
			await store.AppendAsync(path, new[] { new KeyValuePair<string, byte[]>(Key(1), Jpeg(1)) });
			BundleIndex idx = await ReadFreshAsync(path);
			byte[] img = Jpeg(2);
			idx.Append(new[] { new KeyValuePair<string, byte[]>(Key(2), img) }, out byte[] tail, out _);
			using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Write))
			{
				fs.Position = idx.DataEnd;
				fs.Write(tail, 0, tail.Length - 20); // the image is complete; the new index is not
			}
			BundleIndex damaged = await ReadFreshAsync(path);
			Assert.True(damaged.WasRebuilt);
			Assert.Equal(new[] { Key(1), Key(2) }, damaged.Entries.Select(e => e.Key));
			Assert.Empty(damaged.DroppedKeys);

			// Importing the same image again fails gracefully: it is reported as already there.
			List<string> skipped = await store.AppendAsync(path, new[] { new KeyValuePair<string, byte[]>(Key(2), img) });
			Assert.Equal(new[] { Key(2) }, skipped);
			Assert.False((await ReadFreshAsync(path)).WasRebuilt);
			Assert.Equal(img, await ReadAsync(path, Key(2)));
		}

		[Fact]
		public async Task ImagesAfterDamagedBytesAreFoundAgain()
		{
			string path = Path.Combine(root, "15.bdl");
			byte[] a = Jpeg(1), b = Jpeg(2), c = Jpeg(3);
			byte[] garbage = new byte[1500];
			new Random(9).NextBytes(garbage);
			using (MemoryStream ms = new MemoryStream())
			{
				ms.Write(Item(Key(1), a));
				ms.Write(Item(Key(2), b));
				ms.Write(garbage);
				ms.Write(Item(Key(3), c));
				ms.Write(new byte[] { 0xCF, 0xC7, 0x00 }); // the start of an index, cut off
				File.WriteAllBytes(path, ms.ToArray());
			}
			BundleIndex idx = await ReadFreshAsync(path);
			Assert.True(idx.WasRebuilt);
			Assert.Equal(new[] { Key(1), Key(2), Key(3) }, idx.Entries.Select(e => e.Key));
			Assert.Equal(c, await ReadAsync(path, Key(3)));
		}

		[Fact]
		public async Task ReadingADamagedBundleRepairsItWithoutLosingAByte()
		{
			string path = Path.Combine(root, "16.bdl");
			await store.AppendAsync(path, new[] { new KeyValuePair<string, byte[]>(Key(1), Jpeg(1)), new KeyValuePair<string, byte[]>(Key(2), Jpeg(2)) });
			byte[] full = File.ReadAllBytes(path);
			byte[] damaged = full.AsSpan(0, full.Length - 5).ToArray(); // the trailer is cut off
			File.WriteAllBytes(path, damaged);

			BundleStore reader = new BundleStore(1024 * 1024);
			try
			{
				BundleIndex idx = await reader.GetIndexAsync(path);
				Assert.Equal(2, idx.Count);
				for (int i = 0; i < 100 && (await ReadFreshAsync(path)).WasRebuilt; i++)
					await Task.Delay(50);
			}
			finally
			{
				reader.Stop();
			}
			Assert.False((await ReadFreshAsync(path)).WasRebuilt);
			byte[] after = File.ReadAllBytes(path);
			Assert.True(after.Length > damaged.Length);
			Assert.Equal(damaged, after.AsSpan(0, damaged.Length).ToArray());
			Assert.Equal(Jpeg(2), await ReadAsync(path, Key(2)));
		}

		[Fact]
		public void ArchiveFolderIsNotCreatedUnderAnEmptyMountPoint()
		{
			string mount = Path.Combine(root, "mnt");
			Directory.CreateDirectory(mount);
			ArchiveAvailability av = new ArchiveAvailability(Path.Combine(mount, "ImageArchive")) { MayCreateRoot = false };
			Assert.False(av.CanWrite()); // unmounted: the mount point is empty
			File.WriteAllBytes(Path.Combine(mount, "other.txt"), new byte[] { 1 });
			Assert.True(av.CanWrite()); // mounted share without the folder yet
			Directory.Delete(mount, true);
			Assert.False(av.CanWrite());
			av.MayCreateRoot = true; // inside the data folder
			Assert.True(av.CanWrite());
		}

		[Theory]
		[InlineData("20261213095500")]
		[InlineData("20261213095500 41.5")]
		[InlineData("20261213095500 -3")]
		[InlineData("20261213095500 41°F")]
		[InlineData("20261213095500 a/b\\c")]
		public void PendingFileNamesRoundTrip(string key)
		{
			string name = PendingUploads.FileNameOf(key);
			Assert.DoesNotContain('/', name);
			Assert.DoesNotContain('\\', name);
			Assert.Equal(key, PendingUploads.KeyOf(name));
		}

		[Theory]
		[InlineData("foo.jpg")]
		[InlineData("2026121309550.jpg")]
		[InlineData(".tl-pending-0011.tmp")]
		[InlineData("x41.jpg")]
		[InlineData("20261213095500.jpeg")]
		public void ForeignFilesAreNotPendingImages(string name)
		{
			Assert.Null(PendingUploads.KeyOf(name));
		}

		[Fact]
		public void PendingImageIsKeptOnceAndListedInOrder()
		{
			PendingUploads p = new PendingUploads(Path.Combine(root, "pending"));
			Assert.True(p.Add("cam1", Key(2), Jpeg(2)));
			Assert.True(p.Add("cam1", Key(1), Jpeg(1)));
			Assert.False(p.Add("cam1", Key(1), Jpeg(99))); // the first image of a timestamp wins, as in the archive
			List<(FileInfo file, string key)> list = p.List("cam1");
			Assert.Equal(new[] { Key(1), Key(2) }, list.Select(x => x.key));
			Assert.Equal(Jpeg(1), File.ReadAllBytes(list[0].file.FullName));
			Assert.Equal(new[] { "cam1" }, p.CameraIds());
		}

		[Fact]
		public void NearlyFullDiskLosesOnlyTheOldestWaitingImages()
		{
			string full = Path.Combine(root, "full"), roomy = Path.Combine(root, "roomy");
			Directory.CreateDirectory(full);
			Directory.CreateDirectory(roomy);
			DateTime t0 = DateTime.UtcNow.AddHours(-1);
			for (int i = 0; i < 5; i++)
			{
				string f = Path.Combine(full, "img" + i + ".jpg");
				File.WriteAllBytes(f, new byte[] { 1 });
				File.SetLastWriteTimeUtc(f, t0.AddMinutes(i));
				string g = Path.Combine(roomy, "img" + i + ".jpg");
				File.WriteAllBytes(g, new byte[] { 1 });
				File.SetLastWriteTimeUtc(g, t0.AddMinutes(i));
			}
			File.WriteAllBytes(Path.Combine(full, "notes.txt"), new byte[] { 1 });
			// The "full" disk has enough room again once 2 of its images are gone.
			long? Free(string d) => Path.GetFullPath(d).TrimEnd(Path.DirectorySeparatorChar) == Path.GetFullPath(full)
				? (Directory.GetFiles(full, "*.jpg").Length > 3 ? 10 : 1000) : 1000;
			int deleted = FreeSpace.Enforce(new[] { full, roomy }, Free, 100);
			Assert.Equal(2, deleted);
			Assert.Equal(new[] { "img2.jpg", "img3.jpg", "img4.jpg" }, Directory.GetFiles(full, "*.jpg").Select(Path.GetFileName).OrderBy(x => x));
			Assert.True(File.Exists(Path.Combine(full, "notes.txt")));
			Assert.Equal(5, Directory.GetFiles(roomy).Length);
		}
	}
}
