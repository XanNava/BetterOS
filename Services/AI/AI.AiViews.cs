using Alexander.Graphics;

namespace Alexander.Services.AI;

// The AI service's windows (service views). The GUI finds them like any
// service's - View > Service views, and a command window's Views menu -
// so another AI package adds its own the same way: an IServiceViewProvider
// registered in its AddAlexander... with "ai.*" ids. Here, one usage window
// per provider: a line in Usage adds another (e.g. OpenAI).
internal sealed class AiViewProvider(AiPricing pricing, IAiClientStore clients) : IServiceViewProvider {
	private static readonly (string Id, string Title, string Provider, string ModelPrefix)[] Usage = [
		("ai.claude.usage", "Claude API usage", "claude", "claude")
	];

	public IReadOnlyList<ServiceViewInfo> Views { get; } = Usage
		.Select(view => new ServiceViewInfo(view.Id, view.Title, "What it has cost, against your AI budget, live.", 0xE9D2, ViewGroup.Automation))   // a chart, in AI's purple
		.ToList();

	public ServiceView CreateView(string id, IViewHost host) {
		foreach (var view in Usage) {
			if (view.Id == id) {
				return new AiUsageView(pricing, clients, host, view.Id, view.Title, view.Provider, view.ModelPrefix);
			}
		}

		throw new ArgumentException($"No AI view named '{id}'.", nameof(id));
	}
}

// One provider's usage: the AI budget (spent, left, today), what this
// provider's models have cost (ai-spend.json "models"), and the last two
// weeks of all AI spending. Re-read every few seconds, so it's live while
// workers run; the refresh button (bottom left) re-reads it now.
//
// Two layouts (its gear, bottom left - the same for every usage window):
//   full  - each section in turn: client, budget, spend by model, the chart;
//   chart - the chart first, everything else in one Details drop-down.
// Each section's heading folds it (▾ / ▸, drawn). The chart's height is
// dragged with the grip under it. Hovering a bar shows that day and its cost.
internal sealed class AiUsageView : ServiceView {
	private static readonly TimeSpan Poll = TimeSpan.FromSeconds(3);
	private const int ChartDays = 14;
	private const double DefaultChartHeight = 80;
	private const double MinChartHeight = 24;
	private const double MaxChartHeight = 600;

	// The total spent, under the title.
	private static readonly TextStyle TotalStyle = new(28, Bold: true);

	private const string LayoutKey = "layout";
	private const string AutoKey = "autoUpdate";
	private const string FullLayout = "full";
	private const string ChartLayout = "chart";

	private static readonly ViewSettingsPage Settings = new(
		"Usage window settings",
		ViewIcon.Gear,
		[
			new ViewSetting(LayoutKey, "Layout", FullLayout, [
				new ViewSettingChoice(FullLayout, "Everything", "Each section in turn: AI client, budget, spend by model, then the chart."),
				new ViewSettingChoice(ChartLayout, "Chart first", "The chart on top; the client, budget and spend by model in one Details drop-down under it.")
			], "How the usage window is laid out (every usage window)."),
				new ViewSetting(AutoKey, "Auto update", "off", [
					new ViewSettingChoice("off", "Off", "Spending is re-read every 3 seconds; the Claude app's usage when it is 5 minutes old."),
					new ViewSettingChoice("1", "1 sec", "Re-read the spending and the Claude app's usage every second."),
					new ViewSettingChoice("2", "2 sec", "Re-read everything every 2 seconds."),
					new ViewSettingChoice("3", "3 sec", "Re-read everything every 3 seconds."),
					new ViewSettingChoice("5", "5 sec", "Re-read everything every 5 seconds."),
					new ViewSettingChoice("15", "15 sec", "Re-read everything every 15 seconds.")
				], "How often the window updates by itself, reading the Claude app's usage from its window too (every usage window).")
		]);

	private readonly AiPricing pricing;
	private readonly IAiClientStore clients;
	private readonly string id;
	private readonly string title;
	private readonly string provider;
	private readonly string modelPrefix;
	private readonly CancellationTokenSource stop = new();

	private Snapshot? data;
	private string? problem;

	// The Claude desktop app's own usage ("59% of 5-hour limit, Resets at
	// 10:00 AM"), as the GUI last read it from the app's window: it reads it
	// after each AI request while the app is open and keeps it in
	// %AppData%\Alexander\claude-app-usage.json (the panels' ClaudeApp). Shown
	// under the chart; nothing is shown until there's a reading.
	private (string Text, double? Percent, DateTimeOffset At)? appUsage;

	private static (string Text, double? Percent, DateTimeOffset At)? ReadAppUsage() {
		return ClaudeAppUsage.Read() is { } reading ? (reading.Text, reading.Percent, reading.At) : null;
	}

