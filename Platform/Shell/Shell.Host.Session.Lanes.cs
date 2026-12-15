using System.Text;
using System.Threading.Channels;

using Alexander.Contracts;
using Alexander.Graphics;
using Alexander.Hosting;
using Alexander.Services.Contracts;

namespace Alexander.Shell;

internal sealed partial class HostSession
{
	// --- command lane -----------------------------------------------

	private async Task CommandLaneAsync() {
		await foreach (var work in commands.Reader.ReadAllAsync()) {
			try {
				await RunCommandAsync(work);
				work.Done?.TrySetResult();
			}
			catch (Exception exception) {
				work.Done?.TrySetException(exception);
			}
		}
	}

	private async Task RunCommandAsync(Work work) {
		if (work.Message.Type == AutoRebuild) {
			Interlocked.Exchange(ref autoRebuildQueued, 0);

			if (restartNeededFor is null) {
				Send(new HostMessage { Type = HostMessageTypes.Output, Text = $"{autoRebuildFile ?? "Core's sources"} changed - rebuilding and reloading Core…" });
				await RebuildAsync();
				SendState();
			}

			return;
		}

		var text = work.Message.Text ?? "";

		if (work.Echo) {
			// An --api-key value is never shown back (SecretFlags).
			Send(new HostMessage { Type = HostMessageTypes.Echo, Text = SecretFlags.Redact(text) });
		}

		if (host?.CurrentOrNull is not { } core) {
			Send(new HostMessage { Type = HostMessageTypes.Error, Id = work.Message.Id, Text = "Core isn't loaded." });
			return;
		}

		DtResult result;

		try {
			result = await core.HandleInputAsync(text, stopping.Token);
		}
		catch (OperationCanceledException) {
			return;
		}
		catch (Exception exception) {
			Send(new HostMessage { Type = HostMessageTypes.Error, Id = work.Message.Id, Text = exception.Message });
			return;
		}

		Send(new HostMessage {
			Type = HostMessageTypes.Result,
			Id = work.Message.Id,
			Action = result.Action.ToString().ToLowerInvariant(),
			Text = result.Message
		});

		switch (result.Action) {
			case DtAction.Exit:
				stopping.Cancel();
				return;

			case DtAction.Rebuild:
				await RebuildAsync();
				break;
		}

		SendState();
	}

	// The Shell's rebuild, unchanged - the GUI just sees progress. Views
	// hold types from the old generation, so they're disposed before the
	// swap and recreated from the new Core after it (same instance ids, so
	// the GUI's windows stay open).
	//
	// AI requests and calls running off the command lane are waited for
	// first (new ones wait for the new Core), and folder services that were
	// running are started again afterwards.
	private async Task RebuildAsync() {
		if (host is null || rebuild is null) {
			return;
		}

		var gate = await CloseFlightsAsync();
		var swapped = false;
		var running = host.CurrentOrNull is { } old
			? Workers(old)
				.Where(worker => string.Equals(worker.Status, "Running", StringComparison.OrdinalIgnoreCase))
				.Select(worker => worker.Name)
				.Distinct(StringComparer.OrdinalIgnoreCase)
				.ToList()
			: [];

		try {
			swapped = await RebuildCoreAsync();
		}
		finally {
			OpenFlights(gate);
		}

		if (swapped) {
			await RestartServicesAsync(running);
		}
	}

	// True when a new Core was swapped in.
	private async Task<bool> RebuildCoreAsync() {
		ready = false;
		ReportStage(HostStages.Building, "Rebuilding Core…");

		await viewGate.WaitAsync();
		var succeeded = false;
		var swapped = false;
		List<OpenView> reopened;

		try {
			foreach (var view in views.Values) {
				DisposeView(view);
			}

			var before = host!.CurrentOrNull;

			try {
				await rebuild!(new LineProgress(this), stopping.Token);
				succeeded = true;
			}
			catch (Exception exception) when (exception is not OperationCanceledException) {
				ReportStage(HostStages.Failed, $"Rebuild failed: {exception.Message} The current Core keeps running.", isError: true);
			}

			if (succeeded && !ReferenceEquals(before, host.CurrentOrNull) && host.CurrentOrNull is not null) {
				swapped = true;
				ReportStage(HostStages.Loading, "Starting the new Core…");

				try {
					await StartCurrentCoreAsync();
				}
				catch (Exception exception) when (exception is not OperationCanceledException) {
					ReportStage(HostStages.Failed, $"The new Core failed to start: {exception.Message}", isError: true);
				}
			}

			foreach (var view in views.Values.ToList()) {
				CreateView(view);
			}

			reopened = views.Values.ToList();
		}
		finally {
			ready = true;
			viewGate.Release();
		}

		ReportStage(HostStages.Ready, succeeded ? "Core rebuilt and reloaded." : null);

		foreach (var view in reopened) {
			QueueRender(view);
		}

		return swapped;
	}

	private async Task StartCurrentCoreAsync() {
		var banner = await host!.Current.StartAsync(stopping.Token);

		if (!string.IsNullOrEmpty(banner)) {
			Send(new HostMessage { Type = HostMessageTypes.Output, Text = banner });
		}
	}

	private void SendState() {
		if (host?.CurrentOrNull is not { } core) {
			return;
		}

		var info = core as ISessionInfo;
		var provider = core as IServiceViewProvider;
		var workers = Workers(core);

		lock (stateLock) {
			sentWorkers = Signature(workers);

			Send(new HostMessage {
				Type = HostMessageTypes.State,
				State = new SessionState {
					Prompt = core.PromptLabel,
					Folder = info?.CurrentFolder ?? "",
					Layer = info?.ActiveLayer,
					Views = provider?.Views
						.Select(view => new ViewDescriptor(view.Id, view.Title, view.Description, view.Icon, view.Group.ToString().ToLowerInvariant()))
						.ToList() ?? [],
					Services = workers
				}
			});
		}
	}

	// Workers start, stop and fault on their own (and from service views),
	// not only from commands, so they're polled; state goes out only when
	// the list actually changed.
	private async Task WatchWorkersAsync() {
		using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));

		try {
			while (await timer.WaitForNextTickAsync(stopping.Token)) {
				if (!ready || host?.CurrentOrNull is not { } core) {
					continue;
				}

				string current;

				lock (stateLock) {
					current = Signature(Workers(core));

					if (current == sentWorkers) {
						continue;
					}
				}

				SendState();
			}
		}
		catch (OperationCanceledException) {
			// Stopping.
		}
	}

