using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace BetterOS.Core;

// The file tools an AI step can use (Anthropic tool use), only inside the
// step's folders (roots): the worker's folder, folder variables, and
// folders named in the instruction or your answers.
// - Looking: list a folder, read a file (text with line numbers; images and
//   PDFs as themselves, for the AI to see), search files for text. What's
//   returned counts toward per-step limits, so a step can't read a whole drive.
// - Making: create a folder, write a new file, copy a file or folder to a
//   new place, edit a file this step made.
// - Permissions (AiFilePermissions; unsafe mode = all) say where it may
//   create, overwrite, edit, rename, move and delete: inside AI folders
//   (internal: folders AI steps made, marked with MarkerName) and/or
//   anywhere else (external). Each change is backed up first (BetterOS's
//   trash folder), so it can be put back.
// - Running: run a command line in one of the folders (builds, tests, git).
//   Not undoable.
// Changes lists how to undo each change, newest last; AiAsker puts them on
// /undo as one step.
internal sealed partial class AiFileTools(IReadOnlyList<string> roots, AiFilePermissions? permissions = null, string? trashRoot = null, CancellationToken cancellationToken = default) {
	private readonly AiFilePermissions may = permissions ?? AiFilePermissions.Default;

	private static readonly HashSet<string> SkippedFolders = new(StringComparer.OrdinalIgnoreCase) {
		".git", ".vs", ".idea", "bin", "obj", "node_modules", "packages", "Library", "Temp", "Logs", "UserSettings", "Build", "Builds", "__pycache__"
	};

	private static readonly Dictionary<string, string> ImageTypes = new(StringComparer.OrdinalIgnoreCase) {
		[".png"] = "image/png", [".jpg"] = "image/jpeg", [".jpeg"] = "image/jpeg", [".gif"] = "image/gif", [".webp"] = "image/webp"
	};

	private readonly List<string> allowed = roots
		.Where(root => !string.IsNullOrWhiteSpace(root) && Directory.Exists(root))
		.Select(root => Path.GetFullPath(root).TrimEnd('\\', '/'))
		.Distinct(StringComparer.OrdinalIgnoreCase)
		.ToList();

	// Files this step made or copied: it may always change these.
	private readonly HashSet<string> own = new(StringComparer.OrdinalIgnoreCase);
	private readonly List<Change> changes = [];

	// What it looked at, made and ran, for the step's output ("read
	// Assets\X.cs, lines 1-400 of 812", "created Packages\x\package.json").
	public List<string> Log { get; } = [];

	// The files it made or changed, for the step's file log: full path and
	// what happened ("created", "copied", "edited, replaced"...), in the order
	// first touched.
	private readonly List<(string Path, List<string> Actions)> touched = [];

	// Per step: about 150,000 tokens of file text, all calls together.
	public const int MaxCharsPerStep = 600_000;

	// Per step, for copies: files and bytes, all copies together.
	public const int MaxCopyFiles = 5000;
	public const long MaxCopyBytes = 500L * 1024 * 1024;
	private const int MaxWriteChars = 1_000_000;

	// Images and PDFs: sent whole (base64), and resent every round, so the
	// request stays under the API's 32 MB.
	private const long MaxImageBytes = 3_750_000;
	private const long MaxMediaBytesPerStep = 15_000_000;
	private const int MaxPdfPagesPerStep = 100;
	private const int TokensPerPdfPage = 2500;

	private const int DefaultCommandSeconds = 120;
	private const int MaxCommandSeconds = 600;
	private const int MaxCommandOutput = 30_000;

	private const int MaxReadLines = 2000;
	private const int DefaultReadLines = 400;
	private const int MaxFileBytes = 5_000_000;
	private const int MaxMatches = 150;
	private const int MaxSearchFiles = 5000;
	private const int MaxListed = 400;
	private const int MaxFilesPerFolder = 40;

	private int used;
	private int copiedFiles;
	private long copiedBytes;
	private long mediaBytes;
	private int pdfPages;

	// One change and how to undo it: Undo returns null when done, else why
	// it was left (it changed since, something new is in the way).
	public sealed record Change(string Path, Func<string?> Undo);

