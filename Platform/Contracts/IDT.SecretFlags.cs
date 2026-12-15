using System.Text.RegularExpressions;

namespace Alexander.Services.Contracts;

// Flags whose value is a secret (an API key). Nothing that records a
// command - the logs, .terminal.log, the echo, command history - should
// ever hold one, so:
//
//   Redact      "--api-key=sk-..." / "--api-key sk-..." -> "--api-key=(hidden)"
//   NeedsPrompt the flag is there with no value ("/ai set --id x --api-key"):
//               the front end (GUI, console Shell) asks for it, hidden,
//   Fill        and puts the answer in before the command runs - recording
//               the command as typed, without it.
//
// --api-key-env (the NAME of a variable) isn't a secret and is left alone.
// The GUI has a copy of this (Gui.Secrets.cs) - it doesn't reference
// Contracts; keep the two patterns the same.
public static class SecretFlags {
	public const string Hidden = "(hidden)";

	// --api-key, then = or spaces, then a quoted or plain value that isn't the next flag.
	private static readonly Regex WithValue = new(
		"""(?<flag>--api-key)(?![\w-])(?<sep>=|\s+)(?!--)(?<value>"(?:\\"|[^"])*"|'(?:\\'|[^'])*'|[^\s"']+)""",
		RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

	// --api-key with nothing after it, or with the next flag right after.
	private static readonly Regex Bare = new(
		"""--api-key(?![\w=-])(?=\s+--|\s*$)""",
		RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

	public static string Redact(string text) {
		return string.IsNullOrEmpty(text) ? text : WithValue.Replace(text, match =>
			match.Groups["value"].Value == Hidden ? match.Value : $"{match.Groups["flag"].Value}={Hidden}");
	}

	public static bool NeedsPrompt(string text) {
		return !string.IsNullOrEmpty(text) && Bare.IsMatch(text);
	}

	// The command with the secret in place of the bare flag, quoted (the
	// parser reads \" inside quotes as a quote).
	public static string Fill(string text, string secret) {
		var quoted = "\"" + secret.Trim().Replace("\"", "\\\"") + "\"";
		return Bare.Replace(text, $"--api-key={quoted}", 1);
	}
}
