using System.Management.Automation;
using System.Management.Automation.Runspaces;

using Alexander.Contracts;
using Alexander.Services.ToolPacks;
using Alexander.Shared;

namespace Alexander.Core;

// Runs "?" input - system commands, as opposed to Alexander's own - in
// an in-process PowerShell (the Microsoft.PowerShell.SDK package, the
// same engine pwsh is built from, so it behaves the same on Windows,
// Linux and macOS). PowerShell rather than per-OS shells because it
// gives one syntax everywhere, still runs native programs (git, dotnet,
// ls on Unix) as-is, and ships the completion engine PSReadLine uses:
// cmdlets, parameters, parameter values, paths and native commands all
// complete with no command definitions of our own.
//
// One runspace lives for the whole Core generation, so variables,
// functions and imported modules carry over between lines the way they
// would in a terminal. A second runspace serves completion only, so Tab
// still works while a long command is running in the first.
//
// The runspace's location follows Alexander's current folder in both
// directions: /cd moves it, and ?cd (Set-Location) moves Alexander.
//
// PowerShell only knows the arguments of its own commands (and of
// programs a module has registered a completer for). Every other
// program's subcommands and flags come from its tool pack, if one has
// been learned (/tool learn); see ToolPackCompleter.
public sealed class SystemShell(
	CurrentFolderState folderState,
	IToolPackStore toolPacks,
	IStateStore stateStore,
	IOutputWriter output) : IDisposable {

	public const char Prefix = '?';

	// GetCompletions is called on every keystroke and must stay cheap
	// (see ICoreInteraction); PowerShell completion usually answers in a
	// few milliseconds but can take much longer the first time it meets
	// a module. Past this budget the keystroke gets nothing and the
	// answer is cached for the next one.
	private static readonly TimeSpan CompletionBudget = TimeSpan.FromMilliseconds(300);

	private const int MaxCompletions = 50;

	// Out-String's width when there's no console to measure (host mode,
	// where stdout is the GUI protocol pipe).
	private const int DefaultWidth = 120;

	private readonly Lazy<Runspace> commandRunspace = new(OpenRunspace);
	private readonly Lazy<Runspace> completionRunspace = new(OpenRunspace);

	private readonly object completionLock = new();
	private Completion? lastCompletion;
	private Completion? pendingCompletion;

	// The folder each runspace was last moved to, so a location the
	// user moved to themselves (e.g. ?cd HKLM:\) is only overridden when
	// Alexander's own folder actually changed.
	private string? commandFolder;
	private string? completionFolder;

	private sealed record Completion(string Input, Task<IReadOnlyList<string>> Items);

	// Opens both runspaces in the background, so the first ? command or
	// completion doesn't pay PowerShell's startup cost. The completion
	// half goes through pendingCompletion like any keystroke, so a real
	// completion waits for it instead of sharing the runspace with it.
	// It completes a command name (the first one scans every module and
	// all of PATH, which takes seconds) and then a parameter (which loads
	// the core modules' command metadata).
	public void WarmUp() {
		_ = Task.Run(() => {
			try {
				_ = commandRunspace.Value;
			}
			catch (Exception exception) when (exception is not OutOfMemoryException) {
				// Reported properly by the first real use instead.
			}
		});

		lock (completionLock) {
			pendingCompletion = new Completion(
				"",
				Task.Run(() => {
					CompleteNow("?Get-Chi");
					return CompleteNow("?Get-ChildItem -Pa");
				}));
		}
	}

	public async Task<DtResult> ExecuteAsync(
		string commandText,
		CancellationToken cancellationToken) {

		if (string.IsNullOrWhiteSpace(commandText)) {
			throw new CommandValidationException(
				$"Type a system command after {Prefix}, e.g. {Prefix}git status.");
		}

		var runspace = commandRunspace.Value;
		commandFolder = SyncLocation(runspace, commandFolder);

		// Reset so a non-zero value afterwards belongs to this command,
		// not to one run earlier in the session.
		runspace.SessionStateProxy.SetVariable("LASTEXITCODE", 0);

		using var shell = PowerShell.Create(runspace);

		// Out-String -Stream renders objects exactly as a terminal would
		// (tables, lists, ...) one line at a time, so output appears as
		// it's produced rather than when the command ends.
		shell.AddScript(commandText)
			.AddCommand("Out-String")
			.AddParameter("Stream")
			.AddParameter("Width", OutputWidth());

		var results = new PSDataCollection<PSObject>();
		results.DataAdded += (_, args) =>
			output.WriteLine(results[args.Index]?.ToString() ?? "");

		var streams = shell.Streams;
		streams.Error.DataAdded += (_, args) =>
			output.WriteError(streams.Error[args.Index].ToString());
		streams.Warning.DataAdded += (_, args) =>
			output.WriteLine($"WARNING: {streams.Warning[args.Index].Message}");
		// Write-Host lands here when there's no host UI to draw on.
		streams.Information.DataAdded += (_, args) =>
			output.WriteLine(streams.Information[args.Index].MessageData?.ToString() ?? "");

		using (cancellationToken.Register(() => shell.BeginStop(null, null))) {
			try {
				await shell.InvokeAsync<PSObject, PSObject>(null, results);
			}
			catch (PipelineStoppedException) when (cancellationToken.IsCancellationRequested) {
				throw new OperationCanceledException(cancellationToken);
			}
			catch (RuntimeException exception) {
				// Parse errors and terminating errors ("throw", a
				// -ErrorAction Stop) - the command's own fault, so shown
				// as-is rather than as an Alexander error.
				output.WriteError(exception.ErrorRecord?.ToString() ?? exception.Message);
			}
		}

		if (runspace.SessionStateProxy.GetVariable("LASTEXITCODE") is int exitCode
			&& exitCode != 0) {

			output.WriteError($"Exit code: {exitCode}");
		}

		await AdoptLocationAsync(runspace, cancellationToken);

		return DtResult.Continue();
	}

	// rawInput starts with Prefix. Every candidate is a full replacement
	// for rawInput, the same contract as CommandLayer.GetCompletions.
	public IReadOnlyList<string> GetCompletions(string rawInput) {
		// Instant (a cached file), so it skips the budgeted path below.
		if (CompleteFromToolPack(rawInput) is { Count: > 0 } fromPack) {
			return fromPack;
		}

		Completion completion;

		lock (completionLock) {
			if (lastCompletion?.Input == rawInput) {
				return lastCompletion.Items.Result;
			}

			if (pendingCompletion is { Items.IsCompleted: false } running) {
				// The completion runspace is single-threaded and still
				// busy with an earlier keystroke; the next keystroke will
				// ask again.
				if (running.Input != rawInput) {
					return [];
				}

				completion = running;
			} else {
				completion = pendingCompletion = new Completion(
					rawInput,
					Task.Run(() => CompleteNow(rawInput)));
			}
		}

		return completion.Items.Wait(CompletionBudget)
			? completion.Items.Result
			: [];
	}

	public void Dispose() {
		if (commandRunspace.IsValueCreated) {
			commandRunspace.Value.Dispose();
		}

		if (completionRunspace.IsValueCreated) {
			completionRunspace.Value.Dispose();
		}
	}

	private IReadOnlyList<string> CompleteFromToolPack(string rawInput) {
		var text = rawInput[1..];
		var programEnd = text.IndexOf(' ');

		if (programEnd <= 0 || toolPacks.Find(text[..programEnd]) is not { } pack) {
			return [];
		}

		return ToolPackCompleter.Complete(pack, text)
			.Where(candidate => candidate.Length > text.Length)
			.Take(MaxCompletions)
			.Select(candidate => Prefix + candidate)
			.ToArray();
	}

	private IReadOnlyList<string> CompleteNow(string rawInput) {
		IReadOnlyList<string> candidates;

		try {
			candidates = CompleteWithPowerShell(rawInput);
		}
		catch (Exception exception) when (exception is not OutOfMemoryException) {
			// Completion is a convenience; a broken completer shouldn't
			// surface as an error on every keystroke.
			candidates = [];
		}

		lock (completionLock) {
			lastCompletion = new Completion(rawInput, Task.FromResult(candidates));
		}

		return candidates;
	}

	private IReadOnlyList<string> CompleteWithPowerShell(string rawInput) {
		var text = rawInput[1..];

		// Nothing typed yet would list every command on the machine.
		if (string.IsNullOrWhiteSpace(text)) {
			return [];
		}

		var runspace = completionRunspace.Value;
		completionFolder = SyncLocation(runspace, completionFolder);

		using var shell = PowerShell.Create(runspace);
		var result = CommandCompletion.CompleteInput(text, text.Length, null, shell);

		var before = rawInput[..(result.ReplacementIndex + 1)];
		var after = text[(result.ReplacementIndex + result.ReplacementLength)..];
		var typedWord = text.Substring(result.ReplacementIndex, result.ReplacementLength);

		return result.CompletionMatches
			.Select(match => before + Replacement(match, typedWord) + after)
			// Callers show candidate[rawInput.Length..] as ghost text, so
			// only completions that extend what was typed can be offered
			// (PowerShell also suggests corrections, e.g. adding quotes).
			.Where(candidate =>
				candidate.Length > rawInput.Length
				&& candidate.StartsWith(rawInput, StringComparison.OrdinalIgnoreCase))
			.Distinct(StringComparer.OrdinalIgnoreCase)
			.Take(MaxCompletions)
			.ToArray();
	}

	// PowerShell writes relative paths as ".\name" (or "./name"); drop
	// that when it wasn't typed, so "?cd Al" can still complete to
	// "?cd Alexander\".
	private static string Replacement(CompletionResult match, string typedWord) {
		var text = match.CompletionText;

		var isPath = match.ResultType
			is CompletionResultType.ProviderItem
			or CompletionResultType.ProviderContainer;

		return isPath
			&& !typedWord.StartsWith('.')
			&& (text.StartsWith(".\\", StringComparison.Ordinal)
				|| text.StartsWith("./", StringComparison.Ordinal))
				? text[2..]
				: text;
	}

	// Moves the runspace to Alexander's current folder if that changed
	// since the runspace was last moved; returns the folder it's now in.
	private string SyncLocation(Runspace runspace, string? syncedFolder) {
		var folder = folderState.Folder;

		if (string.Equals(folder, syncedFolder, StringComparison.Ordinal)) {
			return folder;
		}

		using var shell = PowerShell.Create(runspace);
		shell.AddCommand("Set-Location").AddParameter("LiteralPath", folder);
		shell.Invoke();

		return folder;
	}

	// The other direction: a ?cd (or anything else that moved the
	// runspace) becomes Alexander's current folder, saved the same way
	// /cd saves it.
	private async Task AdoptLocationAsync(
		Runspace runspace,
		CancellationToken cancellationToken) {

		var location = runspace.SessionStateProxy.Path.CurrentFileSystemLocation.ProviderPath;

		if (string.Equals(location, folderState.Folder, StringComparison.Ordinal)
			|| !Directory.Exists(location)) {

			return;
		}

		folderState.Folder = location;
		commandFolder = location;

		var state = await stateStore.LoadAsync(cancellationToken);
		state.CurrentFolder = location;
		await stateStore.SaveAsync(state, cancellationToken);
	}

	private static Runspace OpenRunspace() {
		var sessionState = InitialSessionState.CreateDefault2();

		// What pwsh itself defaults to on Windows: local scripts run,
		// downloaded ones need a signature. Process scope only - group
		// policy still wins, and nothing on the machine is changed.
		if (OperatingSystem.IsWindows()) {
			sessionState.ExecutionPolicy = Microsoft.PowerShell.ExecutionPolicy.RemoteSigned;
		}

		var runspace = RunspaceFactory.CreateRunspace(sessionState);
		runspace.Open();

		return runspace;
	}

	private static int OutputWidth() {
		try {
			return !Console.IsOutputRedirected && Console.WindowWidth > 20
				? Console.WindowWidth - 1
				: DefaultWidth;
		}
		catch (IOException) {
			return DefaultWidth;
		}
	}
}
