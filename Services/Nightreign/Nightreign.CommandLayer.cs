using System.Globalization;
using System.Runtime.Versioning;

using Alexander.Contracts;
using Alexander.Services.Contracts;
using Alexander.Shared;

namespace Alexander.Services.Nightreign;

// "/game ...": turning the watching on and off, the events, and teaching
// them. Works from any command window - whichever Shell is watching does it.
[SupportedOSPlatform("windows")]
public sealed class GameEventCommandLayer : IServiceCommandLayer {
	private readonly IGameEvents events;
	private readonly IRecordingEncoder encoder;
	private readonly GameEventWatcher watcher;
	private readonly IOutputWriter output;

	public GameEventCommandLayer(IGameEvents events, GameEventWatcher watcher, IRecordingEncoder encoder, IOutputWriter output) {
		this.events = events;
		this.watcher = watcher;
		this.encoder = encoder;
		this.output = output;

		// The encoder service ends by itself at once when there's nothing to
		// make and recording is off.
		encoder.EnsureStarted();

		// The command layers are made when a Shell starts: that's what gets
		// the watcher going again after a restart - only if it was left on.
		// Off, nothing is started at all.
		if (events.Store.Load().Enabled) {
			watcher.EnsureStarted();
		}
	}

	public string Name => "game";

	public string Description =>
		"Elden Ring Nightreign: watches small squares of the game's picture for events (buying relics, a boss fight...).";

	public IReadOnlyList<CommandDefinition> Commands { get; } = [
		new("start", "Starts watching the game (while its window is in front).", []),
		new("stop", "Stops watching.", []),
		new("status", "What it's doing, the squares, and every event.", []),
		new("squares", "How the squares are taken (also the tab's gear).", [
			new("--size", $"Side of a square in pixels: {string.Join(", ", SquareSettings.Sizes)}."),
			new("--every", $"Milliseconds between two reads of the same square: {string.Join(", ", SquareSettings.Periods)}."),
			new("--grid", $"The most squares: {string.Join(", ", SquareSettings.Grids)}."),
			new("--tolerance", $"How alike counts as the same: {string.Join(", ", SquareSettings.Tolerances)} (lower is stricter)."),
			new("--app", "Set them only for the application being watched, over the ones for every application. A value of \"default\" takes its own value away again.", IsBoolean: true)
		]),
		new("record", "Records what's read: each square where it lies on the window. Nothing is encoded while you play - the encoder service makes the video (HLS: stream.m3u8 and segments, with ffmpeg) once the application isn't open.", [
			new("--on", "Record while watching.", IsBoolean: true),
			new("--off", "Don't record.", IsBoolean: true),
			new("--folder", "Where recordings go; \"default\" for Videos\\Alexander."),
			new("--ffmpeg", "The path of ffmpeg.exe; \"default\" to look for it."),
			new("--keep", "yes or no: keep the raw recording after its video is made (default no: it's deleted).")
		]),
		new("encode", "Starts the encoder service and says what's waiting. It makes videos from recordings only while the application isn't open.", []),
		new("app", "Which application is watched (its settings can differ: /game squares --app).", [
			new("--process", "The program's process name, e.g. nightreign.")
		]),
		new("ai", "Whether the AI may be asked when an answer isn't remembered. Each question is one paid request.", [
			new("--on", "Ask the AI by itself.", IsBoolean: true),
			new("--off", "Never by itself (only /game ask and /game calibrate).", IsBoolean: true),
			new("--max", "The most questions a day."),
			new("--stop-at", "Stop asking once this percent of the AI budget, the day's limit or the Claude app's usage is used (default 90)."),
			new("--client", "Which AI client (a Claude one); \"default\" for the default.")
		]),
		new("add", "Adds an event, or changes one.", [
			new("--name", "The event's name."),
			new("--question", "A yes-or-no question about the game's picture."),
			new("--every", "Seconds between checks (default 5)."),
			new("--grid", "How many squares it's judged on; \"most\" for the setting."),
			new("--on-yes", "Command to run when it starts (e.g. start a recording)."),
			new("--on-no", "Command to run when it ends."),
			new("--off", "Don't check it.", IsBoolean: true),
			new("--on", "Check it again.", IsBoolean: true)
		]),
		new("remove", "Removes an event and what was remembered for it.", [
			new("--name", "The event's name.")
		]),
		new("label", "Teaches an event from what's on screen now - no AI. Switch to the game during the countdown.", [
			new("--event", "The event's name."),
			new("--answer", "yes or no: is it happening?"),
			new("--delay", "Seconds before the screen is read (default 5).")
		]),
		new("ask", "Asks the AI once about what's on screen (one paid request).", [
			new("--event", "The event's name."),
			new("--delay", "Seconds before the screen is read (default 5).")
		]),
		new("calibrate", "Finds the fewest squares the AI still answers the same on: asks with the most, then fewer (a paid request a step).", [
			new("--event", "The event's name."),
			new("--delay", "Seconds before the screen is read (default 5).")
		]),
		new("forget", "Drops everything remembered for an event.", [
			new("--event", "The event's name.")
		])
	];

