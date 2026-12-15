namespace Alexander.Core;

// What /undo reverses: one step per command that changed something
// (/mkdir, /make, /rm, /copy, /move, /cd), newest last. Lives as long as this Core
// generation - /rebuild starts an empty history.
public sealed class UndoHistory {
	private const int MaxSteps = 200;

	private readonly object gate = new();
	private readonly List<UndoStep> steps = [];

	public IReadOnlyList<UndoStep> Steps {
		get {
			lock (gate) {
				return [.. steps];
			}
		}
	}

	// undo returns what it did, for the output; it throws
	// CommandValidationException when it can't (the thing changed since).
	public void Push(string description, Func<CancellationToken, Task<string>> undo) {
		lock (gate) {
			steps.Add(new UndoStep(description, undo));

			if (steps.Count > MaxSteps) {
				steps.RemoveAt(0);
			}
		}
	}

	public UndoStep? Pop() {
		lock (gate) {
			if (steps.Count == 0) {
				return null;
			}

			var last = steps[^1];
			steps.RemoveAt(steps.Count - 1);
			return last;
		}
	}

	// A step that couldn't be undone goes back, so it can be retried.
	public void Restore(UndoStep step) {
		lock (gate) {
			steps.Add(step);
		}
	}
}

public sealed record UndoStep(string Description, Func<CancellationToken, Task<string>> Undo);