	// Empty when Core has none, or mid-rebuild when asking it fails.
	private static List<ServiceWorkerState> Workers(IDT core) {
		try {
			return (core as IServiceWorkerSource)?.Workers
				.Select(worker => new ServiceWorkerState(worker.Name, worker.Type, worker.Folder, worker.Status))
				.ToList() ?? [];
		}
		catch (Exception exception) when (exception is not OutOfMemoryException) {
			return [];
		}
	}

	private static string Signature(List<ServiceWorkerState> workers) {
		return string.Join('\n', workers);
	}

	// --- view lane ---------------------------------------------------

	private async Task ViewLaneAsync() {
		await foreach (var message in viewWork.Reader.ReadAllAsync()) {
			await viewGate.WaitAsync();

			try {
				HandleView(message);
			}
			catch (Exception exception) {
				Send(new HostMessage { Type = HostMessageTypes.Output, Text = $"Service view error: {exception.Message}", IsError = true });
			}
			finally {
				viewGate.Release();
			}
		}
	}

	private void HandleView(HostMessage message) {
		OpenView? view;

		switch (message.Type) {
			case HostMessageTypes.OpenView:
				view = new OpenView(message.ViewInstance, message.ViewId ?? "") {
					Width = message.Width,
					Height = message.Height
				};

				views[view.Instance] = view;
				CreateView(view);
				Render(view);
				break;

			case HostMessageTypes.ResizeView when views.TryGetValue(message.ViewInstance, out view):
				view.Width = message.Width;
				view.Height = message.Height;
				Render(view);
				break;

			case HostMessageTypes.ViewInput when views.TryGetValue(message.ViewInstance, out view) && view.View is { } serviceView:
				Deliver(serviceView, message);
				break;

			case HostMessageTypes.CloseView when views.Remove(message.ViewInstance, out view):
				DisposeView(view);
				break;

			case RenderOne when views.TryGetValue(message.ViewInstance, out view):
				Interlocked.Exchange(ref view.RenderQueued, 0);
				Render(view);
				break;

			case RenderAll:
				foreach (var each in views.Values) {
					Render(each);
				}

				break;
		}
	}

	private void CreateView(OpenView view) {
		view.View = null;

		var provider = host?.CurrentOrNull as IServiceViewProvider;
		var offered = provider?.Views.Any(info =>
			string.Equals(info.Id, view.ViewId, StringComparison.OrdinalIgnoreCase)) == true;

		if (!offered) {
			views.Remove(view.Instance);
			Send(new HostMessage {
				Type = HostMessageTypes.ViewClosed,
				ViewInstance = view.Instance,
				Text = $"'{view.ViewId}' isn't offered by this Core."
			});

			return;
		}

		try {
			var serviceView = provider!.CreateView(view.ViewId, new ViewHost(this));
			serviceView.Invalidated += (_, _) => QueueRender(view);
			view.View = serviceView;

			if (serviceView.RefreshInterval is { } interval) {
				view.Refresh = new Timer(_ => QueueRender(view), null, interval, interval);
			}
		}
		catch (Exception exception) {
			views.Remove(view.Instance);
			Send(new HostMessage {
				Type = HostMessageTypes.ViewClosed,
				ViewInstance = view.Instance,
				Text = exception.Message
			});
		}
	}