	public Task<DtResult> ExecuteAsync(ParsedCommand command, CancellationToken cancellationToken) {
		return command.Text.ToLowerInvariant() switch {
			"start" => Turn(true),
			"stop" => Turn(false),
			"status" => Status(),
			"squares" => Squares(command),
			"app" => App(command),
			"record" => Record(command),
			"encode" => Encode(),
			"ai" => Ai(command),
			"add" => Add(command),
			"remove" => Remove(command),
			"label" => RequestAsync("label", command, cancellationToken),
			"ask" => RequestAsync("ask", command, cancellationToken),
			"calibrate" => RequestAsync("calibrate", command, cancellationToken),
			"forget" => Forget(command),
			_ => throw new InvalidOperationException($"GameEventCommandLayer cannot handle '{command.Text}'.")
		};
	}

	private static bool Has(ParsedCommand command, string flag) {
		return command.BareFlags.Contains(flag) || command.Flags.ContainsKey(flag);
	}

	private Task<DtResult> Turn(bool on) {
		var config = events.Store.Update(saved => saved.Enabled = on);

		if (!on) {
			output.WriteLine("Off: nothing is read from the screen and nothing runs until /game start.");
		} else {
			watcher.EnsureStarted();

			output.WriteLine(
				$"Watching {config.Process}.exe while its window is in front: {SquareSettings.GridLabel(SquareSettings.Read(config.Process).Grid)} squares. " +
				(config.Ai
					? $"The AI is asked when an answer isn't remembered (at most {config.MaxAsksPerDay} a day)."
					: "The AI isn't asked by itself (/game ai --on); teach events with /game label."));
		}

		return Done();
	}

	private Task<DtResult> Status() {
		var config = events.Store.Load();
		var options = SquareSettings.Read(config.Process);
		var status = events.Status();
		var count = SquareSettings.CountOf(options.Grid);

		output.WriteLine(!config.Enabled
			? "Off (/game start)."
			: status?.Phase switch {
				"watching" => $"Watching the game ({status.Width} x {status.Height}).",
				"background" => "On - the game isn't in front, so nothing is read.",
				"waiting" => $"On - waiting for {config.Process}.exe.",
				"error" => $"On - can't read the screen: {status.Error}",
				_ => "On - starting."
			});

		output.WriteLine(
			$"Squares: up to {count} of {options.Size} px, each read {SquareSettings.PeriodLabel(options.PeriodMs).ToLowerInvariant()} " +
			$"(about {count * 1000.0 / options.PeriodMs:0.#} reads, {count * 1000.0 / options.PeriodMs * options.Size * options.Size / 1000:N0} thousand pixels a second).");

		if (SquareSettings.Overridden(config.Process) is { Count: > 0 } own) {
			output.WriteLine($"  {config.Process} has its own: {string.Join(", ", own)} (the rest as for every application).");
		}

		output.WriteLine(config.Ai
			? $"AI: asked when an answer isn't remembered - {status?.AsksToday ?? events.Store.AsksToday()} of {config.MaxAsksPerDay} today; stops at {config.StopAtPercent}% of the usage."
			: "AI: not asked by itself.");

		if (status?.Stopped is { } stopped) {
			output.WriteLine($"AI: STOPPED for now - {stopped}.");
		}

		var made = encoder.Status();

		output.WriteLine(made?.Phase switch {
			"encoding" => $"Encoder: encoding {made.Percent}% - {made.Folder}",
			"waiting" => $"Encoder: waiting for {made.Application} to close - {made.Pending} recording(s) to make",
			"faulted" => $"Encoder: can't - {made.Error}",
			"idle" => "Encoder: running, nothing to make",
			_ => "Encoder: not running"
		});

		if (config.Record) {
			output.WriteLine(status?.Recording is { } folder
				? $"Recording: {folder} ({status.RecordedFrames:N0} frames so far)."
				: $"Recording: on, but not now{(status?.RecordProblem is { } problem ? $" - {problem}" : " (it records while the game is in front)")}.");
		}

		foreach (var gameEvent in config.Events) {
			var seen = status?.Events.FirstOrDefault(found => found.Name == gameEvent.Name);
			var samples = events.Store.LoadSamples(gameEvent.Name);

			output.WriteLine(
				$"  {gameEvent.Name}{(gameEvent.Enabled ? "" : " (off)")}: " +
				(seen?.State switch { true => "YES", false => "no", _ => "?" }) +
				(seen?.Source is { } source ? $" ({source})" : "") +
				$" - {SquareSettings.CountOf(gameEvent.Grid ?? options.Grid)} squares{(gameEvent.Grid is null ? "" : ", calibrated")}, every {gameEvent.Every} s, " +
				$"{samples.Count(sample => sample.Answer)} yes / {samples.Count(sample => !sample.Answer)} no remembered");

			output.WriteLine($"      {gameEvent.Question}");

			if (!string.IsNullOrWhiteSpace(gameEvent.OnYes) || !string.IsNullOrWhiteSpace(gameEvent.OnNo)) {
				output.WriteLine($"      on yes: {gameEvent.OnYes ?? "-"}   on no: {gameEvent.OnNo ?? "-"}");
			}
		}

		return Done();
	}

