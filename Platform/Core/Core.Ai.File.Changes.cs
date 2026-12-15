using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Alexander.Core;

internal sealed partial class AiFileTools
{
	// Roughly: images are scaled to fit 1568 px, about 750 pixels a token.
	private static int ImageTokens(int width, int height) {
		if (width <= 0 || height <= 0) {
			return 1600;
		}

		var scale = Math.Min(1.0, 1568.0 / Math.Max(width, height));
		return Math.Max(100, (int)(width * scale * (height * scale) / 750));
	}

	// Width and height from a PNG, GIF or JPEG header; (0, 0) when unknown.
	private static (int Width, int Height) ImageSize(byte[] bytes) {
		try {
			if (bytes.Length > 24 && bytes[0] == 0x89 && bytes[1] == (byte)'P') {
				return ((bytes[16] << 24) | (bytes[17] << 16) | (bytes[18] << 8) | bytes[19], (bytes[20] << 24) | (bytes[21] << 16) | (bytes[22] << 8) | bytes[23]);
			}

			if (bytes.Length > 10 && bytes[0] == (byte)'G' && bytes[1] == (byte)'I') {
				return (bytes[6] | (bytes[7] << 8), bytes[8] | (bytes[9] << 8));
			}

			if (bytes.Length > 4 && bytes[0] == 0xFF && bytes[1] == 0xD8) {
				for (var at = 2; at + 9 < bytes.Length;) {
					if (bytes[at] != 0xFF) {
						at++;
						continue;
					}

					var marker = bytes[at + 1];
					var size = (bytes[at + 2] << 8) | bytes[at + 3];

					if (marker is >= 0xC0 and <= 0xCF and not 0xC4 and not 0xC8 and not 0xCC) {
						return ((bytes[at + 7] << 8) | bytes[at + 8], (bytes[at + 5] << 8) | bytes[at + 6]);
					}

					at += 2 + size;
				}
			}
		}
		catch (IndexOutOfRangeException) {
			// A damaged header: unknown.
		}

		return (0, 0);
	}

	// Pages in a PDF, roughly: its /Type /Page objects, else by size.
	private static int PdfPages(byte[] bytes) {
		var text = Encoding.Latin1.GetString(bytes);
		var pages = Regex.Matches(text, @"/Type\s*/Page(?![a-zA-Z])").Count;
		return pages > 0 ? pages : (int)Math.Max(1, bytes.Length / 60_000);
	}

	private string ReadFile(string path, int startLine, int maxLines) {
		if (Directory.Exists(path)) {
			throw new ArgumentException($"{path} is a folder - use list_folder.");
		}

		var info = new FileInfo(path);

		if (info.Length > MaxFileBytes) {
			throw new ArgumentException($"{Short(path)} is {info.Length:N0} bytes - too big to read here. Search it with find_in_files instead.");
		}

		if (LooksBinary(path)) {
			throw new ArgumentException($"{Short(path)} isn't a text file, image or PDF ({info.Length:N0} bytes).");
		}

		var all = File.ReadAllLines(path);
		var first = Math.Min(startLine, Math.Max(1, all.Length));
		var last = Math.Min(all.Length, first + maxLines - 1);
		var text = new StringBuilder($"{path} - lines {first}-{last} of {all.Length}:");

		for (var line = first; line <= last; line++) {
			text.Append($"\n{line,5}  {all[line - 1]}");
		}

		if (last < all.Length) {
			text.Append($"\n… {all.Length - last} more lines (read on with start_line {last + 1})");
		}

		Log.Add($"read {Short(path)}, lines {first}-{last} of {all.Length}");
		return text.ToString();
	}

