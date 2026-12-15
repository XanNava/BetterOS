using System.Globalization;
using System.Text.Json;

using Alexander.Shared;

namespace Alexander.Services.AI;

// What AI requests cost, and the limits Alexander holds them to.
//
//   ai-prices.json  USD per million input and output tokens, by model, and
//                   "limits": maxPerRequest (an Ask AI plan's estimate may
//                   not exceed it) and maxPerDay (no AI request is sent
//                   once today's spending reaches it). Written with
//                   defaults on first use; edit it to add your other
//                   providers' models, correct prices, or set limits
//                   (null = no limit).
//   ai-spend.json   what each day's requests actually cost, from the
//                   tokens providers reported - the running total
//                   maxPerDay is checked against.
//
// A model with no price is "price unknown": its requests can't be
// counted, so a set limit refuses them rather than guess.
public sealed class AiPricing(AppPaths paths) {
	private const int DaysKept = 60;

	private static readonly SemaphoreSlim LedgerGate = new(1, 1);

	public sealed record Price(decimal InputPerMillion, decimal OutputPerMillion);

	public sealed class Limits {
		public decimal? MaxPerRequest { get; set; }
		public decimal? MaxPerDay { get; set; }

		// The budget: no AI request is sent once the total spent (since
		// ai-spend.json's "since") reaches it - e.g. what you put on the API.
		public decimal? MaxTotal { get; set; }
	}

	public sealed class PriceFile {
		public string Note { get; set; } =
			"USD per million tokens. Keys match a model id, or the start of one. " +
			"Claude prices: Anthropic's published first-party rates as of 2026-10-06. " +
			"limits (USD, null = none): maxPerRequest caps one Ask AI plan's estimate; " +
			"maxPerDay stops all AI requests once today's spending reaches it; " +
			"maxTotal (the budget) stops them once everything spent reaches it (/ai budget).";

		public Limits Limits { get; set; } = new();

		public Dictionary<string, Price> Models { get; set; } = new(StringComparer.OrdinalIgnoreCase);
	}

	public sealed class SpendFile {
		public Dictionary<string, decimal> Days { get; set; } = [];

		// Everything spent since Since (yyyy-MM-dd) - kept apart from Days,
		// which only holds the last 60. Null in files from before it: the
		// days' sum stands in.
		public decimal? Total { get; set; }
		public string? Since { get; set; }

		// Spending per model (its id as the provider reports it) since
		// ModelsSince: the budget's breakdown, for the usage windows. Null in
		// files from before it - that spending isn't split by model.
		public Dictionary<string, decimal>? Models { get; set; }
		public string? ModelsSince { get; set; }

		// Spending per hour ("yyyy-MM-dd HH", local time) since HoursSince
		// (the hour it began being recorded), for the usage window's hourly
		// chart; kept as long as Days. Null in files from before it.
		public Dictionary<string, decimal>? Hours { get; set; }
		public string? HoursSince { get; set; }
	}

	// Where the budget stands. Max null = no budget set.
	public sealed record Budget(decimal? Max, decimal Spent, string Since, decimal Today, decimal? MaxPerDay) {
		public decimal? Remaining => Max is { } max ? Math.Max(0, max - Spent) : null;
		public bool Exhausted => Max is { } max && Spent >= max;
		public double? Fraction => Max is { } max and > 0 ? (double)Math.Min(1, Spent / max) : null;

		public string Describe() {
			var budget = Max is { } max
				? $"{Money(Spent)} of {Money(max)} budget spent ({Fraction:P0}), {Money(Remaining)} left{(Exhausted ? " - BUDGET REACHED: AI requests are refused" : "")}"
				: $"{Money(Spent)} spent, no budget set (/ai budget --set 5)";

			return $"{budget}. Since {Since}; today {Money(Today)}{(MaxPerDay is { } day ? $" of {Money(day)} a day" : "")}.";
		}
	}

