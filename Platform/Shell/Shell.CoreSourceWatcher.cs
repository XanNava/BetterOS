namespace Alexander.Shell;

// Watches the solution's sources so a saved change reloads Core by itself
// (host mode). Changes are told apart by where they are:
//
//   * Swappable - Platform\Core, Platform\Shared, Services: what Core's
//     load context holds, so a rebuild and swap picks them up.
//   * Restart only - Platform\Contracts, Platform\Graphics (shared with the
//     Shell's own context, so a new Core can't bring a new copy), and
//     Platform\Hosting, Platform\Shell (the Shell itself).
//
// Editors save in bursts, and a change is often several files saved one
// after another, so Settled is raised once nothing has been saved for
// SettleTime. bin, obj and dot folders (.vs, .git) are ignored, so builds
// don't set it off. Settled is raised on a thread-pool thread.
internal sealed class CoreSourceWatcher : IDisposable {
	private static readonly TimeSpan SettleTime = TimeSpan.FromSeconds(3);

	private static readonly string[] Swappable = [
		Path.Combine("Platform", "Core"),
		Path.Combine("Platform", "Shared"),
		"Services"
	];

	private static readonly string[] RestartOnly = [
		Path.Combine("Platform", "Contracts"),
		Path.Combine("Platform", "Graphics"),
		Path.Combine("Platform", "Hosting"),
		Path.Combine("Platform", "Shell")
	];

	private readonly string root;
	private readonly FileSystemWatcher watcher;
	private readonly object gate = new();
	private int version;
	private string? lastSwappable;
	private string? lastRestartOnly;
	private bool disposed;

	public CoreSourceWatcher(string root) {
		this.root = Path.GetFullPath(root);

		watcher = new FileSystemWatcher(this.root) {
			IncludeSubdirectories = true,
			NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size | NotifyFilters.CreationTime
		};

		watcher.Changed += OnEvent;
		watcher.Created += OnEvent;
		watcher.Renamed += OnEvent;
		watcher.Deleted += OnEvent;
		watcher.EnableRaisingEvents = true;
	}

	// Saving has stopped. Swappable / RestartOnly: the last such file saved
	// in this burst (relative to the solution), or null when none was.
	public event Action<SourceChange>? Settled;

	public void Dispose() {
		lock (gate) {
			disposed = true;
		}

		watcher.Dispose();
	}

	private void OnEvent(object sender, FileSystemEventArgs e) {
		var relative = Path.GetRelativePath(root, e.FullPath);
		var kind = Classify(relative);

		if (kind is null) {
			return;
		}

		int mine;

		lock (gate) {
			if (disposed) {
				return;
			}

			if (kind == true) {
				lastRestartOnly = relative;
			} else {
				lastSwappable = relative;
			}

			mine = ++version;
		}

		_ = SettleAsync(mine);
	}

	private async Task SettleAsync(int mine) {
		await Task.Delay(SettleTime);

		SourceChange change;

		lock (gate) {
			if (disposed || mine != version) {
				return;
			}

			change = new SourceChange(lastSwappable, lastRestartOnly);
			(lastSwappable, lastRestartOnly) = (null, null);
		}

		Settled?.Invoke(change);
	}

	// true: restart only; false: swappable; null: not a source we care about.
	private static bool? Classify(string relative) {
		var extension = Path.GetExtension(relative).ToLowerInvariant();

		if (extension is not (".cs" or ".csproj" or ".props" or ".targets")) {
			return null;
		}

		var parts = relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

		if (parts.Any(part => part.Equals("bin", StringComparison.OrdinalIgnoreCase)
			|| part.Equals("obj", StringComparison.OrdinalIgnoreCase)
			|| part.StartsWith('.'))) {
			return null;
		}

		// A .props/.targets at the solution root affects every project.
		if (parts.Length == 1) {
			return extension is ".props" or ".targets" ? true : null;
		}

		bool Under(string folder) =>
			relative.StartsWith(folder + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

		if (RestartOnly.Any(Under)) {
			return true;
		}

		return Swappable.Any(Under) ? false : null;
	}
}

internal sealed record SourceChange(string? Swappable, string? RestartOnly);
