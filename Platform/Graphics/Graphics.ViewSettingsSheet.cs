namespace Alexander.Graphics;

// A window's settings drawn in place of its content - the same for every
// window: a service view (its Shell draws it) and the GUI's own panels (the
// GUI draws it over them). The gear that opens it sits in the window's tab
// bar. The open page shows its title, its settings (pick a choice) and the
// pages under it; a page opened under another shows the way back above its
// title: gear › speaker › equalizer (click one to go back to it).
//
// value(key): a setting's value now; pick(key, value): one was picked.
public sealed class ViewSettingsSheet(ViewSettingsPage root) {
	private const double TrailSize = 22;
	private const double TrailGap = 14;

	private const double WheelStep = 48;

	private readonly List<(Rect Bounds, Action Act)> hits = [];
	private Point? pointer;

	// Scrolling: how far the content is moved up, how tall it was at the last Draw, and how
	// much of it shows. A page taller than the window scrolls with the mouse wheel.
	private double scroll;
	private double contentHeight;
	private double viewHeight;
	private ViewSettingsPage? scrolledPage;

	public ViewSettingsPage Root { get; } = root;

	// The open pages, the top one first.
	public List<ViewSettingsPage> Path { get; private set; } = [root];

	public void Draw(IGraphics graphics, Func<string, string> value, Action<string, string> pick) {
		var theme = graphics.Theme;
		var page = Path[^1];
		hits.Clear();
		graphics.Clear(theme.Background);

		// A different page starts at the top; a taller window may no longer need the scroll.
		if (!ReferenceEquals(scrolledPage, page)) {
			scrolledPage = page;
			scroll = 0;
		}

		viewHeight = graphics.Size.Height;
		scroll = Math.Clamp(scroll, 0, Math.Max(0, contentHeight - viewHeight));

		const double x = 16;
		var inner = Math.Max(120, graphics.Size.Width - 32 - 6);
		var y = 12.0 - scroll;

		// The way back: the pages above this one, each a button.
		if (Path.Count > 1) {
			var at = x;

			for (var index = 0; index < Path.Count; index++) {
				if (index > 0) {
					ViewIcons.Chevron(graphics, new Point(at + TrailGap / 2 - 2, y + TrailSize / 2), ViewIcons.Direction.Right, theme.MutedText, 7);
					at += TrailGap;
				}

				var bounds = new Rect(at, y, TrailSize, TrailSize);
				var current = index == Path.Count - 1;
				var back = Hot(bounds) ? theme.Surface : theme.Background;
				var level = index;
				graphics.FillRect(bounds, back, 4);
				ViewIcons.Draw(graphics, Path[index].Icon, bounds.Deflate(4), current ? theme.Accent : theme.MutedText, back);
				hits.Add((bounds, () => Path = Path.Take(level + 1).ToList()));
				at += TrailSize;
			}

			y += TrailSize + 10;
		}

		graphics.DrawText(ViewText.Ellipsize(graphics, page.Title, inner, TextStyle.Heading), new Point(x, y), theme.Text, TextStyle.Heading);
		y += 34;

		foreach (var setting in page.Settings) {
			graphics.DrawText(setting.Label, new Point(x, y), theme.Text, TextStyle.Strong);
			y += 20;

			if (setting.Description is { } about) {
				graphics.DrawText(ViewText.Ellipsize(graphics, about, inner, TextStyle.Small), new Point(x, y), theme.MutedText, TextStyle.Small);
				y += 18;
			}

			var now = value(setting.Key);

			foreach (var choice in setting.Choices) {
				var height = choice.Description is null ? 24 : 40;
				var row = new Rect(x - 4, y - 2, inner + 8, height);
				var picked = choice.Value == now;

				if (Hot(row)) {
					graphics.FillRect(row, theme.Surface, 4);
				}

				var dot = new Point(x + 7, y + 9);
				graphics.DrawEllipse(new Rect(dot.X - 6, dot.Y - 6, 12, 12), picked ? theme.Accent : theme.MutedText, 1.5);

				if (picked) {
					graphics.FillEllipse(new Rect(dot.X - 3, dot.Y - 3, 6, 6), theme.Accent);
				}

				graphics.DrawText(choice.Label, new Point(x + 22, y), theme.Text);

				if (choice.Description is { } detail) {
					graphics.DrawText(ViewText.Ellipsize(graphics, detail, inner - 22, TextStyle.Small), new Point(x + 22, y + 18), theme.MutedText, TextStyle.Small);
				}

				var key = setting.Key;
				var chosen = choice.Value;
				hits.Add((row, () => pick(key, chosen)));
				y += height + 2;
			}

			y += 12;
		}

		// Pages under this one.
		foreach (var sub in page.Pages ?? []) {
			var row = new Rect(x - 4, y - 2, inner + 8, 26);
			var back = Hot(row) ? theme.Surface : theme.Background;

			if (Hot(row)) {
				graphics.FillRect(row, theme.Surface, 4);
			}

			ViewIcons.Draw(graphics, sub.Icon, new Rect(x, y + 1, 18, 18), theme.Text, back);
			graphics.DrawText(sub.Title, new Point(x + 26, y + 2), theme.Text);
			ViewIcons.Chevron(graphics, new Point(x + inner - 6, y + 11), ViewIcons.Direction.Right, theme.MutedText, 8);

			var open = sub;
			hits.Add((row, () => Path = [.. Path, open]));
			y += 30;
		}

		// How tall it all is, and a thin bar at the right edge when it doesn't fit.
		contentHeight = y + scroll + 12;

		if (contentHeight > viewHeight + 0.5) {
			var track = viewHeight - 8;
			var barHeight = Math.Max(24, track * viewHeight / contentHeight);
			var barTop = 4 + (track - barHeight) * (scroll / Math.Max(1, contentHeight - viewHeight));
			graphics.FillRect(new Rect(graphics.Size.Width - 7, barTop, 3, barHeight), theme.MutedText, 1.5);
		}
	}

	// The mouse wheel (notches, positive = up): scrolls the page; true when it moved (redraw then).
	public bool Wheel(double notches) => ScrollBy(-notches * WheelStep);

	private bool ScrollBy(double pixels) {
		var next = Math.Clamp(scroll + pixels, 0, Math.Max(0, contentHeight - viewHeight));

		if (Math.Abs(next - scroll) < 0.01) {
			return false;
		}

		scroll = next;
		return true;
	}

	// A click: true when it hit something (redraw then).
	public bool PointerDown(Point position) {
		foreach (var (bounds, act) in hits) {
			if (bounds.Contains(position)) {
				act();
				return true;
			}
		}

		return false;
	}

	// A move: true when what's under the pointer changed (redraw then).
	public bool PointerMove(Point position) {
		var before = hits.FindIndex(hit => pointer is { } at && hit.Bounds.Contains(at));
		pointer = position;
		return before != hits.FindIndex(hit => hit.Bounds.Contains(position));
	}

	public bool PointerLeave() {
		var had = pointer is not null;
		pointer = null;
		return had;
	}

	private bool Hot(Rect bounds) => pointer is { } at && bounds.Contains(at);
}