	private static readonly Dictionary<string, Price> Defaults = new(StringComparer.OrdinalIgnoreCase) {
		["claude-fable-5-1"] = new(10.00m, 50.00m),
		["claude-fable-5"] = new(10.00m, 50.00m),
		["claude-opus-5-5"] = new(4.00m, 20.00m),
		["claude-opus-5"] = new(5.00m, 25.00m),
		["claude-opus-4-8"] = new(5.00m, 25.00m),
		["claude-opus-4-7"] = new(5.00m, 25.00m),
		["claude-opus-4-6"] = new(5.00m, 25.00m),
		["claude-sonnet-5-5"] = new(2.00m, 10.00m),
		["claude-sonnet-5"] = new(2.00m, 10.00m),
		["claude-sonnet-4-6"] = new(3.00m, 15.00m),
		["claude-haiku-5-5"] = new(0.10m, 0.50m),
		["claude-haiku-4-5"] = new(1.00m, 5.00m)
	};

	public string FilePath => Path.Combine(paths.GlobalRoot, "ai-prices.json");
	public string SpendPath => Path.Combine(paths.GlobalRoot, "ai-spend.json");

	private static string Today => DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

	private static string ThisHour => DateTime.Now.ToString("yyyy-MM-dd HH", CultureInfo.InvariantCulture);

	// Null when the model has no price.
	public async Task<decimal?> CostAsync(string model, int inputTokens, int outputTokens, CancellationToken cancellationToken) {
		var prices = (await LoadAsync(cancellationToken)).Models;

		// The longest key that the model id starts with, so
		// "claude-opus-5-5" isn't priced as "claude-opus-5".
		var match = prices
			.Where(pair => model.StartsWith(pair.Key, StringComparison.OrdinalIgnoreCase))
			.OrderByDescending(pair => pair.Key.Length)
			.Select(pair => pair.Value)
			.FirstOrDefault();

		return match is null
			? null
			: inputTokens / 1_000_000m * match.InputPerMillion + outputTokens / 1_000_000m * match.OutputPerMillion;
	}

	public async Task<Limits> LimitsAsync(CancellationToken cancellationToken) {
		return (await LoadAsync(cancellationToken)).Limits;
	}

	public async Task<decimal> SpentTodayAsync(CancellationToken cancellationToken) {
		var ledger = await JsonFiles.ReadAsync<SpendFile>(SpendPath, cancellationToken);
		return ledger?.Days.GetValueOrDefault(Today) ?? 0;
	}

	// Before any AI request: refused, with nothing sent, once today's
	// spending has reached maxPerDay, or everything spent has reached the
	// budget (maxTotal).
	public async Task EnforceDailyCapAsync(CancellationToken cancellationToken) {
		var budget = await BudgetAsync(cancellationToken);

		if (budget.Exhausted) {
			throw new AiLimitException(
				$"Your AI budget is used up: {Money(budget.Spent)} spent of {Money(budget.Max)} (since {budget.Since}). Nothing was sent. " +
				"Add funds and raise it with /ai budget --set <dollars>.");
		}

		if (budget.MaxPerDay is { } cap && budget.Today >= cap) {
			throw new AiLimitException(
				$"Today's AI spending ({Money(budget.Today)}) has reached your daily limit ({Money(cap)}). Nothing was sent. " +
				$"Raise or clear limits.maxPerDay in {FilePath} to continue today.");
		}
	}

	// Before a request with a known estimate: refused if it would take the
	// spending past the budget.
	public async Task EnforceBudgetAsync(decimal? estimate, CancellationToken cancellationToken) {
		var budget = await BudgetAsync(cancellationToken);

		if (budget.Max is { } max && estimate is { } cost && budget.Spent + cost > max) {
			throw new AiLimitException(
				$"This request is estimated at {Money(cost)}, but only {Money(budget.Remaining)} of your {Money(max)} budget is left. Nothing was sent. " +
				"Raise it with /ai budget --set <dollars>.");
		}
	}

	public async Task<Budget> BudgetAsync(CancellationToken cancellationToken) {
		var limits = await LimitsAsync(cancellationToken);
		var ledger = await JsonFiles.ReadAsync<SpendFile>(SpendPath, cancellationToken) ?? new SpendFile();

		return new Budget(
			limits.MaxTotal,
			ledger.Total ?? ledger.Days.Values.Sum(),
			ledger.Since ?? ledger.Days.Keys.Order().FirstOrDefault() ?? Today,
			ledger.Days.GetValueOrDefault(Today),
			limits.MaxPerDay);
	}

