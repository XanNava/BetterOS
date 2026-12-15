using Alexander.Services.AI;

namespace Alexander.Services.Nightreign;

// Says when the AI shouldn't be asked any more because the usage is about
// to run out. Asked before every question; a test gives its own.
public interface IUsageGuard {
	// Why to stop, in words for the user - or null: go on. stopAtPercent:
	// how much of a limit may be used before stopping (90 = stop with a
	// tenth left).
	string? WhyStop(int stopAtPercent);
}

// Three limits, any one stops it:
//   - the AI budget (/ai budget): what's spent of it;
//   - the daily limit (ai-prices.json maxPerDay): what's spent today;
//   - the Claude app's own usage, as its window shows it (read again when
//     the reading is more than a few minutes old).
// A limit that isn't set, or a usage that was never read, stops nothing.
internal sealed class AiUsageGuard(AiPricing pricing) : IUsageGuard {
	private static readonly TimeSpan Fresh = TimeSpan.FromMinutes(5);

	public string? WhyStop(int stopAtPercent) {
		var share = Math.Clamp(stopAtPercent, 1, 100) / 100m;

		try {
			var budget = Task.Run(() => pricing.BudgetAsync(CancellationToken.None)).GetAwaiter().GetResult();

			if (budget.Max is { } max and > 0 && budget.Spent >= max * share) {
				return $"the AI budget is {budget.Spent / max:P0} spent ({budget.Remaining:0.00} left of {max:0.00})";
			}

			if (budget.MaxPerDay is { } day and > 0 && budget.Today >= day * share) {
				return $"today's AI spending is at {budget.Today / day:P0} of the daily limit ({budget.Today:0.00} of {day:0.00})";
			}
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Text.Json.JsonException) {
			// Unreadable now: the AI client's own check still stands.
		}

		ClaudeAppUsage.RefreshIfOlderThan(Fresh);

		// An old reading says nothing about now (the limit resets).
		if (ClaudeAppUsage.Read() is { Percent: { } percent } reading
			&& reading.Age < TimeSpan.FromHours(1)
			&& percent >= stopAtPercent) {

			return $"the Claude app's usage is at {percent:0}% ({reading.Text})";
		}

		return null;
	}
}
