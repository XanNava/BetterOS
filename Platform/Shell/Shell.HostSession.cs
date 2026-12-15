using System.Text;
using System.Threading.Channels;

using Alexander.Contracts;
using Alexander.Graphics;
using Alexander.Hosting;
using Alexander.Services.Contracts;

namespace Alexander.Shell;

// Host mode: the Shell run by Alexander.Gui (with --host) instead of a
// person at a console. The Shell still does everything it always does -
// builds Core, loads it through CoreHost, handles /rebuild - but talks to
// the GUI over stdin/stdout (Alexander.Hosting protocol) instead of
// drawing a prompt:
//
//   * Anything written to the console - build output included - becomes
//     a progress message until Core is ready, output after that.
//   * Commands run one at a time on a command lane; service views render
//     on their own view lane, so a long command never freezes a view.
//   * Service views live here, next to Core; the GUI gets their drawings
//     as display lists (RecordingGraphics) and sends input back.
//
// Wiring (in Program.Main, before anything touches the console):
//
//   if (HostSession.IsRequested(args)) {
//       await using var session = HostSession.Attach();
//       coreHost.Output = session.Output;
//       session.ReportStage(HostStages.Building, "Building Core…");
//       ... your existing build + coreHost.LoadAsync(...), token: session.Stopping ...
//       ... on failure: session.ReportStage(HostStages.Failed, message); return 1;
//       return await session.RunAsync(coreHost, (progress, token) =>
//           ... your existing rebuild: build, then coreHost.SwapAsync(...) ...);
//   }
//
// Don't call StartAsync on Core yourself in host mode - RunAsync does it,
// for the first generation and after every rebuild.
internal sealed partial class HostSession : IOutputSink, IGroupOutputSink, IAsyncDisposable {

	private readonly object writeLock = new();

	private readonly CancellationTokenSource stopping = new();

	private readonly Channel<Work> commands =
		Channel.CreateUnbounded<Work>(new UnboundedChannelOptions { SingleReader = true });

	private readonly Channel<HostMessage> viewWork =
		Channel.CreateUnbounded<HostMessage>(new UnboundedChannelOptions { SingleReader = true });

	// Held by the view lane per operation, and by a rebuild for its whole
	// duration (views are disposed and recreated around the swap).
	private readonly SemaphoreSlim viewGate = new(1, 1);

	// Only touched under viewGate.
	private readonly Dictionary<long, OpenView> views = new();

	private volatile TextMetrics metrics = TextMetrics.Approximate;
	private volatile ViewTheme theme = ViewTheme.Dark;

	// Requests running off the command lane (AI steps, plans, named calls).
	// A rebuild closes the gate, waits for those to finish, swaps, and opens
	// it again; one arriving meanwhile waits for the new Core instead of
	// failing.
	private readonly object flightLock = new();

	// The worker list last sent, so the poll only resends real changes.
	private readonly object stateLock = new();
	private string sentWorkers = "";

	private readonly object groupGate = new();

	private const string RenderOne = "~renderOne";
	private const string RenderAll = "~renderAll";

	// A saved source change, queued on the command lane so it waits for the
	// command running now rather than swapping Core out from under it.
	private const string AutoRebuild = "~autoRebuild";

	private sealed record Work(HostMessage Message, TaskCompletionSource? Done = null, bool Echo = false);

	private sealed class OpenView(long instance, string viewId) {
		public long Instance { get; } = instance;
		public string ViewId { get; } = viewId;
		public double Width { get; set; } = 400;
		public double Height { get; set; } = 300;
		public ServiceView? View { get; set; }
		public Timer? Refresh { get; set; }

		// 1 while a render is queued, so a burst of Invalidate calls
		// (every pointer move) collapses into one frame.
		public int RenderQueued;
	}

	private readonly StreamWriter writer;
	private readonly StreamReader reader;

	private volatile bool ready;

	private CoreHost? host;
	private Func<IProgress<string>, CancellationToken, Task>? rebuild;

	private int inFlight;
	private TaskCompletionSource? rebuildGate;
	private TaskCompletionSource? flightsDone;

	// Reloading by itself: one queued at a time, and none once something
	// only a Shell restart can load (Contracts, Graphics, the Shell) changed.
	private int autoRebuildQueued;
	private string? restartNeededFor;
	private string? autoRebuildFile;

	private HostSession(Stream input, Stream output) {
		reader = new StreamReader(input, new UTF8Encoding(false));
		writer = new StreamWriter(output, new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };

		// Start reading at once: the GUI's init (font metrics) and any
		// commands typed during the build queue up until Core is ready.
		_ = Task.Run(ReadLoopAsync);
	}

	public static bool IsRequested(IEnumerable<string> args) {
		return args.Contains(HostProtocol.HostArgument, StringComparer.OrdinalIgnoreCase);
	}

