namespace Alexander.Graphics;

[Flags]
public enum KeyModifiers {
	None = 0,
	Shift = 1,
	Control = 2,
	Alt = 4
}

public enum PointerButton {
	None,
	Left,
	Right,
	Middle
}

public sealed record PointerEvent(Point Position, PointerButton Button, KeyModifiers Modifiers);

public sealed record WheelEvent(Point Position, double Delta, KeyModifiers Modifiers);

// Key is the host's key name (e.g. "Enter", "Up", "A").
public sealed record KeyEvent(string Key, KeyModifiers Modifiers);

// What a view can ask of the window hosting it.
public interface IViewHost {
	// The owning session's current folder.
	string CurrentFolder { get; }

	// Runs a command in the owning session exactly as if typed into its
	// command window (it's echoed there, and its output appears there).
	Task RunCommandAsync(string input);
}

// What kind of thing a view is: the GUI colours its tab icon by it - blue for System (parts of
// Alexander itself), grey for Application (a module you work in: the game, a tool), purple for
// Automation (workers and AI). The same three groups as the GUI's PanelGroup; the colours are the
// GUI theme's, so a view names its group, never a colour.
public enum ViewGroup {
	Application,
	System,
	Automation
}

// A window a service offers. Icon is a code point of the Segoe MDL2 Assets font (0xE9D2 is a chart;
// 0 = none, and the GUI draws a plain chart), shown in the view's tab, coloured by Group.
public sealed record ServiceViewInfo(string Id, string Title, string Description, int Icon = 0, ViewGroup Group = ViewGroup.Application);

// Registered in DI by a service (as IServiceViewProvider) to offer its
// custom windows. Ids should be namespaced by service, e.g.
// "service.status", so they stay unique across services.
public interface IServiceViewProvider {
	IReadOnlyList<ServiceViewInfo> Views { get; }

	ServiceView CreateView(string id, IViewHost host);
}

// A service's custom window. Retained by the GUI, drawn on demand:
//   Render       - draw the whole view; called whenever it needs repainting.
//   Invalidate() - ask for a repaint (safe from any thread).
//   RefreshInterval - optional periodic repaint, for live status views.
//   On...        - input, delivered on the GUI thread.
//
// Render runs on the GUI thread, so read shared service state the same
// thread-safe way any other caller would.
//
// Settings and refresh (opt in: draw with RenderWithSettings and pass input
// to SettingsPointerDown / SettingsPointerMove first):
//   SettingsPage   - the view's settings, the same for every view of its kind
//                    (ViewSettingsStore); read one with Setting(key). The
//                    gear in the window's tab bar opens them in place of the
//                    content (ViewSettingsSheet, as every window's settings
//                    are drawn); the gear again closes them.
//   OnRefreshAsync - what the refresh button (left of the gear, in the tab bar) does, and
//                    what runs every AutoRefreshInterval (an hour): fetch the
//                    newest data; the view is redrawn after it.
public abstract class ServiceView : IDisposable {
	private readonly CancellationTokenSource lifetime = new();

	protected ServiceView(IViewHost host) {
		Host = host;
		_ = AutoRefreshAsync();
	}

	protected IViewHost Host { get; }

	public abstract string Title { get; }

	public virtual TimeSpan? RefreshInterval => null;

	public event EventHandler? Invalidated;

	public abstract void Render(IGraphics graphics);

	public virtual void OnPointerMove(PointerEvent pointer) { }
	public virtual void OnPointerDown(PointerEvent pointer) { }
	public virtual void OnPointerUp(PointerEvent pointer) { }
	public virtual void OnPointerLeave() { }
	public virtual void OnWheel(WheelEvent wheel) { }
	public virtual void OnKeyDown(KeyEvent key) { }

	public virtual void Dispose() {
		lifetime.Cancel();
	}

	protected void Invalidate() {
		Invalidated?.Invoke(this, EventArgs.Empty);
	}

	// --- refresh ---------------------------------------------------------------------

