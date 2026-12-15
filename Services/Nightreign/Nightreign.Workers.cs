using Alexander.Contracts;
using Alexander.Services.Desktop;

namespace Alexander.Services.Nightreign;

// The two services as hosts list them (the GUI's Services panel, and the
// terminal's [svc] group): the screen capture and the encoder. Each says in
// one line what it's doing, read from shared memory - so every command
// window shows them, whichever Shell is running them.
//   Status: Running (on - even when idle, waiting for the game), Stopped
//   (off), Faulted (it can't).
internal sealed class GameServiceWorkerSource(IGameEvents events, IRecordingEncoder encoder, IGameEventStore store) : IServiceWorkerSource {
	private readonly object gate = new();
	private DateTime stamp = DateTime.MaxValue;
	private GameEventConfig config = new();

	public IReadOnlyList<ServiceWorkerInfo> Workers {
		get {
			GameEventConfig now;

			lock (gate) {
				var written = store.Stamp();

				if (written != stamp) {
					stamp = written;
					config = store.Load();
				}

				now = config;
			}

			return [Capture(now), Encoder(now)];
		}
	}

	private ServiceWorkerInfo Capture(GameEventConfig now) {
		const string name = "Game capture";
		var process = $"{now.Process}.exe";

		if (!now.Enabled) {
			return new ServiceWorkerInfo(name, "capture · off (/game start)", process, "Stopped");
		}

		var status = events.Status();

		if (status is null) {
			return new ServiceWorkerInfo(name, "capture · starting", process, "Running");
		}

		var detail = status.Phase switch {
			"watching" => $"watching · {status.Squares.Count} squares of {status.Size} px, {SquareSettings.PeriodLabel(status.PeriodMs).ToLowerInvariant()}",
			"background" => "on · the game isn't in front, nothing is read",
			"waiting" => "on · waiting for the game",
			"error" => $"can't read the screen · {status.Error}",
			_ => "starting"
		};

		if (status.Recording is not null) {
			detail += " · recording";
		}

		return new ServiceWorkerInfo(name, $"capture · {detail}", process, status.Phase == "error" ? "Faulted" : "Running");
	}

	private ServiceWorkerInfo Encoder(GameEventConfig now) {
		const string name = "Game encoder";
		var root = RecordingFiles.RootOf(now.RecordFolder);
		var status = encoder.Status();

		if (status is null) {
			return new ServiceWorkerInfo(name, now.Record ? "encoder · not running (/game encode)" : "encoder · off", root, "Stopped");
		}

		var recordings = status.Pending == 1 ? "1 recording" : $"{status.Pending} recordings";

		return status.Phase switch {
			"encoding" => new ServiceWorkerInfo(name, $"encoder · encoding {status.Percent}% · {Path.GetFileName(status.Folder)} · {recordings}", status.Folder ?? root, "Running"),
			"waiting" => new ServiceWorkerInfo(name, $"encoder · waiting for {status.Application} to close · {recordings}", root, "Running"),
			"faulted" => new ServiceWorkerInfo(name, $"encoder · {status.Error}", status.Folder ?? root, "Faulted"),
			_ => new ServiceWorkerInfo(name, "encoder · idle · nothing to encode", root, "Running")
		};
	}
}

// Says on the desktop's list of applications that the game is being watched.
internal sealed class GameDesktopAnnotator(IGameEventStore store, IGameEvents events) : IDesktopAnnotator {
	public string? NoteFor(string process) {
		var config = store.Load();

		if (!string.Equals(process, config.Process, StringComparison.OrdinalIgnoreCase)) {
			return null;
		}

		if (!config.Enabled) {
			return "game events: off";
		}

		if (events.Status() is not { } status) {
			return "game events: on";
		}

		var note = status.Phase switch {
			"watching" => $"game events: watching {status.Squares.Count} squares",
			"background" => "game events: on, not in front",
			"error" => "game events: can't read the screen",
			_ => "game events: on"
		};

		return status.Recording is not null ? note + ", recording" : note;
	}
}