	// Takes over stdin/stdout for the protocol and redirects Console.Out /
	// Console.Error into it. Call before anything else writes to the console.
	public static HostSession Attach() {
		var session = new HostSession(Console.OpenStandardInput(), Console.OpenStandardOutput());
		Console.SetOut(new ForwardingWriter(session, isError: false));
		Console.SetError(new ForwardingWriter(session, isError: true));
		return session;
	}

	// Cancelled when the GUI asks the Shell to stop or goes away.
	public CancellationToken Stopping => stopping.Token;

	// Give this to CoreHost.Output.
	public IOutputSink Output => this;

	public void ReportStage(string stage, string? text = null, bool isError = false) {
		Send(new HostMessage { Type = HostMessageTypes.Progress, Stage = stage, Text = text, IsError = isError });
	}

	// Runs until the GUI disconnects or Core asks to exit. rebuildCore is
	// the Shell's own rebuild: build, then coreHost.SwapAsync - progress
	// lines go to the GUI.
	// sourceRoot: the solution folder; its sources are watched, and a saved
	// change to what Core holds rebuilds and reloads it by itself.
	public async Task<int> RunAsync(
		CoreHost coreHost,
		Func<IProgress<string>, CancellationToken, Task> rebuildCore,
		string? sourceRoot = null) {

		host = coreHost;
		rebuild = rebuildCore;

		ReportStage(HostStages.Loading, "Starting Core…");

		try {
			await StartCurrentCoreAsync();
		}
		catch (Exception exception) when (exception is not OperationCanceledException) {
			ReportStage(HostStages.Failed, $"Core failed to start: {exception.Message}", isError: true);
		}

		ready = true;
		ReportStage(HostStages.Ready);
		SendState();

		var commandLane = Task.Run(CommandLaneAsync);
		var viewLane = Task.Run(ViewLaneAsync);
		_ = Task.Run(WatchWorkersAsync);

		CoreSourceWatcher? sources = null;

		if (sourceRoot is not null && Directory.Exists(sourceRoot)) {
			try {
				sources = new CoreSourceWatcher(sourceRoot);
				sources.Settled += OnSourcesSettled;
			}
			catch (Exception exception) when (exception is IOException or ArgumentException or UnauthorizedAccessException) {
				Send(new HostMessage { Type = HostMessageTypes.Output, Text = $"Core won't reload by itself here: can't watch its sources ({exception.Message}). /rebuild --confirm still works.", IsError = true });
			}
		}

		try {
			await Task.Delay(Timeout.Infinite, stopping.Token);
		}
		catch (OperationCanceledException) {
			// Shutting down.
		}

		sources?.Dispose();

		commands.Writer.TryComplete();
		viewWork.Writer.TryComplete();
		await Task.WhenAny(Task.WhenAll(commandLane, viewLane), Task.Delay(TimeSpan.FromSeconds(3)));

		await viewGate.WaitAsync();

		try {
			foreach (var view in views.Values) {
				DisposeView(view);
			}

			views.Clear();
		}
		finally {
			viewGate.Release();
		}

		return 0;
	}

	void IOutputSink.WriteLine(string text, bool isError) {
		Send(new HostMessage {
			Type = ready ? HostMessageTypes.Output : HostMessageTypes.Progress,
			Text = text,
			IsError = isError
		});
	}

	// A group: the heading as an echo (the GUI shows it like a command, and
	// what follows goes under it), then its lines as output.
	void IGroupOutputSink.WriteGroup(string heading, IReadOnlyList<string> lines) {
		lock (groupGate) {
			Send(new HostMessage { Type = HostMessageTypes.Echo, Text = SecretFlags.Redact(heading) });

			foreach (var line in lines) {
				Send(new HostMessage { Type = HostMessageTypes.Output, Text = line });
			}
		}
	}

	public ValueTask DisposeAsync() {
		stopping.Cancel();
		return ValueTask.CompletedTask;
	}

	// --- reading -----------------------------------------------------

	private async Task ReadLoopAsync() {
		try {
			while (await reader.ReadLineAsync(stopping.Token) is { } line) {
				if (HostProtocol.TryParse(line) is { } message) {
					Dispatch(message);
				}
			}
		}
		catch (Exception exception) when (exception is OperationCanceledException or IOException or ObjectDisposedException) {
			// Stopping, or the GUI closed the pipe.
		}

		// stdin closed: the GUI is gone, so stop.
		stopping.Cancel();
	}