	private Task<DtResult> Squares(ParsedCommand command) {
		var changed = false;
		var process = events.Store.Load().Process;

		// --app: this application's own value, over the one for every application.
		var forApp = Has(command, "--app");

		void Take(string flag, string key, IEnumerable<string> allowed) {
			if (!command.Flags.TryGetValue(flag, out var value)) {
				return;
			}

			var choices = forApp ? [SquareSettings.Same, .. allowed] : allowed.ToArray();

			if (!choices.Contains(value)) {
				throw new CommandValidationException($"{flag} must be one of: {string.Join(", ", choices)}.");
			}

			if (forApp) {
				SquareSettings.SetFor(process, key, value);
			} else {
				SquareSettings.Set(key, value);
			}

			changed = true;
		}

		Take("--size", SquareSettings.Size, SquareSettings.Sizes.Select(Text));
		Take("--every", SquareSettings.Every, SquareSettings.Periods.Select(Text));
		Take("--grid", SquareSettings.Grid, SquareSettings.Grids);
		Take("--tolerance", SquareSettings.Tolerance, SquareSettings.Tolerances.Select(Text));

		var everywhere = SquareSettings.Read();
		var options = SquareSettings.Read(process);
		var own = SquareSettings.Overridden(process);

		string Describe(SquareOptions shown) {
			return $"up to {SquareSettings.GridLabel(shown.Grid)} of {shown.Size} px, " +
				$"each read {SquareSettings.PeriodLabel(shown.PeriodMs).ToLowerInvariant()}, tolerance {shown.Tolerance}";
		}

		output.WriteLine($"Every application: {Describe(everywhere)}.");

		output.WriteLine(own.Count == 0
			? $"{process}: the same (no settings of its own; /game squares --app --every 250 gives it one)."
			: $"{process}: {Describe(options)} - its own: {string.Join(", ", own)}.");

		if (changed && (command.Flags.ContainsKey("--size") || command.Flags.ContainsKey("--grid"))) {
			output.WriteLine("Answers are remembered per size and number of squares: events need teaching again at the new ones.");
		}

		return Done();
	}