	// Sets (or clears, null) the budget in ai-prices.json.
	public async Task SetBudgetAsync(decimal? max, CancellationToken cancellationToken) {
		var file = await LoadAsync(cancellationToken);
		file.Limits.MaxTotal = max;
		await JsonFiles.WriteAsync(FilePath, file, cancellationToken);
	}

	// Starts counting the budget's spending again from now (new funds).
	public async Task ResetSpentAsync(CancellationToken cancellationToken) {
		await LedgerGate.WaitAsync(cancellationToken);

		try {
			var ledger = await JsonFiles.ReadAsync<SpendFile>(SpendPath, cancellationToken) ?? new SpendFile();
			ledger.Total = 0;
			ledger.Since = Today;
			ledger.Models = null;
			ledger.ModelsSince = Today;
			await JsonFiles.WriteAsync(SpendPath, ledger, cancellationToken);
		}
		finally {
			LedgerGate.Release();
		}
	}

	// After a request: its cost, when the provider reported tokens and the
	// model has a price, goes on today's total.
	public async Task RecordAsync(string model, int? inputTokens, int? outputTokens, CancellationToken cancellationToken) {
		if (inputTokens is null || outputTokens is null
			|| await CostAsync(model, inputTokens.Value, outputTokens.Value, cancellationToken) is not { } cost) {

			return;
		}

		await LedgerGate.WaitAsync(cancellationToken);

		try {
			var ledger = await JsonFiles.ReadAsync<SpendFile>(SpendPath, cancellationToken) ?? new SpendFile();

			// The budget's running total (from the days' sum the first time).
			ledger.Since ??= ledger.Days.Keys.Order().FirstOrDefault() ?? Today;
			ledger.Total = (ledger.Total ?? ledger.Days.Values.Sum()) + cost;

			ledger.Days[Today] = ledger.Days.GetValueOrDefault(Today) + cost;

			ledger.Models ??= [];
			ledger.ModelsSince ??= Today;
			ledger.Models[model] = ledger.Models.GetValueOrDefault(model) + cost;

			ledger.Hours ??= [];
			ledger.HoursSince ??= ThisHour;
			ledger.Hours[ThisHour] = ledger.Hours.GetValueOrDefault(ThisHour) + cost;

			foreach (var old in ledger.Days.Keys.Order().SkipLast(DaysKept).ToList()) {
				ledger.Days.Remove(old);
			}

			// Hours go with their days.
			var firstDay = ledger.Days.Keys.Order().FirstOrDefault() ?? Today;

			foreach (var old in ledger.Hours.Keys.Where(hour => string.CompareOrdinal(hour[..Math.Min(10, hour.Length)], firstDay) < 0).ToList()) {
				ledger.Hours.Remove(old);
			}

			await JsonFiles.WriteAsync(SpendPath, ledger, cancellationToken);
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException) {
			// Losing one entry beats failing a request that already succeeded.
		}
		finally {
			LedgerGate.Release();
		}
	}

	// The spending file as it is now (an empty one if there's none yet).
	public async Task<SpendFile> LedgerAsync(CancellationToken cancellationToken) {
		return await JsonFiles.ReadAsync<SpendFile>(SpendPath, cancellationToken) ?? new SpendFile();
	}

	public static string Money(decimal? cost) {
		return cost switch {
			null => "price unknown",
			< 0.01m => "$" + cost.Value.ToString("0.0000", CultureInfo.InvariantCulture),
			_ => "$" + cost.Value.ToString("0.00", CultureInfo.InvariantCulture)
		};
	}

	private async Task<PriceFile> LoadAsync(CancellationToken cancellationToken) {
		try {
			if (!File.Exists(FilePath)) {
				await JsonFiles.WriteAsync(FilePath, new PriceFile { Models = new(Defaults, StringComparer.OrdinalIgnoreCase) }, cancellationToken);
			}

			var file = await JsonFiles.ReadAsync<PriceFile>(FilePath, cancellationToken) ?? new PriceFile();
			file.Limits ??= new Limits();

			file.Models = file.Models is { Count: > 0 } models
				? new(models, StringComparer.OrdinalIgnoreCase)
				: new(Defaults, StringComparer.OrdinalIgnoreCase);

			return file;
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException) {
			// A broken price file shouldn't stop the AI working; the
			// built-in prices stand in, with no limits.
			return new PriceFile { Models = new(Defaults, StringComparer.OrdinalIgnoreCase) };
		}
	}
}
