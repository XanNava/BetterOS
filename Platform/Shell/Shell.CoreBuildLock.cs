namespace Alexander.Shell;

// A lock file every Shell takes around "dotnet build" on Core, so two
// Shells (one per command window) never build it at the same moment. It's
// held open with no sharing; another Shell waits until it's let go. A Shell
// that dies lets go with it (the OS closes the file), so it can't stick.
internal sealed class CoreBuildLock : IDisposable {
	private static readonly TimeSpan GiveUpAfter = TimeSpan.FromMinutes(5);

	private readonly FileStream file;

	private CoreBuildLock(FileStream file) {
		this.file = file;
	}

	public static string LockPath => Path.Combine(
		Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
		"Alexander", "state", "core-build.lock");

	// Waits its turn (saying so once). After GiveUpAfter it builds anyway
	// rather than never: a stuck lock is worse than one clash.
	public static async Task<IDisposable> AcquireAsync(CancellationToken cancellationToken) {
		Directory.CreateDirectory(Path.GetDirectoryName(LockPath)!);

		var started = DateTime.UtcNow;
		var said = false;

		while (true) {
			try {
				return new CoreBuildLock(new FileStream(LockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None));
			}
			catch (IOException) when (DateTime.UtcNow - started < GiveUpAfter) {
				if (!said) {
					Console.WriteLine("Waiting for another Shell to finish building Core...");
					said = true;
				}

				await Task.Delay(TimeSpan.FromMilliseconds(500), cancellationToken);
			}
			catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
				Console.WriteLine($"Couldn't take the Core build lock ({exception.Message}); building anyway.");
				return new Nothing();
			}
		}
	}

	public void Dispose() {
		file.Dispose();
	}

	private sealed class Nothing : IDisposable {
		public void Dispose() { }
	}
}