	private Task<DtResult> Record(ParsedCommand command) {
		static string? PathOf(string value) {
			return string.IsNullOrWhiteSpace(value) || string.Equals(value, "default", StringComparison.OrdinalIgnoreCase) ? null : value;
		}

		if (command.Flags.TryGetValue("--ffmpeg", out var ffmpegPath) && PathOf(ffmpegPath) is { } path && !File.Exists(path)) {
			throw new CommandValidationException($"There's no file at {path}.");
		}

		var config = events.Store.Update(saved => {
			if (Has(command, "--on")) {
				saved.Record = true;
			}

			if (Has(command, "--off")) {
				saved.Record = false;
			}

			if (command.Flags.TryGetValue("--folder", out var folder)) {
				saved.RecordFolder = PathOf(folder);
			}

			if (command.Flags.TryGetValue("--ffmpeg", out var given)) {
				saved.Encoder = PathOf(given);
			}

			if (command.Flags.TryGetValue("--keep", out var keep)) {
				saved.KeepSpool = keep.Trim().ToLowerInvariant() is "yes" or "y" or "true" or "on";
			}
		});

		encoder.EnsureStarted();

		var root = RecordingFiles.RootOf(config.RecordFolder);

		output.WriteLine(config.Record
			? $"Recording while watching: the squares are written to {root}\\{config.Process}\\<when>\\ as they're read. Nothing is encoded while you play: the encoder makes {RecordingFiles.Playlist} once {config.Process} isn't open{(config.KeepSpool ? "" : ", then deletes the raw recording (/game record --keep yes)")}."
			: $"Not recording. (/game record --on; recordings go to {root}.)");

		if (config.Record && !config.Enabled) {
			output.WriteLine("It isn't watching yet: /game start.");
		}

		return Done();
	}

	private Task<DtResult> Encode() {
		var config = events.Store.Load();
		encoder.EnsureStarted();

		var waiting = encoder.PendingCount();

		output.WriteLine(waiting == 0
			? "Nothing is waiting to be encoded."
			: $"{waiting} recording{(waiting == 1 ? " is" : "s are")} waiting. They're made into videos while {config.Process} isn't open (at idle priority).");

		return Done();
	}

	private Task<DtResult> App(ParsedCommand command) {
		if (command.Flags.TryGetValue("--process", out var name)) {
			var process = SquareSettings.Normalize(name);

			if (process.Length is 0 or > 100 || process.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) {
				throw new CommandValidationException("--process is a program's process name, like nightreign.");
			}

			events.Store.Update(saved => saved.Process = process);
		}

		var config = events.Store.Load();
		var own = SquareSettings.Overridden(config.Process);

		output.WriteLine(
			$"Watching for {config.Process}.exe. " +
			(own.Count == 0 ? "It uses the settings for every application." : $"Its own settings: {string.Join(", ", own)}."));

		return Done();
	}

	private Task<DtResult> Ai(ParsedCommand command) {
		int? most = null;

		if (command.Flags.TryGetValue("--max", out var text)) {
			if (!int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number) || number is < 1 or > 100000) {
				throw new CommandValidationException("--max must be a whole number, at least 1.");
			}

			most = number;
		}

		int? stopAt = null;

		if (command.Flags.TryGetValue("--stop-at", out var percentText)) {
			if (!int.TryParse(percentText.TrimEnd('%'), NumberStyles.Integer, CultureInfo.InvariantCulture, out var percent) || percent is < 1 or > 100) {
				throw new CommandValidationException("--stop-at must be 1 to 100 (percent).");
			}

			stopAt = percent;
		}

		var config = events.Store.Update(saved => {
			if (stopAt is { } limit) {
				saved.StopAtPercent = limit;
			}

			if (Has(command, "--on")) {
				saved.Ai = true;
			}

			if (Has(command, "--off")) {
				saved.Ai = false;
			}

			if (most is { } value) {
				saved.MaxAsksPerDay = value;
			}

			if (command.Flags.TryGetValue("--client", out var client)) {
				saved.Client = string.Equals(client, "default", StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(client) ? null : client;
			}
		});

		output.WriteLine(config.Ai
			? $"The AI ({config.Client ?? "default client"}) is asked when an answer isn't remembered: one paid request a question, at most {config.MaxAsksPerDay} a day."
			: $"The AI isn't asked by itself. /game ask and /game calibrate still ask it ({config.Client ?? "default client"}).");

		output.WriteLine($"It stops once {config.StopAtPercent}% of the AI budget, of the day's limit, or of the Claude app's usage is used.");

		return Done();
	}

	private Task<DtResult> Add(ParsedCommand command) {
		var name = command.Required("--name").Trim().ToLowerInvariant();

		if (name.Length > 40 || name.Any(character => !char.IsLetterOrDigit(character) && character is not ('-' or '_'))) {
			throw new CommandValidationException("An event's name is up to 40 letters, digits, hyphens or underscores.");
		}

		int? every = null;

		if (command.Flags.TryGetValue("--every", out var text)) {
			if (!int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var seconds) || seconds is < 1 or > 3600) {
				throw new CommandValidationException("--every must be a whole number of seconds, 1 to 3600.");
			}

			every = seconds;
		}

