using System.Globalization;
using System.IO.MemoryMappedFiles;
using System.Runtime.Versioning;
using System.Text.Json;
using System.Text.Json.Serialization;

using Alexander.Graphics;
using Alexander.Shared;

namespace Alexander.Services.Nightreign;

// How the squares are taken: the tab's gear and "/game squares" both write
// these (view-settings.json, the same for every Shell), and the watcher
// reads them while it runs - a change takes effect at once. There's a value
// for every application, and each application can have its own over it
// (SquareSettings.AppKey; "/game squares --app").
public sealed record SquareOptions(int Size, int PeriodMs, string Grid, int Tolerance);

public static class SquareSettings {
	public const string Key = "NightreignEvents";

	public const string Size = "size", Every = "every", Grid = "grid", Tolerance = "tolerance";

	// An application's own value for a setting that says "use the one for
	// every application".
	public const string Same = "default";

	public static readonly int[] Sizes = [16, 24, 32, 48, 64, 96, 128, 192];
	public static readonly int[] Periods = [100, 250, 500, 1000, 2000, 5000];

	// Fewest squares first: the steps a calibration walks down.
	public static readonly string[] Grids = ["2x1", "3x2", "4x3", "6x4", "8x5", "10x6"];
	public static readonly int[] Tolerances = [4, 8, 14, 22];

	private static readonly Dictionary<string, ViewSettingsPage> Pages = new(StringComparer.OrdinalIgnoreCase);

	// The gear's page: the settings for every application, and under them a
	// page of the same settings for the application being watched - each one
	// "Same as every application" until it's given its own value there.
	public static ViewSettingsPage PageFor(string process) {
		var name = Normalize(process);

		lock (Pages) {
			if (!Pages.TryGetValue(name, out var page)) {
				page = new ViewSettingsPage(
					"Game events - every application",
					ViewIcon.Equalizer,
					Settings(key => key, own: false),
					[
						new ViewSettingsPage(
							$"Only for {name}",
							ViewIcon.List,
							Settings(key => AppKey(name, key), own: true))
					]);

				Pages[name] = page;
			}

			return page;
		}
	}

	// Where an application's own value for a setting is kept.
	public static string AppKey(string process, string key) {
		return $"app.{Normalize(process)}.{key}";
	}

	// The process name as it's kept: lower case, without ".exe".
	public static string Normalize(string process) {
		var name = process.Trim().ToLowerInvariant();
		return name.EndsWith(".exe", StringComparison.Ordinal) ? name[..^4] : name;
	}

	// How often comes first: it's the one most worth setting per application.
	private static ViewSetting[] Settings(Func<string, string> keyOf, bool own) {
		IReadOnlyList<ViewSettingChoice> Choices(IEnumerable<ViewSettingChoice> values) {
			return own
				? [new ViewSettingChoice(Same, "Same as every application"), .. values]
				: [.. values];
		}

		string Fallback(string value) => own ? Same : value;

		return [
			new ViewSetting(keyOf(Every), "Each square updates", Fallback("500"),
				Choices(Periods.Select(period => new ViewSettingChoice(
					period.ToString(CultureInfo.InvariantCulture), PeriodLabel(period)))),
				"How often it captures: how often a square is read again. The squares take turns, spread over this time."),
			new ViewSetting(keyOf(Size), "Square size", Fallback("64"),
				Choices(Sizes.Select(size => new ViewSettingChoice(
					size.ToString(CultureInfo.InvariantCulture), $"{size} px", $"{size * size:N0} pixels a square"))),
				"How much of the picture each square reads. Bigger sees more and costs more."),
			new ViewSetting(keyOf(Grid), "Most squares", Fallback("6x4"),
				Choices(Grids.Select(grid => new ViewSettingChoice(grid, GridLabel(grid)))),
				"How many squares at most, spread evenly over the window. Calibrating an event starts here and goes down."),
			new ViewSetting(keyOf(Tolerance), "How alike", Fallback("8"),
				Choices([
					new ViewSettingChoice("4", "Strict"),
					new ViewSettingChoice("8", "Normal"),
					new ViewSettingChoice("14", "Loose"),
					new ViewSettingChoice("22", "Very loose")
				]),
				"How close the squares must be to a remembered answer to reuse it without asking the AI.")
		];
	}