	private string Find(string path, string text, string? pattern) {
		if (text.Trim().Length == 0) {
			throw new ArgumentException("find_in_files needs some text to look for.");
		}

		if (!Directory.Exists(path)) {
			throw new ArgumentException($"{path} is a file - use read_file.");
		}

		var matches = new StringBuilder();
		var count = 0;
		var searched = 0;
		var pending = new Stack<string>([path]);
		var glob = string.IsNullOrWhiteSpace(pattern) ? "*" : pattern.Trim();

		while (pending.TryPop(out var folder) && count < MaxMatches && searched < MaxSearchFiles) {
			try {
				foreach (var child in Directory.EnumerateDirectories(folder)) {
					var name = Path.GetFileName(child);

					if (!SkippedFolders.Contains(name) && !name.StartsWith('.')) {
						pending.Push(child);
					}
				}

				foreach (var file in Directory.EnumerateFiles(folder, glob)) {
					if (count >= MaxMatches || searched >= MaxSearchFiles) {
						break;
					}

					if (file.EndsWith(".meta", StringComparison.OrdinalIgnoreCase) || new FileInfo(file).Length > MaxFileBytes || LooksBinary(file)) {
						continue;
					}

					searched++;
					var number = 0;

					foreach (var line in File.ReadLines(file)) {
						number++;

						if (line.Contains(text, StringComparison.OrdinalIgnoreCase)) {
							var shown = line.Trim();
							matches.Append($"\n{Path.GetRelativePath(path, file)}:{number}: {(shown.Length <= 200 ? shown : shown[..200] + " …")}");

							if (++count >= MaxMatches) {
								break;
							}
						}
					}
				}
			}
			catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
				// A folder or file that can't be read: skip it.
			}
		}

		Log.Add($"searched {Short(path)} for \"{text}\"{(glob == "*" ? "" : $" in {glob}")}: {count}{(count >= MaxMatches ? "+" : "")} match{(count == 1 ? "" : "es")}");