	// Under the chart (the Claude window only): a bar for the percentage, the
	// app's own words, and when it was read.
	private void DrawAppUsage(IGraphics graphics, double x, double inner, ref double y) {
		if (appUsage is not { } app || !string.Equals(provider, "claude", StringComparison.OrdinalIgnoreCase)) {
			return;
		}

		var theme = graphics.Theme;
		graphics.DrawText("Claude app usage", new Point(x, y), theme.Text, TextStyle.Strong);
		y += 22;

		if (app.Percent is { } percent) {
			var fraction = Math.Clamp(percent / 100, 0, 1);
			var bar = new Rect(x, y, inner, 12);
			graphics.FillRect(bar, theme.Surface, 4);

			if (fraction > 0) {
				graphics.FillRect(new Rect(x, y, Math.Max(6, inner * fraction), 12), fraction >= 0.9 ? theme.Danger : theme.Accent, 4);
			}

			graphics.DrawRect(bar, theme.Border, 1, 4);
			y += 18;
		}

		graphics.DrawText(ViewText.Ellipsize(graphics, app.Text, inner, TextStyle.Body), new Point(x, y), theme.Text, TextStyle.Body);
		y += 18;

		var local = app.At.LocalDateTime;
		var read = app.At == DateTimeOffset.MinValue ? "Read from the Claude app's window"
			: local.Date == DateTime.Today ? $"Read from the Claude app's window at {local:HH:mm}"
			: $"Read from the Claude app's window on {local:yyyy-MM-dd HH:mm}";

		graphics.DrawText(ViewText.Ellipsize(graphics, read + " - after each AI request while it's open", inner, TextStyle.Small), new Point(x, y), theme.MutedText, TextStyle.Small);
		y += 26;
	}

	// --- printing --------------------------------------------------------------------

	// The Print button (top right): where the last render put it, whether the
	// pointer is on it, and what printing last said (shown beside it a while).
	private Rect? printButton;
	private bool printHot;
	private (string Text, bool Failed, DateTime Until)? printNote;

