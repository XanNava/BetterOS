using System.Collections.Concurrent;
using System.Globalization;
using System.IO.Compression;
using System.Text.Json;

using Alexander.Shared;

namespace Alexander.Services.Nightreign;

// What's recorded: the size of the application's window (both even) and how
// often a frame is made. Root: where recordings go (null: Videos\Alexander).
public sealed record RecordingFormat(
	string Application, int Width, int Height, double FramesPerSecond, string? Root = null);

// One square read: where it lies on the window (pixels from the window's
// top-left) and its pixels (3 bytes each, R G B, row after row).
public sealed record RecordedSquare(int X, int Y, int Width, int Height, byte[] Rgb);

// The names of what a recording folder holds.
public static class RecordingFiles {
	// What was read, square by square (SpoolWriter): cheap to write while playing.
	public const string Spool = "capture.spool";

	// Size, rate, when, whether it was closed properly.
	public const string Meta = "recording.json";

	// Written once the video is made (or it was given up on).
	public const string Encoded = "encoded.json";

	public const string Playlist = "stream.m3u8";

	public static string DefaultRoot => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), "Alexander");

	public static string RootOf(string? configured) => string.IsNullOrWhiteSpace(configured) ? DefaultRoot : configured;
}

public sealed class RecordingMeta {
	public string Application { get; set; } = "";
	public int Width { get; set; }
	public int Height { get; set; }
	public double FramesPerSecond { get; set; }
	public DateTime StartedAt { get; set; }

	// True once the recorder ended it properly (a crash leaves it false; the
	// spool is still read as far as it goes).
	public bool Closed { get; set; }
	public long Frames { get; set; }
}

// Writes what the watcher reads to disk, so the video can be made later:
// nothing is encoded while the game is being played. The watcher knows only
// this interface; a test gives its own.
public interface ISquareRecorder : IDisposable {
	// Where the recording being written is; null when none is.
	string? Folder { get; }

	// Why it isn't recording, in words for the user; null when it is, or
	// when it wasn't asked to.
	string? Problem { get; }

	// Frames handed over that weren't written because the disk was behind.
	long Dropped { get; }

	// True when a recording was started.
	bool Start(RecordingFormat format);

	// One frame: the squares read since the last one. The recorder keeps
	// the arrays - the caller doesn't touch them again.
	void Frame(IReadOnlyList<RecordedSquare> updated);

	void Stop();
}

// The spool: a header, then one record a frame - its length, then the
// squares of that frame (count; each: x, y, width, height, pixels),
// deflated at the fastest level. Records are written whole, so a recording
// that ended badly is still read up to its last good frame.
internal static class SpoolFormat {
	public static readonly byte[] Magic = "ASQ1"u8.ToArray();

	// The most a record may hold (a sanity limit when reading).
	public const int MaxRecord = 256 * 1024 * 1024;

	public static byte[] Pack(IReadOnlyList<RecordedSquare> squares) {
		using var raw = new MemoryStream();
		using (var writer = new BinaryWriter(raw, System.Text.Encoding.UTF8, leaveOpen: true)) {
			writer.Write(squares.Count);

			foreach (var square in squares) {
				writer.Write(square.X);
				writer.Write(square.Y);
				writer.Write(square.Width);
				writer.Write(square.Height);
				writer.Write(square.Rgb, 0, square.Width * square.Height * 3);
			}
		}

		using var packed = new MemoryStream();

		using (var deflate = new DeflateStream(packed, CompressionLevel.Fastest, leaveOpen: true)) {
			raw.Position = 0;
			raw.CopyTo(deflate);
		}

		return packed.ToArray();
	}

	public static List<RecordedSquare> Unpack(byte[] packed) {
		using var source = new MemoryStream(packed);
		using var deflate = new DeflateStream(source, CompressionMode.Decompress);
		using var reader = new BinaryReader(deflate);

		var count = reader.ReadInt32();
		var squares = new List<RecordedSquare>(Math.Clamp(count, 0, 4096));

		for (var index = 0; index < count; index++) {
			var x = reader.ReadInt32();
			var y = reader.ReadInt32();
			var width = reader.ReadInt32();
			var height = reader.ReadInt32();

			if (width is < 0 or > 16384 || height is < 0 or > 16384) {
				throw new InvalidDataException("A square's size isn't sensible.");
			}

			var rgb = reader.ReadBytes(width * height * 3);

			if (rgb.Length != width * height * 3) {
				throw new EndOfStreamException();
			}

			squares.Add(new RecordedSquare(x, y, width, height, rgb));
		}

		return squares;
	}
}

// Reads a spool, a frame at a time. Stops quietly at the first record that
// isn't whole.
internal sealed class SpoolReader(string path) : IDisposable {
	private readonly FileStream file = new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);

	public long Length => file.Length;

	public long Position => file.Position;

	public IEnumerable<List<RecordedSquare>> Frames() {
		var magic = new byte[SpoolFormat.Magic.Length];

		if (file.Read(magic, 0, magic.Length) != magic.Length || !magic.AsSpan().SequenceEqual(SpoolFormat.Magic)) {
			yield break;
		}

		var length = new byte[4];

		while (true) {
			if (file.Read(length, 0, 4) != 4) {
				yield break;
			}

			var size = BitConverter.ToInt32(length);

			if (size is <= 0 or > SpoolFormat.MaxRecord || file.Length - file.Position < size) {
				yield break;
			}

			var record = new byte[size];

			if (file.Read(record, 0, size) != size) {
				yield break;
			}

			List<RecordedSquare> squares;

			try {
				squares = SpoolFormat.Unpack(record);
			}
			catch (Exception exception) when (exception is InvalidDataException or EndOfStreamException or IOException) {
				yield break;
			}

			yield return squares;
		}
	}

	public void Dispose() => file.Dispose();
}

