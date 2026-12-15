using System.Text;

using Alexander.Shared;

namespace Alexander.Core;

// The output writer every handler gets: passes everything on to the real
// one (console or GUI), and also keeps a copy of what the command running
// on this async flow writes, for .terminal.log. A background service's
// later writes - even one the command started - aren't part of it: the
// recording is closed when the command finishes.
public sealed class RecordingOutputWriter(IOutputWriter inner) : IOutputWriter {
	private readonly AsyncLocal<Recording?> current = new();

	public Recording Begin() {
		var recording = new Recording();
		current.Value = recording;
		return recording;
	}

	public void WriteLine(string text = "") {
		inner.WriteLine(text);
		current.Value?.Append(text + Environment.NewLine);
	}

	public void Write(string text) {
		inner.Write(text);
		current.Value?.Append(text);
	}

	public void WriteColored(string text, ConsoleColor color) {
		inner.WriteColored(text, color);
		current.Value?.Append(text);
	}

	public void WriteError(string text) {
		inner.WriteError(text);
		current.Value?.Append(text + Environment.NewLine);
	}

	public sealed class Recording : IDisposable {
		private readonly StringBuilder text = new();
		private bool closed;

		public string Text {
			get {
				lock (text) {
					return text.ToString();
				}
			}
		}

		public void Append(string value) {
			lock (text) {
				if (!closed && text.Length < 200_000) {
					text.Append(value);
				}
			}
		}

		public void Dispose() {
			lock (text) {
				closed = true;
			}
		}
	}
}

// .terminal.log: every command run in a folder, appended to that folder,
// with when, what, and what it printed - the folder's own terminal history.
public sealed class TerminalLog(IAppLog log) {
	public const string FileName = ".terminal.log";

	public void Append(string folder, string prompt, string command, string output, string? message) {
		// Before StartAsync there's no current folder yet: nowhere to log.
		if (!Path.IsPathRooted(folder) || !Directory.Exists(folder)) {
			return;
		}

		var entry = new StringBuilder()
			.Append('[').Append(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")).Append("] ")
			.Append(prompt).Append("> ").AppendLine(command);

		if (output.Length > 0) {
			entry.Append(output);

			if (!output.EndsWith('\n')) {
				entry.AppendLine();
			}
		}

		if (!string.IsNullOrWhiteSpace(message)) {
			entry.AppendLine(message);
		}

		entry.AppendLine();

		try {
			File.AppendAllText(Path.Combine(folder, FileName), entry.ToString());
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
			// A folder we can't write to still runs commands; it just has no log.
			log.WriteLine($"Couldn't write {FileName} in {folder}: {exception.Message}");
		}
	}
}