	// Alexander's windows are kept out of screen captures (the GUI's
	// CaptureGuard), so this is how the usage gets onto paper or into a PDF:
	// the same figures as a plain page (light, whatever the theme), opened in
	// the default browser with its print dialog up. The page is a file in
	// %TEMP%\Alexander\print (the last day's are kept); nothing is sent anywhere.
	private void Print() {
		if (data is not { } snapshot) {
			return;
		}

		var page = PrintPage(snapshot);
		printNote = ("Opening it to print…", false, DateTime.Now.AddSeconds(8));
		Invalidate();

		_ = Task.Run(() => {
			try {
				var folder = Path.Combine(Path.GetTempPath(), "Alexander", "print");
				Directory.CreateDirectory(folder);

				foreach (var old in Directory.EnumerateFiles(folder, "*.html")) {
					if (File.GetLastWriteTime(old) < DateTime.Now.AddDays(-1)) {
						File.Delete(old);
					}
				}

				var path = Path.Combine(folder, $"{id.Replace('.', '-')}-{DateTime.Now:yyyyMMdd-HHmmss}.html");
				File.WriteAllText(path, page, new System.Text.UTF8Encoding(true));

				if (OperatingSystem.IsWindows()) {
					System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(path) { UseShellExecute = true })?.Dispose();
				} else {
					var start = new System.Diagnostics.ProcessStartInfo(OperatingSystem.IsMacOS() ? "open" : "xdg-open") { UseShellExecute = false };
					start.ArgumentList.Add(path);
					System.Diagnostics.Process.Start(start)?.Dispose();
				}

				printNote = ("Opened in your browser to print", false, DateTime.Now.AddSeconds(8));
			}
			catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException
				or System.ComponentModel.Win32Exception or PlatformNotSupportedException) {

				printNote = ($"Couldn't print: {exception.Message}", true, DateTime.Now.AddSeconds(15));
			}

			Invalidate();
		});
	}

	// The page that's printed: what the window shows, every section open.
	private string PrintPage(Snapshot snapshot) {
		static string E(string? text) => System.Net.WebUtility.HtmlEncode(text ?? "");
		static string N(double value) => value.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture);

		var invariant = System.Globalization.CultureInfo.InvariantCulture;
		var budget = snapshot.Budget;
		var page = new System.Text.StringBuilder();

		page.Append("<!doctype html><html><head><meta charset=\"utf-8\"><title>").Append(E(title)).Append(" - ").Append(DateTime.Now.ToString("yyyy-MM-dd HH:mm", invariant)).Append("</title>");
		page.Append("<style>")
			.Append("body{font:13px/1.45 'Segoe UI',system-ui,sans-serif;color:#111;background:#fff;margin:32px auto;max-width:720px;padding:0 16px}")
			.Append("h1{font-size:20px;margin:0}h2{font-size:14px;margin:22px 0 6px;border-bottom:1px solid #bbb;padding-bottom:3px}")
			.Append(".muted{color:#555}.big{font-size:28px;font-weight:700}p{margin:4px 0}")
			.Append("table{border-collapse:collapse;width:100%}td,th{padding:3px 0;text-align:left;border-bottom:1px solid #e4e4e4;font-weight:normal}")
			.Append("th{color:#555}.n{text-align:right;font-variant-numeric:tabular-nums}tr.total td{font-weight:600;border-top:1px solid #888}")
			.Append(".bar{height:12px;border:1px solid #888;border-radius:4px;overflow:hidden;margin:6px 0}.bar i{display:block;height:100%;background:#444}")
			.Append("svg{width:100%;height:auto;display:block}@media print{body{margin:0;max-width:none;padding:0}}")
			.Append("</style></head><body>");

		page.Append("<h1>").Append(E(title)).Append("</h1>");
		page.Append("<p class=\"muted\">Printed from Alexander on ").Append(E(DateTime.Now.ToString("ddd yyyy-MM-dd HH:mm", invariant))).Append("</p>");

		void Bar(double fraction) {
			page.Append("<div class=\"bar\"><i style=\"width:").Append(N(Math.Clamp(fraction, 0, 1) * 100)).Append("%\"></i></div>");
		}

		// --- the total and the budget
		page.Append("<h2>Budget</h2><p><span class=\"big\">").Append(E(AiPricing.Money(budget.Spent))).Append("</span> ");

		if (budget.Max is { } max) {
			var fraction = budget.Fraction ?? 0;
			page.Append("of ").Append(E(AiPricing.Money(max))).Append(" used (").Append(E(fraction.ToString("P0", invariant))).Append(") - ")
				.Append(E(AiPricing.Money(budget.Remaining))).Append(" left").Append(budget.Exhausted ? " - used up: AI requests are refused" : "").Append("</p>");
			Bar(fraction);
		} else {
			page.Append("used since ").Append(E(budget.Since)).Append(" - no budget set</p>");
		}

		page.Append("<p>Today: ").Append(E(AiPricing.Money(budget.Today)));

		if (budget.MaxPerDay is { } perDay) {
			page.Append(" of ").Append(E(AiPricing.Money(perDay))).Append(" a day");
		}

		page.Append(" - counted since ").Append(E(budget.Since)).Append("</p>");

		// --- which client
		page.Append("<h2>AI client</h2><p>").Append(snapshot.Client is null
			? "No AI client set up yet."
			: E($"Default AI client: {snapshot.Client} - {snapshot.ClientModel} ({snapshot.ClientProvider})")).Append("</p>");

		// --- this provider's models
		var mine = snapshot.Models
			.Where(pair => pair.Key.StartsWith(modelPrefix, StringComparison.OrdinalIgnoreCase))
			.OrderByDescending(pair => pair.Value)
			.ToList();
		var mineTotal = mine.Sum(pair => pair.Value);
		var others = snapshot.Models.Values.Sum() - mineTotal;
		var earlier = budget.Spent - snapshot.Models.Values.Sum();

		page.Append("<h2>").Append(E($"{Name} spend by model{(snapshot.ModelsSince is { } since ? $" (since {since})" : "")}")).Append("</h2>");

		if (mine.Count == 0) {
			page.Append("<p class=\"muted\">Nothing yet.</p>");
		} else {
			page.Append("<table><tr><th>Model</th><th class=\"n\">Cost</th></tr>");

			foreach (var (model, cost) in mine) {
				page.Append("<tr><td>").Append(E(model)).Append("</td><td class=\"n\">").Append(E(AiPricing.Money(cost))).Append("</td></tr>");
			}

			page.Append("<tr class=\"total\"><td>").Append(E($"{Name} total")).Append("</td><td class=\"n\">").Append(E(AiPricing.Money(mineTotal))).Append("</td></tr></table>");
		}

		if (others > 0.005m) {
			page.Append("<p class=\"muted\">Other providers' models: ").Append(E(AiPricing.Money(others))).Append("</p>");
		}

		if (earlier > 0.005m) {
			page.Append("<p class=\"muted\">Before costs were counted per model: ").Append(E(AiPricing.Money(earlier))).Append(" (all providers, in the budget's total).</p>");
		}

		// --- the chart, as it's showing (daily or one day's hours), then its figures
		var slots = hourly ? 24 : ChartDays;
		var times = hourly
			? Enumerable.Range(0, 24).Select(hour => hourDay.Date.AddHours(hour)).ToList()
			: Enumerable.Range(0, ChartDays).Select(offset => DateTime.Today.AddDays(offset - ChartDays + 1)).ToList();
		var values = times.Select(when => hourly
			? snapshot.Hours.GetValueOrDefault(when.ToString("yyyy-MM-dd HH", invariant))
			: snapshot.Days.GetValueOrDefault(when.ToString("yyyy-MM-dd", invariant))).ToList();
		var top = Math.Max(0.01m, values.Max());

		page.Append("<h2>").Append(E(hourly ? $"AI spend on {hourDay.ToString("ddd yyyy-MM-dd", invariant)}, by hour" : $"All AI spend, last {ChartDays} days")).Append("</h2>");

		const double chartWidth = 700;
		const double chartTall = 150;
		var slot = chartWidth / slots;

		page.Append("<svg viewBox=\"0 0 ").Append(N(chartWidth)).Append(' ').Append(N(chartTall + 20)).Append("\" xmlns=\"http://www.w3.org/2000/svg\">");

		for (var index = 0; index < slots; index++) {
			var height = (double)(values[index] / top) * chartTall;

			if (values[index] > 0) {
				page.Append("<rect x=\"").Append(N(index * slot + 2)).Append("\" y=\"").Append(N(chartTall - Math.Max(1, height)))
					.Append("\" width=\"").Append(N(Math.Max(2, slot - 4))).Append("\" height=\"").Append(N(Math.Max(1, height))).Append("\" fill=\"#444\"/>");
			}

			page.Append("<text x=\"").Append(N(index * slot + slot / 2)).Append("\" y=\"").Append(N(chartTall + 14))
				.Append("\" font-size=\"10\" text-anchor=\"middle\" fill=\"#555\">").Append(hourly ? times[index].Hour : times[index].Day).Append("</text>");
		}

		page.Append("<line x1=\"0\" y1=\"").Append(N(chartTall)).Append("\" x2=\"").Append(N(chartWidth)).Append("\" y2=\"").Append(N(chartTall)).Append("\" stroke=\"#888\"/></svg>");

		page.Append("<table><tr><th>").Append(hourly ? "Hour" : "Day").Append("</th><th class=\"n\">Cost</th></tr>");

		for (var index = 0; index < slots; index++) {
			if (hourly && values[index] <= 0) {
				continue;
			}

			page.Append("<tr><td>").Append(E(hourly ? $"{times[index]:HH}:00" : times[index].ToString("ddd yyyy-MM-dd", invariant)))
				.Append("</td><td class=\"n\">").Append(E(AiPricing.Money(values[index]))).Append("</td></tr>");
		}

		page.Append("<tr class=\"total\"><td>Total</td><td class=\"n\">").Append(E(AiPricing.Money(values.Sum()))).Append("</td></tr></table>");

		// --- the Claude app's own usage
		if (appUsage is { } app && string.Equals(provider, "claude", StringComparison.OrdinalIgnoreCase)) {
			page.Append("<h2>Claude app usage</h2>");

			if (app.Percent is { } percent) {
				Bar(percent / 100);
			}

			page.Append("<p>").Append(E(app.Text)).Append("</p>");

			if (app.At != DateTimeOffset.MinValue) {
				page.Append("<p class=\"muted\">Read from the Claude app's window on ").Append(E(app.At.LocalDateTime.ToString("yyyy-MM-dd HH:mm", invariant))).Append("</p>");
			}
		}

		// The print dialog, once it's drawn.
		page.Append("<script>addEventListener('load',function(){setTimeout(function(){print()},200)})</script></body></html>");
		return page.ToString();
	}

	// Interaction: folded sections (Details starts folded); where the last
	// render put the section headings, the bars and the chart's grip (for
	// hit-testing); the chart's height; the pointer (for the hover tip); a
	// grip drag in progress.
	private readonly HashSet<string> folded = new(StringComparer.Ordinal) { "details" };
	private readonly List<(Rect Bounds, string Section)> headings = [];
	private readonly List<(Rect Bounds, DateTime Day, decimal Value)> bars = [];
	private Rect? chartGrip;
	private double chartHeight = DefaultChartHeight;
	private Point? pointer;
	private int hovered = -1;
	private double? resizeFromY;
	private double resizeFromHeight;

	// The chart: the last 14 days, or one day by the hour (HourDay).
	private bool hourly;
	private DateTime hourDay = DateTime.Today;
	private bool scaleMenuOpen;
	private Rect? scaleButton;
	private readonly List<(Rect Bounds, bool Hourly)> scaleItems = [];

	private sealed record Snapshot(
		AiPricing.Budget Budget,
		Dictionary<string, decimal> Days,
		Dictionary<string, decimal> Hours,
		string? HoursSince,
		Dictionary<string, decimal> Models,
		string? ModelsSince,
		string? Client,
		string? ClientModel,
		string? ClientProvider);

	public AiUsageView(AiPricing pricing, IAiClientStore clients, IViewHost host, string id, string title, string provider, string modelPrefix) : base(host) {
		this.pricing = pricing;
		this.clients = clients;
		this.id = id;
		this.title = title;
		this.provider = provider;
		this.modelPrefix = modelPrefix;
		_ = PollAsync();
	}

	public override string Title => title;

	protected override ViewSettingsPage SettingsPage => Settings;

	protected override string SettingsKey => id;

	private string Name => title.EndsWith(" usage", StringComparison.Ordinal) ? title[..^" usage".Length] : title;

	private async Task PollAsync() {
		while (!stop.IsCancellationRequested) {
			try {
				await ReadAsync(stop.Token);
			}
			catch (OperationCanceledException) {
				return;
			}

			// The Claude app's usage only changed in the file when the GUI made
			// an AI request: without this it stood still for hours. Read from
			// the app's window again once the reading is 5 minutes old - or as
			// often as the Auto update setting says.
			var every = int.TryParse(Setting(AutoKey), out var seconds) && seconds > 0 ? TimeSpan.FromSeconds(seconds) : (TimeSpan?)null;

			if (string.Equals(provider, "claude", StringComparison.OrdinalIgnoreCase)) {
				ClaudeAppUsage.RefreshIfOlderThan(every ?? TimeSpan.FromMinutes(5));
			}

			Invalidate();

			try {
				await Task.Delay(every ?? Poll, stop.Token);
			}
			catch (OperationCanceledException) {
				return;
			}
		}
	}

	// The refresh button (and every hour): read the newest spending now.
	protected override async Task OnRefreshAsync(CancellationToken cancellationToken) {
		using var both = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, stop.Token);

		// The refresh button reads the Claude app's usage from its window now.
		if (string.Equals(provider, "claude", StringComparison.OrdinalIgnoreCase)) {
			await ClaudeAppUsage.RefreshAsync(both.Token);
		}

		await ReadAsync(both.Token);
	}

	// The budget, the spending ledger and the default client, read afresh.
	private async Task ReadAsync(CancellationToken cancellationToken) {
		appUsage = ReadAppUsage();

		try {
			var budget = await pricing.BudgetAsync(cancellationToken);
			var ledger = await pricing.LedgerAsync(cancellationToken);
			AiClientProfile? profile = null;

			try {
				profile = await clients.ResolveAsync(null, cancellationToken);
			}
			catch (Exception exception) when (exception is not OperationCanceledException) {
				// No client set up: said in the window.
			}

			data = new Snapshot(
				budget,
				new Dictionary<string, decimal>(ledger.Days),
				new Dictionary<string, decimal>(ledger.Hours ?? []),
				ledger.HoursSince,
				new Dictionary<string, decimal>(ledger.Models ?? [], StringComparer.OrdinalIgnoreCase),
				ledger.ModelsSince,
				profile?.Id,
				profile?.Model,
				profile?.Provider);

			problem = null;
		}
		catch (OperationCanceledException) {
			throw;
		}
		catch (Exception exception) {
			problem = $"Couldn't read the AI spending: {exception.Message}";
		}
	}

	public override void Dispose() {
		stop.Cancel();
		stop.Dispose();
		base.Dispose();
	}

	// --- input ---------------------------------------------------------------------

	public override void OnPointerDown(PointerEvent pointer) {
		if (SettingsPointerDown(pointer) || pointer.Button != PointerButton.Left) {
			return;
		}

		// The Daily / Hourly menu: pick one; anywhere else closes it.
		if (scaleMenuOpen) {
			scaleMenuOpen = false;

			foreach (var (bounds, pick) in scaleItems) {
				if (bounds.Contains(pointer.Position)) {
					hourly = pick;
				}
			}

			Invalidate();
			return;
		}

		if (scaleButton is { } button && button.Contains(pointer.Position)) {
			scaleMenuOpen = true;
			Invalidate();
			return;
		}

		if (printButton is { } print && print.Contains(pointer.Position)) {
			Print();
			return;
		}

		// A day's bar (daily): that day, by the hour.
		if (!hourly && bars.FindIndex(bar => bar.Bounds.Contains(pointer.Position)) is var day and >= 0) {
			hourly = true;
			hourDay = bars[day].Day.Date;
			hovered = -1;
			Invalidate();
			return;
		}

		// The grip under the chart: drag up / down for a shorter / taller chart.
		if (chartGrip is { } grip && grip.Contains(pointer.Position)) {
			resizeFromY = pointer.Position.Y;
			resizeFromHeight = chartHeight;
			return;
		}

		// A section's heading: fold / unfold it.
		foreach (var (bounds, section) in headings) {
			if (bounds.Contains(pointer.Position)) {
				if (!folded.Remove(section)) {
					folded.Add(section);
				}

				Invalidate();
				return;
			}
		}
	}

	public override void OnPointerMove(PointerEvent pointer) {
		if (SettingsPointerMove(pointer)) {
			return;
		}

		this.pointer = pointer.Position;

		if ((printButton is { } print && print.Contains(pointer.Position)) != printHot) {
			printHot = !printHot;
			Invalidate();
		}

		if (resizeFromY is { } from) {
			chartHeight = Math.Clamp(resizeFromHeight + (pointer.Position.Y - from), MinChartHeight, MaxChartHeight);
			Invalidate();
			return;
		}

		// Over a bar (or just off one): the tip follows the pointer.
		var over = bars.FindIndex(bar => bar.Bounds.Contains(pointer.Position));

		if (over >= 0 || over != hovered) {
			hovered = over;
			Invalidate();
		}
	}

	public override void OnPointerUp(PointerEvent pointer) {
		resizeFromY = null;
	}

	public override void OnPointerLeave() {
		SettingsPointerLeave();
		pointer = null;
		resizeFromY = null;

		if (hovered >= 0 || printHot) {
			hovered = -1;
			printHot = false;
			Invalidate();
		}
	}

	// --- drawing ---------------------------------------------------------------------

	public override void Render(IGraphics graphics) {
		RenderWithSettings(graphics, Draw);
	}

	private void Draw(IGraphics graphics) {
		var theme = graphics.Theme;
		graphics.Clear(theme.Background);
		headings.Clear();
		bars.Clear();
		chartGrip = null;
		scaleButton = null;
		scaleItems.Clear();

		const double x = 16;
		var inner = Math.Max(120, graphics.Size.Width - 32);
		var y = 12.0;

		// Print, right of the title (once there's something to print), with what
		// printing last said left of it for a few seconds.
		printButton = null;
		var titleRoom = graphics.Size.Width - x - TopRightWidth - 8;

		if (data is not null) {
			const string printLabel = "Print";
			var printWidth = graphics.MeasureText(printLabel, TextStyle.Small).Width + 20;
			var button = new Rect(Math.Max(x, graphics.Size.Width - TopRightWidth - 8 - printWidth), y + 1, printWidth, 20);

			graphics.FillRect(button, printHot ? theme.Surface : theme.Background, 4);
			graphics.DrawRect(button, theme.Border, 1, 4);
			graphics.DrawText(printLabel, new Point(button.X + 10, button.Y + 3), theme.Text, TextStyle.Small);
			printButton = button;
			titleRoom = button.X - x - 10;

			if (printNote is { } note && note.Until > DateTime.Now) {
				var noteWidth = graphics.MeasureText(note.Text, TextStyle.Small).Width;
				var noteX = button.X - noteWidth - 10;
				var titleWidth = graphics.MeasureText(title, TextStyle.Heading).Width;

				// Only where it doesn't run into the title.
				if (noteX > x + titleWidth + 12) {
					graphics.DrawText(note.Text, new Point(noteX, button.Y + 3), note.Failed ? theme.Danger : theme.MutedText, TextStyle.Small);
				} else if (note.Failed) {
					titleRoom = 0;
					graphics.DrawText(ViewText.Ellipsize(graphics, note.Text, Math.Max(40, button.X - x - 10), TextStyle.Small), new Point(x, button.Y + 3), theme.Danger, TextStyle.Small);
				}
			}
		}

		if (titleRoom > 0) {
			graphics.DrawText(ViewText.Ellipsize(graphics, title, Math.Max(40, titleRoom), TextStyle.Heading), new Point(x, y), theme.Text, TextStyle.Heading);
		}

		y += 28;

		if (data is not { } snapshot) {
			graphics.DrawText(problem ?? "Loading…", new Point(x, y), problem is null ? theme.MutedText : theme.Danger);
			return;
		}

		// The total, large: what's been spent (of the budget, when there is one).
		{
			var spent = snapshot.Budget;
			var big = AiPricing.Money(spent.Spent);
			var bigSize = graphics.MeasureText(big, TotalStyle);
			graphics.DrawText(big, new Point(x, y), spent.Exhausted ? theme.Danger : theme.Text, TotalStyle);

			var beside = spent.Max is { } cap
				? $"of {AiPricing.Money(cap)} · {AiPricing.Money(spent.Remaining)} left"
				: $"spent since {spent.Since}";
			var today = $"today {AiPricing.Money(spent.Today)}";
			var besideX = x + bigSize.Width + 10;
			var room = Math.Max(40, inner - bigSize.Width - 10);

			graphics.DrawText(ViewText.Ellipsize(graphics, beside, room, TextStyle.Body), new Point(besideX, y + 2), theme.MutedText, TextStyle.Body);
			graphics.DrawText(ViewText.Ellipsize(graphics, today, room, TextStyle.Small), new Point(besideX, y + 19), theme.MutedText, TextStyle.Small);
			y += Math.Max(bigSize.Height, 34) + 12;
		}

		void Line(string text, Color color, TextStyle? style = null, double after = 18) {
			graphics.DrawText(ViewText.Ellipsize(graphics, text, inner, style), new Point(x, y), color, style);
			y += after;
		}

		// A section's heading: a drawn ▾ (open) / ▸ (folded), clickable across
		// the width. True when it's open (draw its contents).
		bool Section(string key, string text, double after = 22) {
			var open = !folded.Contains(key);
			var bounds = new Rect(x - 4, y - 2, inner + 8, 20);
			headings.Add((bounds, key));

			if (pointer is { } at && bounds.Contains(at)) {
				graphics.FillRect(bounds, theme.Surface, 3);
			}

			ViewIcons.Chevron(graphics, new Point(x + 5, y + 8), open ? ViewIcons.Direction.Down : ViewIcons.Direction.Right, theme.MutedText, 8);
			graphics.DrawText(ViewText.Ellipsize(graphics, text, inner - 16, TextStyle.Strong), new Point(x + 16, y), theme.Text, TextStyle.Strong);
			y += open ? after : 24;
			return open;
		}

		var budget = snapshot.Budget;
		var mine = snapshot.Models
			.Where(pair => pair.Key.StartsWith(modelPrefix, StringComparison.OrdinalIgnoreCase))
			.OrderByDescending(pair => pair.Value)
			.ToList();

		var mineTotal = mine.Sum(pair => pair.Value);
		var allModels = snapshot.Models.Values.Sum();
		var modelsTitle = $"{Name} spend by model{(snapshot.ModelsSince is { } since ? $" (since {since})" : "")}";

		// --- which client the AI steps use
		void Client() {
			Line(snapshot.Client is null
					? "No AI client set up yet (/ai set in a command window)."
					: $"Default AI client: {snapshot.Client} · {snapshot.ClientModel}" +
					  (string.Equals(snapshot.ClientProvider, provider, StringComparison.OrdinalIgnoreCase) ? "" : $" ({snapshot.ClientProvider}, not {Name})"),
				theme.MutedText, TextStyle.Small, 26);
		}

		// --- the budget
		void Budget() {
			if (budget.Max is { } max) {
				var fraction = budget.Fraction ?? 0;
				var bar = new Rect(x, y, inner, 18);
				graphics.FillRect(bar, theme.Surface, 4);

				if (fraction > 0) {
					graphics.FillRect(new Rect(x, y, Math.Max(6, inner * fraction), 18), fraction >= 0.9 ? theme.Danger : theme.Accent, 4);
				}

				graphics.DrawRect(bar, theme.Border, 1, 4);
				y += 24;

				Line($"{AiPricing.Money(budget.Spent)} of {AiPricing.Money(max)} used ({fraction:P0}) · {AiPricing.Money(budget.Remaining)} left" +
					(budget.Exhausted ? " - used up: AI requests are refused" : ""),
					budget.Exhausted ? theme.Danger : theme.Text, TextStyle.Body, 20);
			} else {
				Line($"{AiPricing.Money(budget.Spent)} used since {budget.Since} · no budget set", theme.Text, TextStyle.Body, 18);
				Line("Set one in a command window: /ai budget --set 20 (dollars).", theme.MutedText, TextStyle.Small, 20);
			}

			Line($"Today: {AiPricing.Money(budget.Today)}{(budget.MaxPerDay is { } day ? $" of {AiPricing.Money(day)} a day" : "")} · counted since {budget.Since}",
				theme.MutedText, TextStyle.Small, 28);
		}

		// --- this provider's models
		void Models() {
			if (mine.Count == 0) {
				Line("Nothing yet - each request's cost is added here from now on.", theme.MutedText, TextStyle.Small, 20);
			} else {
				foreach (var (model, cost) in mine) {
					var money = AiPricing.Money(cost);
					var width = graphics.MeasureText(money).Width;
					graphics.DrawText(ViewText.Ellipsize(graphics, model, inner - width - 12), new Point(x, y), theme.Text);
					graphics.DrawText(money, new Point(x + inner - width, y), theme.Text);
					y += 20;
				}

				graphics.DrawLine(new Point(x, y), new Point(x + inner, y), theme.Border);
				y += 4;
				var total = AiPricing.Money(mineTotal);
				var totalWidth = graphics.MeasureText(total, TextStyle.Strong).Width;
				graphics.DrawText($"{Name} total", new Point(x, y), theme.Text, TextStyle.Strong);
				graphics.DrawText(total, new Point(x + inner - totalWidth, y), theme.Text, TextStyle.Strong);
				y += 22;
			}

			var others = allModels - mineTotal;
			var earlier = budget.Spent - allModels;

			if (others > 0.005m) {
				Line($"Other providers' models: {AiPricing.Money(others)}", theme.MutedText, TextStyle.Small);
			}

			if (earlier > 0.005m) {
				Line($"Before costs were counted per model: {AiPricing.Money(earlier)} (all providers, in the budget's total).", theme.MutedText, TextStyle.Small);
			}

			y += 10;
		}

		if (Setting(LayoutKey) == ChartLayout) {
			// The chart first; everything else in one drop-down under it.
			if (ChartSection()) {
				Chart();
			}

			DrawAppUsage(graphics, x, inner, ref y);

			if (Section("details", "Details")) {
				Line("AI client", theme.Text, TextStyle.Strong, 20);
				Client();
				Line("Budget", theme.Text, TextStyle.Strong, 20);
				Budget();
				Line(modelsTitle, theme.Text, TextStyle.Strong, 22);
				Models();
			}
		} else {
			if (Section("client", "AI client")) {
				Client();
			}

			if (Section("budget", "Budget")) {
				Budget();
			}

			if (Section("models", modelsTitle)) {
				Models();
			}

			if (ChartSection()) {
				Chart();
			}

			DrawAppUsage(graphics, x, inner, ref y);
		}

		// The Daily / Hourly menu, over everything (drawn last).
		if (scaleMenuOpen && scaleButton is { } anchor) {
			var items = new[] { (Label: $"Daily - last {ChartDays} days", Hourly: false), (Label: $"Hourly - {hourDay:ddd yyyy-MM-dd}", Hourly: true) };
			var width = Math.Max(anchor.Width, items.Max(item => graphics.MeasureText(item.Label).Width) + 28);
			var menu = new Rect(anchor.X, anchor.Bottom + 2, width, items.Length * 24 + 6);
			graphics.FillRect(menu, theme.Surface, 4);
			graphics.DrawRect(menu, theme.Border, 1, 4);

			for (var index = 0; index < items.Length; index++) {
				var row = new Rect(menu.X + 3, menu.Y + 3 + index * 24, menu.Width - 6, 24);

				if (pointer is { } at && row.Contains(at)) {
					graphics.FillRect(row, theme.Background, 3);
				}

				if (items[index].Hourly == hourly) {
					graphics.FillEllipse(new Rect(row.X + 6, row.Y + 9, 6, 6), theme.Accent);
				}

				graphics.DrawText(items[index].Label, new Point(row.X + 18, row.Y + 3), theme.Text);
				scaleItems.Add((row, items[index].Hourly));
			}
		}

		// The chart's heading, with the Daily / Hourly drop-down right of its text.
		bool ChartSection() {
			var heading = hourly ? $"AI spend on {hourDay:ddd yyyy-MM-dd}, by hour" : $"All AI spend, last {ChartDays} days";
			var top = y;
			var open = Section("chart", heading);
			var label = hourly ? "Hourly" : "Daily";
			var textWidth = graphics.MeasureText(heading, TextStyle.Strong).Width;
			var buttonWidth = graphics.MeasureText(label, TextStyle.Small).Width + 26;
			var button = new Rect(Math.Min(x + 16 + textWidth + 10, x + inner - buttonWidth), top - 1, buttonWidth, 18);
			var hot = scaleMenuOpen || (pointer is { } at && button.Contains(at));

			graphics.FillRect(button, hot ? theme.Surface : theme.Background, 4);
			graphics.DrawRect(button, theme.Border, 1, 4);
			graphics.DrawText(label, new Point(button.X + 8, button.Y + 2), theme.Text, TextStyle.Small);
			ViewIcons.Chevron(graphics, new Point(button.Right - 9, button.Y + 9), ViewIcons.Direction.Down, theme.MutedText, 7);
			scaleButton = button;
			return open;
		}

		// --- the last two weeks, all AI spending
		void Chart() {
			// Daily: the last 14 days. Hourly: hourDay's 24 hours.
			var slots = hourly ? 24 : ChartDays;
			var days = hourly
				? Enumerable.Range(0, 24).Select(hour => hourDay.Date.AddHours(hour)).ToList()
				: Enumerable.Range(0, ChartDays).Select(offset => DateTime.Today.AddDays(offset - ChartDays + 1)).ToList();
			var values = days.Select(when => hourly
				? snapshot.Hours.GetValueOrDefault(when.ToString("yyyy-MM-dd HH", System.Globalization.CultureInfo.InvariantCulture))
				: snapshot.Days.GetValueOrDefault(when.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture))).ToList();
			var top = Math.Max(0.01m, values.Max());
			var slot = inner / slots;
			var nowSlot = hourly ? (hourDay.Date == DateTime.Today ? DateTime.Now.Hour : -1) : ChartDays - 1;

			// Hours before hourly spending was recorded aren't known.
			if (hourly && (snapshot.HoursSince is not { } since
				|| string.CompareOrdinal(hourDay.ToString("yyyy-MM-dd HH", System.Globalization.CultureInfo.InvariantCulture)[..10], since[..Math.Min(10, since.Length)]) < 0)) {
				var dayTotal = snapshot.Days.GetValueOrDefault(hourDay.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture));
				Line($"{AiPricing.Money(dayTotal)} that day. Spending by the hour is recorded from {(snapshot.HoursSince is { } from ? from + ":00" : "the next AI request")} on.", theme.MutedText, TextStyle.Small, 20);
			}

			graphics.DrawText(AiPricing.Money(values.Max()), new Point(x, y - 2), theme.MutedText, TextStyle.Small);
			var chartTop = y + 12;
			var baseline = chartTop + chartHeight;

			for (var index = 0; index < slots; index++) {
				var height = (double)(values[index] / top) * chartHeight;
				var isToday = index == nowSlot;
				var column = new Rect(x + index * slot, chartTop, slot, chartHeight + 16);

				// The whole column (bar or not) answers the hover.
				bars.Add((column, days[index], values[index]));

				if (index == hovered) {
					graphics.FillRect(new Rect(column.X + 1, chartTop, Math.Max(2, slot - 2), chartHeight), theme.Surface, 2);
				}

				if (values[index] > 0) {
					graphics.FillRect(new Rect(x + index * slot + 2, baseline - Math.Max(2, height), Math.Max(2, slot - 4), Math.Max(2, height)),
						isToday || index == hovered ? theme.Accent : theme.Accent.WithAlpha(150), 2);
				}

				// Hours: every third labelled (or each, when there's room).
				if (slot >= 16 && (!hourly || slot >= 26 || index % 3 == 0)) {
					var label = (hourly ? days[index].Hour : days[index].Day).ToString(System.Globalization.CultureInfo.InvariantCulture);
					var labelWidth = graphics.MeasureText(label, TextStyle.Small).Width;
					graphics.DrawText(label, new Point(x + index * slot + (slot - labelWidth) / 2, baseline + 3), isToday || index == hovered ? theme.Text : theme.MutedText, TextStyle.Small);
				}
			}

			graphics.DrawLine(new Point(x, baseline), new Point(x + inner, baseline), theme.Border);

			// The grip: drag it for a shorter / taller chart.
			var gripBounds = new Rect(x, baseline + 20, inner, 10);
			chartGrip = gripBounds;
			var gripHot = resizeFromY is not null || (pointer is { } near && gripBounds.Contains(near));
			graphics.FillRect(new Rect(x + inner / 2 - 24, gripBounds.Y + 3, 48, 3), gripHot ? theme.Accent : theme.Border, 2);
			y = gripBounds.Bottom + 12;

			// The hover tip: that day and what it cost.
			if (hovered >= 0 && hovered < bars.Count && pointer is { } at && resizeFromY is null) {
				var (_, day, value) = bars[hovered];
				var tip = hourly
					? $"{day:ddd yyyy-MM-dd HH}:00-{day.AddHours(1):HH}:00{(hovered == nowSlot ? " (this hour)" : "")}: {AiPricing.Money(value)}"
					: $"{day:ddd yyyy-MM-dd}{(hovered == nowSlot ? " (today)" : "")}: {AiPricing.Money(value)} - click for its hours";
				var size = graphics.MeasureText(tip, TextStyle.Small);
				var box = new Rect(
					Math.Clamp(at.X + 12, 2, Math.Max(2, graphics.Size.Width - size.Width - 14)),
					Math.Max(2, at.Y - size.Height - 14),
					size.Width + 12,
					size.Height + 8);

				graphics.FillRect(box, theme.Surface, 4);
				graphics.DrawRect(box, theme.Border, 1, 4);
				graphics.DrawText(tip, new Point(box.X + 6, box.Y + 4), theme.Text, TextStyle.Small);
			}
		}
	}
}