	public static string PeriodLabel(int period) {
		return period switch {
			< 1000 => $"{1000.0 / period:0.#} times a second",
			1000 => "Every second",
			_ => $"Every {period / 1000.0:0.#} seconds"
		};
	}

	public static string GridLabel(string grid) {
		var (columns, rows) = ParseGrid(grid);
		return $"{columns * rows} ({columns} x {rows})";
	}

	// The settings in force for an application: its own value where it has
	// one, else the one for every application. No process: those alone.
	public static SquareOptions Read(string? process = null) {
		var grid = Value(process, Grid);

		return new SquareOptions(
			Number(process, Size, Sizes, 64),
			Number(process, Every, Periods, 500),
			grid is not null && Grids.Contains(grid) ? grid : "6x4",
			Number(process, Tolerance, Tolerances, 8));
	}

	// Which of the settings this application has its own value for.
	public static IReadOnlyList<string> Overridden(string process) {
		return [.. new[] { Every, Size, Grid, Tolerance }.Where(key => Own(process, key) is not null)];
	}

	public static void Set(string key, string value) {
		ViewSettingsStore.Set(Key, key, value);
	}

	// An application's own value; Same takes it away again.
	public static void SetFor(string process, string key, string value) {
		ViewSettingsStore.Set(Key, AppKey(process, key), value);
	}

	public static (int Columns, int Rows) ParseGrid(string grid) {
		var parts = grid.Split('x');

		return parts.Length == 2
			&& int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var columns)
			&& int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var rows)
			&& columns is > 0 and <= 32 && rows is > 0 and <= 32
				? (columns, rows)
				: (4, 3);
	}

	public static int CountOf(string grid) {
		var (columns, rows) = ParseGrid(grid);
		return columns * rows;
	}

	// The grids from the fewest squares up to (and with) this one.
	public static string[] LevelsUpTo(string grid) {
		var most = CountOf(grid);
		return [.. Grids.Where(level => CountOf(level) <= most)];
	}

	private static string? Own(string? process, string key) {
		return !string.IsNullOrWhiteSpace(process)
			&& ViewSettingsStore.Get(Key, AppKey(process, key)) is { Length: > 0 } value
			&& value != Same
				? value
				: null;
	}

	private static string? Value(string? process, string key) {
		return Own(process, key) ?? ViewSettingsStore.Get(Key, key);
	}

	private static int Number(string? process, string key, int[] allowed, int fallback) {
		if (int.TryParse(Own(process, key), NumberStyles.Integer, CultureInfo.InvariantCulture, out var own) && allowed.Contains(own)) {
			return own;
		}

		return int.TryParse(ViewSettingsStore.Get(Key, key), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
			&& allowed.Contains(value) ? value : fallback;
	}
}

// Something that can be happening in the game, put as a question with a
// yes or no answer.
public sealed class GameEvent {
	public string Name { get; set; } = "";
	public string Question { get; set; } = "";
	public bool Enabled { get; set; } = true;

	// How many squares it's judged on ("4x3"); null: the most (the setting).
	// A calibration sets it to the fewest that still gets the same answer.
	public string? Grid { get; set; }

	// Seconds between checks.
	public int Every { get; set; } = 5;

	// Commands run (in the system shell) when the answer turns to yes / to
	// no - e.g. start and stop a recording.
	public string? OnYes { get; set; }
	public string? OnNo { get; set; }
}

// A command from any Shell for the one that's watching.
public sealed class GameEventRequest {
	public string Id { get; set; } = "";

	// label, ask, calibrate
	public string Kind { get; set; } = "";
	public string Event { get; set; } = "";
	public bool Answer { get; set; }
	public DateTime At { get; set; }
}

// %AppData%\Alexander\nightreign-events.json
public sealed class GameEventConfig {
	public bool Enabled { get; set; }

	// The game's process name, without ".exe".
	public string Process { get; set; } = "nightreign";

	// May the watcher ask the AI by itself when it doesn't remember an
	// answer? Off: only what it remembers, and what you ask for by hand.
	public bool Ai { get; set; }

	// Which AI client; null: the default one.
	public string? Client { get; set; }

	// At most this many AI questions a day, whatever the budget says.
	public int MaxAsksPerDay { get; set; } = 300;

