using System.Text;

using Alexander.Contracts;
using Alexander.Shared;

namespace Alexander.Core;

// IOutputWriter for hosts that aren't a console (Alexander.Gui). Registered
// by CoreEntryPoint.CreateWithOutput in place of ConsoleOutputWriter, so
// every command handler and background service writes to the host's sink
// without knowing it.
//
// The sink is line-based, so Write / WriteColored text is buffered until
// the next newline (or WriteLine) and sent as one line. The sink has no
// colors; WriteColored keeps the text and drops the color.
internal sealed class SinkOutputWriter(IOutputSink sink) : IOutputWriter {
	private readonly object writeLock = new();
	private readonly StringBuilder pending = new();

	public void WriteLine(string text = "") {
		lock (writeLock) {
			pending.Append(text);
			Flush(isError: false);
		}
	}

	public void Write(string text) {
		lock (writeLock) {
			Append(text);
		}
	}

	public void WriteColored(string text, ConsoleColor color) {
		lock (writeLock) {
			Append(text);
		}
	}

	public void WriteError(string text) {
		lock (writeLock) {
			// Finish any partial line first so it isn't glued to the error.
			if (pending.Length > 0) {
				Flush(isError: false);
			}

			sink.WriteLine(text, isError: true);
		}
	}

	// Sends every complete line in text; keeps the remainder pending.
	private void Append(string text) {
		var start = 0;

		for (var index = 0; index < text.Length; index++) {
			if (text[index] != '\n') {
				continue;
			}

			var end = index > start && text[index - 1] == '\r' ? index - 1 : index;
			pending.Append(text, start, end - start);
			Flush(isError: false);
			start = index + 1;
		}

		pending.Append(text, start, text.Length - start);
	}

	private void Flush(bool isError) {
		sink.WriteLine(pending.ToString(), isError);
		pending.Clear();
	}
}