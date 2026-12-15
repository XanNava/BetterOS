using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;

using Microsoft.Extensions.DependencyInjection;

namespace Alexander.Services.Desktop;

// One application with a window on the desktop, as the rest of Alexander
// sees it: a facade over processes and windows. A program with several
// windows is one application.
//   State: "in front" (one of its windows is), "minimized" (all are), else "open".
//   Note: what another module says about it (IDesktopAnnotator) - e.g. that
//         it's being watched.
public sealed record DesktopApp(
	string Process,
	int ProcessId,
	string Name,
	string Title,
	string State,
	int Windows,
	double MemoryMb,
	string? Note);

// A module that knows something about an application the desktop doesn't.
public interface IDesktopAnnotator {
	// A short note for the application (its process name, no ".exe"), or null.
	string? NoteFor(string process);
}

public interface IDesktop {
	// The applications that have a window now, in front first.
	IReadOnlyList<DesktopApp> Apps();

	// Whether a process of this name (no ".exe") is running at all, window or not.
	bool IsRunning(string process);
}

// Registered by the module that provides it; Windows only.
public static class DesktopServiceCollectionExtensions {
	public static IServiceCollection AddAlexanderDesktop(this IServiceCollection services) {
		if (!OperatingSystem.IsWindows()) {
			return services;
		}

		return Register(services);
	}

	[SupportedOSPlatform("windows")]
	private static IServiceCollection Register(IServiceCollection services) {
		services.AddSingleton<IDesktop, WindowsDesktop>();
		return services;
	}
}

// Top-level windows with EnumWindows, the way the taskbar would list them: visible,
// titled, not owned by another window, not a tool window, not cloaked (a
// suspended store app keeps a hidden window). Cached for a moment: a few
// windows of Alexander ask at once.
[SupportedOSPlatform("windows")]
internal sealed class WindowsDesktop(IEnumerable<IDesktopAnnotator> annotators) : IDesktop {
	private static readonly TimeSpan Fresh = TimeSpan.FromMilliseconds(1500);
	private static readonly TimeSpan RunningFresh = TimeSpan.FromSeconds(3);

	private readonly IDesktopAnnotator[] notes = [.. annotators];
	private readonly object gate = new();
	private readonly Dictionary<string, (long At, bool Running)> running = new(StringComparer.OrdinalIgnoreCase);
	private long appsAt = long.MinValue;
	private IReadOnlyList<DesktopApp> apps = [];

	public IReadOnlyList<DesktopApp> Apps() {
		lock (gate) {
			var now = Environment.TickCount64;

			if (appsAt != long.MinValue && now - appsAt < Fresh.TotalMilliseconds) {
				return apps;
			}

			apps = Read();
			appsAt = now;
			return apps;
		}
	}

