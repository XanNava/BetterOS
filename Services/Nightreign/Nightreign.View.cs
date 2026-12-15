using System.Globalization;

using Alexander.Graphics;

namespace Alexander.Services.Nightreign;

// The module's tab (View > Service views, or a command window's Views).
internal sealed class GameEventViewProvider(IGameEvents events, IRecordingEncoder encoder) : IServiceViewProvider {
	public const string ViewId = "nightreign.events";

	public IReadOnlyList<ServiceViewInfo> Views { get; } = [
		new(ViewId, "Game events", "Elden Ring Nightreign: the squares being read and the events they're watched for.", 0xE7FC, ViewGroup.Application)   // a game controller, grey
	];

	public ServiceView CreateView(string id, IViewHost host) {
		return id == ViewId
			? new GameEventView(events, encoder, host)
			: throw new ArgumentException($"No Nightreign view named '{id}'.", nameof(id));
	}
}

// What's being read (each square as its 4 x 4 signature, where it lies on
// the game's window), what it costs, and every event: its answer now, and
// buttons to teach it (Yes / No - no AI), ask the AI once, or calibrate how
// many squares it needs. The gear: square size, how often, how many.
// Every button types a /game command into the command window, so what it
// did is there to read.
internal sealed class GameEventView(IGameEvents events, IRecordingEncoder encoder, IViewHost host) : ServiceView(host) {
	private readonly List<(ViewButton Button, string Command)> buttons = [];
	private Point? pointer;
	private GameEventConfig config = new();
	private DateTime configStamp = DateTime.MaxValue;

	public override string Title => "Game events";

	public override TimeSpan? RefreshInterval => TimeSpan.FromMilliseconds(500);

	// The settings for every application, and the watched application's own.
	protected override ViewSettingsPage? SettingsPage => SquareSettings.PageFor(Process);

	private string Process => (config.Process.Length > 0 ? config : events.Store.Load()).Process;

	protected override string SettingsKey => SquareSettings.Key;

	public override void Render(IGraphics graphics) {
		RenderWithSettings(graphics, Draw);
	}

