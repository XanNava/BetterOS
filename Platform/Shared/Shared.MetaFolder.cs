using System.Collections.Concurrent;

namespace BetterOS.Shared;

// A folder's own BetterOS data (services, run logs, deleted workers, pasted images) lives in <folder>\.betteros.
// Before the rename it was <folder>\.alexander. Of() gives the .betteros path and, the first time a folder is
// asked about, renames an existing .alexander folder to .betteros so nothing already saved there is lost. If the
// rename fails (something has it open) the old folder is used until the next start. The panels project keeps
// its own copy of this class (Shared\MetaFolder.cs): hot-built projects must not link files from outside.
public static class MetaFolder {
	public const string Name = ".betteros";
	public const string OldName = ".alexander";

	private static readonly ConcurrentDictionary<string, string> Resolved = new(StringComparer.OrdinalIgnoreCase);

	public static string Of(string folder) {
		if (Resolved.TryGetValue(folder, out var known)) {
			return known;
		}

		var current = Path.Combine(folder, Name);
		var old = Path.Combine(folder, OldName);

		if (!Directory.Exists(current) && Directory.Exists(old)) {
			try {
				Directory.Move(old, current);
			}
			catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
				// In use: keep working from the old folder and try the rename again next start.
				return Directory.Exists(current) ? current : old;
			}
		}

		Resolved[folder] = current;
		return current;
	}
}