	// The AI stops being asked once this much of the AI budget, of the
	// day's limit, or of the Claude app's usage is used.
	public int StopAtPercent { get; set; } = 90;

	// Record what's read as a video: each square where it lies on the
	// window, the rest black (HLS: a playlist and segments).
	public bool Record { get; set; }

	// Where recordings go; null: Videos\Alexander.
	public string? RecordFolder { get; set; }

	// The path of ffmpeg.exe; null: looked for.
	public string? Encoder { get; set; }

	// Keep what was recorded (capture.spool) after its video is made; off:
	// it's deleted once the video is there.
	public bool KeepSpool { get; set; }

	public List<GameEvent> Events { get; set; } = [];

	public GameEventRequest? Request { get; set; }

	public GameEvent? Find(string name) {
		return Events.FirstOrDefault(found => string.Equals(found.Name, name, StringComparison.OrdinalIgnoreCase));
	}

	public static GameEventConfig Default() {
		return new GameEventConfig {
			Events = [
				new GameEvent {
					Name = "buy-relics",
					Question = "Is a shop menu open where the player is buying relics (a list of relics for sale with prices)?"
				},
				new GameEvent {
					Name = "sell-relics",
					Question = "Is a menu open where the player is selling relics (their own relics listed with sell prices)?"
				},
				new GameEvent {
					Name = "boss-fight",
					Question = "Is a boss fight going on (a large boss health bar with the boss's name across the lower part of the screen)?"
				}
			]
		};
	}
}

// One remembered answer: what the squares looked like, and whether the
// event was happening. Data: every square's signature, one after another.
public sealed class GameEventSample {
	public string Grid { get; set; } = "";
	public int Size { get; set; }
	public bool Answer { get; set; }

	// "ai" or "you".
	public string Source { get; set; } = "";
	public DateTime At { get; set; }
	public string Data { get; set; } = "";

	private byte[]? bytes;

	[JsonIgnore]
	public byte[] Bytes {
		get {
			if (bytes is null) {
				try {
					bytes = Convert.FromBase64String(Data);
				}
				catch (FormatException) {
					bytes = [];
				}
			}

			return bytes;
		}
	}
}

// Where the events, the remembered answers and the day's AI count are kept.
public interface IGameEventStore {
	DateTime Stamp();
	GameEventConfig Load();
	GameEventConfig Update(Action<GameEventConfig> change);

	List<GameEventSample> LoadSamples(string eventName);
	void SaveSamples(string eventName, List<GameEventSample> samples);

	int AsksToday();
	int CountAsk();

	// One line per change of an event's answer.
	void LogEvent(string line);
}

[SupportedOSPlatform("windows")]
public sealed class GameEventStore : IGameEventStore {
	public const int MaxSamples = 300;

	private const string LockName = @"Local\Alexander.Nightreign.Events.Config";

	private static readonly JsonSerializerOptions Json = new() {
		WriteIndented = true,
		PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
		DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
	};

	private readonly string path;
	private readonly string folder;
	private readonly object asksGate = new();
	private AskCount? asks;

	public GameEventStore(AppPaths paths) : this(paths.GlobalRoot) { }

	public GameEventStore(string root) {
		path = Path.Combine(root, "nightreign-events.json");
		folder = Path.Combine(root, "nightreign-events");
	}

	public DateTime Stamp() {
		try {
			return File.Exists(path) ? File.GetLastWriteTimeUtc(path) : DateTime.MinValue;
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
			return DateTime.MinValue;
		}
	}

	public GameEventConfig Load() {
		return Read<GameEventConfig>(path) ?? GameEventConfig.Default();
	}

	// Read, change, write - one Shell at a time.
	public GameEventConfig Update(Action<GameEventConfig> change) {
		using var gate = new Mutex(false, LockName);
		var held = false;

		try {
			try {
				held = gate.WaitOne(2000);
			}
			catch (AbandonedMutexException) {
				held = true;
			}

			var config = Load();
			change(config);
			Write(path, config);
			return config;
		}
		finally {
			if (held) {
				gate.ReleaseMutex();
			}
		}
	}

	public List<GameEventSample> LoadSamples(string eventName) {
		return Read<List<GameEventSample>>(SamplesPath(eventName)) ?? [];
	}

