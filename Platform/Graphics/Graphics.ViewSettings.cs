using System.Text.Json;

namespace Alexander.Graphics;

// A service view's settings (its gear): how every view of that kind is
// shown. A page has a title and an icon (shown at the top right while it's
// open, after the pages above it: gear › speaker › equalizer), settings to
// pick from, and pages under it.
public enum ViewIcon {
	Gear,
	Refresh,
	Speaker,
	Equalizer,
	Chart,
	List
}

public sealed record ViewSettingChoice(string Value, string Label, string? Description = null);

public sealed record ViewSetting(string Key, string Label, string Default, IReadOnlyList<ViewSettingChoice> Choices, string? Description = null);

public sealed record ViewSettingsPage(string Title, ViewIcon Icon, IReadOnlyList<ViewSetting> Settings, IReadOnlyList<ViewSettingsPage>? Pages = null) {
	// The setting with this key, on this page or one under it.
	public ViewSetting? Find(string key) {
		return Settings.FirstOrDefault(setting => setting.Key == key)
			?? Pages?.Select(page => page.Find(key)).FirstOrDefault(found => found is not null);
	}
}

// Where views' settings are kept: %AppData%\Alexander\view-settings.json,
// { "<view>": { "<key>": "<value>" } } - the same for every view of a kind,
// in every Shell (re-read when the file changes).
public static class ViewSettingsStore {
	private static readonly object Gate = new();
	private static Dictionary<string, Dictionary<string, string>> values = new(StringComparer.Ordinal);
	private static DateTime readAt = DateTime.MinValue;

	private static string FilePath => Path.Combine(
		Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Alexander", "view-settings.json");

	public static string? Get(string view, string key) {
		lock (Gate) {
			Load();
			return values.TryGetValue(view, out var settings) && settings.TryGetValue(key, out var value) ? value : null;
		}
	}

	public static void Set(string view, string key, string value) {
		lock (Gate) {
			Load();

			if (!values.TryGetValue(view, out var settings)) {
				values[view] = settings = new Dictionary<string, string>(StringComparer.Ordinal);
			}

			settings[key] = value;

			try {
				Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
				var temporary = FilePath + ".tmp";
				File.WriteAllText(temporary, JsonSerializer.Serialize(values, new JsonSerializerOptions { WriteIndented = true }));
				File.Move(temporary, FilePath, overwrite: true);
				readAt = File.GetLastWriteTimeUtc(FilePath);
			}
			catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
				// Kept for now (this Shell); written next time.
			}
		}
	}

	// Re-read when another Shell changed the file.
	private static void Load() {
		try {
			if (!File.Exists(FilePath)) {
				return;
			}

			var written = File.GetLastWriteTimeUtc(FilePath);

			if (written == readAt) {
				return;
			}

			values = JsonSerializer.Deserialize<Dictionary<string, Dictionary<string, string>>>(File.ReadAllText(FilePath))
				?? new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
			readAt = written;
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException) {
			// Unreadable now: what was read before stands.
		}
	}
}

// Icons drawn from shapes (a view's text font may not have symbol glyphs).
public static class ViewIcons {
	public enum Direction { Right, Down, Left, Up }

	// A small chevron (fold arrows: Down open, Right folded), centred on center.
	public static void Chevron(IGraphics graphics, Point center, Direction direction, Color color, double size = 8) {
		var half = size / 2;
		var depth = size / 4;
		var (a, tip, b) = direction switch {
			Direction.Down => (new Point(center.X - half, center.Y - depth), new Point(center.X, center.Y + depth), new Point(center.X + half, center.Y - depth)),
			Direction.Up => (new Point(center.X - half, center.Y + depth), new Point(center.X, center.Y - depth), new Point(center.X + half, center.Y + depth)),
			Direction.Left => (new Point(center.X + depth, center.Y - half), new Point(center.X - depth, center.Y), new Point(center.X + depth, center.Y + half)),
			_ => (new Point(center.X - depth, center.Y - half), new Point(center.X + depth, center.Y), new Point(center.X - depth, center.Y + half))
		};

		graphics.DrawLine(a, tip, color, 1.6);
		graphics.DrawLine(tip, b, color, 1.6);
	}