	private void Draw(IGraphics graphics) {
		var theme = graphics.Theme;
		var width = graphics.Size.Width;

		graphics.Clear(theme.Background);
		buttons.Clear();

		var stamp = events.Store.Stamp();

		if (stamp != configStamp) {
			configStamp = stamp;
			config = events.Store.Load();
		}

		var status = config.Enabled ? events.Status() : null;
		var options = SquareSettings.Read(config.Process);
		var count = SquareSettings.CountOf(options.Grid);
		var own = SquareSettings.Overridden(config.Process);

		graphics.DrawText("Nightreign events", new Point(16, 12), theme.Text, TextStyle.Heading);

		var (headline, tone) = !config.Enabled
			? ("Off", theme.MutedText)
			: status?.Phase switch {
				"watching" => ($"Watching the game ({status.Width} x {status.Height})", theme.Success),
				"background" => ("The game isn't in front - nothing is read", theme.MutedText),
				"waiting" => ($"Waiting for {config.Process}.exe", theme.MutedText),
				"error" => ($"Can't read the screen: {status.Error}", theme.Danger),
				_ => ("Starting...", theme.MutedText)
			};

		graphics.FillEllipse(new Rect(17, 42, 9, 9), tone);
		graphics.DrawText(ViewText.Ellipsize(graphics, headline, width - 320), new Point(32, 38), theme.Text);

		Button(graphics, config.Record ? "Rec: on" : "Rec: off", new Rect(width - 282, 34, 62, 24),
			config.Record ? "/game record --off" : "/game record --on", danger: config.Record);

		Button(graphics, config.Enabled ? "Stop" : "Start", new Rect(width - 214, 34, 64, 24),
			config.Enabled ? "/game stop" : "/game start", danger: config.Enabled);

		Button(graphics, config.Ai ? "AI: asks itself" : "AI: only when told", new Rect(width - 142, 34, 126, 24),
			config.Ai ? "/game ai --off" : "/game ai --on", danger: config.Ai);

		// What it costs, from the settings alone.
		var readsPerSecond = count * 1000.0 / options.PeriodMs;

		graphics.DrawText(
			ViewText.Ellipsize(
				graphics,
				$"Up to {count} squares of {options.Size} px, each {SquareSettings.PeriodLabel(options.PeriodMs).ToLowerInvariant()}: " +
				$"{readsPerSecond:0.#} reads, {readsPerSecond * options.Size * options.Size / 1000:N0}k pixels a second" +
				(own.Count == 0 ? "" : $" · {SquareSettings.Normalize(config.Process)} has its own {string.Join(", ", own)}") +
				(status is null ? "" : $" · {status.Frames:N0} frames, {status.Reads:N0} reads so far") +
				(config.Ai || status?.AsksToday > 0 ? $" · AI asked {status?.AsksToday ?? 0} of {config.MaxAsksPerDay} today" : ""),
				width - 32,
				TextStyle.Small),
			new Point(16, 64),
			theme.MutedText,
			TextStyle.Small);

		var y = 86.0;

		if (status?.Stopped is { } stopped) {
			graphics.DrawText(
				ViewText.Ellipsize(graphics, $"The AI isn't asked for now: {stopped}.", width - 32, TextStyle.Small),
				new Point(16, y - 4),
				theme.Danger,
				TextStyle.Small);

			y += 16;
		}

		if (config.Record && config.Enabled && (status?.Recording ?? status?.RecordProblem) is { } said) {
			graphics.DrawText(
				ViewText.Ellipsize(graphics, status?.Recording is null ? said : $"Recording to {said}", width - 32, TextStyle.Small),
				new Point(16, y - 4),
				status?.Recording is null ? theme.Danger : theme.MutedText,
				TextStyle.Small);

			y += 16;
		}

		if (encoder.Status() is { Phase: not "idle" } made) {
			graphics.DrawText(
				ViewText.Ellipsize(
					graphics,
					made.Phase switch {
						"encoding" => $"Encoder: making the video, {made.Percent}% - {made.Folder}",
						"waiting" => $"Encoder: waiting for {made.Application} to close - {made.Pending} recording(s) to make",
						_ => $"Encoder: {made.Error}"
					},
					width - 32,
					TextStyle.Small),
				new Point(16, y - 4),
				made.Phase == "faulted" ? theme.Danger : theme.MutedText,
				TextStyle.Small);

			y += 16;
		}

		y = DrawPreview(graphics, status, y);

		foreach (var gameEvent in config.Events) {
			if (y > graphics.Size.Height) {
				break;
			}

			y = DrawEvent(graphics, gameEvent, status?.Events.FirstOrDefault(found => found.Name == gameEvent.Name), options, y);
		}

		if (status?.RequestMessage is { } message) {
			graphics.DrawText(
				ViewText.Ellipsize(graphics, message, width - 32, TextStyle.Small),
				new Point(16, y + 4),
				status.RequestOk ? theme.MutedText : theme.Danger,
				TextStyle.Small);

			y += 22;
		}

		graphics.DrawText(
			ViewText.Ellipsize(
				graphics,
				"Yes / No teach an event from the screen without the AI. Each button counts 5 s down first: switch to the game.",
				width - 32,
				TextStyle.Small),
			new Point(16, y + 4),
			theme.MutedText,
			TextStyle.Small);
	}

	// The game's window, small, with each square where it lies: its 16
	// colours. Returns the y under it.
	private static double DrawPreview(IGraphics graphics, GameEventsStatus? status, double top) {
		var theme = graphics.Theme;
		var aspect = status is { Width: > 0, Height: > 0 } ? status.Width / (double)status.Height : 16.0 / 9;
		var boxWidth = Math.Max(120, Math.Min(graphics.Size.Width - 32, 520));
		var boxHeight = boxWidth / aspect;
		var box = new Rect(16, top, boxWidth, boxHeight);

		graphics.FillRect(box, theme.Surface, 4);
		graphics.DrawRect(box, theme.Border, 1, 4);

		if (status is null || status.Squares.Count == 0) {
			graphics.DrawText("No squares are being read.", new Point(box.X + 12, box.Y + 10), theme.MutedText, TextStyle.Small);
			return box.Bottom + 12;
		}

		graphics.PushClip(box);

		foreach (var square in status.Squares) {
			// Never so small it can't be seen.
			var sideLength = Math.Max(10, square.Size * boxHeight);
			var left = box.X + square.X * boxWidth - sideLength / 2;
			var upper = box.Y + square.Y * boxHeight - sideLength / 2;

			if (square.Colors.Length == SquareSignature.Length * 2) {
				var cell = sideLength / SquareSignature.Cells;

				for (var index = 0; index < SquareSignature.Cells * SquareSignature.Cells; index++) {
					graphics.FillRect(
						new Rect(
							left + index % SquareSignature.Cells * cell,
							upper + index / SquareSignature.Cells * cell,
							cell + 0.5,
							cell + 0.5),
						new Color(Part(square.Colors, index * 6), Part(square.Colors, index * 6 + 2), Part(square.Colors, index * 6 + 4)));
				}
			}

			graphics.DrawRect(new Rect(left, upper, sideLength, sideLength), theme.Border);
		}

		graphics.PopClip();
		return box.Bottom + 12;
	}

