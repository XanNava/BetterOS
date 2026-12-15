namespace Alexander.Core;

// The one piece of session-like state this app has: which folder /ls,
// /cat, /make, /run, /exec (and friends) currently apply to. Persisted to
// AppState.CurrentFolder (see CommandLayer.StartAsync/FileCommandHandlers)
// so it survives a relaunch or a /rebuild without needing anything
// resembling the old app's session-resume mechanism.
//
// Service layers see it read-only through ICurrentFolder.
//
// AppState.CurrentFolder is one file for every Shell, so it's only where a
// NEW Shell starts. Each Shell process also keeps its own folder (a process
// environment variable): a Core reload (/rebuild, a saved source change)
// stays where that Shell was, rather than jumping to whichever folder
// another Shell went to last.
public sealed class CurrentFolderState : ICurrentFolder {
	public const string ProcessVariable = "ALEXANDER_SHELL_FOLDER";

	private string folder = "";

	public string Folder {
		get => folder;
		set {
			folder = value;

			if (!string.IsNullOrWhiteSpace(value)) {
				Environment.SetEnvironmentVariable(ProcessVariable, value, EnvironmentVariableTarget.Process);
			}
		}
	}

	// This Shell's folder from before a Core reload; null in a new Shell.
	public static string? ThisShell =>
		Environment.GetEnvironmentVariable(ProcessVariable, EnvironmentVariableTarget.Process) is { Length: > 0 } kept && Directory.Exists(kept)
			? kept
			: null;
}