	public void SaveSamples(string eventName, List<GameEventSample> samples) {
		if (samples.Count > MaxSamples) {
			samples.RemoveRange(0, samples.Count - MaxSamples);
		}

		Write(SamplesPath(eventName), samples);
	}

	// Kept in memory once read: only the watching Shell counts.
	public int AsksToday() {
		lock (asksGate) {
			asks ??= Read<AskCount>(AsksPath) ?? new AskCount();

			if (asks.Day != Today) {
				asks = new AskCount { Day = Today };
			}

			return asks.Count;
		}
	}

	public int CountAsk() {
		lock (asksGate) {
			AsksToday();
			asks!.Count++;
			Write(AsksPath, asks);
			return asks.Count;
		}
	}

	public void LogEvent(string line) {
		try {
			Directory.CreateDirectory(folder);
			File.AppendAllText(Path.Combine(folder, "events.log"), $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {line}{Environment.NewLine}");
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
			// The command window has it too.
		}
	}

	private static string Today => DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

	private string AsksPath => Path.Combine(folder, "asks.json");

	private string SamplesPath(string eventName) {
		return Path.Combine(folder, $"{JsonFiles.SafeFileName(eventName)}.samples.json");
	}

	private static T? Read<T>(string file) where T : class {
		try {
			if (File.Exists(file)) {
				return JsonSerializer.Deserialize<T>(File.ReadAllText(file), Json);
			}
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException) {
			// Unreadable: as if there were none.
		}

		return null;
	}

	private static void Write<T>(string file, T value) {
		try {
			Directory.CreateDirectory(Path.GetDirectoryName(file)!);
			var temporary = file + ".tmp";
			File.WriteAllText(temporary, JsonSerializer.Serialize(value, Json));
			File.Move(temporary, file, overwrite: true);
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
			// Kept in memory; written with the next change.
		}
	}

	private sealed class AskCount {
		public string Day { get; set; } = "";
		public int Count { get; set; }
	}
}

// What a square looks like, small enough to compare and remember: the
// average colour of each cell of a 4 x 4 grid over it (R, G, B: 48 bytes).
public static unsafe class SquareSignature {
	public const int Cells = 4;
	public const int Length = Cells * Cells * 3;

	// rgb: width x height pixels, 3 bytes each.
	public static byte[] Of(byte[] rgb, int width, int height) {
		var signature = new byte[Length];

		if (width <= 0 || height <= 0 || rgb.Length < width * height * 3) {
			return signature;
		}

		for (var cellY = 0; cellY < Cells; cellY++) {
			var top = cellY * height / Cells;
			var bottom = Math.Min(height, Math.Max(top + 1, (cellY + 1) * height / Cells));

			for (var cellX = 0; cellX < Cells; cellX++) {
				var left = cellX * width / Cells;
				var right = Math.Min(width, Math.Max(left + 1, (cellX + 1) * width / Cells));
				long red = 0, green = 0, blue = 0;

				for (var y = top; y < bottom; y++) {
					var at = (y * width + left) * 3;

					for (var x = left; x < right; x++, at += 3) {
						red += rgb[at];
						green += rgb[at + 1];
						blue += rgb[at + 2];
					}
				}

				var count = Math.Max(1, (bottom - top) * (right - left));
				var cell = (cellY * Cells + cellX) * 3;

				signature[cell] = (byte)(red / count);
				signature[cell + 1] = (byte)(green / count);
				signature[cell + 2] = (byte)(blue / count);
			}
		}

		return signature;
	}

	// A square's pixels out of the capture, as RGB.
	public static byte[] Rgb(byte* pixels, int stride, int width, int height, bool bgra) {
		var rgb = new byte[width * height * 3];
		var at = 0;

		for (var y = 0; y < height; y++) {
			var row = pixels + (long)y * stride;

			for (var x = 0; x < width; x++, at += 3) {
				rgb[at] = row[x * 4 + (bgra ? 2 : 0)];
				rgb[at + 1] = row[x * 4 + 1];
				rgb[at + 2] = row[x * 4 + (bgra ? 0 : 2)];
			}
		}

		return rgb;
	}

	// 0 (the same) to 255: the average difference, over signatures laid end
	// to end. 255 when they aren't the same length.
	public static double Distance(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b) {
		if (a.Length != b.Length || a.Length == 0) {
			return 255;
		}

		long sum = 0;

		for (var index = 0; index < a.Length; index++) {
			sum += Math.Abs(a[index] - b[index]);
		}

		return sum / (double)a.Length;
	}