	// An icon filling bounds (square is best). background: what's behind
	// (holes are drawn in it).
	public static void Draw(IGraphics graphics, ViewIcon icon, Rect bounds, Color color, Color background) {
		var size = Math.Min(bounds.Width, bounds.Height);
		var center = new Point(bounds.X + bounds.Width / 2, bounds.Y + bounds.Height / 2);
		var r = size / 2;

		Point At(double radius, double degrees) {
			var angle = degrees * Math.PI / 180;
			return new Point(center.X + radius * Math.Cos(angle), center.Y + radius * Math.Sin(angle));
		}

		Rect Circle(double radius) => new(center.X - radius, center.Y - radius, radius * 2, radius * 2);

		switch (icon) {
			case ViewIcon.Gear:
				for (var tooth = 0; tooth < 8; tooth++) {
					graphics.DrawLine(At(r * 0.5, tooth * 45), At(r * 0.95, tooth * 45), color, Math.Max(2, r * 0.36));
				}

				graphics.FillEllipse(Circle(r * 0.7), color);
				graphics.FillEllipse(Circle(r * 0.3), background);
				break;

			case ViewIcon.Refresh:
				// A circle three-quarters round, an arrowhead at its end.
				var radius = r * 0.7;
				const int steps = 14;

				for (var step = 0; step < steps; step++) {
					graphics.DrawLine(At(radius, -60 + step * 300.0 / steps), At(radius, -60 + (step + 1) * 300.0 / steps), color, Math.Max(1.6, r * 0.16));
				}

				var end = At(radius, 240);
				graphics.DrawLine(end, new Point(end.X + r * 0.5, end.Y - r * 0.05), color, Math.Max(1.6, r * 0.16));
				graphics.DrawLine(end, new Point(end.X + r * 0.05, end.Y + r * 0.5), color, Math.Max(1.6, r * 0.16));
				break;

			case ViewIcon.Speaker:
				graphics.FillRect(new Rect(center.X - r * 0.8, center.Y - r * 0.3, r * 0.45, r * 0.6), color);
				graphics.DrawLine(new Point(center.X - r * 0.35, center.Y - r * 0.3), new Point(center.X + r * 0.15, center.Y - r * 0.75), color, 1.6);
				graphics.DrawLine(new Point(center.X - r * 0.35, center.Y + r * 0.3), new Point(center.X + r * 0.15, center.Y + r * 0.75), color, 1.6);
				graphics.DrawLine(new Point(center.X + r * 0.15, center.Y - r * 0.75), new Point(center.X + r * 0.15, center.Y + r * 0.75), color, 1.6);
				graphics.DrawLine(new Point(center.X + r * 0.45, center.Y - r * 0.3), new Point(center.X + r * 0.45, center.Y + r * 0.3), color, 1.6);
				graphics.DrawLine(new Point(center.X + r * 0.75, center.Y - r * 0.55), new Point(center.X + r * 0.75, center.Y + r * 0.55), color, 1.6);
				break;

			case ViewIcon.Equalizer:
				foreach (var (offset, low, high, knob) in new[] { (-0.55, -0.8, 0.8, 0.3), (0.0, -0.8, 0.8, -0.35), (0.55, -0.8, 0.8, 0.1) }) {
					var x = center.X + r * offset;
					graphics.DrawLine(new Point(x, center.Y + r * low), new Point(x, center.Y + r * high), color, 1.4);
					graphics.FillRect(new Rect(x - r * 0.16, center.Y + r * knob - r * 0.1, r * 0.32, r * 0.2), color);
				}

				break;

			case ViewIcon.Chart:
				foreach (var (offset, height) in new[] { (-0.55, 0.5), (0.0, 1.1), (0.55, 0.8) }) {
					graphics.FillRect(new Rect(center.X + r * offset - r * 0.18, center.Y + r * 0.7 - r * height, r * 0.36, r * height), color);
				}

				break;

			case ViewIcon.List:
				for (var line = -1; line <= 1; line++) {
					graphics.DrawLine(new Point(center.X - r * 0.7, center.Y + line * r * 0.5), new Point(center.X + r * 0.7, center.Y + line * r * 0.5), color, 1.6);
				}

				break;
		}
	}
}
