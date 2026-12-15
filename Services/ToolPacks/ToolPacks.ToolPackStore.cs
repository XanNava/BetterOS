using System.Collections.Concurrent;
using System.Text.Json;

using Alexander.Services.Contracts;
using Alexander.Shared;

namespace Alexander.Services.ToolPacks;

// A tool pack: what Alexander knows about one external program's
// command line, in the same CommandDefinition/CommandFlag templates the
// shell layer uses for its own commands. Text is the full command as
// typed, starting with the program ("git", "git commit", "git remote
// add"). Packs only drive completion for "?" input; running the command
// is always left to the program itself, so a pack that's missing a flag
// never stops anyone using it.
//
// Usually learned from the program's help (ToolPackLearner), but it's
// a plain JSON file - hand-written or edited packs work the same way,
// for programs whose help can't be parsed.
public sealed record ToolPack(
	string Command,
	string HelpPattern,
	DateTimeOffset LearnedAt,
	IReadOnlyList<CommandDefinition> Commands);

public interface IToolPackStore {
	string Folder { get; }

	// command is the program as typed: "git", "git.exe", "./tools/x".
	// Synchronous and cached - completion calls it on every keystroke.
	ToolPack? Find(string command);

	IReadOnlyList<ToolPack> All();

	Task<string> SaveAsync(ToolPack pack, CancellationToken cancellationToken);

	bool Remove(string command);

	// The name a pack is stored under: file name only, lower case, and
	// on Windows without .exe/.cmd/.bat, so "Git.exe" and "git" match.
	static string Key(string command) {
		var name = Path.GetFileName(command.Trim());

		if (OperatingSystem.IsWindows()
			&& Path.GetExtension(name).ToLowerInvariant() is ".exe" or ".cmd" or ".bat" or ".com") {

			name = Path.GetFileNameWithoutExtension(name);
		}

		return name.ToLowerInvariant();
	}
}

internal sealed class ToolPackStore(AppPaths paths) : IToolPackStore {
	private sealed record Entry(DateTime WrittenAt, ToolPack? Pack);

	private readonly ConcurrentDictionary<string, Entry> cache = new();

	public string Folder => paths.ToolPacksFolder;

	public ToolPack? Find(string command) {
		var key = IToolPackStore.Key(command);

		if (key.Length == 0) {
			return null;
		}

		var path = PathFor(key);

		if (!File.Exists(path)) {
			cache.TryRemove(key, out _);
			return null;
		}

		// Re-read only when the file changed, so a hand edit is picked
		// up on the next keystroke without a reload command.
		var writtenAt = File.GetLastWriteTimeUtc(path);

		if (cache.TryGetValue(key, out var cached) && cached.WrittenAt == writtenAt) {
			return cached.Pack;
		}

		var pack = Read(path);
		cache[key] = new Entry(writtenAt, pack);

		return pack;
	}

	public IReadOnlyList<ToolPack> All() {
		if (!Directory.Exists(Folder)) {
			return [];
		}

		return Directory.EnumerateFiles(Folder, "*.json")
			.Select(path => Find(Path.GetFileNameWithoutExtension(path)))
			.OfType<ToolPack>()
			.OrderBy(pack => pack.Command, StringComparer.OrdinalIgnoreCase)
			.ToArray();
	}

	public async Task<string> SaveAsync(ToolPack pack, CancellationToken cancellationToken) {
		var path = PathFor(IToolPackStore.Key(pack.Command));
		await JsonFiles.WriteAsync(path, pack, cancellationToken);
		return path;
	}

	public bool Remove(string command) {
		var key = IToolPackStore.Key(command);
		var path = PathFor(key);

		cache.TryRemove(key, out _);

		if (!File.Exists(path)) {
			return false;
		}

		File.Delete(path);
		return true;
	}

	private string PathFor(string key) {
		return Path.Combine(Folder, JsonFiles.SafeFileName(key) + ".json");
	}

	// A broken hand edit shouldn't break completion for every other
	// program - it just means no pack for this one until it's fixed.
	private static ToolPack? Read(string path) {
		try {
			return JsonSerializer.Deserialize<ToolPack>(File.ReadAllText(path), JsonFiles.Options);
		}
		catch (Exception exception) when (exception is JsonException or IOException or NotSupportedException) {
			return null;
		}
	}
}