	public IReadOnlyList<Change> Changes => [.. changes];

	public IReadOnlyList<(string Path, string Action)> Files =>
		touched.Select(file => (file.Path, string.Join(", ", file.Actions))).ToList();

	private void NoteFile(string path, string action) {
		var index = touched.FindIndex(file => string.Equals(file.Path, path, StringComparison.OrdinalIgnoreCase));

		if (index < 0) {
			touched.Add((path, [action]));
		} else if (!touched[index].Actions.Contains(action)) {
			touched[index].Actions.Add(action);
		}
	}

	public IReadOnlyList<string> Roots => allowed;

	public bool HasRoots => allowed.Count > 0;

	public AiFilePermissions Permissions => may;

	// Images and PDFs in the conversation: their base64 length (to leave out
	// of the size estimate) and roughly what they cost in tokens instead.
	public long MediaDataChars { get; private set; }

	public int MediaTokens { get; private set; }

	public static JsonArray Definitions(AiFilePermissions? permissions = null) {
		var may = permissions ?? AiFilePermissions.Default;

		static JsonObject Tool(string name, string description, JsonObject properties, params string[] required) {
			return new JsonObject {
				["name"] = name,
				["description"] = description,
				["input_schema"] = new JsonObject {
					["type"] = "object",
					["properties"] = properties,
					["required"] = new JsonArray(required.Select(item => (JsonNode)item).ToArray())
				}
			};
		}

		static JsonObject Property(string type, string description) => new() { ["type"] = type, ["description"] = description };

		var tools = new JsonArray {
			Tool("list_folder",
				"Lists a folder's subfolders and files (names and sizes), a few levels deep. Build output and caches (bin, obj, .git, Library...) aren't walked, and Unity .meta files are left out.",
				new JsonObject {
					["path"] = Property("string", "The folder: an absolute path, or relative to the first allowed folder."),
					["depth"] = Property("integer", "How many levels to go down, 1-4 (default 2).")
				}, "path"),
			Tool("read_file",
				"Reads a file. Text comes with line numbers; long files come in parts (give start_line to read on). Images (png, jpg, gif, webp) and PDFs come as themselves, so you can see them.",
				new JsonObject {
					["path"] = Property("string", "The file: an absolute path, or relative to the first allowed folder."),
					["start_line"] = Property("integer", "First line to read (default 1)."),
					["max_lines"] = Property("integer", $"How many lines (default {DefaultReadLines}, at most {MaxReadLines}).")
				}, "path"),
			Tool("find_in_files",
				"Searches the text files under a folder for a word or phrase (not case-sensitive) and returns each match as path:line: text. Use it to find where a class, method or asset is defined or used.",
				new JsonObject {
					["path"] = Property("string", "The folder to search under."),
					["text"] = Property("string", "What to look for."),
					["file_pattern"] = Property("string", "Which files, like *.cs or *.asset (default: all text files).")
				}, "path", "text"),
			Tool("create_folder",
				"Creates a new folder (and any missing folders above it). Does nothing if it already exists. " +
				"A new folder made in a folder that isn't inside an AI folder becomes an AI folder (only one per folder), and everything in it is internal.",
				new JsonObject {
					["path"] = Property("string", "The new folder: an absolute path, or relative to the first allowed folder.")
				}, "path"),
			Tool("write_file",
				(may.Overwrite.Any
					? $"Writes a text file (folders above it are created), replacing it if it exists - the old one is backed up; replacing is allowed {may.Overwrite.Describe()}."
					: "Writes a NEW text file (folders above it are created). It can't overwrite a file that already exists - except one you made earlier in this step.") +
				$" Making new files is allowed {may.Create.Describe()}. To change part of a file, prefer edit_file.",
				new JsonObject {
					["path"] = Property("string", "The file: an absolute path, or relative to the first allowed folder."),
					["content"] = Property("string", "The whole text of the file.")
				}, "path", "content"),
			Tool("copy_path",
				$"Copies a file, or a folder with everything in it (Unity .meta files included), to a new place. The destination must not exist yet. At most {MaxCopyFiles:N0} files / {MaxCopyBytes / (1024 * 1024)} MB per step.",
				new JsonObject {
					["from"] = Property("string", "The file or folder to copy."),
					["to"] = Property("string", "Where the copy goes - its full new path (not the folder to put it in).")
				}, "from", "to"),
			Tool("edit_file",
				(may.Edit.Any
					? $"Replaces text in a text file (the old version is backed up). Allowed {may.Edit.Describe()}, and always in files you made this step."
					: "Replaces text in a file you made or copied earlier in this step (never in the user's own files).") +
				" old_text must appear exactly once, unless replace_all is true.",
				new JsonObject {
					["path"] = Property("string", "The file to edit."),
					["old_text"] = Property("string", "The exact text to replace, including whitespace."),
					["new_text"] = Property("string", "What to put instead (empty to remove it)."),
					["replace_all"] = Property("boolean", "Replace every occurrence (default false).")
				}, "path", "old_text", "new_text"),
			Tool("run_command",
				"Runs a command line (Windows cmd) in one of the allowed folders and returns its exit code and output (stdout and stderr; the end, if it's long). For builds, tests, git and other tools. It can't be undone" +
				(may.IsAll ? "." : ". Don't use it to make or change files where this worker's permissions (in the system prompt) don't allow it.") +
				" Nothing can be typed into it, so use non-interactive options.",
				new JsonObject {
					["command"] = Property("string", "The command line, like: dotnet build MyApp.csproj"),
					["folder"] = Property("string", "The folder to run it in (default: the first allowed folder)."),
					["timeout_seconds"] = Property("integer", $"Stop it after this long (default {DefaultCommandSeconds}, at most {MaxCommandSeconds}).")
				}, "command")
		};

		if (may.MayMoveOrRename) {
			tools.Add(Tool("move_path",
				$"Moves or renames a file or folder. Renaming (same folder) is allowed {may.Rename.Describe()}; moving to another folder {may.Move.Describe()} (and the new place must allow making things there). " +
				"Always allowed for what you made this step. The destination must not exist yet.",
				new JsonObject {
					["from"] = Property("string", "The file or folder to move."),
					["to"] = Property("string", "Its full new path.")
				}, "from", "to"));
		}

		if (may.Delete.Any) {
			tools.Add(Tool("delete_path",
				$"Deletes a file or folder (with everything in it). It goes to BetterOS's trash folder, so the user can get it back. Allowed {may.Delete.Describe()}.",
				new JsonObject {
					["path"] = Property("string", "The file or folder to delete.")
				}, "path"));
		}

		return tools;
	}