	public static string Hex(byte[] signature) {
		return Convert.ToHexString(signature);
	}
}

// What the watching Shell says about itself, for every Shell's tab and
// "/game status": kept in shared memory (no file is written while you play).
public sealed class GameEventsStatus {
	public int Owner { get; set; }
	public DateTime At { get; set; }

	// off, waiting (the game isn't running), background (it isn't in
	// front), watching, error.
	public string Phase { get; set; } = "off";
	public string? Error { get; set; }

	public int Width { get; set; }
	public int Height { get; set; }
	public int Size { get; set; }
	public int PeriodMs { get; set; }
	public string Grid { get; set; } = "";

	public bool Ai { get; set; }
	public int AsksToday { get; set; }
	public int MaxAsks { get; set; }

	// Why the AI isn't being asked (the usage is about to run out); null: it is.
	public string? Stopped { get; set; }

	// Since watching began: frames taken from the screen, squares read back.
	public long Frames { get; set; }
	public long Reads { get; set; }

	// The recording being written (its folder), or why there's none though
	// recording is on.
	public string? Recording { get; set; }
	public string? RecordProblem { get; set; }
	public long RecordedFrames { get; set; }

	// The last request that was answered.
	public string? RequestId { get; set; }
	public bool RequestOk { get; set; }
	public string? RequestMessage { get; set; }

	public List<SquareStatus> Squares { get; set; } = [];
	public List<GameEventStatus> Events { get; set; } = [];
}

public sealed class SquareStatus {
	// The middle, as a share of the window's width and height; the side, as
	// a share of the height.
	public double X { get; set; }
	public double Y { get; set; }
	public double Size { get; set; }

	// The signature: 16 colours, "RRGGBB" each. Empty before it's read.
	public string Colors { get; set; } = "";
}

public sealed class GameEventStatus {
	public string Name { get; set; } = "";
	public bool Enabled { get; set; }
	public string Grid { get; set; } = "";
	public bool Calibrated { get; set; }
	public int Every { get; set; }

	// null: not known yet.
	public bool? State { get; set; }
	public DateTime? Since { get; set; }

	// Where the answer came from: "remembered", "AI", "you".
	public string? Source { get; set; }
	public bool Asking { get; set; }

	public int Yes { get; set; }
	public int No { get; set; }
}

// One value kept in shared memory (JSON), for every Shell to read: what the
// watcher and the encoder say about themselves, without writing a file
// while you play.
[SupportedOSPlatform("windows")]
internal sealed class SharedBlock<T> : IDisposable where T : class {
	private const int Capacity = 512 * 1024;

	private readonly MemoryMappedFile map;
	private readonly Mutex gate;

	public SharedBlock(string name) {
		map = MemoryMappedFile.CreateOrOpen($@"Local\Alexander.Nightreign.{name}", Capacity);
		gate = new Mutex(false, $@"Local\Alexander.Nightreign.{name}.Lock");
	}

	public void Write(T value) {
		var bytes = JsonSerializer.SerializeToUtf8Bytes(value);

		if (bytes.Length > Capacity - 4 || !Enter()) {
			return;
		}

		try {
			using var view = map.CreateViewAccessor(0, Capacity);
			view.Write(0, bytes.Length);
			view.WriteArray(4, bytes, 0, bytes.Length);
		}
		finally {
			gate.ReleaseMutex();
		}
	}

	public T? Read() {
		if (!Enter()) {
			return null;
		}

		byte[] bytes;

		try {
			using var view = map.CreateViewAccessor(0, Capacity);
			var length = view.ReadInt32(0);

			if (length <= 0 || length > Capacity - 4) {
				return null;
			}

			bytes = new byte[length];
			view.ReadArray(4, bytes, 0, length);
		}
		finally {
			gate.ReleaseMutex();
		}

		try {
			return JsonSerializer.Deserialize<T>(bytes);
		}
		catch (JsonException) {
			return null;
		}
	}

	public void Dispose() {
		map.Dispose();
		gate.Dispose();
	}

	private bool Enter() {
		try {
			return gate.WaitOne(200);
		}
		catch (AbandonedMutexException) {
			return true;
		}
	}
}