	private void Dispatch(HostMessage message) {
		switch (message.Type) {
			case HostMessageTypes.Init:
				if (message.Metrics is { } measured) {
					metrics = measured;
				}

				if (message.Theme is { } themeName) {
					theme = themeName == "light" ? ViewTheme.Light : ViewTheme.Dark;
				}

				viewWork.Writer.TryWrite(new HostMessage { Type = RenderAll });
				break;

			case HostMessageTypes.Input:
				commands.Writer.TryWrite(new Work(message));
				break;

			// Answered straight away, even mid-command: completion only
			// reads the catalog.
			case HostMessageTypes.Complete:
				Send(new HostMessage {
					Type = HostMessageTypes.Completions,
					Id = message.Id,
					Items = Completions(message.Text ?? "")
				});
				break;

			case HostMessageTypes.OpenView:
			case HostMessageTypes.ResizeView:
			case HostMessageTypes.ViewInput:
			case HostMessageTypes.CloseView:
				viewWork.Writer.TryWrite(message);
				break;

			case HostMessageTypes.Shutdown:
				stopping.Cancel();
				break;

			// AI requests take seconds: off both lanes, so commands and
			// views carry on meanwhile.
			case HostMessageTypes.PlanInfo:
			case HostMessageTypes.Plan:
				_ = Task.Run(() => PlanAsync(message));
				break;

			case HostMessageTypes.Ask:
				_ = Task.Run(() => AskAsync(message));
				break;

			// Named Core calls can take as long as an AI request: same lane.
			case HostMessageTypes.Call:
				_ = Task.Run(() => CallAsync(message));
				break;
		}
	}

	// --- reloading Core by itself --------------------------------------------

	private void OnSourcesSettled(SourceChange change) {
		if (stopping.IsCancellationRequested) {
			return;
		}

		if (change.RestartOnly is { } shared) {
			var first = restartNeededFor is null;
			restartNeededFor = shared;

			if (first) {
				Send(new HostMessage {
					Type = HostMessageTypes.Output,
					Text = $"{shared} changed. That's shared with the Shell itself, so a new Core can't bring it in - use Restart to load it. " +
						"Until then Core won't reload by itself here (/rebuild --confirm still swaps it).",
					IsError = true
				});
			}

			return;
		}

		if (change.Swappable is not { } file) {
			return;
		}

		if (restartNeededFor is not null) {
			Send(new HostMessage { Type = HostMessageTypes.Output, Text = $"{file} changed - not reloading Core by itself: restart this Shell first ({restartNeededFor} changed)." });
			return;
		}

		autoRebuildFile = file;

		// One queued is enough: it builds whatever's saved by the time it runs.
		if (Interlocked.Exchange(ref autoRebuildQueued, 1) == 0) {
			commands.Writer.TryWrite(new Work(new HostMessage { Type = AutoRebuild }));
		}
	}

	// Off-lane requests hold this for their whole length; disposing lets go.
	private async Task<IDisposable> EnterFlightAsync() {
		while (true) {
			Task wait;

			lock (flightLock) {
				if (rebuildGate is null) {
					inFlight++;
					return new Flight(this);
				}

				wait = rebuildGate.Task;
			}

			await wait.WaitAsync(stopping.Token);
		}
	}

	private void LeaveFlight() {
		lock (flightLock) {
			inFlight--;

			if (inFlight == 0) {
				flightsDone?.TrySetResult();
			}
		}
	}

	// Closes the gate, and waits for what's running to finish (saying so).
	private async Task<TaskCompletionSource> CloseFlightsAsync() {
		var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		Task? done = null;
		int waitingFor;

		lock (flightLock) {
			rebuildGate = gate;
			waitingFor = inFlight;

			if (inFlight > 0) {
				flightsDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
				done = flightsDone.Task;
			}
		}

		if (done is not null) {
			ReportStage(HostStages.Building, $"Waiting for {waitingFor} running AI request{(waitingFor == 1 ? "" : "s")} or call{(waitingFor == 1 ? "" : "s")} to finish before reloading Core…");
			await done.WaitAsync(stopping.Token);
		}

		return gate;
	}

	private void OpenFlights(TaskCompletionSource gate) {
		lock (flightLock) {
			rebuildGate = null;
			flightsDone = null;
		}

		gate.TrySetResult();
	}

	private sealed class Flight(HostSession session) : IDisposable {
		private int left;

		public void Dispose() {
			if (Interlocked.Exchange(ref left, 1) == 0) {
				session.LeaveFlight();
			}
		}
	}

	// Folder services running before a swap, started again after it (the
	// swap stops them along with the old Core).
	private async Task RestartServicesAsync(IReadOnlyList<string> names) {
		if (names.Count == 0 || host?.CurrentOrNull is not { } core) {
			return;
		}

		foreach (var name in names) {
			try {
				var result = await core.HandleInputAsync($"/service start --name=\"{name}\"", stopping.Token);
				Send(new HostMessage { Type = HostMessageTypes.Output, Text = result.Message ?? $"Started '{name}' again." });
			}
			catch (Exception exception) when (exception is not OperationCanceledException) {
				Send(new HostMessage { Type = HostMessageTypes.Output, Text = $"Couldn't start '{name}' again after the reload: {exception.Message} - /service start --name=\"{name}\"", IsError = true });
			}
		}
	}