	private static byte Part(string hex, int at) {
		return byte.Parse(hex.AsSpan(at, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
	}

	private double DrawEvent(IGraphics graphics, GameEvent gameEvent, GameEventStatus? seen, SquareOptions options, double y) {
		var theme = graphics.Theme;
		var row = new Rect(12, y, Math.Max(0, graphics.Size.Width - 24), 46);

		graphics.FillRect(row, theme.Surface, 6);

		var dot = new Rect(row.X + 12, row.Y + 18, 10, 10);

		if (seen?.State == true) {
			graphics.FillEllipse(dot, theme.Success);
		} else if (seen?.State == false) {
			graphics.FillEllipse(dot, theme.MutedText);
		} else {
			graphics.DrawEllipse(dot, theme.MutedText);
		}

		// The buttons, from the right.
		var right = row.Right - 10;

		void Place(string label, double buttonWidth, string command, bool danger = false) {
			right -= buttonWidth;
			Button(graphics, label, new Rect(right, row.Y + 11, buttonWidth, 24), command, danger, enabled: config.Enabled);
			right -= 6;
		}

		Place("Calibrate", 68, $"/game calibrate --event={gameEvent.Name}", danger: true);
		Place("Ask AI", 54, $"/game ask --event={gameEvent.Name}", danger: true);
		Place("No", 34, $"/game label --event={gameEvent.Name} --answer=no");
		Place("Yes", 34, $"/game label --event={gameEvent.Name} --answer=yes");

		var textWidth = right - (row.X + 32) - 4;

		var answer = !gameEvent.Enabled
			? "off"
			: seen?.State switch {
				true => $"YES{Since(seen.Since)}",
				false => "no",
				_ => seen?.Asking == true ? "asking the AI..." : "not known"
			};

		graphics.DrawText(
			ViewText.Ellipsize(graphics, $"{gameEvent.Name}: {answer}{(seen is { Source: { } source, State: not null } ? $" ({source})" : "")}", textWidth, TextStyle.Strong),
			new Point(row.X + 32, row.Y + 5),
			seen?.State == true ? theme.Success : theme.Text,
			TextStyle.Strong);

		graphics.DrawText(
			ViewText.Ellipsize(
				graphics,
				$"{SquareSettings.CountOf(gameEvent.Grid ?? options.Grid)} squares{(gameEvent.Grid is null ? "" : " (calibrated)")} · every {gameEvent.Every} s · " +
				$"{seen?.Yes ?? 0} yes / {seen?.No ?? 0} no remembered · {gameEvent.Question}",
				textWidth,
				TextStyle.Small),
			new Point(row.X + 32, row.Y + 25),
			theme.MutedText,
			TextStyle.Small);

		return y + 52;
	}

	private static string Since(DateTime? since) {
		if (since is not { } start) {
			return "";
		}

		var span = DateTime.Now - start;
		return span.TotalSeconds < 60 ? $" for {span.TotalSeconds:0} s" : $" for {span.TotalMinutes:0} min";
	}

	// danger: drawn in the warning colour - it stops something, or costs.
	private void Button(IGraphics graphics, string label, Rect bounds, string command, bool danger = false, bool enabled = true) {
		var button = new ViewButton(label) { Bounds = bounds, IsDanger = danger, IsEnabled = enabled };
		button.Draw(graphics, pointer);
		buttons.Add((button, command));
	}

	public override void OnPointerMove(PointerEvent pointerEvent) {
		if (SettingsPointerMove(pointerEvent)) {
			return;
		}

		pointer = pointerEvent.Position;
		Invalidate();
	}

	public override void OnPointerLeave() {
		SettingsPointerLeave();
		pointer = null;
		Invalidate();
	}

	public override void OnPointerDown(PointerEvent pointerEvent) {
		if (SettingsPointerDown(pointerEvent) || pointerEvent.Button != PointerButton.Left) {
			return;
		}

		foreach (var (button, command) in buttons) {
			if (button.HitTest(pointerEvent.Position)) {
				_ = Host.RunCommandAsync(command);
				return;
			}
		}
	}
}
