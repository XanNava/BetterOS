using Alexander.Contracts;
using Alexander.Graphics;
using Alexander.Services.AI;
using Alexander.Services.Automation;
using Alexander.Services.Connections;
using Alexander.Services.Database;
using Alexander.Services.Desktop;
using Alexander.Services.Explorer;
using Alexander.Services.Nightreign;
using Alexander.Services.ToolPacks;
using Alexander.Shared;

using Microsoft.Extensions.DependencyInjection;

namespace Alexander.Core;

// The one method Shell finds by reflection (see
// Platform/Shell/Alexander.Platform.Shell.CoreHost.cs) to
// build a new Core generation. launchFolder is Environment.CurrentDirectory
// as seen by Shell; shellBaseDirectory is Shell's own exe folder (used
// only for locating version.xml - see AppPaths.ResolveVersionFile).
public static class CoreEntryPoint {
	public static IDT Create(string launchFolder, string shellBaseDirectory) {
		return Build(launchFolder, shellBaseDirectory, output: null);
	}

	// For hosts that aren't a console (Alexander.Gui): output goes to the
	// sink instead. A separate name rather than an overload, because the
	// Shell looks Create up by name and an overload would make that
	// lookup ambiguous.
	public static IDT CreateWithOutput(
		string launchFolder,
		string shellBaseDirectory,
		IOutputSink output) {

		return Build(launchFolder, shellBaseDirectory, output);
	}

	private static IDT Build(
		string launchFolder,
		string shellBaseDirectory,
		IOutputSink? output) {

		var services = new ServiceCollection();
		var paths = new AppPaths(launchFolder, shellBaseDirectory);

		services
			.AddAlexanderShared(paths)
			.AddAlexanderCore()
			.AddAlexanderFolderServices()
			.AddAlexanderAi()
			.AddAlexanderExplorer()
			.AddAlexanderDesktop()
			.AddAlexanderDatabase()
			.AddAlexanderNightreign()
			.AddAlexanderConnections()
			.AddAlexanderToolPacks()
			.AddAlexanderCommandHandlers();

		// Registered last, so it's what IOutputWriter resolves to: the
		// host's writer (GUI sink or console), recorded for .terminal.log.
		var recorder = new RecordingOutputWriter(
			output is not null ? new SinkOutputWriter(output) : new ConsoleOutputWriter());

		services.AddSingleton(recorder);
		services.AddSingleton<IOutputWriter>(recorder);

		// The host's sink, when it can show groups (terminal.group).
		if (output is IGroupOutputSink groups) {
			services.AddSingleton(groups);
		}

		var provider = services.BuildServiceProvider();

		return new CoreInstance(provider);
	}

	// Also exposes ISessionInfo, IServiceViewProvider and
	// IServiceWorkerSource, which a GUI host discovers with "is" - the
	// console Shell never needs to know.
	private sealed class CoreInstance(ServiceProvider provider)
		: IDT, ISessionInfo, IServiceViewProvider, IServiceWorkerSource, ICommandPlanner, IAiAsker, ICoreCalls {

		private readonly CallDispatcher calls =
			provider.GetRequiredService<CallDispatcher>();

		public IReadOnlyList<string> CallNames => calls.Names;

		public Task<string?> CallAsync(string name, string? payloadJson, CancellationToken cancellationToken) {
			return calls.CallAsync(name, payloadJson, cancellationToken);
		}

		private readonly CommandPlanner planner =
			provider.GetRequiredService<CommandPlanner>();

		private readonly AiAsker asker =
			provider.GetRequiredService<AiAsker>();

		public Task<AiAnswer> AskAsync(string prompt, string? input, string folder, CancellationToken cancellationToken) {
			return asker.AskAsync(prompt, input, folder, cancellationToken);
		}

		public Task<PlannerInfo> DescribeAsync(string prompt, string folder, CancellationToken cancellationToken) {
			return planner.DescribeAsync(prompt, folder, cancellationToken);
		}

		public Task<CommandPlan> PlanAsync(string prompt, string folder, string? profileId, CancellationToken cancellationToken) {
			return planner.PlanAsync(prompt, folder, profileId, cancellationToken);
		}

		private readonly CommandLayer commandLayer =
			provider.GetRequiredService<CommandLayer>();

		private readonly CurrentFolderState folderState =
			provider.GetRequiredService<CurrentFolderState>();

		private readonly ActiveLayerState activeLayer =
			provider.GetRequiredService<ActiveLayerState>();

		private readonly IServiceViewProvider[] viewProviders =
			provider.GetServices<IServiceViewProvider>().ToArray();

		private readonly IServiceWorkerSource[] workerSources =
			provider.GetServices<IServiceWorkerSource>().ToArray();

		public Task<string?> StartAsync(CancellationToken cancellationToken) {
			// The page reader's receiver listens only once the user has made a token (and only one Shell holds the port).
			provider.GetRequiredService<PageDataReceiver>().EnsureStarted();
			return commandLayer.StartAsync(cancellationToken);
		}

		public string PromptLabel => commandLayer.PromptLabel;

		public IReadOnlyList<string> GetCompletions(string input) {
			return commandLayer.GetCompletions(input);
		}

		public Task<DtResult> HandleInputAsync(
			string input,
			CancellationToken cancellationToken) {

			return commandLayer.HandleInputAsync(input, cancellationToken);
		}

		public string CurrentFolder => folderState.Folder;

		public string? ActiveLayer => activeLayer.Current?.Name;

		public IReadOnlyList<ServiceViewInfo> Views =>
			[.. viewProviders.SelectMany(viewProvider => viewProvider.Views)];

		public ServiceView CreateView(string id, IViewHost host) {
			var owner = viewProviders.FirstOrDefault(viewProvider =>
				viewProvider.Views.Any(view =>
					string.Equals(view.Id, id, StringComparison.OrdinalIgnoreCase)))
				?? throw new ArgumentException($"No service view named '{id}'.", nameof(id));

			return owner.CreateView(id, host);
		}

		public IReadOnlyList<ServiceWorkerInfo> Workers =>
			[.. workerSources.SelectMany(source => source.Workers)];

		// Disposing the ServiceProvider releases the HttpClientFactory's
		// handlers and anything else IDisposable that DI constructed
		// (e.g. ExplorerHost's threads), after commandLayer.DisposeAsync
		// has stopped any running folder-worker services cleanly.
		public async ValueTask DisposeAsync() {
			await commandLayer.DisposeAsync();
			await provider.DisposeAsync();
		}
	}
}
