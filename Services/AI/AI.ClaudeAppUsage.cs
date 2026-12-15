using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Alexander.Services.AI;

// The Claude desktop app's own usage, as its window words it ("Weekly ·
// Fable: 28%, Resets Wed 6:00 PM"), kept in
// %AppData%\Alexander\claude-app-usage.json.
//
// The GUI's panels write it after each AI request they make (their
// ClaudeApp). That alone leaves it as old as the last request - so here it
// can be read afresh from the Shell side too: by the usage window when it
// refreshes, and by whatever wants to stop before the usage runs out. The
// reading is done by the panels' own script (its read-only "status" action:
// the usage button's name, through UI Automation - nothing is clicked, the
// window isn't brought forward), which they leave in %TEMP%\Alexander\claude-app.
public static class ClaudeAppUsage {
	public sealed record Reading(string Text, double? Percent, DateTimeOffset At) {
		public TimeSpan Age => DateTimeOffset.Now - At;
	}

	private static int refreshing;
	private static long lastTry = long.MinValue;

	public static string FilePath => Path.Combine(
		Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Alexander", "claude-app-usage.json");

	private static string ScriptFolder => Path.Combine(Path.GetTempPath(), "Alexander", "claude-app");

	// What was read last; null when there's no reading.
	public static Reading? Read() {
		try {
			if (!File.Exists(FilePath)) {
				return null;
			}

			using var saved = JsonDocument.Parse(File.ReadAllText(FilePath));
			var root = saved.RootElement;

			if (root.ValueKind != JsonValueKind.Object
				|| !root.TryGetProperty("text", out var said)
				|| said.ValueKind != JsonValueKind.String
				|| said.GetString() is not { Length: > 0 } text) {

				return null;
			}

			var at = root.TryGetProperty("at", out var when) && when.ValueKind == JsonValueKind.String
				&& DateTimeOffset.TryParse(when.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.None, out var read)
					? read
					: DateTimeOffset.MinValue;

			if (text.StartsWith("Usage:", StringComparison.OrdinalIgnoreCase)) {
				text = text["Usage:".Length..].Trim();
			}

			var match = Regex.Match(text, @"(\d+(?:\.\d+)?)\s*%");

			double? percent = match.Success
				&& double.TryParse(match.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
					? value
					: null;

			return new Reading(text, percent, at);
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException) {
			return null;
		}
	}

	// The Claude app has a window showing (not just its tray icon).
	public static bool AppOpen() {
		if (!OperatingSystem.IsWindows()) {
			return false;
		}

		try {
			var processes = Process.GetProcessesByName("claude");

			try {
				return processes.Any(process => process.MainWindowHandle != IntPtr.Zero);
			}
			finally {
				foreach (var process in processes) {
					process.Dispose();
				}
			}
		}
		catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception) {
			return false;
		}
	}

	// Reads the usage from the app's window now and saves it. False when it
	// couldn't (the app isn't open, the panels haven't left their script yet,
	// another read is going) - what was read before stands.
	public static async Task<bool> RefreshAsync(CancellationToken cancellationToken) {
		if (!AppOpen() || Interlocked.Exchange(ref refreshing, 1) == 1) {
			return false;
		}

		var result = Path.Combine(ScriptFolder, Guid.NewGuid().ToString("N") + ".result.json");

		try {
			Volatile.Write(ref lastTry, Environment.TickCount64);

			// The newest version of the script the panels wrote.
			var script = Directory.Exists(ScriptFolder)
				? Directory.EnumerateFiles(ScriptFolder, "claude-window-*.ps1").OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault()
				: null;

			if (script is null) {
				return false;
			}

			var start = new ProcessStartInfo {
				FileName = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"),
				UseShellExecute = false,
				CreateNoWindow = true,
				RedirectStandardOutput = true,
				RedirectStandardError = true
			};

			foreach (var argument in new[] { "-NoProfile", "-NonInteractive", "-STA", "-ExecutionPolicy", "Bypass", "-File", script, "-Action", "status", "-Result", result }) {
				start.ArgumentList.Add(argument);
			}

			using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
			limit.CancelAfter(TimeSpan.FromSeconds(45));

			using var process = Process.Start(start);

			if (process is null) {
				return false;
			}

			var errors = process.StandardError.ReadToEndAsync(limit.Token);
			var output = process.StandardOutput.ReadToEndAsync(limit.Token);

			try {
				await process.WaitForExitAsync(limit.Token);
				await Task.WhenAll(errors, output);
			}
			catch (OperationCanceledException) {
				try {
					process.Kill(entireProcessTree: true);
				}
				catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception) {
				}

				cancellationToken.ThrowIfCancellationRequested();
				return false;
			}

			if (!File.Exists(result)
				|| JsonNode.Parse(await File.ReadAllTextAsync(result, cancellationToken)) is not JsonObject answer
				|| answer["usage"] is not JsonValue value
				|| !value.TryGetValue<string>(out var usage)
				|| usage.Trim().Length == 0) {

				return false;
			}

			var temporary = FilePath + ".tmp";
			Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
			await File.WriteAllTextAsync(
				temporary,
				new JsonObject { ["text"] = usage.Trim(), ["at"] = DateTimeOffset.Now.ToString("o") }.ToJsonString(),
				cancellationToken);
			File.Move(temporary, FilePath, overwrite: true);
			return true;
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or System.ComponentModel.Win32Exception) {
			return false;
		}
		finally {
			try {
				File.Delete(result);
			}
			catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
			}

			Interlocked.Exchange(ref refreshing, 0);
		}
	}

	// In the background, when the reading is older than this - and no more
	// often than that, however many ask.
	public static void RefreshIfOlderThan(TimeSpan age) {
		var last = Volatile.Read(ref lastTry);

		if ((Read() is { } reading && reading.Age < age)
			|| (last != long.MinValue && Environment.TickCount64 - last < age.TotalMilliseconds)) {

			return;
		}

		Volatile.Write(ref lastTry, Environment.TickCount64);

		_ = Task.Run(async () => {
			try {
				await RefreshAsync(CancellationToken.None);
			}
			catch (Exception) {
				// Not read this time.
			}
		});
	}
}
