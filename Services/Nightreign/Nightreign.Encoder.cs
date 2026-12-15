using System.Diagnostics;
using System.Globalization;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;

using Alexander.Services.Desktop;
using Alexander.Shared;

namespace Alexander.Services.Nightreign;

// What the encoder service says about itself, for every Shell's terminal and
// "/game status" (shared memory, like the watcher's).
//   Phase: off (not running), idle (running; nothing to make), waiting (the
//   application is open), encoding, faulted (it can't - see Error).
public sealed class EncoderStatus {
	public int Owner { get; set; }
	public DateTime At { get; set; }
	public string Phase { get; set; } = "off";
	public string? Folder { get; set; }
	public int Percent { get; set; }
	public int Pending { get; set; }
	public string? Application { get; set; }
	public string? Error { get; set; }
}

public interface IRecordingEncoder : IDisposable {
	// What the running encoder said last; null when none is running.
	EncoderStatus? Status();

	// Starts the service, unless it's running. It ends by itself when there's
	// nothing to do and recording is off.
	void EnsureStarted();

	// How many recordings are waiting to be made into videos.
	int PendingCount();
}

// Makes the videos, later: finds the recordings the watcher spooled to disk
// (capture.spool) and, only while the application they're of is NOT open,
// puts each square where it lay on the window and encodes it to HLS with
// ffmpeg - at idle priority, two threads, so it never competes with what
// you're doing. The application opening again stops it at once (the partial
// video is removed; the spool stays and is made again later).
//
// A service of its own, apart from the capture: it runs while recording is
// on or recordings are waiting, and it's listed with the capture in the
// terminal (GameServiceWorkerSource).
[SupportedOSPlatform("windows")]
public sealed class SquareEncoder(
	IGameEventStore store,
	ISquareRecorder recorder,
	IDesktop desktop,
	IAppLog log,
	IOutputWriter output) : IRecordingEncoder {

	private const string OwnerName = @"Local\Alexander.Nightreign.Encoder.Owner";
	private const int SegmentSeconds = 4;

	private readonly SharedBlock<EncoderStatus> shared = new("Encoder.Status");
	private readonly CancellationTokenSource stop = new();
	private readonly object startGate = new();
	private readonly Dictionary<string, int> failures = new(StringComparer.OrdinalIgnoreCase);
	private Thread? thread;
	private EncoderStatus current = new();

	public EncoderStatus? Status() {
		var status = shared.Read();
		return status is null || status.Phase == "off" || DateTime.UtcNow - status.At > TimeSpan.FromSeconds(12) ? null : status;
	}

	public void EnsureStarted() {
		lock (startGate) {
			if (thread is not null || stop.IsCancellationRequested) {
				return;
			}

			thread = new Thread(Run) { IsBackground = true, Name = "Nightreign encoder", Priority = ThreadPriority.BelowNormal };
			thread.Start();
		}
	}

	public int PendingCount() => Pending(store.Load()).Count;

	public void Dispose() {
		stop.Cancel();
		thread?.Join(6000);
		shared.Dispose();
	}

	// --- the thread -----------------------------------------------------------------

	private void Run() {
		using var owner = new Mutex(false, OwnerName);
		var owned = false;

		try {
			while (!stop.IsCancellationRequested) {
				var config = store.Load();
				var pending = Pending(config);

				if (!config.Record && pending.Count == 0) {
					break;
				}

				if (!owned) {
					try {
						owned = owner.WaitOne(0);
					}
					catch (AbandonedMutexException) {
						owned = true;
					}

					if (!owned) {
						// Another Shell is the encoder.
						Wait(5000);
						continue;
					}
				}

				current.Pending = pending.Count;
				current.Application = config.Process;

				if (pending.Count == 0) {
					Publish("idle", null, 0);
					Wait(10_000);
					continue;
				}

				if (desktop.IsRunning(config.Process)) {
					Publish("waiting", null, 0);
					Wait(5000);
					continue;
				}

				Encode(config, pending[0]);
			}
		}
		catch (Exception exception) when (exception is not OperationCanceledException) {
			current.Error = exception.Message;
			log.WriteLine($"[encoder] {exception}");
			Publish("faulted", null, 0);
		}
		finally {
			current.Pending = 0;
			Publish("off", null, 0);

			if (owned) {
				owner.ReleaseMutex();
			}

			lock (startGate) {
				thread = null;
			}
		}
	}

	private void Wait(int milliseconds) {
		stop.Token.WaitHandle.WaitOne(milliseconds);
	}

	// The recordings not made into a video yet, oldest first - not the one
	// being written.
	private List<string> Pending(GameEventConfig config) {
		var root = RecordingFiles.RootOf(config.RecordFolder);
		var found = new List<string>();

		try {
			if (!Directory.Exists(root)) {
				return found;
			}

			var writing = recorder.Folder;

			foreach (var application in Directory.EnumerateDirectories(root)) {
				foreach (var folder in Directory.EnumerateDirectories(application)) {
					if (File.Exists(Path.Combine(folder, RecordingFiles.Spool))
						&& !File.Exists(Path.Combine(folder, RecordingFiles.Encoded))
						&& !string.Equals(folder, writing, StringComparison.OrdinalIgnoreCase)) {

						found.Add(folder);
					}
				}
			}
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
			// Looked at again shortly.
		}

		found.Sort(StringComparer.OrdinalIgnoreCase);
		return found;
	}

	// --- making a video -------------------------------------------------------------

	private void Encode(GameEventConfig config, string folder) {
		var spoolPath = Path.Combine(folder, RecordingFiles.Spool);
		RecordingMeta? meta = null;

		try {
			meta = JsonSerializer.Deserialize<RecordingMeta>(File.ReadAllText(Path.Combine(folder, RecordingFiles.Meta)));
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException) {
			// Handled below.
		}

		if (meta is not { Width: >= 2, Height: >= 2, FramesPerSecond: > 0 } || meta.Width % 2 != 0 || meta.Height % 2 != 0) {
			GiveUp(folder, "its details (recording.json) are missing or not usable");
			return;
		}

		if (new FileInfo(spoolPath).Length <= SpoolFormat.Magic.Length + 4) {
			GiveUp(folder, "nothing was recorded");
			return;
		}

		if (FfmpegLocator.Find(config.Encoder) is not { } ffmpeg) {
			current.Error = "ffmpeg.exe wasn't found (winget install Gyan.FFmpeg, or /game record --ffmpeg <path>)";
			Publish("faulted", folder, 0);
			Wait(60_000);
			return;
		}

		current.Error = null;
		Report($"Encoding {folder} (a video from what was recorded - {meta.Application} isn't open).");
		Publish("encoding", folder, 0);

		var group = Math.Max(1, (int)Math.Ceiling(meta.FramesPerSecond * SegmentSeconds)).ToString(CultureInfo.InvariantCulture);
		var rate = meta.FramesPerSecond.ToString("0.###", CultureInfo.InvariantCulture);

		var start = new ProcessStartInfo {
			FileName = ffmpeg,
			WorkingDirectory = folder,
			UseShellExecute = false,
			CreateNoWindow = true,
			RedirectStandardInput = true,
			RedirectStandardError = true
		};

		// A recording a game was in the way of: keyframes on every segment's
		// start (each plays alone), a finished playlist (VOD: it ends).
		foreach (var argument in new[] {
			"-hide_banner", "-loglevel", "error", "-nostdin", "-y",
			"-f", "rawvideo", "-pix_fmt", "rgb24",
			"-video_size", $"{meta.Width}x{meta.Height}",
			"-framerate", rate,
			"-i", "pipe:0",
			"-an",
			"-threads", "2",
			"-c:v", "libx264", "-preset", "veryfast", "-crf", "23",
			"-pix_fmt", "yuv420p",
			"-g", group, "-keyint_min", group, "-sc_threshold", "0",
			"-f", "hls",
			"-hls_time", SegmentSeconds.ToString(CultureInfo.InvariantCulture),
			"-hls_list_size", "0",
			"-hls_playlist_type", "vod",
			"-hls_flags", "independent_segments",
			"-hls_segment_filename", "seg%05d.ts",
			RecordingFiles.Playlist
		}) {
			start.ArgumentList.Add(argument);
		}

		var said = new StringBuilder();
		Process? process = null;
		var interrupted = false;
		long frames = 0;

		try {
			process = Process.Start(start) ?? throw new IOException("ffmpeg couldn't be started.");

			try {
				process.PriorityClass = ProcessPriorityClass.Idle;
			}
			catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception) {
				// It runs at the usual priority then.
			}

			process.ErrorDataReceived += (_, line) => {
				if (line.Data is { Length: > 0 } text) {
					lock (said) {
						if (said.Length < 2000) {
							said.AppendLine(text);
						}
					}
				}
			};

			process.BeginErrorReadLine();

			var canvas = new byte[meta.Width * meta.Height * 3];
			var pipe = process.StandardInput.BaseStream;
			var last = Environment.TickCount64;

			using var spool = new SpoolReader(spoolPath);

			foreach (var squares in spool.Frames()) {
				foreach (var square in squares) {
					Place(canvas, meta.Width, meta.Height, square);
				}

				pipe.Write(canvas, 0, canvas.Length);
				frames++;

				if (stop.IsCancellationRequested || (frames % 20 == 0 && desktop.IsRunning(config.Process))) {
					interrupted = true;
					break;
				}

				if (Environment.TickCount64 - last > 700) {
					last = Environment.TickCount64;
					current.Pending = Pending(config).Count + 1;
					Publish("encoding", folder, (int)(spool.Position * 100 / Math.Max(1, spool.Length)));
				}
			}

			pipe.Flush();
			process.StandardInput.Close();
		}
		catch (Exception exception) when (exception is IOException or ObjectDisposedException or InvalidOperationException or System.ComponentModel.Win32Exception) {
			lock (said) {
				said.AppendLine(exception.Message);
			}
		}

		var exited = false;

		if (process is not null) {
			try {
				if (interrupted) {
					process.Kill(entireProcessTree: true);
					process.WaitForExit(5000);
				} else if (!process.WaitForExit(120_000)) {
					process.Kill(entireProcessTree: true);
				} else {
					exited = process.ExitCode == 0;
				}
			}
			catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception) {
				// Gone.
			}
			finally {
				process.Dispose();
			}
		}

		if (interrupted) {
			RemoveVideo(folder);

			if (!stop.IsCancellationRequested) {
				Report($"Encoding stopped: {config.Process} was opened. {folder} will be made when it's closed.");
			}

			return;
		}

		if (exited && File.Exists(Path.Combine(folder, RecordingFiles.Playlist)) && frames > 0) {
			File.WriteAllText(
				Path.Combine(folder, RecordingFiles.Encoded),
				JsonSerializer.Serialize(new { Encoded = DateTime.Now, Frames = frames, Video = RecordingFiles.Playlist, meta.Width, meta.Height }, new JsonSerializerOptions { WriteIndented = true }));

			if (!config.KeepSpool) {
				TryDelete(spoolPath);
			}

			failures.Remove(folder);
			Report($"Encoded {folder}: {frames:N0} frames, {RecordingFiles.Playlist} and its segments.");
			Publish("idle", null, 0);
			return;
		}

		string why;

		lock (said) {
			why = said.ToString().Trim();
		}

		RemoveVideo(folder);
		failures[folder] = failures.GetValueOrDefault(folder) + 1;
		current.Error = why.Length > 0 ? why : "ffmpeg ended without a video";
		Report($"Encoding {folder} failed ({failures[folder]} of 3): {current.Error}");

		if (failures[folder] >= 3) {
			GiveUp(folder, current.Error);
		} else {
			Publish("faulted", folder, 0);
			Wait(30_000);
		}
	}

	// A recording that can't be made into a video: marked, so it isn't tried again.
	private void GiveUp(string folder, string why) {
		try {
			File.WriteAllText(
				Path.Combine(folder, RecordingFiles.Encoded),
				JsonSerializer.Serialize(new { Encoded = (DateTime?)null, Skipped = why }, new JsonSerializerOptions { WriteIndented = true }));
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
			// Tried again next time.
		}

		Report($"Not encoding {folder}: {why}.");
	}

	private static void RemoveVideo(string folder) {
		try {
			foreach (var file in Directory.EnumerateFiles(folder)) {
				var name = Path.GetFileName(file);

				if (name == RecordingFiles.Playlist || (name.StartsWith("seg", StringComparison.Ordinal) && name.EndsWith(".ts", StringComparison.Ordinal))) {
					TryDelete(file);
				}
			}
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
			// Left; the next try overwrites them.
		}
	}

	private static void TryDelete(string path) {
		try {
			File.Delete(path);
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
			// Left behind.
		}
	}

	// A square onto the frame, where it lay on the window (the part inside it).
	internal static void Place(byte[] canvas, int width, int height, RecordedSquare square) {
		var from = Math.Max(0, -square.X);
		var to = Math.Min(square.Width, width - square.X);

		if (to <= from) {
			return;
		}

		for (var y = 0; y < square.Height; y++) {
			var row = square.Y + y;

			if (row < 0 || row >= height) {
				continue;
			}

			Buffer.BlockCopy(square.Rgb, (y * square.Width + from) * 3, canvas, (row * width + square.X + from) * 3, (to - from) * 3);
		}
	}

	private void Publish(string phase, string? folder, int percent) {
		current.Owner = Environment.ProcessId;
		current.At = DateTime.UtcNow;
		current.Phase = phase;
		current.Folder = folder;
		current.Percent = percent;
		shared.Write(current);
	}

	// To the terminal once per change of what it's doing (not every poll).
	private void Report(string message) {
		var line = $"[encoder] {message}";

		try {
			output.WriteLine(line);
		}
		catch (Exception) {
			// The window it wrote to is gone.
		}

		log.WriteLine(line);
	}
}

// Where ffmpeg.exe is: the one asked for, else on the PATH, else where winget
// puts it (a Shell started before it was installed doesn't have it on its PATH).
public static class FfmpegLocator {
	public static string? Find(string? given) {
		if (!string.IsNullOrWhiteSpace(given)) {
			return File.Exists(given) ? given : null;
		}

		var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
		var folders = new List<string>((Environment.GetEnvironmentVariable("PATH") ?? "")
			.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)) {
			Path.Combine(local, "Microsoft", "WinGet", "Links")
		};

		try {
			var packages = Path.Combine(local, "Microsoft", "WinGet", "Packages");

			if (Directory.Exists(packages)) {
				foreach (var package in Directory.EnumerateDirectories(packages, "Gyan.FFmpeg*")) {
					folders.AddRange(Directory.EnumerateDirectories(package, "ffmpeg-*").Select(build => Path.Combine(build, "bin")));
				}
			}
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
			// Not there.
		}

		foreach (var folder in folders) {
			try {
				var candidate = Path.Combine(folder, "ffmpeg.exe");

				if (File.Exists(candidate)) {
					return candidate;
				}
			}
			catch (ArgumentException) {
				// A PATH entry that isn't a path.
			}
		}

		return null;
	}
}