	// What refreshing does: fetch the newest data (the default only redraws).
	protected virtual Task OnRefreshAsync(CancellationToken cancellationToken) => Task.CompletedTask;

	// How often it refreshes by itself; null: never.
	protected virtual TimeSpan? AutoRefreshInterval => TimeSpan.FromHours(1);

	private int refreshing;

	public bool IsRefreshing => Volatile.Read(ref refreshing) > 0;

	// The refresh button, or the hourly one: the hook, then a redraw.
	protected async Task RefreshAsync() {
		if (Interlocked.Increment(ref refreshing) > 1) {
			Interlocked.Decrement(ref refreshing);
			return;
		}

		Invalidate();

		try {
			await OnRefreshAsync(lifetime.Token);
		}
		catch (OperationCanceledException) {
			// Closed meanwhile.
		}
		catch (Exception) {
			// The view says what it couldn't do; the button stays usable.
		}
		finally {
			Interlocked.Decrement(ref refreshing);
			Invalidate();
		}
	}

	private async Task AutoRefreshAsync() {
		try {
			while (!lifetime.IsCancellationRequested) {
				await Task.Delay(AutoRefreshInterval ?? TimeSpan.FromHours(1), lifetime.Token);

				if (AutoRefreshInterval is not null) {
					await RefreshAsync();
				}
			}
		}
		catch (OperationCanceledException) {
			// Closed.
		}
	}

	// --- settings (the gear) -------------------------------------------------------------

	// The view's settings: null for none (then there's no gear).
	protected virtual ViewSettingsPage? SettingsPage => null;

	// Which settings it shares: every view of this kind (by default its type).
	protected virtual string SettingsKey => GetType().Name;

	// While its settings are open: the sheet drawn in place of the content.
	private ViewSettingsSheet? sheet;

	public bool HasSettings => SettingsPage is not null;

	public bool SettingsOpen => sheet is not null;

	// The gear in the window's tab bar: opens or closes the settings.
	public void ToggleSettings() {
		sheet = sheet is null && SettingsPage is { } root ? new ViewSettingsSheet(root) : null;
		Invalidate();
	}

	// The refresh button in the window's tab bar.
	public void RequestRefresh() {
		_ = RefreshAsync();
	}

	// A setting's value: what's kept, else its default.
	protected string Setting(string key) {
		var setting = SettingsPage?.Find(key);
		var kept = ViewSettingsStore.Get(SettingsKey, key);
		return kept is not null && (setting is null || setting.Choices.Any(choice => choice.Value == kept)) ? kept : setting?.Default ?? "";
	}

	// The view's content (content), or its settings while they're open.
	protected void RenderWithSettings(IGraphics graphics, Action<IGraphics> content) {
		if (sheet is { } open) {
			open.Draw(graphics, Setting, (key, value) => ViewSettingsStore.Set(SettingsKey, key, value));
		} else {
			content(graphics);
		}
	}

	// Input to the settings first: true when it was theirs (all of it, while open).
	protected bool SettingsPointerDown(PointerEvent pointer) {
		if (sheet is not { } open) {
			return false;
		}

		if (pointer.Button == PointerButton.Left && open.PointerDown(pointer.Position)) {
			Invalidate();
		}

		return true;
	}

	protected bool SettingsPointerMove(PointerEvent pointer) {
		if (sheet is not { } open) {
			return false;
		}

		if (open.PointerMove(pointer.Position)) {
			Invalidate();
		}

		return true;
	}

	// The mouse wheel while the settings are open: scrolls them (true = it was theirs, all of it).
	// The Shell calls this before OnWheel, so a view needn't.
	public bool ScrollSettings(WheelEvent wheel) {
		if (sheet is not { } open) {
			return false;
		}

		if (open.Wheel(wheel.Delta)) {
			Invalidate();
		}

		return true;
	}

	protected void SettingsPointerLeave() {
		if (sheet?.PointerLeave() == true) {
			Invalidate();
		}
	}

	// Room to keep clear at the top right. The refresh and gear buttons are in
	// the window's tab bar now, so just a margin.
	protected double TopRightWidth => 8;
}
