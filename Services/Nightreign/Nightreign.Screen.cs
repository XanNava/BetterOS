using System.Diagnostics;
using System.Runtime.Versioning;

namespace Alexander.Services.Nightreign;

// Running: the game's process is there. InFront: its window is the one in
// front (only then are squares taken); Client: that window's picture, in
// screen pixels.
public readonly record struct GameWindow(bool Running, bool InFront, PixelRect Client);

// Small squares of a screen. Slot n is the n-th rect given to SetRegions.
public interface ISquareCapture : IDisposable {
	// Frames taken from the screen so far.
	long Frames { get; }

	// False until a frame has been taken for the current squares.
	bool HasContent { get; }

	void SetRegions(IReadOnlyList<PixelRect> rects);

	// Takes the newest frame if the screen changed; true when it did.
	bool Refresh();

	// The asked-for squares as RGB (3 bytes a pixel, the rect's width x
	// height). A square that's off the screen isn't visited.
	void Read(IReadOnlyList<int> which, Action<int, byte[]> visit);
}

// Where the game is, and a capture of the screen it's on. The watcher only
// knows this - a test gives a made-up screen.
public interface IGameScreen {
	// Called once on the thread that will use it.
	void PrepareThread();

	GameWindow Find(string processName);

	ISquareCapture Open(PixelRect client);

	// A sound for "done" / "couldn't", heard while the game fills the screen.
	void Signal(bool ok);
}

[SupportedOSPlatform("windows")]
internal sealed class WindowsGameScreen : IGameScreen {
	private uint knownProcess;
	private string knownName = "";
	private long runningCheckedAt = long.MinValue;
	private bool running;

	public void PrepareThread() {
		// Per-monitor aware (-4): window and screen sizes in real pixels,
		// whatever the Shell process itself is.
		CaptureNative.SetThreadDpiAwarenessContext(new IntPtr(-4));
	}

	public GameWindow Find(string processName) {
		var name = processName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? processName[..^4] : processName;
		var foreground = CaptureNative.GetForegroundWindow();

		if (foreground != IntPtr.Zero && !CaptureNative.IsIconic(foreground)) {
			CaptureNative.GetWindowThreadProcessId(foreground, out var processId);

			if (string.Equals(NameOf(processId), name, StringComparison.OrdinalIgnoreCase)
				&& CaptureNative.GetClientRect(foreground, out var client)) {

				var origin = new CaptureNative.POINT();
				CaptureNative.ClientToScreen(foreground, ref origin);

				if (client.Right > 0 && client.Bottom > 0) {
					return new GameWindow(true, true, new PixelRect(origin.X, origin.Y, client.Right, client.Bottom));
				}
			}
		}

		var now = Environment.TickCount64;

		if (now - runningCheckedAt > 3000 || runningCheckedAt == long.MinValue) {
			runningCheckedAt = now;

			try {
				var processes = Process.GetProcessesByName(name);
				running = processes.Length > 0;

				foreach (var process in processes) {
					process.Dispose();
				}
			}
			catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception) {
				running = false;
			}
		}

		return new GameWindow(running, false, default);
	}

	public ISquareCapture Open(PixelRect client) {
		return new ScreenCapture(RegionCapture.Open(client.X + client.Width / 2, client.Y + client.Height / 2));
	}

	public void Signal(bool ok) {
		CaptureNative.Beep(ok ? 880u : 220u, ok ? 120u : 300u);
	}

	private string NameOf(uint processId) {
		if (processId == knownProcess) {
			return knownName;
		}

		knownProcess = processId;

		try {
			using var process = Process.GetProcessById((int)processId);
			knownName = process.ProcessName;
		}
		catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) {
			knownName = "";
		}

		return knownName;
	}

	// RegionCapture, giving each square as RGB of the size asked for (a
	// square cut by the screen's edge is filled out with black).
	private sealed unsafe class ScreenCapture(RegionCapture capture) : ISquareCapture {
		private IReadOnlyList<PixelRect> asked = [];

		public long Frames => capture.Frames;
		public bool HasContent => capture.HasContent;

		public void SetRegions(IReadOnlyList<PixelRect> rects) {
			asked = [.. rects];
			capture.SetRegions(asked);
		}

		public bool Refresh() => capture.Refresh();

		public void Read(IReadOnlyList<int> which, Action<int, byte[]> visit) {
			capture.Read(which, (slot, pixels, stride, width, height, bgra) => {
				var rgb = SquareSignature.Rgb(pixels, stride, width, height, bgra);
				var rect = asked[slot];

				if (width != rect.Width || height != rect.Height) {
					var whole = new byte[rect.Width * rect.Height * 3];

					for (var y = 0; y < height; y++) {
						Buffer.BlockCopy(rgb, y * width * 3, whole, y * rect.Width * 3, width * 3);
					}

					rgb = whole;
				}

				visit(slot, rgb);
			});
		}

		public void Dispose() => capture.Dispose();
	}
}
