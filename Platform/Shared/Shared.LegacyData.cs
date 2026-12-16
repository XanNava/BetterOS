namespace BetterOS.Shared;

// BetterOS used to be called Alexander, and its per-user data lived in %AppData%\Alexander. The first time any
// BetterOS process starts, this copies that folder into %AppData%\BetterOS so settings, databases, notes and usage
// carry over. It only copies: nothing is moved or deleted (the old folder stays as a backup; remove it by hand
// when you are happy), files already in the new folder are never overwritten, and every process may call it
// (a named mutex lines them up). The marker file is written only after a copy with no failures, so a locked
// file is retried on the next start. The GUI host compiles this same file (a link in BetterOS.Gui.csproj),
// because it reads its settings before any Shell, and so before AppPaths, exists.
public static class LegacyData {
	public const string OldFolderName = "Alexander";
	public const string NewFolderName = "BetterOS";
	public const string Marker = ".migrated-from-alexander";

	public static void MigrateAppData() {
		var roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
		Migrate(Path.Combine(roaming, OldFolderName), Path.Combine(roaming, NewFolderName));
	}

	// True when there is nothing left to do: copied, or there was no old folder. False: try again next start.
	public static bool Migrate(string oldFolder, string newFolder) {
		try {
			if (!Directory.Exists(oldFolder) || File.Exists(Path.Combine(newFolder, Marker))) {
				return true;
			}

			using var gate = new Mutex(false, "Local\\BetterOS.LegacyData");
			var owned = false;

			try {
				owned = gate.WaitOne(TimeSpan.FromSeconds(10));
			}
			catch (AbandonedMutexException) {
				owned = true;
			}

			if (!owned) {
				return false;
			}

			try {
				if (File.Exists(Path.Combine(newFolder, Marker))) {
					return true;
				}

				var failed = CopyMissing(oldFolder, newFolder);

				if (failed == 0) {
					Directory.CreateDirectory(newFolder);
					File.WriteAllText(Path.Combine(newFolder, Marker), DateTimeOffset.Now.ToString("O"));
				}

				return failed == 0;
			}
			finally {
				gate.ReleaseMutex();
			}
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
			return false;
		}
	}

	// The application's own state database is rebuilt at every start under its new name (BetterOS.adb); copying the
	// old Alexander.adb would only leave a stale second one in the Database panel.
	private static bool IsRebuilt(string file) {
		var name = Path.GetFileName(file);
		return name.Equals("Alexander.adb", StringComparison.OrdinalIgnoreCase) || name.Equals("Alexander.adb.bak", StringComparison.OrdinalIgnoreCase);
	}

	// Copies what the new folder does not have yet. Returns how many files could not be copied.
	private static int CopyMissing(string from, string to) {
		var failed = 0;
		Directory.CreateDirectory(to);

		foreach (var file in Directory.EnumerateFiles(from)) {
			var target = Path.Combine(to, Path.GetFileName(file));

			if (File.Exists(target) || IsRebuilt(file)) {
				continue;
			}

			try {
				File.Copy(file, target, overwrite: false);
			}
			catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
				failed++;
			}
		}

		foreach (var directory in Directory.EnumerateDirectories(from)) {
			failed += CopyMissing(directory, Path.Combine(to, Path.GetFileName(directory)));
		}

		return failed;
	}
}