	// Runs one tool call: the result (text, or blocks for an image or PDF),
	// or an error the AI can act on.
	public async Task<(JsonNode Content, bool IsError)> RunAsync(string name, JsonObject? input) {
		newAiFolder = null;

		try {
			switch (name) {
				case "create_folder": return (CreateFolder(ResolveNew(Text(input, "path"))), false);
				case "write_file": return (WriteFile(ResolveNew(Text(input, "path")), Text(input, "content")), false);
				case "copy_path": return (Copy(Resolve(Text(input, "from")), ResolveNew(Text(input, "to"))), false);
				case "edit_file": return (EditFile(Resolve(Text(input, "path")), Text(input, "old_text"), Text(input, "new_text"), Flag(input, "replace_all")), false);
				case "move_path": return (Move(Resolve(Text(input, "from")), ResolveNew(Text(input, "to"))), false);
				case "delete_path": return (Delete(Resolve(Text(input, "path"))), false);
			}

			if (used >= MaxCharsPerStep) {
				return ($"The reading limit for this step ({MaxCharsPerStep:N0} characters) is used up. Answer with what you have, saying what you couldn't check.", true);
			}

			if (name == "run_command") {
				return (Counted(await RunCommandAsync(Text(input, "command"), Text(input, "folder"), Math.Clamp(Number(input, "timeout_seconds") ?? DefaultCommandSeconds, 1, MaxCommandSeconds))), false);
			}

			if (name == "read_file" && Resolve(Text(input, "path")) is var file && Media(file) is { } media) {
				return (media, false);
			}

			var result = name switch {
				"list_folder" => ListFolder(Resolve(Text(input, "path")), Math.Clamp(Number(input, "depth") ?? 2, 1, 4)),
				"read_file" => ReadFile(Resolve(Text(input, "path")), Math.Max(1, Number(input, "start_line") ?? 1), Math.Clamp(Number(input, "max_lines") ?? DefaultReadLines, 1, MaxReadLines)),
				"find_in_files" => Find(Resolve(Text(input, "path")), Text(input, "text"), Text(input, "file_pattern")),
				_ => throw new ArgumentException($"There's no tool named {name}.")
			};

			return (Counted(result), false);
		}
		catch (Exception exception) when (exception is ArgumentException or IOException or UnauthorizedAccessException or System.Security.SecurityException or InvalidOperationException or System.ComponentModel.Win32Exception) {
			Log.Add($"(couldn't: {exception.Message})");
			return (exception.Message, true);
		}
	}

