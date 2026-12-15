using Alexander.Services.Contracts;

namespace Alexander.Services.ToolPacks;

// Completion for an external program's command line from its pack: the
// next subcommand, or a flag of the deepest subcommand typed so far.
// Flags are completed in the program's own syntax ("--message", then a
// space and the value), not Alexander's "--flag=value".
public static class ToolPackCompleter {
	// text is the command line without the leading "?", e.g. "git com".
	// Every candidate is a full replacement for text.
	public static IReadOnlyList<string> Complete(ToolPack pack, string text) {
		var lastSpace = text.LastIndexOf(' ');

		// Still typing the program name - not this pack's job.
		if (lastSpace < 0) {
			return [];
		}

		var prefix = text[..(lastSpace + 1)];
		var currentWord = text[(lastSpace + 1)..];
		var words = prefix.Split(' ', StringSplitOptions.RemoveEmptyEntries);

		// DistinctBy: a hand-edited pack may repeat an entry.
		var byText = pack.Commands
			.DistinctBy(definition => definition.Text, StringComparer.OrdinalIgnoreCase)
			.ToDictionary(
				definition => definition.Text,
				StringComparer.OrdinalIgnoreCase);

		// Follow subcommands for as long as the typed words are ones;
		// the first that isn't (a flag, a file name) ends the chain.
		var commandText = pack.Command;
		var consumed = 1;

		while (consumed < words.Length
			&& byText.ContainsKey($"{commandText} {words[consumed]}")) {

			commandText = $"{commandText} {words[consumed]}";
			consumed++;
		}

		if (!byText.TryGetValue(commandText, out var definition)) {
			return [];
		}

		var flags = CompleteFlags(definition, words, prefix, currentWord);

		if (currentWord.StartsWith('-')) {
			return flags;
		}

		// A subcommand can only come straight after its parent, before
		// any arguments.
		var subcommands = consumed == words.Length
			? pack.Commands
				.Select(candidate => candidate.Text)
				.Where(candidateText =>
					candidateText.StartsWith($"{commandText} ", StringComparison.OrdinalIgnoreCase)
					&& candidateText.IndexOf(' ', commandText.Length + 1) < 0)
				.Select(candidateText => candidateText[(commandText.Length + 1)..])
				.Where(name => name.StartsWith(currentWord, StringComparison.OrdinalIgnoreCase))
				.OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
				.Select(name => prefix + name)
				.ToArray()
			: [];

		// Nothing typed yet for this word: subcommands first, then flags,
		// as the shell layer does for its own commands.
		return currentWord.Length == 0
			? [.. subcommands, .. flags]
			: subcommands;
	}

	private static IReadOnlyList<string> CompleteFlags(
		CommandDefinition definition,
		string[] words,
		string prefix,
		string currentWord) {

		var alreadyUsed = words
			.Where(word => word.StartsWith('-'))
			.Select(word => word.Split('=')[0])
			.ToHashSet(StringComparer.Ordinal);

		// Flags is null when a hand-written entry leaves it out.
		return (definition.Flags ?? [])
			.Where(flag =>
				flag.Text.StartsWith(currentWord, StringComparison.Ordinal)
				&& !alreadyUsed.Contains(flag.Text))
			.OrderBy(flag => flag.Text, StringComparer.Ordinal)
			.Select(flag => prefix + flag.Text)
			.ToArray();
	}
}