	// --- named Core calls ---------------------------------------------------

	private async Task CallAsync(HostMessage message) {
		using var flight = await EnterFlightAsync();

		if (!ready || host?.CurrentOrNull is not ICoreCalls core) {
			Send(new HostMessage { Type = HostMessageTypes.Error, Id = message.Id, Text = "This Core can't take named calls (still starting, or built before they existed - /rebuild)." });
			return;
		}

		if (string.IsNullOrWhiteSpace(message.Name)) {
			Send(new HostMessage { Type = HostMessageTypes.Error, Id = message.Id, Text = "A call needs a name." });
			return;
		}

		try {
			var result = await core.CallAsync(message.Name, message.Payload, stopping.Token);
			Send(new HostMessage { Type = HostMessageTypes.Call, Id = message.Id, Name = message.Name, Payload = result });
		}
		catch (OperationCanceledException) {
			// Shutting down.
		}
		catch (Exception exception) {
			Send(new HostMessage { Type = HostMessageTypes.Error, Id = message.Id, Text = exception.Message });
		}
	}

	// --- AI steps -----------------------------------------------------------

	private async Task AskAsync(HostMessage message) {
		using var flight = await EnterFlightAsync();

		if (!ready || host?.CurrentOrNull is not IAiAsker asker) {
			Send(new HostMessage { Type = HostMessageTypes.Error, Id = message.Id, Text = "This Core can't answer AI steps (still starting, or built before they existed)." });
			return;
		}

		var folder = message.Folder is { Length: > 0 } given ? given : (host.CurrentOrNull as ISessionInfo)?.CurrentFolder ?? "";

		try {
			var answer = await asker.AskAsync(message.Text ?? "", message.Input, folder, stopping.Token);

			Send(new HostMessage {
				Type = HostMessageTypes.Ask,
				Id = message.Id,
				Answer = new AiAnswerState(answer.Text, answer.ProfileId, answer.Model, answer.InputTokens, answer.OutputTokens, answer.Estimated, answer.Cost)
			});
		}
		catch (OperationCanceledException) {
			// Shutting down.
		}
		catch (Exception exception) {
			Send(new HostMessage { Type = HostMessageTypes.Error, Id = message.Id, Text = exception.Message });
		}
	}

	// --- AI command plans ---------------------------------------------------

	private async Task PlanAsync(HostMessage message) {
		using var flight = await EnterFlightAsync();

		if (!ready || host?.CurrentOrNull is not ICommandPlanner planner) {
			Send(new HostMessage { Type = HostMessageTypes.Error, Id = message.Id, Text = "This Core can't plan commands (still starting, or built before planning existed)." });
			return;
		}

		var prompt = message.Text ?? "";
		var folder = message.Folder is { Length: > 0 } given ? given : (host.CurrentOrNull as ISessionInfo)?.CurrentFolder ?? "";

		try {
			if (message.Type == HostMessageTypes.PlanInfo) {
				var info = await planner.DescribeAsync(prompt, folder, stopping.Token);

				Send(new HostMessage {
					Type = HostMessageTypes.PlanInfo,
					Id = message.Id,
					PlannerInfo = new PlannerInfoState(
						info.EstimatedInputTokens,
						info.AssumedOutputTokens,
						[.. info.Profiles.Select(profile => new PlannerProfileState(
							profile.Id, profile.Provider, profile.Model, profile.IsDefault, profile.EstimatedCost, profile.ProviderLimits, profile.Blocked))],
						[.. info.AllowedCommands],
						info.MaxPerRequest,
						info.MaxPerDay,
						info.SpentToday)
				});

				return;
			}

			var plan = await planner.PlanAsync(prompt, folder, message.Profile, stopping.Token);

			Send(new HostMessage {
				Type = HostMessageTypes.Plan,
				Id = message.Id,
				Plan = new CommandPlanState(
					plan.ProfileId,
					plan.Provider,
					plan.Model,
					plan.Explanation,
					[.. plan.Commands.Select(command => new PlannedCommandState(command.Text, command.Identifier, command.Verdict, command.Reason))],
					[.. plan.Usage.Select(usage => new PlanUsageState(usage.Pass, usage.InputTokens, usage.OutputTokens, usage.Estimated, usage.Cost))],
					plan.TotalCost,
					plan.Notice)
			});
		}
		catch (OperationCanceledException) {
			// Shutting down.
		}
		catch (Exception exception) {
			Send(new HostMessage { Type = HostMessageTypes.Error, Id = message.Id, Text = exception.Message });
		}
	}

	private List<string> Completions(string text) {
		try {
			return host?.CurrentOrNull?.GetCompletions(text).ToList() ?? [];
		}
		catch {
			return [];
		}
	}
}