	// Over what's left of the reading limit: cut, and say so.
	private JsonNode Counted(string result) {
		var left = MaxCharsPerStep - used;

		if (result.Length > left) {
			result = result[..left] + "\n… (cut: the step's reading limit was reached)";
		}

		used += result.Length;
		return JsonValue.Create(result)!;
	}

	// --- paths ----------------------------------------------------------------

	// A path inside one of the allowed folders, or an error saying which they are.
	private string Resolve(string path) {
		if (allowed.Count == 0) {
			throw new ArgumentException("No folders are open to this step.");
		}

		var candidates = Path.IsPathRooted(path)
			? new List<string> { Path.GetFullPath(path) }
			: allowed.Select(root => Path.GetFullPath(Path.Combine(root, path))).ToList();

		foreach (var full in candidates) {
			var trimmed = full.TrimEnd('\\', '/');

			if (Inside(trimmed, orRoot: true) && (File.Exists(trimmed) || Directory.Exists(trimmed))) {
				return trimmed;
			}
		}

		throw new ArgumentException(Path.IsPathRooted(path) && !Inside(Path.GetFullPath(path).TrimEnd('\\', '/'), orRoot: true)
			? $"{path} is outside the folders open to this step: {string.Join("; ", allowed)}."
			: $"{path} wasn't found in {string.Join("; ", allowed)}.");
	}

	// A path for something new: inside an allowed folder (it needn't exist
	// yet), and not inside .git and the like.
	private string ResolveNew(string path) {
		if (allowed.Count == 0) {
			throw new ArgumentException("No folders are open to this step.");
		}

		if (string.IsNullOrWhiteSpace(path)) {
			throw new ArgumentException("A path is needed.");
		}

		var full = Path.GetFullPath(Path.IsPathRooted(path) ? path : Path.Combine(allowed[0], path)).TrimEnd('\\', '/');

		if (!Inside(full, orRoot: false)) {
			throw new ArgumentException($"{path} is outside the folders this step may write in: {string.Join("; ", allowed)}.");
		}

		CheckWritable(full);
		return full;
	}

