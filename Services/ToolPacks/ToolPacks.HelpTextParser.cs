using System.Text.RegularExpressions;

using Alexander.Services.Contracts;

namespace Alexander.Services.ToolPacks;

// Reads one page of a program's help output into subcommands and flags.
// There's no standard for help text, so this follows the layout most
// CLI frameworks share - GNU getopt, git's parse-options, .NET's
// System.CommandLine, Go's Cobra, Rust's clap:
//
//   Commands:                          <- a header at column 0 mentioning
//     build, b    Compile the project     "command" starts a command list
//     run         Run it               <- name(s), 2+ spaces, description
//
//   Options:                           <- "option"/"flag"/"argument"/
//     -o, --output <DIR>  Where to...     "usage" ends it
//     -v, --[no-]verbose  Say more     <- flags are read anywhere
//
// Anything that doesn't fit is skipped rather than guessed at; a pack
// can always be finished by hand.
public static partial class HelpTextParser {
	public sealed record Subcommand(string Name, IReadOnlyList<string> Aliases, string Description);

	public sealed record Result(IReadOnlyList<Subcommand> Subcommands, IReadOnlyList<CommandFlag> Flags);

	public static Result Parse(string helpText) {
		var lines = AnsiEscape().Replace(helpText, "")
			.Replace("\r", "")
			.Replace("\t", "    ")
			.Split('\n');

		var subcommands = new List<Subcommand>();
		var flags = new Dictionary<string, CommandFlag>(StringComparer.Ordinal);

		var inCommandList = false;
		int? commandIndent = null;

		for (var index = 0; index < lines.Length; index++) {
			var line = lines[index].TrimEnd();
			var trimmed = line.TrimStart();

			if (trimmed.Length == 0) {
				continue;
			}

			var indent = line.Length - trimmed.Length;

			if (trimmed.StartsWith('-')) {
				foreach (var flag in ParseFlagLine(trimmed, NextLineDescription(lines, index, indent))) {
					flags.TryAdd(flag.Text, flag);
				}

				continue;
			}

			if (indent == 0) {
				var header = trimmed.ToLowerInvariant();

				if (header.StartsWith("usage")
					|| header.Contains("option")
					|| header.Contains("flag")
					|| header.Contains("argument")) {

					inCommandList = false;
				} else if (header.Contains("command")) {
					inCommandList = true;
					commandIndent = null;
				}

				// Any other header (git groups its commands under ones
				// like "start a working area") leaves the list as it was.
				continue;
			}

			// Only lines at the list's own indent: deeper ones are a
			// description wrapped onto the next line.
			if (inCommandList && (commandIndent is null || indent == commandIndent)) {
				var parsed = ParseCommandLine(trimmed);

				if (parsed.Count > 0) {
					commandIndent = indent;
					subcommands.AddRange(parsed);
				}
			}
		}

		return new Result(
			subcommands
				.DistinctBy(subcommand => subcommand.Name, StringComparer.Ordinal)
				.ToArray(),
			[.. flags.Values]);
	}

	// "-m, --message <message>  commit message" -> --message (takes a
	// value), described as "(-m) commit message". A flag with only a
	// short form keeps it as its name. "--[no-]verify" gives both
	// --verify and --no-verify. Any name longer than one letter counts
	// as a long form, however many dashes (dotnet's "-verbosity"), and
	// clap's "--verbose..." (repeatable) is just --verbose.
	private static IEnumerable<CommandFlag> ParseFlagLine(string trimmed, string? nextLine) {
		var gap = DescriptionGap().Match(trimmed);
		var spec = gap.Success ? trimmed[..gap.Index] : trimmed;
		var description = gap.Success ? trimmed[(gap.Index + gap.Length)..] : nextLine ?? "";

		var names = FlagName().Matches(spec);

		if (names.Count == 0) {
			yield break;
		}

		var longNames = names.Where(name => name.Groups["name"].Value.TrimEnd('.').Length > 1).ToArray();
		var shortNames = names.Except(longNames).ToArray();
		var last = names[^1];

		// What follows the last name says whether it takes a value:
		// "<file>", "=<n>", "FILE", "{a,b}" do; an optional "[=<when>]"
		// doesn't need one, so the flag works bare.
		var rest = spec[(last.Index + last.Length)..];
		var isBoolean = rest.TrimStart().StartsWith('[') || !TakesValue().IsMatch(rest);

		if (longNames.Length == 0) {
			foreach (var shortName in shortNames) {
				yield return new CommandFlag(shortName.Value, description, isBoolean);
			}

			yield break;
		}

		if (shortNames.Length > 0) {
			var shorts = string.Join(", ", shortNames.Select(shortName => shortName.Value));
			description = $"({shorts}) {description}".TrimEnd();
		}

		foreach (var longName in longNames) {
			var dashes = longName.Groups["dashes"].Value;
			var name = longName.Groups["name"].Value.TrimEnd('.');

			yield return new CommandFlag(dashes + name, description, isBoolean);

			if (longName.Groups["negatable"].Success) {
				yield return new CommandFlag($"{dashes}no-{name}", description, IsBoolean: true);
			}
		}
	}

	// Some programs put a flag's description on the line below it.
	private static string? NextLineDescription(string[] lines, int index, int indent) {
		if (index + 1 >= lines.Length) {
			return null;
		}

		var next = lines[index + 1].TrimEnd();
		var trimmed = next.TrimStart();

		return trimmed.Length > 0
			&& next.Length - trimmed.Length > indent
			&& !trimmed.StartsWith('-')
				? trimmed
				: null;
	}

	private static IReadOnlyList<Subcommand> ParseCommandLine(string trimmed) {
		var match = CommandLine().Match(trimmed);

		if (match.Success) {
			var names = match.Groups["names"].Value
				.Split([',', '|'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

			return [new Subcommand(names[0], names[1..], match.Groups["description"].Value)];
		}

		// npm-style: a bare, comma-separated list of names.
		if (CommandList().IsMatch(trimmed)) {
			return trimmed
				.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
				.Select(name => new Subcommand(name, [], ""))
				.ToArray();
		}

		return [];
	}

	[GeneratedRegex(@"\x1B\[[0-9;?]*[A-Za-z]")]
	private static partial Regex AnsiEscape();

	[GeneratedRegex(@"\s{2,}")]
	private static partial Regex DescriptionGap();

	[GeneratedRegex(@"(?<![\w-])(?<dashes>--?)(?<negatable>\[no-\])?(?<name>[A-Za-z0-9?][\w.-]*)")]
	private static partial Regex FlagName();

	[GeneratedRegex(@"^(=|:|\s+)?\s*(<|\{|[A-Z][A-Z0-9_-]*\b)")]
	private static partial Regex TakesValue();

	[GeneratedRegex(@"^(?<names>[A-Za-z][\w:.-]*(?:\s*[,|]\s*[A-Za-z][\w:.-]*)*)\*?\s{2,}(?<description>\S.*)$")]
	private static partial Regex CommandLine();

	[GeneratedRegex(@"^[a-z][\w-]*(?:,\s*[a-z][\w-]*)+,?$")]
	private static partial Regex CommandList();
}
