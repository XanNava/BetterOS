using Alexander.Contracts;
using Alexander.Services.Contracts;
using Alexander.Shared;

namespace Alexander.Services.ToolPacks;

// Manages tool packs: "/tool learn --command=git" reads git's help into
// a pack, and from then on "?git " completes git's subcommands and
// flags. Registered by AddAlexanderToolPacks.
public sealed class ToolPackCommandLayer(
	IToolPackStore store,
	ToolPackLearner learner,
	IOutputWriter output) : IServiceCommandLayer {

	private delegate Task<DtResult> Handler(
		ToolPackCommandLayer self,
		ParsedCommand command,
		CancellationToken cancellationToken);

	private sealed record Entry(CommandDefinition Definition, Handler Run);

	private static readonly Entry[] Entries = [
		new(
			new CommandDefinition("learn", "Reads a program's help into a tool pack, for ? completion. Runs its help command once per subcommand.", [
				new("--command", "Program to learn, e.g. git or dotnet."),
				new("--depth", $"Subcommand levels to read help for, 0-{ToolPackLearner.MaxDepth}; default 1."),
				new("--help-pattern", "How to ask for help; default \"{command} --help\" (git uses \"{command} -h\").")
			]),
			(self, command, ct) => self.LearnAsync(command, ct)),

		new(
			new CommandDefinition("list", "Lists learned tool packs.", []),
			(self, _, _) => Task.FromResult(self.List())),

		new(
			new CommandDefinition("show", "Shows a pack's commands and flags.", [
				new("--command", "Program, or a subcommand to show only that part, e.g. \"git remote\".")
			]),
			(self, command, _) => Task.FromResult(self.Show(command))),

		new(
			new CommandDefinition("remove", "Deletes a tool pack.", [
				new("--command", "Program whose pack to delete."),
				new("--confirm", "Required to actually delete.", IsBoolean: true)
			]),
			(self, command, _) => Task.FromResult(self.Remove(command)))
	];

	private static readonly IReadOnlyDictionary<string, Handler> Handlers =
		Entries.ToDictionary(
			entry => entry.Definition.Text,
			entry => entry.Run,
			StringComparer.OrdinalIgnoreCase);

	public string Name => "tool";

	public string Description => "Tool packs: subcommand and flag completion for external programs run with ?.";

	public IReadOnlyList<CommandDefinition> Commands { get; } =
		[.. Entries.Select(entry => entry.Definition)];

	public Task<DtResult> ExecuteAsync(
		ParsedCommand command,
		CancellationToken cancellationToken) {

		return Handlers.TryGetValue(command.Text, out var handler)
			? handler(this, command, cancellationToken)
			: throw new InvalidOperationException(
				$"ToolPackCommandLayer cannot handle '{command.Text}'.");
	}

	private async Task<DtResult> LearnAsync(
		ParsedCommand command,
		CancellationToken cancellationToken) {

		var program = command.Required("--command").Trim();
		var depth = 1;

		if (command.Flags.TryGetValue("--depth", out var depthText)
			&& (!int.TryParse(depthText, out depth) || depth < 0 || depth > ToolPackLearner.MaxDepth)) {

			throw new CommandValidationException(
				$"--depth must be a whole number from 0 to {ToolPackLearner.MaxDepth}.");
		}

		command.Flags.TryGetValue("--help-pattern", out var helpPattern);

		var pack = await learner.LearnAsync(program, depth, helpPattern, cancellationToken);
		var path = await store.SaveAsync(pack, cancellationToken);

		output.WriteLine(
			$"Learned {pack.Command}: {pack.Commands.Count} command(s), " +
			$"{pack.Commands.Sum(definition => definition.Flags.Count)} flag(s).");
		output.WriteLine($"Saved to {path} - edit it to fix or add anything the help didn't show.");
		output.WriteLine($"Try ?{pack.Command} and Tab.");

		return DtResult.Continue();
	}

	private DtResult List() {
		var packs = store.All();

		if (packs.Count == 0) {
			output.WriteLine("No tool packs yet. Learn one with /tool learn --command=<program>.");
			return DtResult.Continue();
		}

		foreach (var pack in packs) {
			output.WriteLine(
				$"  {pack.Command}  {pack.Commands.Count} command(s), " +
				$"learned {pack.LearnedAt:yyyy-MM-dd} with \"{pack.HelpPattern}\"");
		}

		output.WriteLine($"Packs live in {store.Folder}.");
		return DtResult.Continue();
	}

	private DtResult Show(ParsedCommand command) {
		var commandText = string.Join(' ', command.Required("--command")
			.Split(' ', StringSplitOptions.RemoveEmptyEntries));

		var program = commandText.Split(' ')[0];

		var pack = store.Find(program)
			?? throw new CommandValidationException(
				$"No tool pack for {program}. Learn one with /tool learn --command={program}.");

		// The program's own name as stored, then whatever was typed after it.
		var shown = pack.Command + commandText[program.Length..];

		var matching = pack.Commands
			.Where(definition =>
				definition.Text.Equals(shown, StringComparison.OrdinalIgnoreCase)
				|| definition.Text.StartsWith($"{shown} ", StringComparison.OrdinalIgnoreCase))
			.ToArray();

		if (matching.Length == 0) {
			throw new CommandValidationException($"The {pack.Command} pack has no command '{shown}'.");
		}

		foreach (var definition in matching) {
			output.WriteLine(string.IsNullOrEmpty(definition.Description)
				? definition.Text
				: $"{definition.Text}  {definition.Description}");

			foreach (var flag in definition.Flags ?? []) {
				var value = flag.IsBoolean ? "" : " <value>";
				output.WriteLine($"    {flag.Text}{value}  {flag.Description}");
			}
		}

		return DtResult.Continue();
	}

	private DtResult Remove(ParsedCommand command) {
		var program = command.Required("--command").Trim();

		if (!command.Flags.ContainsKey("--confirm")) {
			throw new CommandValidationException(
				$"This deletes the {program} tool pack - add --confirm to proceed.");
		}

		output.WriteLine(store.Remove(program)
			? $"Deleted the {program} tool pack."
			: $"There is no {program} tool pack.");

		return DtResult.Continue();
	}
}
