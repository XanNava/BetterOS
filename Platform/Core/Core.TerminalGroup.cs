using System.Text.Json.Nodes;

using Alexander.Contracts;
using Alexander.Shared;

namespace Alexander.Core;

// "terminal.group" {heading, text, folder?} -> {shown: true}: shows a block
// of output in this Shell's command window as its own group - the heading
// like a command, the lines under it (the GUI folds groups like this one) -
// and adds it to the folder's .terminal.log. Used for a worker run's output
// (the Worker window sends it when a run ends), so what ran through this
// Shell shows in its terminal too. Without a group-capable host (the
// console), the heading and lines are written as plain output.
internal sealed class TerminalGroupCallHandler(IServiceProvider services, IOutputWriter output, TerminalLog log, CurrentFolderState folderState) : ICallHandler {
	private const int MaxLines = 20_000;

	public string Name => "terminal.group";

	public Task<string?> HandleAsync(string? payloadJson, CancellationToken cancellationToken) {
		var payload = CallDispatcher.Payload(payloadJson);
		var heading = CallDispatcher.Text(payload, "heading") is { Length: > 0 } given ? given : "Group";
		var text = CallDispatcher.Text(payload, "text") ?? "";

		var lines = text.Replace("\r\n", "\n", StringComparison.Ordinal).TrimEnd('\n').Split('\n').ToList();

		if (lines.Count > MaxLines) {
			lines = [.. lines.Take(MaxLines / 4), $"… ({lines.Count - MaxLines:N0} lines left out) …", .. lines.Skip(lines.Count - MaxLines * 3 / 4)];
		}

		if (services.GetService(typeof(IGroupOutputSink)) is IGroupOutputSink groups) {
			groups.WriteGroup(heading, lines);
		} else {
			output.WriteLine(heading);

			foreach (var line in lines) {
				output.WriteLine(line);
			}
		}

		var folder = CallDispatcher.Text(payload, "folder") is { Length: > 0 } where ? where : folderState.Folder;
		log.Append(folder, "worker", heading, string.Join(Environment.NewLine, lines), null);

		return Task.FromResult<string?>(new JsonObject { ["shown"] = true, ["lines"] = lines.Count }.ToJsonString());
	}
}