	public bool IsRunning(string process) {
		var name = Normalize(process);

		if (name.Length == 0) {
			return false;
		}

		lock (gate) {
			var now = Environment.TickCount64;

			if (running.TryGetValue(name, out var known) && now - known.At < RunningFresh.TotalMilliseconds) {
				return known.Running;
			}

			var found = false;

			try {
				var processes = Process.GetProcessesByName(name);
				found = processes.Length > 0;

				foreach (var each in processes) {
					each.Dispose();
				}
			}
			catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception) {
				found = false;
			}

			running[name] = (now, found);
			return found;
		}
	}

	private sealed class Group {
		public int ProcessId;
		public string Title = "";
		public bool Front;
		public int Windows;
		public int Minimized;
	}

	private List<DesktopApp> Read() {
		var foreground = Native.GetForegroundWindow();
		var groups = new Dictionary<int, Group>();
		var order = new List<int>();

		Native.EnumWindows((window, _) => {
			if (!Listed(window)) {
				return true;
			}

			Native.GetWindowThreadProcessId(window, out var processId);

			if (!groups.TryGetValue((int)processId, out var group)) {
				group = new Group { ProcessId = (int)processId, Title = TitleOf(window) };
				groups[(int)processId] = group;
				order.Add((int)processId);
			}

			group.Windows++;

			if (Native.IsIconic(window)) {
				group.Minimized++;
			}

			if (window == foreground) {
				group.Front = true;
				group.Title = TitleOf(window);
			}

			return true;
		}, IntPtr.Zero);

		var result = new List<DesktopApp>();

		foreach (var processId in order) {
			var group = groups[processId];
			string process;
			double memory;

			try {
				using var each = Process.GetProcessById(group.ProcessId);
				process = each.ProcessName;
				memory = each.WorkingSet64 / 1048576.0;
			}
			catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) {
				continue;
			}

			// Store apps are shown by a host process; the window's title is the app.
			var name = string.Equals(process, "ApplicationFrameHost", StringComparison.OrdinalIgnoreCase) ? group.Title : process;

			result.Add(new DesktopApp(
				process,
				group.ProcessId,
				name,
				group.Title,
				group.Front ? "in front" : group.Minimized == group.Windows ? "minimized" : "open",
				group.Windows,
				Math.Round(memory, 1),
				Note(process)));
		}

		return [.. result.OrderByDescending(app => app.State == "in front").ThenBy(app => app.Name, StringComparer.OrdinalIgnoreCase)];
	}

	private string? Note(string process) {
		foreach (var annotator in notes) {
			try {
				if (annotator.NoteFor(process) is { Length: > 0 } note) {
					return note;
				}
			}
			catch (Exception exception) when (exception is IOException or InvalidOperationException or UnauthorizedAccessException) {
				// That module can't say now.
			}
		}

		return null;
	}

	private static bool Listed(IntPtr window) {
		if (!Native.IsWindowVisible(window) || Native.GetWindow(window, Native.GwOwner) != IntPtr.Zero) {
			return false;
		}

		var style = Native.GetWindowLong(window, Native.GwlExStyle);

		if ((style & Native.WsExNoActivate) != 0 || ((style & Native.WsExToolWindow) != 0 && (style & Native.WsExAppWindow) == 0)) {
			return false;
		}

		if (Native.DwmGetWindowAttribute(window, Native.DwmaCloaked, out var cloaked, sizeof(int)) == 0 && cloaked != 0) {
			return false;
		}

		var className = new StringBuilder(64);
		Native.GetClassName(window, className, className.Capacity);

		return className.ToString() is not ("Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd") && TitleOf(window).Length > 0;
	}

	private static string TitleOf(IntPtr window) {
		var length = Native.GetWindowTextLength(window);

		if (length <= 0) {
			return "";
		}

		var text = new StringBuilder(length + 1);
		Native.GetWindowText(window, text, text.Capacity);
		return text.ToString();
	}

	private static string Normalize(string process) {
		var name = process.Trim();
		return name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? name[..^4] : name;
	}

	private static class Native {
		public const int GwOwner = 4;
		public const int GwlExStyle = -20;
		public const int WsExToolWindow = 0x80;
		public const int WsExAppWindow = 0x40000;
		public const int WsExNoActivate = 0x08000000;
		public const int DwmaCloaked = 14;

		public delegate bool EnumProc(IntPtr window, IntPtr parameter);

		[DllImport("user32.dll")] public static extern bool EnumWindows(EnumProc callback, IntPtr parameter);
		[DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr window);
		[DllImport("user32.dll")] public static extern bool IsIconic(IntPtr window);
		[DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
		[DllImport("user32.dll")] public static extern IntPtr GetWindow(IntPtr window, int command);
		[DllImport("user32.dll")] public static extern int GetWindowLong(IntPtr window, int index);
		[DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);
		[DllImport("user32.dll")] public static extern int GetWindowTextLength(IntPtr window);
		[DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetWindowText(IntPtr window, StringBuilder text, int maximum);
		[DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetClassName(IntPtr window, StringBuilder text, int maximum);
		[DllImport("dwmapi.dll")] public static extern int DwmGetWindowAttribute(IntPtr window, int attribute, out int value, int size);
	}
}
