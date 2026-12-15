using Alexander.Services.Contracts;
using Alexander.Shared;

namespace Alexander.Services.ToolPacks;

// Builds a ToolPack by running a program's help and parsing it
// (HelpTextParser): the top-level page lists subcommands, then each
// subcommand's own page gives its flags and any deeper subcommands, to
// the requested depth.
//
// Each page comes from the help pattern with {command} filled in
// ("git commit --help"). --help is the default because it's the one
// flag nearly every program treats as "print help and do nothing
// else"; -h means something else to plenty of tools (ls, df, sort...).
public sealed class ToolPackLearner(ICurrentFolder currentFolder, IOutputWriter output) {
	public const string DefaultHelpPattern = "{command} --help";

	public const int MaxDepth = 3;

	// Help pages read at once; most are quick, a few (dotnet) aren't.
	private const int Parallelism = 4;

	private static readonly TimeSpan PageTimeout = TimeSpan.FromSeconds(15);

	// Programs whose --help doesn't print to the terminal.
	private static readonly Dictionary<string, string> KnownHelpPatterns =
		new(StringComparer.OrdinalIgnoreCase) {
			// git <command> --help opens the manual (a browser on
			// Windows, a pager elsewhere); -h prints the usage summary.
			["git"] = "{command} -h"
		};

	private sealed record Page(string CommandText, HelpTextParser.Result? Help);

	public async Task<ToolPack> LearnAsync(
		string command,
		int depth,
		string? helpPattern,
		CancellationToken cancellationToken) {

		var program = command.Trim();
		var pattern = helpPattern
			?? KnownHelpPatterns.GetValueOrDefault(IToolPackStore.Key(program))
			?? DefaultHelpPattern;

		if (!pattern.Contains("{command}", StringComparison.Ordinal)) {
			throw new CommandValidationException(
				"--help-pattern must contain {command}, e.g. \"{command} -h\".");
		}

		if (ShellCommandRunner.FindProgram(program) is null) {
			throw new CommandValidationException($"No program named '{program}' was found on PATH.");
		}

		var root = await ReadPageAsync(program, pattern, cancellationToken);

		if (root.Help is not { } rootHelp
			|| (rootHelp.Subcommands.Count == 0 && rootHelp.Flags.Count == 0)) {

			throw new CommandValidationException(
				$"Found no subcommands or flags in the output of \"{Expand(pattern, program)}\". " +
				"If it prints help some other way, pass --help-pattern, e.g. \"{command} -h\" " +
				"or \"{command} help\".");
		}

		var definitions = new List<CommandDefinition> {
			new(program, "", rootHelp.Flags, program)
		};

		var level = Children(program, rootHelp, parentHelp: null);

		for (var currentDepth = 1; level.Count > 0; currentDepth++) {
			// Past the requested depth, subcommands are still recorded
			// (they complete by name) but their help isn't read.
			if (currentDepth > depth) {
				definitions.AddRange(level.SelectMany(child => Definitions(child, help: null, program)));
				break;
			}

			output.WriteLine($"Reading {level.Count} help page(s) at depth {currentDepth}...");

			var pages = await ReadPagesAsync(level, pattern, cancellationToken);
			var next = new List<Child>();

			foreach (var (child, page) in level.Zip(pages)) {
				definitions.AddRange(Definitions(child, page.Help, program));

				if (page.Help is { } help) {
					next.AddRange(Children(child.CommandText, help, child.ParentHelp));
				}
			}

			level = next;
		}

		var unread = definitions.Count(definition => definition.Flags.Count == 0);

		if (depth > 0 && unread > 1) {
			output.WriteLine($"{unread} command(s) have no flags (no help found, or none listed).");
		}

		return new ToolPack(
			program,
			pattern,
			DateTimeOffset.Now,
			definitions
				.DistinctBy(definition => definition.Text, StringComparer.OrdinalIgnoreCase)
				.ToArray());
	}

	private sealed record Child(
		string CommandText,
		HelpTextParser.Subcommand Subcommand,
		HelpTextParser.Result ParentHelp);

	private static List<Child> Children(
		string commandText,
		HelpTextParser.Result help,
		HelpTextParser.Result? parentHelp) {

		// Some programs answer "<command> <sub> --help" with the parent's
		// help again; its command list is then the parent's, not this
		// command's, and following it would repeat the whole tree.
		if (parentHelp is not null
			&& help.Subcommands.Select(subcommand => subcommand.Name)
				.SequenceEqual(parentHelp.Subcommands.Select(subcommand => subcommand.Name))) {

			return [];
		}

		return help.Subcommands
			.Select(subcommand => new Child($"{commandText} {subcommand.Name}", subcommand, help))
			.ToList();
	}

	// Aliases ("build, b") get their own entries with the same flags, so
	// "?cargo b --" completes as well as "?cargo build --".
	private static IEnumerable<CommandDefinition> Definitions(
		Child child,
		HelpTextParser.Result? help,
		string program) {

		IReadOnlyList<CommandFlag> flags = help?.Flags ?? [];
		var parent = child.CommandText[..child.CommandText.LastIndexOf(' ')];

		yield return new CommandDefinition(child.CommandText, child.Subcommand.Description, flags, program);

		foreach (var alias in child.Subcommand.Aliases) {
			yield return new CommandDefinition(
				$"{parent} {alias}",
				$"Alias of {child.Subcommand.Name}. {child.Subcommand.Description}".TrimEnd(),
				flags,
				program);
		}
	}

	private async Task<Page[]> ReadPagesAsync(
		IReadOnlyList<Child> children,
		string pattern,
		CancellationToken cancellationToken) {

		using var gate = new SemaphoreSlim(Parallelism);

		return await Task.WhenAll(children.Select(async child => {
			await gate.WaitAsync(cancellationToken);

			try {
				return await ReadPageAsync(child.CommandText, pattern, cancellationToken);
			}
			finally {
				gate.Release();
			}
		}));
	}

	// Help usually exits non-zero (git -h exits 129) and often prints
	// to stderr, so both are read and the exit code ignored.
	private async Task<Page> ReadPageAsync(
		string commandText,
		string pattern,
		CancellationToken cancellationToken) {

		var commandLine = Expand(pattern, commandText)
			.Split(' ', StringSplitOptions.RemoveEmptyEntries);

		try {
			var captured = await ShellCommandRunner.CaptureAsync(
				commandLine,
				currentFolder.Folder,
				PageTimeout,
				cancellationToken);

			return new Page(
				commandText,
				captured.TimedOut ? null : HelpTextParser.Parse(captured.Text));
		}
		catch (Exception exception) when (
			exception is FileNotFoundException or System.ComponentModel.Win32Exception) {

			return new Page(commandText, null);
		}
	}

	private static string Expand(string pattern, string commandText) {
		return pattern.Replace("{command}", commandText, StringComparison.Ordinal);
	}
}
