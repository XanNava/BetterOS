using Alexander.Contracts;
using Alexander.Shared;

namespace Alexander.Core;

public sealed class FileCommandHandlers(
	CurrentFolderState folderState,
	IStateStore stateStore,
	UndoHistory undo,
	AppPaths paths,
	IOutputWriter output) : ICommandHandler {

	// A file this size or larger isn't something /cat should dump raw
	// into the terminal - almost certainly not what was meant, and could
	// be binary.
	private const long MaxCatBytes = 1_000_000;

	private delegate Task<DtResult> Handler(
		FileCommandHandlers self,
		ParsedCommand command,
		CancellationToken cancellationToken);

	// Single source of truth for which commands this class handles and
	// how each one is dispatched. Static so it's built once per type;
	// handlers receive the instance as `self`.
	private static readonly IReadOnlyDictionary<string, Handler> Registry =
		new Dictionary<string, Handler>(StringComparer.Ordinal) {
			["/pwd"] = Sync((self, _) => self.PrintCurrentFolder()),
			["/cd"] = (self, command, ct) => self.ChangeFolderAsync(command, ct),
			["/ls"] = Sync((self, command) => self.ListFolder(command)),
			["/cat"] = Sync((self, command) => self.ReadFile(command)),
			["/make"] = Sync((self, command) => self.MakeFile(command)),
			["/mkdir"] = Sync((self, command) => self.MakeFolder(command)),
			["/rm"] = Sync((self, command) => self.Remove(command)),
			["/copy"] = (self, command, ct) => self.CopyAsync(command, ct),
			["/move"] = (self, command, ct) => self.MoveAsync(command, ct),
			["/run"] = (self, command, ct) => self.RunFileAsync(command, ct),
			["/exec"] = (self, command, ct) => self.RunShellCommandAsync(command, ct),
			["/undo"] = (self, command, ct) => self.UndoAsync(command, ct),
		};

	// Adapts a synchronous handler to the async Handler shape.
	private static Handler Sync(Func<FileCommandHandlers, ParsedCommand, DtResult> handler) =>
		(self, command, _) => Task.FromResult(handler(self, command));

	public IReadOnlyList<string> HandledCommands { get; } = [.. Registry.Keys];

	public Task<DtResult> ExecuteAsync(
		ParsedCommand command,
		CancellationToken cancellationToken) {

		return Registry.TryGetValue(command.Text, out var handler)
			? handler(this, command, cancellationToken)
			: throw new InvalidOperationException(
				$"FileCommandHandlers cannot handle '{command.Text}'.");
	}

	private DtResult PrintCurrentFolder() {
		output.WriteLine(folderState.Folder);
		return DtResult.Continue();
	}

	private async Task<DtResult> ChangeFolderAsync(
		ParsedCommand command,
		CancellationToken cancellationToken) {

		var target = ResolveAnywhere(command.Required("--path"));

		if (!Directory.Exists(target)) {
			throw new CommandValidationException($"No such folder: {target}");
		}

		var previous = folderState.Folder;
		await SetFolderAsync(target, cancellationToken);

		undo.Push($"/cd {target}", async token => {
			if (!Directory.Exists(previous)) {
				throw new CommandValidationException($"{previous} no longer exists.");
			}

			await SetFolderAsync(previous, token);
			return $"Back in {previous}.";
		});

		output.WriteLine(target);
		return DtResult.Continue();
	}

	private async Task SetFolderAsync(string folder, CancellationToken cancellationToken) {
		folderState.Folder = folder;

		var state = await stateStore.LoadAsync(cancellationToken);
		state.CurrentFolder = folder;
		await stateStore.SaveAsync(state, cancellationToken);
	}

	private DtResult ListFolder(ParsedCommand command) {
		var target = command.Flags.TryGetValue("--path", out var path)
			? ResolveAnywhere(path)
			: folderState.Folder;

		if (!Directory.Exists(target)) {
			throw new CommandValidationException($"No such folder: {target}");
		}

		var entries = new List<string>();

		foreach (var directory in Directory
			.EnumerateDirectories(target)
			.OrderBy(name => name, StringComparer.OrdinalIgnoreCase)) {

			entries.Add($"  {Path.GetFileName(directory)}/");
		}

		foreach (var file in Directory
			.EnumerateFiles(target)
			.OrderBy(name => name, StringComparer.OrdinalIgnoreCase)) {

			entries.Add($"  {Path.GetFileName(file)}");
		}

		output.WriteLine(entries.Count == 0
			? $"{target} is empty."
			: $"{target}:{Environment.NewLine}{string.Join(Environment.NewLine, entries)}");

		return DtResult.Continue();
	}

	private DtResult ReadFile(ParsedCommand command) {
		var target = ResolveAnywhere(command.Required("--path"));

		if (!File.Exists(target)) {
			throw new CommandValidationException($"No such file: {target}");
		}

		var length = new FileInfo(target).Length;

		if (length > MaxCatBytes) {
			throw new CommandValidationException(
				$"{target} is {length:N0} bytes - too large to print. " +
				"Use /run or /exec to process it instead.");
		}

		output.WriteLine(File.ReadAllText(target));
		return DtResult.Continue();
	}

	private DtResult MakeFile(ParsedCommand command) {
		var target = ResolveWithinCurrentFolder(command.Required("--path"));

		if (File.Exists(target)) {
			throw new CommandValidationException(
				$"{target} already exists. Delete it first (/rm) or choose a different path.");
		}

		var directory = Path.GetDirectoryName(target);

		if (!string.IsNullOrEmpty(directory)) {
			Directory.CreateDirectory(directory);
		}

		File.WriteAllText(
			target,
			command.Flags.TryGetValue("--content", out var content) ? content : "");

		// Undone only while it's still what /make wrote.
		var written = File.GetLastWriteTimeUtc(target);
		var length = new FileInfo(target).Length;

		undo.Push($"/make {target}", _ => {
			if (!File.Exists(target)) {
				throw new CommandValidationException($"{target} is already gone.");
			}

			if (File.GetLastWriteTimeUtc(target) != written || new FileInfo(target).Length != length) {
				throw new CommandValidationException($"{target} has changed since /make created it - delete it yourself if you mean to.");
			}

			File.Delete(target);
			return Task.FromResult($"Deleted {target}.");
		});

		output.WriteLine($"Created {target}.");
		return DtResult.Continue();
	}

	private DtResult MakeFolder(ParsedCommand command) {
		var target = ResolveWithinCurrentFolder(command.Required("--path"));
		var existed = Directory.Exists(target);

		Directory.CreateDirectory(target);

		// Nothing to undo when it was already there.
		if (!existed) {
			undo.Push($"/mkdir {target}", _ => {
				if (!Directory.Exists(target)) {
					throw new CommandValidationException($"{target} is already gone.");
				}

				if (Directory.EnumerateFileSystemEntries(target).Any()) {
					throw new CommandValidationException($"{target} isn't empty any more - empty it first.");
				}

				Directory.Delete(target);
				return Task.FromResult($"Deleted {target}.");
			});
		}

		output.WriteLine(existed ? $"{target} already exists." : $"Created {target}.");
		return DtResult.Continue();
	}

	// Deleted files are moved to <app data>\Alexander\trash, not erased.
	private DtResult Remove(ParsedCommand command) {
		var target = ResolveWithinCurrentFolder(command.Required("--path"));

		if (!command.Flags.ContainsKey("--confirm")) {
			throw new CommandValidationException(
				$"This deletes {target} - add --confirm to proceed.");
		}

		// Files go to Alexander's trash folder rather than away for good,
		// so /undo can bring them back.
		if (File.Exists(target)) {
			var kept = Path.Combine(paths.GlobalRoot, "trash", $"{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}", Path.GetFileName(target));
			Directory.CreateDirectory(Path.GetDirectoryName(kept)!);
			File.Move(target, kept);

			undo.Push($"/rm {target}", _ => {
				if (File.Exists(target)) {
					throw new CommandValidationException($"Something new is at {target} now - move it away first.");
				}

				if (!File.Exists(kept)) {
					throw new CommandValidationException($"The deleted copy is gone from {kept}.");
				}

				Directory.CreateDirectory(Path.GetDirectoryName(target)!);
				File.Move(kept, target);
				return Task.FromResult($"Restored {target}.");
			});

			output.WriteLine($"Deleted {target}. /undo brings it back.");
			return DtResult.Continue();
		}

		if (Directory.Exists(target)) {
			if (Directory.EnumerateFileSystemEntries(target).Any()) {
				throw new CommandValidationException(
					$"{target} is not empty. /rm only deletes empty folders.");
			}

			Directory.Delete(target);

			// Empty, so undoing is just making it again.
			undo.Push($"/rm {target}", _ => {
				Directory.CreateDirectory(target);
				return Task.FromResult($"Restored {target}.");
			});

			output.WriteLine($"Deleted {target}. /undo brings it back.");
			return DtResult.Continue();
		}

		throw new CommandValidationException($"No such file or folder: {target}");
	}

	// Copies a file or folder into the current folder, from anywhere. The copy takes a free name
	// ("Docs - Copy" when there is a Docs already) - nothing is overwritten. /undo moves the copy to
	// Alexander's trash, so even a copy that was changed since isn't erased.
	private async Task<DtResult> CopyAsync(
		ParsedCommand command,
		CancellationToken cancellationToken) {

		var source = ExistingSource(command.Required("--path"), out var isFolder);
		var into = Path.GetFullPath(folderState.Folder);

		if (isFolder && IsInside(into, source)) {
			throw new CommandValidationException($"Can't copy {source} into itself ({into}).");
		}

		var target = Path.Combine(into, FreeName(into, Path.GetFileName(source), isFolder));
		var skipped = 0;

		try {
			await Task.Run(() => skipped = CopyAny(source, target, cancellationToken), cancellationToken);
		}
		catch {
			// Half a copy isn't left behind.
			DeleteQuietly(target);
			throw;
		}

		undo.Push($"/copy {source} to {target}", _ => {
			if (!Exists(target)) {
				throw new CommandValidationException($"{target} is already gone.");
			}

			MoveAny(target, TrashPathFor(target));
			return Task.FromResult($"Moved the copy {target} to Alexander's trash.");
		});

		output.WriteLine($"Copied {source} to {target}." +
			(skipped > 0 ? $" Left out {skipped:N0} link{(skipped == 1 ? "" : "s")} (junctions or symbolic links are not followed)." : "") +
			" /undo reverses it.");

		return DtResult.Continue();
	}

	// Moves a file or folder into the current folder, from anywhere (across drives too). Nothing is
	// overwritten: a name already there is an error. /undo moves it back, if its old place is free.
	private async Task<DtResult> MoveAsync(
		ParsedCommand command,
		CancellationToken cancellationToken) {

		var source = ExistingSource(command.Required("--path"), out var isFolder);
		var into = Path.GetFullPath(folderState.Folder);
		var target = Path.Combine(into, Path.GetFileName(source));

		if (string.Equals(target, source, StringComparison.OrdinalIgnoreCase)) {
			output.WriteLine($"{source} is already in {into}.");
			return DtResult.Continue();
		}

		if (isFolder && IsInside(into, source)) {
			throw new CommandValidationException($"Can't move {source} into itself ({into}).");
		}

		if (Exists(target)) {
			throw new CommandValidationException($"{target} already exists - rename or move that one first.");
		}

		try {
			await Task.Run(() => MoveAny(source, target, cancellationToken), cancellationToken);
		}
		catch {
			// A move across drives copies first: what it got to is not left behind, and the original is still there.
			if (Exists(source)) {
				DeleteQuietly(target);
			}

			throw;
		}

		undo.Push($"/move {source} to {target}", _ => {
			if (!Exists(target)) {
				throw new CommandValidationException($"{target} is already gone.");
			}

			if (Exists(source)) {
				throw new CommandValidationException($"Something new is at {source} now - move it away first.");
			}

			Directory.CreateDirectory(Path.GetDirectoryName(source)!);
			MoveAny(target, source);
			return Task.FromResult($"Moved it back to {source}.");
		});

		output.WriteLine($"Moved {source} to {target}. /undo moves it back.");
		return DtResult.Continue();
	}

	// What a copy or move starts from: any file or folder, as /cat and /run read from anywhere.
	private string ExistingSource(string path, out bool isFolder) {
		var source = Path.TrimEndingDirectorySeparator(ResolveAnywhere(path));
		isFolder = Directory.Exists(source);

		if (!isFolder && !File.Exists(source)) {
			throw new CommandValidationException($"No such file or folder: {source}");
		}

		if (Path.GetFileName(source).Length == 0) {
			throw new CommandValidationException($"{source} is a whole drive - copy or move something inside it.");
		}

		return source;
	}

	private static bool Exists(string path) {
		return File.Exists(path) || Directory.Exists(path);
	}

	// Whether path is folder itself, or anywhere under it.
	private static bool IsInside(string path, string folder) {
		var root = Path.TrimEndingDirectorySeparator(folder);
		var full = Path.TrimEndingDirectorySeparator(path);

		return string.Equals(full, root, StringComparison.OrdinalIgnoreCase)
			|| full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
	}

	// name, or "name - Copy", "name - Copy (2)" ... - the first the folder doesn't have yet.
	private static string FreeName(string folder, string name, bool isFolder) {
		if (!Exists(Path.Combine(folder, name))) {
			return name;
		}

		var stem = isFolder ? name : Path.GetFileNameWithoutExtension(name);
		var extension = isFolder ? "" : Path.GetExtension(name);

		// ".gitignore" is all extension: the whole name is the stem.
		if (stem.Length == 0) {
			(stem, extension) = (name, "");
		}

		for (var number = 1; ; number++) {
			var candidate = $"{stem} - Copy{(number == 1 ? "" : $" ({number})")}{extension}";

			if (!Exists(Path.Combine(folder, candidate))) {
				return candidate;
			}
		}
	}

	// A file, or a folder with everything in it. Links inside (junctions, symbolic links) are not followed:
	// they're left out, and counted.
	private static int CopyAny(string from, string to, CancellationToken cancellationToken) {
		if (File.Exists(from)) {
			File.Copy(from, to);
			return 0;
		}

		return CopyFolder(from, to, cancellationToken);
	}

	private static int CopyFolder(string from, string to, CancellationToken cancellationToken) {
		var skipped = 0;
		Directory.CreateDirectory(to);

		foreach (var entry in new DirectoryInfo(from).EnumerateFileSystemInfos()) {
			cancellationToken.ThrowIfCancellationRequested();

			if (entry.Attributes.HasFlag(FileAttributes.ReparsePoint)) {
				skipped++;
			} else if (entry is DirectoryInfo folder) {
				skipped += CopyFolder(folder.FullName, Path.Combine(to, entry.Name), cancellationToken);
			} else {
				File.Copy(entry.FullName, Path.Combine(to, entry.Name));
			}
		}

		return skipped;
	}

	// A move that also works across drives, where a folder can't just be renamed: it is copied, then deleted.
	private static void MoveAny(string from, string to, CancellationToken cancellationToken = default) {
		if (File.Exists(from)) {
			File.Move(from, to);
			return;
		}

		try {
			Directory.Move(from, to);
		}
		catch (IOException) when (!string.Equals(Path.GetPathRoot(from), Path.GetPathRoot(to), StringComparison.OrdinalIgnoreCase)) {
			if (CopyFolder(from, to, cancellationToken) > 0) {
				DeleteQuietly(to);
				throw new IOException($"{from} holds links (junctions or symbolic links), which can't go to another drive - move it on its own drive.");
			}

			Directory.Delete(from, recursive: true);
		}
	}

	private static void DeleteQuietly(string path) {
		try {
			if (Directory.Exists(path)) {
				Directory.Delete(path, recursive: true);
			} else if (File.Exists(path)) {
				File.Delete(path);
			}
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
		}
	}

	// A new place in Alexander's trash for target (as /rm does), its folder made.
	private string TrashPathFor(string target) {
		var kept = Path.Combine(paths.GlobalRoot, "trash", $"{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}", Path.GetFileName(target));
		Directory.CreateDirectory(Path.GetDirectoryName(kept)!);
		return kept;
	}

	// The last change, reversed; --list shows what's there instead.
	private async Task<DtResult> UndoAsync(
		ParsedCommand command,
		CancellationToken cancellationToken) {

		if (command.Flags.ContainsKey("--list")) {
			var steps = undo.Steps;

			output.WriteLine(steps.Count == 0
				? "Nothing to undo."
				: $"Undo history, newest first:{Environment.NewLine}" +
					string.Join(Environment.NewLine, steps.Reverse().Select((step, index) => $"  {index + 1}. {step.Description}")));

			return DtResult.Continue();
		}

		if (undo.Pop() is not { } last) {
			output.WriteLine("Nothing to undo.");
			return DtResult.Continue();
		}

		try {
			output.WriteLine($"Undid {last.Description}: {await last.Undo(cancellationToken)}");
		}
		catch (Exception exception) when (exception is CommandValidationException or IOException or UnauthorizedAccessException) {
			// Kept, so it can be tried again once the problem's fixed.
			undo.Restore(last);
			throw new CommandValidationException($"Couldn't undo {last.Description}: {exception.Message}");
		}

		return DtResult.Continue();
	}

	private async Task<DtResult> RunFileAsync(
		ParsedCommand command,
		CancellationToken cancellationToken) {

		var target = ResolveAnywhere(command.Required("--path"));

		if (!File.Exists(target)) {
			throw new CommandValidationException($"No such file: {target}");
		}

		command.Flags.TryGetValue("--args", out var arguments);

		try {
			var result = await ShellCommandRunner.RunFileAsync(
				target,
				arguments,
				folderState.Folder,
				line => output.WriteLine(line),
				line => output.WriteError(line),
				cancellationToken);

			output.WriteLine($"Exit code: {result.ExitCode}");
		}
		catch (System.ComponentModel.Win32Exception exception) {
			throw new CommandValidationException(
				$"Could not run {target}: {exception.Message}");
		}

		return DtResult.Continue();
	}

	private async Task<DtResult> RunShellCommandAsync(
		ParsedCommand command,
		CancellationToken cancellationToken) {

		var text = command.Required("--command");

		try {
			var result = await ShellCommandRunner.RunShellCommandAsync(
				text,
				folderState.Folder,
				line => output.WriteLine(line),
				line => output.WriteError(line),
				cancellationToken);

			output.WriteLine($"Exit code: {result.ExitCode}");
		}
		catch (System.ComponentModel.Win32Exception exception) {
			throw new CommandValidationException(
				$"Could not run a shell: {exception.Message}");
		}

		return DtResult.Continue();
	}

	// For read/run: any path is fine, relative to the current folder
	// unless already absolute.
	private string ResolveAnywhere(string path) {
		return Path.GetFullPath(
			Path.IsPathRooted(path) ? path : Path.Combine(folderState.Folder, path));
	}

	// For create/delete: the resolved path must stay within the current
	// folder's own tree - a reasonable default for a tool whose whole
	// premise is "operates on the current folder," and cheap insurance
	// against a typo'd --path taking out something far away (e.g. --path=/
	// with --confirm).
	private string ResolveWithinCurrentFolder(string path) {
		var resolved = ResolveAnywhere(path);
		var root = Path.GetFullPath(folderState.Folder)
			.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

		if (resolved != root
			&& !resolved.StartsWith(
				root + Path.DirectorySeparatorChar,
				StringComparison.OrdinalIgnoreCase)) {

			throw new CommandValidationException(
				$"{resolved} is outside the current folder ({folderState.Folder}). " +
				"/cd there first.");
		}

		return resolved;
	}
}