// The recorder: squares to disk, on a thread of its own below normal
// priority - a slow disk drops frames, it never holds the watcher. About a
// quarter of a megabyte a frame before deflate; far less than a video would
// cost to encode now, and the encoder service makes the video later
// (SquareEncoder), once the application isn't open.
public sealed class SpoolRecorder(IAppLog log) : ISquareRecorder {
	private readonly object gate = new();
	private BlockingCollection<IReadOnlyList<RecordedSquare>>? queue;
	private Thread? writer;
	private string? metaPath;
	private RecordingMeta? meta;
	private long written;
	private long dropped;

	public string? Folder { get; private set; }

	public string? Problem { get; private set; }

	public long Dropped => Interlocked.Read(ref dropped);

	public bool Start(RecordingFormat format) {
		lock (gate) {
			StopLocked();
			Problem = null;

			if (format.Width < 2 || format.Height < 2 || format.Width % 2 != 0 || format.Height % 2 != 0) {
				Problem = $"A recording's size must be even (it was {format.Width} x {format.Height}).";
				return false;
			}

			var folder = Path.Combine(
				RecordingFiles.RootOf(format.Root),
				JsonFiles.SafeFileName(format.Application),
				DateTime.Now.ToString("yyyy-MM-dd HH-mm-ss", CultureInfo.InvariantCulture));

			try {
				Directory.CreateDirectory(folder);

				var file = new FileStream(
					Path.Combine(folder, RecordingFiles.Spool), FileMode.CreateNew, FileAccess.Write, FileShare.Read, 1 << 16);

				file.Write(SpoolFormat.Magic);
				file.Flush();

				meta = new RecordingMeta {
					Application = format.Application,
					Width = format.Width,
					Height = format.Height,
					FramesPerSecond = format.FramesPerSecond,
					StartedAt = DateTime.Now
				};

				metaPath = Path.Combine(folder, RecordingFiles.Meta);
				WriteMeta();

				var frames = new BlockingCollection<IReadOnlyList<RecordedSquare>>(8);
				queue = frames;
				Folder = folder;
				written = 0;
				Interlocked.Exchange(ref dropped, 0);

				writer = new Thread(() => Write(file, frames)) {
					IsBackground = true,
					Name = "Square recorder",
					Priority = ThreadPriority.BelowNormal
				};

				writer.Start();

				log.WriteLine($"[game] recording {format.Width} x {format.Height}, a frame every {1000 / format.FramesPerSecond:0} ms, to {folder} (encoded later, when {format.Application} isn't open)");
				return true;
			}
			catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
				Problem = $"The recording couldn't be started: {exception.Message}";
				StopLocked();
				return false;
			}
		}
	}

	public void Frame(IReadOnlyList<RecordedSquare> updated) {
		var frames = queue;

		if (frames is null || frames.IsAddingCompleted) {
			return;
		}

		try {
			if (!frames.TryAdd(updated)) {
				Interlocked.Increment(ref dropped);
			}
		}
		catch (InvalidOperationException) {
			// Stopped meanwhile.
		}
	}

	public void Stop() {
		lock (gate) {
			StopLocked();
		}
	}

	public void Dispose() => Stop();

	private void Write(FileStream file, BlockingCollection<IReadOnlyList<RecordedSquare>> frames) {
		try {
			using (file) {
				foreach (var squares in frames.GetConsumingEnumerable()) {
					var packed = SpoolFormat.Pack(squares);
					file.Write(BitConverter.GetBytes(packed.Length));
					file.Write(packed);
					file.Flush();
					Interlocked.Increment(ref written);
				}
			}
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ObjectDisposedException) {
			Problem = $"The recording stopped: {exception.Message}";
			log.WriteLine($"[game] {Problem}");
			frames.CompleteAdding();
		}
	}

	private void StopLocked() {
		var frames = queue;
		var thread = writer;

		queue = null;
		writer = null;

		if (frames is not null) {
			frames.CompleteAdding();
			thread?.Join(8000);

			if (meta is not null) {
				meta.Closed = true;
				meta.Frames = Interlocked.Read(ref written);
				WriteMeta();
			}

			frames.Dispose();
		}

		Folder = null;
		meta = null;
	}

	private void WriteMeta() {
		if (meta is null || metaPath is null) {
			return;
		}

		try {
			File.WriteAllText(metaPath, JsonSerializer.Serialize(meta, new JsonSerializerOptions { WriteIndented = true }));
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
			// The spool is still good; the encoder reads the size from here, so say so.
			Problem = $"The recording's details couldn't be written: {exception.Message}";
		}
	}
}