		return count == 0
			? $"No matches for \"{text}\" in {searched:N0} files under {path}."
			: $"{count}{(count >= MaxMatches ? "+ (stopped at the limit)" : "")} matches for \"{text}\" under {path}:{matches}";
	}

	// --- making and changing ------------------------------------------------------

	// How a file was left: undo only touches it while it's still like that.
	private readonly record struct Stamp(DateTime WrittenUtc, long Length);

	private static Stamp? StampOf(string path) {
		return File.Exists(path) ? new Stamp(File.GetLastWriteTimeUtc(path), new FileInfo(path).Length) : null;
	}

	// A new file: undo deletes it, if it's still as left.
	private void NoteNewFile(string path) {
		own.Add(path);
		var left = StampOf(path);

		changes.Add(new Change(path, () => {
			if (!File.Exists(path)) {
				return null;
			}

			if (StampOf(path) != left) {
				return "changed since";
			}

			File.Delete(path);
			return null;
		}));
	}

	// Backs a file up, changes it, and notes how to put the old one back
	// (if the file's still as the change left it).
	private void ChangeFile(string path, Action change) {
		var backup = BackupPath(path);
		Directory.CreateDirectory(Path.GetDirectoryName(backup)!);
		File.Copy(path, backup);
		change();
		var left = StampOf(path);

		changes.Add(new Change(path, () => {
			if (File.Exists(path) && StampOf(path) != left) {
				return "changed since";
			}

			File.Copy(backup, path, overwrite: true);
			return null;
		}));
	}

	private string BackupPath(string path) {
		var trash = trashRoot ?? Path.Combine(Path.GetTempPath(), "Alexander", "trash");
		return Path.Combine(trash, $"ai-{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}", Path.GetFileName(path));
	}

	// Creates the folder and any missing ones above it, noting each it made.
	private void EnsureFolder(string folder) {
		if (Directory.Exists(folder)) {
			return;
		}

		if (File.Exists(folder)) {
			throw new ArgumentException($"{Short(folder)} is a file, so it can't hold a folder.");
		}

		if (Path.GetDirectoryName(folder) is { } parent && parent != folder) {
			EnsureFolder(parent);
		}

		Directory.CreateDirectory(folder);
		own.Add(folder);

		var marked = newAiFolder is not null && folder.Equals(newAiFolder, StringComparison.OrdinalIgnoreCase);

		if (marked) {
			MarkAiFolder(folder);
			Log.Add($"made {Short(folder)}\\ an AI folder");
		}

		changes.Add(new Change(folder, () => {
			if (!Directory.Exists(folder)) {
				return null;
			}

			// An AI folder's own mark doesn't count as something in it.
			var marker = Path.Combine(folder, MarkerName);

			if (Directory.EnumerateFileSystemEntries(folder).Any(entry => !entry.Equals(marker, StringComparison.OrdinalIgnoreCase))) {
				return "has other things in it now";
			}

			if (File.Exists(marker)) {
				File.SetAttributes(marker, FileAttributes.Normal);
				File.Delete(marker);
			}

			Directory.Delete(folder);
			return null;
		}));
	}

	private string CreateFolder(string path) {
		if (Directory.Exists(path)) {
			return $"{path} already exists{(File.Exists(Path.Combine(path, MarkerName)) ? " (an AI folder)" : IsInternal(path) ? " (inside an AI folder)" : "")}.";
		}

		CheckMayCreate(path, asFolder: true);
		var aiFolder = newAiFolder;
		EnsureFolder(path);
		newAiFolder = null;
		Log.Add($"created {Short(path)}\\");
		return $"Created {path}{(aiFolder is not null ? $" - {aiFolder} is a new AI folder, so everything in it is internal" : "")}.";
	}

	private string WriteFile(string path, string content) {
		if (Directory.Exists(path)) {
			throw new ArgumentException($"{Short(path)} is a folder.");
		}

		if (content.Length > MaxWriteChars) {
			throw new ArgumentException($"That's {content.Length:N0} characters - at most {MaxWriteChars:N0} per file.");
		}

		var existed = File.Exists(path);
		var lines = content.Length == 0 ? 0 : content.Split('\n').Length;

		if (existed) {
			CheckMayChange(path, "overwritten", may.Overwrite, "Overwrite");
			newAiFolder = null;
			ChangeFile(path, () => File.WriteAllText(path, content));
			NoteFile(path, own.Contains(path) ? "rewritten" : "replaced");
			Log.Add($"{(own.Contains(path) ? "wrote" : "replaced")} {Short(path)} ({lines} line{(lines == 1 ? "" : "s")})");
			return $"Wrote {path} ({content.Length:N0} characters); the old version is backed up.";
		}

		CheckMayCreate(path, asFolder: false);
		EnsureFolder(Path.GetDirectoryName(path)!);
		newAiFolder = null;
		File.WriteAllText(path, content);
		NoteNewFile(path);
		NoteFile(path, "created");
		Log.Add($"wrote {Short(path)} ({lines} line{(lines == 1 ? "" : "s")})");
		return $"Wrote {path} ({content.Length:N0} characters).";
	}

	private string Copy(string from, string to) {
		if (File.Exists(to) || Directory.Exists(to)) {
			throw new ArgumentException($"{Short(to)} already exists - copies only go to a new path." +
				(Directory.Exists(to) ? $" To put it inside that folder, give the full new name, like {Path.Combine(to, Path.GetFileName(from))}." : ""));
		}

		if (File.Exists(from)) {
			var length = new FileInfo(from).Length;
			CheckCopyLimit(1, length);
			CheckMayCreate(to, asFolder: false);
			EnsureFolder(Path.GetDirectoryName(to)!);
			newAiFolder = null;
			File.Copy(from, to, overwrite: false);
			NoteNewFile(to);
			NoteFile(to, "copied");
			(copiedFiles, copiedBytes) = (copiedFiles + 1, copiedBytes + length);
			Log.Add($"copied {Short(from)} to {Short(to)}");
			return $"Copied {from} to {to}.";
		}

		if (to.StartsWith(from + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) {
			throw new ArgumentException("A folder can't be copied into itself.");
		}

		// Everything, hidden files too; links aren't followed.
		var options = new EnumerationOptions {
			RecurseSubdirectories = true,
			AttributesToSkip = FileAttributes.ReparsePoint,
			IgnoreInaccessible = true
		};

		var folders = Directory.EnumerateDirectories(from, "*", options).ToList();

		// An AI folder's mark isn't copied: the copy is an AI folder only if
		// it's made as one (CheckMayCreate), so there's still one per folder.
		var files = Directory.EnumerateFiles(from, "*", options)
			.Where(file => !Path.GetFileName(file).Equals(MarkerName, StringComparison.OrdinalIgnoreCase))
			.Select(file => new FileInfo(file))
			.ToList();
		CheckCopyLimit(files.Count, files.Sum(file => file.Length));

		CheckMayCreate(to, asFolder: true);
		EnsureFolder(to);
		newAiFolder = null;

		foreach (var folder in folders) {
			EnsureFolder(Path.Combine(to, Path.GetRelativePath(from, folder)));
		}

		foreach (var file in files) {
			var target = Path.Combine(to, Path.GetRelativePath(from, file.FullName));
			EnsureFolder(Path.GetDirectoryName(target)!);
			File.Copy(file.FullName, target, overwrite: false);
			NoteNewFile(target);
			NoteFile(target, "copied");
			(copiedFiles, copiedBytes) = (copiedFiles + 1, copiedBytes + file.Length);
		}

		var size = files.Sum(file => file.Length);
		Log.Add($"copied {Short(from)}\\ to {Short(to)}\\ ({files.Count:N0} file{(files.Count == 1 ? "" : "s")}, {size:N0} bytes)");
		return $"Copied {from} to {to}: {files.Count:N0} files in {folders.Count:N0} subfolders, {size:N0} bytes.";
	}

	private void CheckCopyLimit(int files, long bytes) {
		if (copiedFiles + files > MaxCopyFiles || copiedBytes + bytes > MaxCopyBytes) {
			throw new ArgumentException($"That's {files:N0} files / {bytes:N0} bytes - over what one step may copy ({MaxCopyFiles:N0} files / {MaxCopyBytes / (1024 * 1024)} MB, {copiedFiles:N0} files used). Copy a smaller part, or leave it as a TODO for the user.");
		}
	}

	private string EditFile(string path, string oldText, string newText, bool replaceAll) {
		if (Directory.Exists(path)) {
			throw new ArgumentException($"{Short(path)} is a folder.");
		}

		CheckMayChange(path, "edited", may.Edit, "Edit");

		if (oldText.Length == 0) {
			throw new ArgumentException("edit_file needs the old_text to replace.");
		}

		if (LooksBinary(path)) {
			throw new ArgumentException($"{Short(path)} isn't a text file.");
		}

		// Keep the file's BOM, if it had one, and its line endings.
		var bytes = File.ReadAllBytes(path);
		var bom = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF;
		var text = new UTF8Encoding(false).GetString(bytes, bom ? 3 : 0, bytes.Length - (bom ? 3 : 0));

		if (CountOf(text, oldText) == 0 && text.Contains("\r\n") && !oldText.Contains("\r\n")) {
			oldText = oldText.Replace("\n", "\r\n");
			newText = newText.Replace("\r\n", "\n").Replace("\n", "\r\n");
		}

		var count = CountOf(text, oldText);

		if (count == 0) {
			throw new ArgumentException($"old_text wasn't found in {Short(path)}. Read the file again and copy the text exactly.");
		}

		if (count > 1 && !replaceAll) {
			throw new ArgumentException($"old_text appears {count} times in {Short(path)}. Give more of the surrounding text, or set replace_all.");
		}

		ChangeFile(path, () => File.WriteAllText(path, text.Replace(oldText, newText, StringComparison.Ordinal), new UTF8Encoding(bom)));
		NoteFile(path, "edited");
		Log.Add($"edited {Short(path)}{(count > 1 ? $" ({count} places)" : "")}");
		return $"Edited {path}: replaced {count} occurrence{(count == 1 ? "" : "s")}.";
	}

	private string Move(string from, string to) {
		// Same folder = a rename; anywhere else = a move.
		var rename = string.Equals(Path.GetDirectoryName(from), Path.GetDirectoryName(to), StringComparison.OrdinalIgnoreCase);
		CheckMayChange(from, rename ? "renamed" : "moved to another folder", rename ? may.Rename : may.Move, rename ? "Rename" : "Move");

		if (File.Exists(to) || Directory.Exists(to)) {
			throw new ArgumentException($"{Short(to)} already exists - give a new path.");
		}

		if (to.StartsWith(from + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) {
			throw new ArgumentException("A folder can't be moved into itself.");
		}

		// Moving somewhere else is like making it there.
		if (!rename) {
			CheckMayCreate(to, asFolder: false);
		}

		EnsureFolder(Path.GetDirectoryName(to)!);
		newAiFolder = null;
		MoveAny(from, to);

		if (own.Remove(from)) {
			own.Add(to);
		}

		changes.Add(new Change(to, () => {
			if (File.Exists(from) || Directory.Exists(from)) {
				return $"something new is at {from}";
			}

			if (!File.Exists(to) && !Directory.Exists(to)) {
				return "it's gone";
			}

			MoveAny(to, from);
			return null;
		}));

		NoteFile(to, $"moved here from {Short(from)}");
		Log.Add($"moved {Short(from)} to {Short(to)}");
		return $"Moved {from} to {to}.";
	}

	private string Delete(string path) {
		CheckMayChange(path, "deleted", may.Delete, "Delete");
		var trash = BackupPath(path);
		Directory.CreateDirectory(Path.GetDirectoryName(trash)!);
		MoveAny(path, trash);
		own.Remove(path);

		changes.Add(new Change(path, () => {
			if (File.Exists(path) || Directory.Exists(path)) {
				return "something new is there now";
			}

			MoveAny(trash, path);
			return null;
		}));

		NoteFile(path, "deleted (in Alexander's trash)");
		Log.Add($"deleted {Short(path)} (kept in Alexander's trash)");
		return $"Deleted {path} - it's in Alexander's trash ({trash}), and undo brings it back.";
	}

	// A move that also works across drives (folders: copy, then delete).
	private static void MoveAny(string from, string to) {
		if (File.Exists(from)) {
			File.Move(from, to);
			return;
		}

		try {
			Directory.Move(from, to);
		}
		catch (IOException) when (!string.Equals(Path.GetPathRoot(from), Path.GetPathRoot(to), StringComparison.OrdinalIgnoreCase)) {
			CopyFolder(from, to);
			Directory.Delete(from, recursive: true);
		}
	}

	private static void CopyFolder(string from, string to) {
		Directory.CreateDirectory(to);

		foreach (var folder in Directory.EnumerateDirectories(from, "*", SearchOption.AllDirectories)) {
			Directory.CreateDirectory(Path.Combine(to, Path.GetRelativePath(from, folder)));
		}

		foreach (var file in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories)) {
			File.Copy(file, Path.Combine(to, Path.GetRelativePath(from, file)));
		}
	}

	private static int CountOf(string text, string part) {
		var count = 0;

		for (var at = text.IndexOf(part, StringComparison.Ordinal); at >= 0; at = text.IndexOf(part, at + part.Length, StringComparison.Ordinal)) {
			count++;
		}

		return count;
	}

	// Undoes a step's changes, newest first; each is skipped (and named) if
	// something has changed since. Says what it did.
	public static string Undo(IReadOnlyList<Change> changes) {
		var undone = 0;
		var left = new List<string>();

		foreach (var change in changes.Reverse()) {
			try {
				if (change.Undo() is { } why) {
					left.Add($"{change.Path} ({why})");
				} else {
					undone++;
				}
			}
			catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
				left.Add($"{change.Path} ({exception.Message})");
			}
		}

		var text = $"Undid {undone} change{(undone == 1 ? "" : "s")} the AI step made.";
		return left.Count == 0 ? text : text + $" Left {left.Count}:{Environment.NewLine}  " + string.Join(Environment.NewLine + "  ", left);
	}

	// --- running ------------------------------------------------------------------

	private async Task<string> RunCommandAsync(string command, string folder, int seconds) {
		if (command.Trim().Length == 0) {
			throw new ArgumentException("run_command needs a command line.");
		}

		var where = string.IsNullOrWhiteSpace(folder) ? allowed.FirstOrDefault() ?? throw new ArgumentException("No folders are open to this step.") : Resolve(folder);

		if (!Directory.Exists(where)) {
			throw new ArgumentException($"{Short(where)} is a file - give the folder to run in.");
		}

		var start = OperatingSystem.IsWindows()
			? new ProcessStartInfo("cmd.exe") { ArgumentList = { "/d", "/s", "/c", command } }
			: new ProcessStartInfo("/bin/sh") { ArgumentList = { "-c", command } };

		start.WorkingDirectory = where;
		start.RedirectStandardInput = true;
		start.RedirectStandardOutput = true;
		start.RedirectStandardError = true;
		start.UseShellExecute = false;
		start.CreateNoWindow = true;

		var output = new StringBuilder();
		var gate = new object();

		void Take(string? line) {
			if (line is null) {
				return;
			}

			lock (gate) {
				output.AppendLine(line);

				// Keep the start and the end; the middle goes.
				if (output.Length > MaxCommandOutput * 4) {
					output.Remove(MaxCommandOutput / 4, output.Length - MaxCommandOutput * 2);
					output.Insert(MaxCommandOutput / 4, "\n… (output cut) …\n");
				}
			}
		}

		var clock = Stopwatch.StartNew();
		using var process = new Process { StartInfo = start };
		process.OutputDataReceived += (_, data) => Take(data.Data);
		process.ErrorDataReceived += (_, data) => Take(data.Data);
		process.Start();
		process.StandardInput.Close();
		process.BeginOutputReadLine();
		process.BeginErrorReadLine();

		using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
		timeout.CancelAfter(TimeSpan.FromSeconds(seconds));
		var stopped = false;

		try {
			await process.WaitForExitAsync(timeout.Token);
		}
		catch (OperationCanceledException) {
			stopped = true;

			try {
				process.Kill(entireProcessTree: true);
			}
			catch (InvalidOperationException) {
				// It ended meanwhile.
			}

			await process.WaitForExitAsync(CancellationToken.None);
		}

		process.WaitForExit();
		cancellationToken.ThrowIfCancellationRequested();

		string text;

		lock (gate) {
			text = output.ToString().TrimEnd();
		}

		if (text.Length > MaxCommandOutput) {
			text = text[..(MaxCommandOutput / 5)] + "\n… (output cut) …\n" + text[^(MaxCommandOutput * 4 / 5)..];
		}

		var took = $"{clock.Elapsed.TotalSeconds:0.#} s";
		var shownCommand = command.Length <= 120 ? command : command[..120] + " …";
		Log.Add(stopped
			? $"ran {shownCommand} in {Short(where)}: stopped after {seconds} s"
			: $"ran {shownCommand} in {Short(where)}: exit code {process.ExitCode} ({took})");

		return (stopped ? $"Stopped after {seconds} s (timeout) - it didn't finish." : $"Exit code {process.ExitCode} after {took}.")
			+ (text.Length == 0 ? " No output." : $" Output:\n{text}");
	}

	// --- input --------------------------------------------------------------------

	// A NUL byte in the first 8 KB: not text.
	private static bool LooksBinary(string path) {
		using var stream = File.OpenRead(path);
		var buffer = new byte[8192];
		var read = stream.Read(buffer, 0, buffer.Length);
		return Array.IndexOf(buffer, (byte)0, 0, read) >= 0;
	}

	private static string Text(JsonObject? input, string key) {
		return input?[key] is JsonValue value && value.TryGetValue<string>(out var text) ? text : "";
	}

	private static bool Flag(JsonObject? input, string key) {
		return input?[key] is JsonValue value && value.TryGetValue<bool>(out var flag) && flag;
	}

	private static int? Number(JsonObject? input, string key) {
		return input?[key] is JsonValue value && value.TryGetValue<int>(out var number) ? number
			: input?[key] is JsonValue other && other.TryGetValue<double>(out var real) ? (int)real
			: null;
	}
}