		command.Flags.TryGetValue("--grid", out var grid);

		if (grid is not null && grid != "most" && !SquareSettings.Grids.Contains(grid)) {
			throw new CommandValidationException($"--grid must be most or one of: {string.Join(", ", SquareSettings.Grids)}.");
		}

		var existed = events.Store.Load().Find(name) is not null;

		if (!existed && !command.Flags.ContainsKey("--question")) {
			throw new CommandValidationException("A new event needs --question: a yes-or-no question about the game's picture.");
		}

		events.Store.Update(saved => {
			var gameEvent = saved.Find(name);

			if (gameEvent is null) {
				gameEvent = new GameEvent { Name = name };
				saved.Events.Add(gameEvent);
			}

			if (command.Flags.TryGetValue("--question", out var question)) {
				gameEvent.Question = question.Trim();
			}

			if (every is { } value) {
				gameEvent.Every = value;
			}

			if (grid is not null) {
				gameEvent.Grid = grid == "most" ? null : grid;
			}

			if (command.Flags.TryGetValue("--on-yes", out var onYes)) {
				gameEvent.OnYes = string.IsNullOrWhiteSpace(onYes) ? null : onYes;
			}

			if (command.Flags.TryGetValue("--on-no", out var onNo)) {
				gameEvent.OnNo = string.IsNullOrWhiteSpace(onNo) ? null : onNo;
			}

			if (Has(command, "--off")) {
				gameEvent.Enabled = false;
			}

			if (Has(command, "--on")) {
				gameEvent.Enabled = true;
			}
		});

		output.WriteLine($"{(existed ? "Changed" : "Added")} '{name}'.");
		return Done();
	}

	private Task<DtResult> Remove(ParsedCommand command) {
		var name = command.Required("--name").Trim();
		var removed = false;

		events.Store.Update(saved => removed = saved.Events.RemoveAll(found => string.Equals(found.Name, name, StringComparison.OrdinalIgnoreCase)) > 0);

		if (removed) {
			events.Store.SaveSamples(name, []);
		}

		output.WriteLine(removed ? $"Removed '{name}'." : $"No event named '{name}'.");
		return Done();
	}

	private Task<DtResult> Forget(ParsedCommand command) {
		var name = EventName(command);
		events.Store.SaveSamples(name, []);

		// The watching Shell holds them too: off and on again drops its copy.
		output.WriteLine($"Forgot what was remembered for '{name}'. If it's watching now, /game stop then /game start to take effect.");
		return Done();
	}

	private string EventName(ParsedCommand command) {
		var name = command.Required("--event").Trim();

		return events.Store.Load().Find(name)?.Name
			?? throw new CommandValidationException(
				$"No event named '{name}'. There are: {string.Join(", ", events.Store.Load().Events.Select(found => found.Name))}.");
	}

	// label / ask / calibrate: a countdown to get back to the game, then the
	// watching Shell does it and says how it went.
	private async Task<DtResult> RequestAsync(string kind, ParsedCommand command, CancellationToken cancellationToken) {
		var name = EventName(command);
		var answer = false;

		if (kind == "label") {
			answer = command.Required("--answer").Trim().ToLowerInvariant() switch {
				"yes" or "y" or "true" => true,
				"no" or "n" or "false" => false,
				_ => throw new CommandValidationException("--answer must be yes or no.")
			};
		}

		var delay = 5;

		if (command.Flags.TryGetValue("--delay", out var text)
			&& (!int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out delay) || delay is < 0 or > 120)) {

			throw new CommandValidationException("--delay must be 0 to 120 seconds.");
		}

		if (!events.Store.Load().Enabled) {
			throw new CommandValidationException("It isn't watching: /game start first.");
		}

		if (delay > 0) {
			output.WriteLine($"Switch to the game - reading the screen in {delay} s. A high beep: done; a low one: it couldn't.");
			await Task.Delay(TimeSpan.FromSeconds(delay), cancellationToken);
		}

		var (ok, message) = await events.RequestAsync(
			kind, name, answer, TimeSpan.FromSeconds(kind == "label" ? 10 : 180), cancellationToken);

		if (ok) {
			output.WriteLine(message);
		} else {
			output.WriteError(message);
		}

		return DtResult.Continue();
	}

	private static string Text(int value) => value.ToString(CultureInfo.InvariantCulture);

	private static Task<DtResult> Done() => Task.FromResult(DtResult.Continue());
}
