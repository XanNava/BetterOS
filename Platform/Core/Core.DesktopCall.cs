using System.Text.Json.Nodes;

using Alexander.Services.Desktop;

namespace Alexander.Core;

// "desktop.apps": the applications that have a window on the desktop, as
// the terminal's [app] group shows them. {apps: [{name, process, pid,
// title, state, windows, memoryMb, note}]}; empty where the desktop isn't
// known (not Windows).
internal sealed class DesktopCallHandler(IServiceProvider services) : ICallHandler {
	public string Name => "desktop.apps";

	public Task<string?> HandleAsync(string? payloadJson, CancellationToken cancellationToken) {
		var apps = new JsonArray();

		if (services.GetService(typeof(IDesktop)) is IDesktop desktop) {
			foreach (var app in desktop.Apps()) {
				apps.Add(new JsonObject {
					["name"] = app.Name,
					["process"] = app.Process,
					["pid"] = app.ProcessId,
					["title"] = app.Title,
					["state"] = app.State,
					["windows"] = app.Windows,
					["memoryMb"] = app.MemoryMb,
					["note"] = app.Note
				});
			}
		}

		return Task.FromResult<string?>(new JsonObject { ["apps"] = apps }.ToJsonString());
	}
}
