using System.Collections.Concurrent;
using System.Runtime.Versioning;

using Alexander.Shared;

namespace Alexander.Services.Nightreign;

// What the commands and the tab use.
public interface IGameEvents {
	IGameEventStore Store { get; }

	// What the watching Shell last said; null when none is watching.
	GameEventsStatus? Status();

	// Hands a request (label / ask / calibrate) to the watching Shell and
	// waits for its answer.
	Task<(bool Ok, string Message)> RequestAsync(string kind, string eventName, bool answer, TimeSpan timeout, CancellationToken cancellationToken);
}

// Watches the game for its events.
//
// One thread, while watching is on and the game's window is in front:
//   - squares, spread evenly over the window, are read from the screen in
//     turn (each one again every "Each square updates"), and kept as small
//     signatures;
//   - every few seconds each event is checked: when its squares look like a
//     remembered answer, that answer is reused - nothing is sent anywhere.
//     Otherwise, if asking is on, the squares go to the judge (the AI) as
//     one picture with the event's question; its yes or no is remembered;
//   - when an answer changes, it's reported and the event's command runs.
// Before any question the usage guard is asked: with the AI budget, the
// day's limit or the Claude app's usage nearly used up, nothing is sent.
// Only one Shell watches at a time (a named mutex); the others see what it
// does through shared memory and hand it requests through the config file.
//
// Off is off: while watching is off there is no thread, no timer, no
// capture and nothing open on the graphics card - the module does nothing
// at all until /game start (or the tab's Start). Turning it off, from any
// Shell, ends the thread within a second.
[SupportedOSPlatform("windows")]
public sealed partial class GameEventWatcher(
	IGameEventStore store,
	IGameScreen screen,
	IEventJudge judge,
	IUsageGuard usage,
	ISquareRecorder recorder,
	IOutputWriter output,
	IAppLog log) : IGameEvents, IDisposable {

	private readonly SharedBlock<GameEventsStatus> shared = new("Events.Status");
	private readonly CancellationTokenSource stop = new();
	private readonly ConcurrentQueue<Action> finished = new();
	private readonly object startGate = new();

	// Everything below belongs to the watching thread.
	private GameEventConfig config = new();
	private DateTime configStamp = DateTime.MaxValue;
	private SquareOptions options = SquareSettings.Read();

	private readonly List<Square> squares = [];
	private readonly Dictionary<string, int[]> byGrid = new(StringComparer.Ordinal);
	private readonly Dictionary<string, EventRun> runs = new(StringComparer.OrdinalIgnoreCase);
	private string layoutKey = "";

	private string phase = "off";

	private long stopCheckedAt = long.MinValue;

	// Recording: the squares read since the last frame, each with where it
	// lies on the window, handed to the recorder once a period (it writes
	// them to disk; the video is made later, by the encoder).
	private List<RecordedSquare> updates = [];

	private string recordKey = "";

	private const string OwnerName = @"Local\Alexander.Nightreign.Events.Owner";

	private sealed class Square {
		public PixelRect Rect;
		public byte[]? Signature;
		public long ReadFrame = -1;
		public long NextDue;
	}

	private sealed class EventRun {
		public bool? State;
		public DateTime? Since;
		public string? Source;
		public long NextCheck;
		public bool Asking;
		public List<GameEventSample> Samples = [];
	}

	private Thread? thread;

	private GameWindow window;
	private ISquareCapture? capture;

	private int side;

	private string? error;
	private long nextOptions, nextWindow, retryAt, nextPublish, askPausedUntil;
	private long reads;
	private string? handledRequest, requestId, requestMessage;
	private bool requestOk;
	private string? stopReason;

	private int recordWidth, recordHeight;

	private bool recording;
	private long nextFrameAt, recordRetryAt, recordedFrames;
	private string? recordProblem;

	public IGameEventStore Store => store;

	// Starts the thread, unless it's running. It ends by itself when
	// watching is turned off.
	public void EnsureStarted() {
		lock (startGate) {
			if (thread is not null || stop.IsCancellationRequested) {
				return;
			}

			thread = new Thread(Run) { IsBackground = true, Name = "Nightreign events" };
			thread.Start();
		}
	}

	public GameEventsStatus? Status() {
		var status = shared.Read();
		return status is null || DateTime.UtcNow - status.At > TimeSpan.FromSeconds(8) ? null : status;
	}

	public async Task<(bool Ok, string Message)> RequestAsync(
		string kind, string eventName, bool answer, TimeSpan timeout, CancellationToken cancellationToken) {

		var id = Guid.NewGuid().ToString("N");

		store.Update(saved => saved.Request = new GameEventRequest {
			Id = id,
			Kind = kind,
			Event = eventName,
			Answer = answer,
			At = DateTime.UtcNow
		});

		var until = DateTime.UtcNow + timeout;

		while (DateTime.UtcNow < until) {
			await Task.Delay(200, cancellationToken);

			if (Status() is { } status && status.RequestId == id) {
				return (status.RequestOk, status.RequestMessage ?? "");
			}
		}

		return (false, "No answer from the watcher - is it on (/game start)?");
	}

	public void Dispose() {
		stop.Cancel();
		thread?.Join(4000);
		shared.Dispose();
	}

	// --- the thread ------------------------------------------------------------------

	private void Run() {
		screen.PrepareThread();

		using var owner = new Mutex(false, OwnerName);
		var owned = false;

		try {
			while (!stop.IsCancellationRequested) {
				try {
					ReloadConfig();

					// Turned off: let everything go and end (the finally below).
					if (!config.Enabled) {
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
							Wait(2000);
							continue;
						}
					}

					Wait(Step());
				}
				catch (Exception exception) when (exception is not OperationCanceledException) {
					CloseCapture();
					phase = "error";
					error = exception.Message;
					log.WriteLine($"[game] {exception}");
					Publish(force: true);
					Wait(3000);
				}
			}
		}
		finally {
			CloseCapture();

			if (owned) {
				try {
					phase = "off";
					Publish(force: true);
				}
				catch (Exception) {
					// Shutting down.
				}

				owner.ReleaseMutex();
			}

			lock (startGate) {
				thread = null;
			}
		}

		// Turned on again just as it was ending.
		if (!stop.IsCancellationRequested && store.Load().Enabled) {
			EnsureStarted();
		}
	}

	private void Wait(int milliseconds) {
		stop.Token.WaitHandle.WaitOne(milliseconds);
	}

	private void ReloadConfig() {
		var stamp = store.Stamp();

		if (stamp == configStamp) {
			return;
		}

		configStamp = stamp;
		config = store.Load();
	}

	// One turn; returns how long to sleep.
	private int Step() {
		var now = Environment.TickCount64;

		while (finished.TryDequeue(out var done)) {
			done();
		}

		if (now >= nextOptions) {
			options = SquareSettings.Read(config.Process);
			nextOptions = now + 500;
		}

		if (now >= nextWindow) {
			window = screen.Find(config.Process);
			nextWindow = now + 250;
		}

		if (!window.InFront) {
			CloseCapture();
			phase = window.Running ? "background" : "waiting";
			error = null;

			if (PendingRequest() is { } waiting) {
				handledRequest = waiting.Id;
				Finish(waiting.Id, false, "Nightreign isn't in front - switch to it before the countdown ends.");
			}

			Publish();
			return 500;
		}

		Layout();

		if (capture is null) {
			if (now < retryAt) {
				Publish();
				return 500;
			}

			try {
				capture = screen.Open(window.Client);
				capture.SetRegions([.. squares.Select(square => square.Rect)]);
				error = null;
			}
			catch (CaptureException exception) {
				CloseCapture();
				phase = "error";
				error = exception.Message;
				retryAt = now + 3000;
				Publish();
				return 500;
			}
		}

		phase = "watching";

		try {
			HandleRequest();
			ReadDue(now);
			CheckEvents(now);
			Record(now);
		}
		catch (CaptureException exception) {
			// The screen changed under it (resolution, a full-screen switch,
			// the lock screen): start over shortly.
			CloseCapture();
			phase = "error";
			error = exception.Message;
			retryAt = now + 1000;
		}

		Publish();

		var next = squares.Count == 0 ? 250 : squares.Min(square => square.NextDue) - Environment.TickCount64;

		if (recording) {
			next = Math.Min(next, nextFrameAt - Environment.TickCount64);
		}

		return (int)Math.Clamp(next, 5, 250);
	}

	private void CloseCapture() {
		StopRecording();
		capture?.Dispose();
		capture = null;

		foreach (var square in squares) {
			square.ReadFrame = -1;
		}
	}

	// The squares to take: the most (the setting) for the tab, and each
	// event's own grid. A square two grids share is taken once.
	private void Layout() {
		var grids = new List<string> { options.Grid };

		foreach (var gameEvent in config.Events.Where(found => found.Enabled)) {
			var grid = GridOf(gameEvent);

			if (!grids.Contains(grid)) {
				grids.Add(grid);
			}
		}

		var key = $"{window.Client}|{options.Size}|{options.PeriodMs}|{string.Join(',', grids)}";

		if (key == layoutKey) {
			return;
		}

		layoutKey = key;
		side = Math.Max(4, Math.Min(options.Size, Math.Min(window.Client.Width, window.Client.Height)));
		squares.Clear();
		byGrid.Clear();

		var known = new Dictionary<PixelRect, int>();

		foreach (var grid in grids) {
			var rects = RectsOf(grid);
			var indices = new int[rects.Count];

			for (var cell = 0; cell < rects.Count; cell++) {
				if (!known.TryGetValue(rects[cell], out var index)) {
					index = squares.Count;
					known[rects[cell]] = index;
					squares.Add(new Square { Rect = rects[cell] });
				}

				indices[cell] = index;
			}

			byGrid[grid] = indices;
		}

		// The squares take turns: spread over one period.
		var now = Environment.TickCount64;

		for (var index = 0; index < squares.Count; index++) {
			squares[index].NextDue = now + (long)index * options.PeriodMs / squares.Count;
		}

		capture?.SetRegions([.. squares.Select(square => square.Rect)]);
	}

	private string GridOf(GameEvent gameEvent) {
		return gameEvent.Grid is { } grid && SquareSettings.Grids.Contains(grid) ? grid : options.Grid;
	}

	// A grid's squares over the game's window, left to right, top to bottom.
	private List<PixelRect> RectsOf(string grid) {
		var (columns, rows) = SquareSettings.ParseGrid(grid);
		var client = window.Client;
		var rects = new List<PixelRect>(columns * rows);

		for (var row = 0; row < rows; row++) {
			for (var column = 0; column < columns; column++) {
				var centerX = (column + 0.5) / columns * client.Width;
				var centerY = (row + 0.5) / rows * client.Height;

				rects.Add(new PixelRect(
					client.X + (int)Math.Round(centerX - side / 2.0),
					client.Y + (int)Math.Round(centerY - side / 2.0),
					side,
					side));
			}
		}

		return rects;
	}

	// The squares whose turn it is: one frame from the screen (if it
	// changed), then only they are read back.
	private void ReadDue(long now) {
		var due = new List<int>();

		for (var index = 0; index < squares.Count; index++) {
			if (squares[index].NextDue <= now) {
				due.Add(index);
			}
		}

		if (due.Count == 0 || capture is null) {
			return;
		}

		capture.Refresh();

		if (capture.HasContent) {
			// A square already read from this very frame is as it was.
			var frame = capture.Frames;
			var stale = due.Where(index => squares[index].ReadFrame != frame).ToList();

			capture.Read(stale, (index, rgb) => {
				var square = squares[index];
				square.Signature = SquareSignature.Of(rgb, square.Rect.Width, square.Rect.Height);
				square.ReadFrame = frame;
				reads++;
				Draw(square.Rect, rgb);
			});
		}

		foreach (var index in due) {
			var square = squares[index];
			square.NextDue += options.PeriodMs;

			if (square.NextDue <= now) {
				square.NextDue = now + options.PeriodMs;
			}
		}
	}

	// --- recording ---------------------------------------------------------------------

	// A square just read, kept for the next frame with where it lies on the
	// window (nothing is drawn or encoded here: the recorder writes the squares
	// to disk, and the encoder makes the video later).
	private void Draw(PixelRect rect, byte[] rgb) {
		if (recording) {
			updates.Add(new RecordedSquare(rect.X - window.Client.X, rect.Y - window.Client.Y, rect.Width, rect.Height, rgb));
		}
	}

	// While recording is on: one frame a period, the squares as last read.
	// A change of the window's size or of how often starts a new recording.
	private void Record(long now) {
		if (!config.Record) {
			StopRecording();
			recordProblem = null;
			return;
		}

		var key = $"{window.Client.Width}x{window.Client.Height}|{options.PeriodMs}|{config.RecordFolder}|{config.Encoder}";

		if (!recording || key != recordKey) {
			if (key == recordKey && now < recordRetryAt) {
				return;
			}

			StopRecording();
			recordKey = key;

			// A video's sides are even.
			recordWidth = window.Client.Width / 2 * 2;
			recordHeight = window.Client.Height / 2 * 2;

			recording = recordWidth >= 2 && recordHeight >= 2 && recorder.Start(new RecordingFormat(
				config.Process, recordWidth, recordHeight, 1000.0 / options.PeriodMs, config.RecordFolder));

			if (!recording) {
				var why = recorder.Problem ?? "The recording couldn't be started.";

				if (why != recordProblem) {
					Report(why);
				}

				recordProblem = why;
				recordRetryAt = now + 60_000;
				return;
			}

			recordProblem = null;
			updates = [];
			nextFrameAt = now + options.PeriodMs;
			Report($"Recording to {recorder.Folder} - the video is made later, when {config.Process} isn't open.");

			// Every square is drawn afresh into the new frame.
			foreach (var square in squares) {
				square.ReadFrame = -1;
			}

			return;
		}

		// It ended by itself (ffmpeg gone, the disk full).
		if (recorder.Problem is { } problem) {
			StopRecording();
			recordProblem = problem;
			recordRetryAt = now + 60_000;
			Report(problem);
			return;
		}

		if (now >= nextFrameAt) {
			var frame = updates;
			updates = [];
			recorder.Frame(frame);
			recordedFrames++;
			nextFrameAt += options.PeriodMs;

			if (nextFrameAt <= now) {
				nextFrameAt = now + options.PeriodMs;
			}
		}
	}

	private void StopRecording() {
		if (recording) {
			var folder = recorder.Folder;
			recorder.Stop();
			Report($"Recording ended: {folder}");
		}

		recording = false;
		updates = [];
	}
}