	private bool Inside(string full, bool orRoot) {
		return allowed.Any(root => (orRoot && full.Equals(root, StringComparison.OrdinalIgnoreCase))
			|| full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));
	}

	private static void CheckWritable(string full) {
		if (full.Split(Path.DirectorySeparatorChar).Any(part => part is ".git" or ".vs" or ".betteros" or ".alexander")) {
			throw new ArgumentException($"{full} is inside a tool's own folder (.git, .vs, .betteros) - nothing is written there.");
		}

		if (Path.GetFileName(full).Equals(MarkerName, StringComparison.OrdinalIgnoreCase)) {
			throw new ArgumentException($"{full} is BetterOS's mark for an AI folder - it's left alone.");
		}
	}

	// --- AI folders (internal vs external) ------------------------------------------

	// The hidden file that marks an AI folder: a folder an AI step made.
	// Everything in one is internal; everything else is external.
	public const string MarkerName = ".alexander-ai";

	// Inside an AI folder (or one itself)? Looks up from the path (or the
	// nearest folder above it that exists), as far as the allowed folders go.
	private bool IsInternal(string path) {
		var directory = Directory.Exists(path) ? path : Path.GetDirectoryName(path);

		while (!string.IsNullOrEmpty(directory) && Inside(directory, orRoot: true)) {
			if (File.Exists(Path.Combine(directory, MarkerName))) {
				return true;
			}

			directory = Path.GetDirectoryName(directory);
		}

		// An allowed folder that's inside an AI folder itself.
		return !string.IsNullOrEmpty(directory) && HasMarkerAbove(directory);
	}

	private static bool HasMarkerAbove(string directory) {
		for (var current = directory; !string.IsNullOrEmpty(current); current = Path.GetDirectoryName(current)) {
			if (File.Exists(Path.Combine(current, MarkerName))) {
				return true;
			}
		}

		return false;
	}

	// The AI folder directly in this folder, if there is one (one per folder).
	private static string? AiFolderIn(string folder) {
		try {
			return Directory.EnumerateDirectories(folder).FirstOrDefault(child => File.Exists(Path.Combine(child, MarkerName)));
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
			return null;
		}
	}

	// The AI folders in (or holding) the allowed folders, a few levels down - for the system prompt.
	public IReadOnlyList<string> AiFolders() {
		var found = new List<string>();

		foreach (var root in allowed) {
			if (HasMarkerAbove(root)) {
				found.Add(root);
				continue;
			}

			var pending = new Queue<(string Folder, int Depth)>([(root, 0)]);

			while (pending.TryDequeue(out var item) && found.Count < 50) {
				IEnumerable<string> children;

				try {
					children = Directory.EnumerateDirectories(item.Folder).ToList();
				}
				catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
					continue;
				}

				foreach (var child in children) {
					var name = Path.GetFileName(child);

					if (File.Exists(Path.Combine(child, MarkerName))) {
						found.Add(child);
					} else if (item.Depth < 3 && !SkippedFolders.Contains(name) && !name.StartsWith('.')) {
						pending.Enqueue((child, item.Depth + 1));
					}
				}
			}
		}

		return found.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
	}

	// The folder that will become an AI folder when it's made (set by
	// CheckMayCreate, marked by EnsureFolder).
	private string? newAiFolder;

	// Before making something new at target (a file or folder that doesn't
	// exist yet): may it go there? Inside an AI folder needs Create -
	// internal. Outside one: a new folder there becomes an AI folder (one per
	// folder; needs Create - internal), else it needs Create - external.
	// asFolder: target itself is a folder to make.
	private void CheckMayCreate(string target, bool asFolder) {
		newAiFolder = null;

		// The nearest folder that's there already, and the first one to make
		// below it on the way to target (target itself for a folder).
		var existing = Path.GetDirectoryName(target);
		var first = asFolder ? target : null;

		while (!string.IsNullOrEmpty(existing) && !Directory.Exists(existing)) {
			first = existing;
			existing = Path.GetDirectoryName(existing);
		}

		if (string.IsNullOrEmpty(existing)) {
			throw new ArgumentException($"{target} isn't on a drive that's there.");
		}

		if (IsInternal(existing)) {
			if (!may.Create.Internal && !own.Contains(existing)) {
				throw new ArgumentException($"This worker's \"Create - internal\" permission is off, so nothing new can be made in {Short(existing)}. List it for the user in your TODO block (they can turn it on in the Permissions menu).");
			}

			return;
		}

		// Straight into an outside folder: external.
		if (first is null) {
			if (!may.Create.External && !own.Contains(existing)) {
				var ai = AiFolderIn(existing);
				throw new ArgumentException($"{Short(existing)} isn't inside an AI folder, and this worker's \"Create - external\" permission is off. " +
					(ai is not null
						? $"Put it inside the AI folder there, {Short(ai)}."
						: $"Make an AI folder there first (create_folder {Path.Combine(existing, "AI")}, or a better name) and put it inside.") +
					" Or list it for the user in your TODO block.");
			}

			return;
		}

		// A new folder in an outside folder: an AI folder, if that folder has none yet.
		var already = AiFolderIn(existing);

		if (already is null) {
			if (!may.Create.Internal && !may.Create.External) {
				throw new ArgumentException($"This worker's \"Create\" permissions are off, so no folder can be made in {Short(existing)}. List it for the user in your TODO block.");
			}

			if (may.Create.Internal) {
				newAiFolder = first;
			}

			return;
		}

		if (!may.Create.External) {
			throw new ArgumentException($"{Short(existing)} already has an AI folder, {Short(already)} - only one per folder, so work inside that one (or list it for the user in your TODO block).");
		}
	}

	// Writes the mark into a folder this step just made.
	private static void MarkAiFolder(string folder) {
		var marker = Path.Combine(folder, MarkerName);
		File.WriteAllText(marker, $"An AI folder: made by an BetterOS AI step on {DateTime.Now:yyyy-MM-dd HH:mm}. Everything in it counts as internal for AI step permissions.\n");
		File.SetAttributes(marker, File.GetAttributes(marker) | FileAttributes.Hidden);
	}

	// Before changing, moving or deleting something that was already there:
	// only when the worker's permissions allow it there (inside an AI folder
	// or not), or it's something this step made; never a root, a worker file
	// or a tool's own folder. scope: the permission for this kind of change;
	// permission: its name in the Permissions menu.
	private void CheckMayChange(string path, string what, AiScope scope, string permission) {
		CheckWritable(path);

		if (allowed.Any(root => path.Equals(root, StringComparison.OrdinalIgnoreCase))) {
			throw new ArgumentException($"{path} is one of the step's own folders - it can't be {what}.");
		}

		if (path.EndsWith(".wrk", StringComparison.OrdinalIgnoreCase)
			|| (Directory.Exists(path) && Directory.EnumerateFiles(path, "*.wrk", SearchOption.AllDirectories).Any())) {
			throw new ArgumentException($"{Short(path)} is or holds a worker file (.wrk) - BetterOS keeps those; change them in the Worker window.");
		}

		var inside = IsInternal(path);

		if (!scope.Allows(inside) && !own.Contains(path)) {
			var which = $"{permission} - {(inside ? "internal" : "external")}";
			throw new ArgumentException($"{Short(path)} is {(inside ? "inside an AI folder" : "outside any AI folder")}, and this worker's \"{which}\" permission is off, so it can't be {what}. " +
				$"Make a copy in an AI folder and change that, or list the change for the user in your TODO block (they can turn \"{which}\" on in the Permissions menu).");
		}
	}

	// "Assets\X.cs" when it's inside an allowed folder, else the full path.
	private string Short(string path) {
		var root = allowed.FirstOrDefault(root => path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));
		return root is null ? path : Path.GetRelativePath(root, path);
	}

	// --- looking ----------------------------------------------------------------

	private string ListFolder(string path, int depth) {
		if (!Directory.Exists(path)) {
			throw new ArgumentException($"{path} is a file, not a folder - use read_file.");
		}

		var lines = new StringBuilder($"{path}:");
		var queue = new Queue<(string Path, int Depth)>([(path, 0)]);
		var listed = 0;
		var more = 0;

		while (queue.Count > 0) {
			var (current, level) = queue.Dequeue();
			List<FileSystemInfo> entries;

			try {
				entries = new DirectoryInfo(current).EnumerateFileSystemInfos()
					.Where(entry => !entry.Attributes.HasFlag(FileAttributes.Hidden) && !entry.Attributes.HasFlag(FileAttributes.System))
					.Where(entry => !entry.Name.EndsWith(".meta", StringComparison.OrdinalIgnoreCase))
					.OrderBy(entry => entry is FileInfo)
					.ThenBy(entry => entry.Name, StringComparer.OrdinalIgnoreCase)
					.ToList();
			}
			catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
				lines.Append($"\n  {Path.GetRelativePath(path, current)}\\ (can't be listed: {exception.Message})");
				continue;
			}

			var files = entries.OfType<FileInfo>().ToList();
			var shown = files.Take(MaxFilesPerFolder).ToList();

			foreach (var entry in entries.Where(entry => entry is DirectoryInfo).Concat(shown)) {
				if (listed >= MaxListed) {
					more++;
					continue;
				}

				var relative = Path.GetRelativePath(path, entry.FullName);

				if (entry is DirectoryInfo directory) {
					var skipped = SkippedFolders.Contains(directory.Name);
					lines.Append($"\n  {relative}\\{(skipped ? "  (not listed: build output or cache)" : "")}");

					if (!skipped && level + 1 < depth) {
						queue.Enqueue((directory.FullName, level + 1));
					}
				} else if (entry is FileInfo file) {
					lines.Append($"\n  {relative}  ({file.Length:N0} bytes)");
				}

				listed++;
			}

			if (files.Count > shown.Count && listed < MaxListed) {
				var kinds = files.Skip(shown.Count)
					.GroupBy(file => file.Extension.Length > 0 ? file.Extension.ToLowerInvariant() : "(no extension)")
					.OrderByDescending(group => group.Count())
					.Select(group => $"{group.Count()} {group.Key}");

				lines.Append($"\n  {Path.GetRelativePath(path, current)}\\… {files.Count - shown.Count} more files ({string.Join(", ", kinds)})");
			}
		}

		if (more > 0) {
			lines.Append($"\n  … and {more} more entries (list a subfolder to see them)");
		}

		Log.Add($"listed {Short(path)} ({depth} level{(depth == 1 ? "" : "s")})");
		return lines.ToString();
	}

	// An image or PDF, as blocks the AI sees (null for anything else).
	private JsonArray? Media(string path) {
		var extension = Path.GetExtension(path);
		var isPdf = extension.Equals(".pdf", StringComparison.OrdinalIgnoreCase);

		if (Directory.Exists(path) || (!isPdf && !ImageTypes.ContainsKey(extension))) {
			return null;
		}

		var length = new FileInfo(path).Length;

		if (!isPdf && length > MaxImageBytes) {
			throw new ArgumentException($"{Short(path)} is {length:N0} bytes - images can be at most {MaxImageBytes:N0}.");
		}

		if (mediaBytes + length > MaxMediaBytesPerStep) {
			throw new ArgumentException($"{Short(path)} ({length:N0} bytes) would go over the {MaxMediaBytesPerStep / 1_000_000} MB of images and PDFs one step may look at ({mediaBytes:N0} bytes used).");
		}

		var bytes = File.ReadAllBytes(path);
		int tokens;
		string described;
		JsonObject block;
		var data = Convert.ToBase64String(bytes);

		if (isPdf) {
			var pages = PdfPages(bytes);

			if (pdfPages + pages > MaxPdfPagesPerStep) {
				throw new ArgumentException($"{Short(path)} has about {pages} pages - over the {MaxPdfPagesPerStep} PDF pages one step may look at ({pdfPages} used).");
			}

			pdfPages += pages;
			tokens = pages * TokensPerPdfPage;
			described = $"PDF, about {pages} page{(pages == 1 ? "" : "s")}";
			block = new JsonObject {
				["type"] = "document",
				["source"] = new JsonObject { ["type"] = "base64", ["media_type"] = "application/pdf", ["data"] = data }
			};
		} else {
			var (width, height) = ImageSize(bytes);
			tokens = ImageTokens(width, height);
			described = width > 0 ? $"image, {width}x{height}" : "image";
			block = new JsonObject {
				["type"] = "image",
				["source"] = new JsonObject { ["type"] = "base64", ["media_type"] = ImageTypes[extension], ["data"] = data }
			};
		}

		mediaBytes += length;
		MediaDataChars += data.Length;
		MediaTokens += tokens;
		Log.Add($"looked at {Short(path)} ({described})");

		return [
			new JsonObject { ["type"] = "text", ["text"] = $"{path} - {described}, {length:N0} bytes:" },
			block
		];
	}
}