	private void Render(OpenView view) {
		if (view.View is not { } serviceView) {
			return;
		}

		var size = new Size(Math.Max(0, view.Width), Math.Max(0, view.Height));
		var graphics = new RecordingGraphics(size, theme, metrics);

		try {
			serviceView.Render(graphics);
		}
		catch (Exception exception) {
			graphics = new RecordingGraphics(size, theme, metrics);
			graphics.Clear(theme.Background);
			graphics.DrawText($"View error: {exception.Message}", new Point(12, 12), theme.Danger);
		}

		var tools = (serviceView.HasSettings ? ViewToolFlags.HasSettings : 0)
			| (serviceView.SettingsOpen ? ViewToolFlags.SettingsOpen : 0)
			| (serviceView.IsRefreshing ? ViewToolFlags.Refreshing : 0);

		Send(new HostMessage {
			Type = HostMessageTypes.Frame,
			ViewInstance = view.Instance,
			Text = serviceView.Title,
			Ops = [.. graphics.Ops],
			ViewTools = (int)tools
		});
	}

	private static void Deliver(ServiceView view, HostMessage message) {
		var modifiers = (KeyModifiers)message.Modifiers;
		var position = new Point(message.X, message.Y);
		var button = Enum.TryParse<PointerButton>(message.Button, ignoreCase: true, out var parsed)
			? parsed
			: PointerButton.None;

		switch (message.Text) {
			case ViewInputKinds.Move:
				view.OnPointerMove(new PointerEvent(position, button, modifiers));
				break;
			case ViewInputKinds.Down:
				view.OnPointerDown(new PointerEvent(position, button, modifiers));
				break;
			case ViewInputKinds.Up:
				view.OnPointerUp(new PointerEvent(position, button, modifiers));
				break;
			case ViewInputKinds.Leave:
				view.OnPointerLeave();
				break;
			case ViewInputKinds.Wheel:
				var wheel = new WheelEvent(position, message.Delta, modifiers);

				if (!view.ScrollSettings(wheel)) {   // open settings take the wheel (they scroll)
					view.OnWheel(wheel);
				}

				break;
			case ViewInputKinds.Key:
				view.OnKeyDown(new KeyEvent(message.Key ?? "", modifiers));
				break;
			case ViewInputKinds.Settings:
				view.ToggleSettings();
				break;
			case ViewInputKinds.Refresh:
				view.RequestRefresh();
				break;
		}
	}

	// Safe from any thread.
	private void QueueRender(OpenView view) {
		if (Interlocked.Exchange(ref view.RenderQueued, 1) == 0) {
			viewWork.Writer.TryWrite(new HostMessage { Type = RenderOne, ViewInstance = view.Instance });
		}
	}

	private static void DisposeView(OpenView view) {
		view.Refresh?.Dispose();
		view.Refresh = null;

		try {
			view.View?.Dispose();
		}
		catch {
			// A view failing to clean up mustn't stop the others.
		}

		view.View = null;
	}

	// --- writing -----------------------------------------------------

	private void Send(HostMessage message) {
		var line = HostProtocol.Serialize(message);

		lock (writeLock) {
			try {
				writer.WriteLine(line);
			}
			catch (Exception exception) when (exception is IOException or ObjectDisposedException) {
				// The GUI is gone.
				stopping.Cancel();
			}
		}
	}

	private sealed class LineProgress(HostSession session) : IProgress<string> {
		public void Report(string value) {
			session.Send(new HostMessage { Type = HostMessageTypes.Progress, Stage = HostStages.Building, Text = value });
		}
	}

	// What a service view in this Shell can ask for: commands it runs go
	// through the command lane like typed input, echoed in the GUI.
	private sealed class ViewHost(HostSession session) : IViewHost {
		public string CurrentFolder =>
			(session.host?.CurrentOrNull as ISessionInfo)?.CurrentFolder ?? "";

		public Task RunCommandAsync(string input) {
			var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

			session.commands.Writer.TryWrite(new Work(
				new HostMessage { Type = HostMessageTypes.Input, Text = input },
				done,
				Echo: true));

			return done.Task;
		}
	}

	// Console.Out / Console.Error in host mode: whole lines become
	// progress (while building/loading) or output messages.
	private sealed class ForwardingWriter(HostSession session, bool isError) : TextWriter {
		private readonly StringBuilder line = new();

		public override Encoding Encoding => Encoding.UTF8;

		public override void Write(char value) {
			lock (line) {
				if (value == '\n') {
					var text = line.ToString();
					line.Clear();
					((IOutputSink)session).WriteLine(text, isError);
				} else if (value != '\r') {
					line.Append(value);
				}
			}
		}

		public override void Write(string? value) {
			if (value is null) {
				return;
			}

			foreach (var character in value) {
				Write(character);
			}
		}

		public override void WriteLine(string? value) {
			Write(value);
			Write('\n');
		}

		// Partial lines wait for their newline; flushing them early would
		// split one line into several messages.
		public override void Flush() { }
	}
}
