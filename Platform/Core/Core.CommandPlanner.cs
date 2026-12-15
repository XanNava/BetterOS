using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

using Alexander.Contracts;
using Alexander.Services.AI;
using Alexander.Shared;

namespace Alexander.Core;

// ICommandPlanner: a request in, a reviewed list of Alexander commands out.
//
//   1. Plan   - the request goes to the AI wrapped in a template: the
//               folder, what's in it, and every command it may use, read
//               from the live catalog (so a new service layer's commands
//               are offered with no change here), plus the answer format:
//               one fenced ```alexander block, one command per line.
//   2. Scan   - only lines in that block count, and only when they start
//               with an allowed command's identifier; anything else is
//               "blocked" with the reason, and never reaches the review.
//   3. Review - a second request asks the AI whether each command should
//               run, and why, as JSON.
//
// Both requests' tokens are reported (or estimated, ~4 characters a
// token, when the provider doesn't say) and priced from ai-prices.json.
public sealed partial class CommandPlanner(
	CommandCatalog catalog,
	IEnumerable<IServiceCommandLayer> layers,
	IAiClient ai,
	IAiClientStore clients,
	IStateStore stateStore,
	AiPricing pricing) {

	// For estimates before anything is sent.
	private const int AssumedPlanOutput = 400;
	private const int AssumedReviewOutput = 300;
	private const int MaxListing = 60;

	private readonly HashSet<string> layerEntries = layers
		.Select(layer => $"/{layer.Name}")
		.ToHashSet(StringComparer.OrdinalIgnoreCase);

	// The catalog's commands the AI may use: Alexander's own, minus those
	// that reach outside it or would derail a plan. Each excluded one
	// says why, which is also what a plan that uses it is told.
	public IReadOnlyList<CommandDefinition> Allowed =>
		catalog.Definitions.Where(definition => Exclusion(definition.Text) is null).ToList();

	public string? Exclusion(string identifier) {
		return identifier.ToLowerInvariant() switch {
			"/exec" or "/run" => "it runs an outside program, not one of Alexander's own commands",
			"/rebuild" or "/exit" or "/quit" => "it controls the Alexander shell itself",
			"/undo" => "undoing is for you to decide",
			_ when identifier.StartsWith("/ai", StringComparison.OrdinalIgnoreCase) => "it would start another AI request",
			_ when layerEntries.Contains(identifier) => "it switches command layer, which the commands after it don't expect",
			_ => null
		};
	}

	public async Task<PlannerInfo> DescribeAsync(string prompt, string folder, CancellationToken cancellationToken) {
		var planInput = Estimate(PlanTemplate(folder)) + Estimate(prompt);
		var reviewInput = Estimate(ReviewTemplate) + Estimate(prompt) + 150;
		var defaultId = (await stateStore.LoadAsync(cancellationToken)).DefaultAiClientId;
		var limits = await pricing.LimitsAsync(cancellationToken);
		var spent = await pricing.SpentTodayAsync(cancellationToken);
		var profiles = new List<PlannerProfile>();

		foreach (var profile in await clients.LoadAllAsync(cancellationToken)) {
			var estimate = await EstimateAsync(profile.Model, planInput, reviewInput, cancellationToken);

			profiles.Add(new PlannerProfile(
				profile.Id,
				profile.Provider,
				profile.Model,
				string.Equals(profile.Id, defaultId, StringComparison.OrdinalIgnoreCase),
				estimate,
				AiRateLimits.Describe(profile.Id),
				Blocked(profile, estimate, limits, spent)));
		}

		return new PlannerInfo(
			planInput + reviewInput,
			AssumedPlanOutput + AssumedReviewOutput,
			profiles,
			[.. Allowed.Select(definition => definition.Text)],
			limits.MaxPerRequest,
			limits.MaxPerDay,
			spent);
	}

	// Limits are checked before anything is sent; a refusal or failure
	// stops the plan where it is - nothing is retried. The plan request
	// failing throws (the caller shows why); the review failing keeps the
	// plan, all unticked, with the reason as its Notice.
	public async Task<CommandPlan> PlanAsync(string prompt, string folder, string? profileId, CancellationToken cancellationToken) {
		var template = PlanTemplate(folder);
		var profile = await clients.ResolveAsync(profileId, cancellationToken);
		var reviewInput = Estimate(ReviewTemplate) + Estimate(prompt) + 150;

		var estimate = await EstimateAsync(profile.Model, Estimate(template) + Estimate(prompt), reviewInput, cancellationToken);

		if (Blocked(profile, estimate, await pricing.LimitsAsync(cancellationToken), await pricing.SpentTodayAsync(cancellationToken)) is { } blocked) {
			throw new AiLimitException(blocked);
		}

		var plan = await ai.AskDetailedAsync(profile.Id, template, [new ChatMessage("user", prompt)], cancellationToken);
		var usage = new List<PlanUsage> { await UsageAsync("plan", plan, template + prompt, cancellationToken) };

		var commands = Scan(plan.Text).Select(Identify).ToList();
		var toReview = commands.Where(command => command.Verdict != "blocked").ToList();
		string? notice = null;

		if (toReview.Count > 0) {
			try {
				var review = await ReviewAsync(prompt, folder, toReview, plan.ProfileId, usage, cancellationToken);
				commands = commands.Select(command => review.GetValueOrDefault(command, command)).ToList();
			}
			catch (Exception exception) when (!cancellationToken.IsCancellationRequested
				&& exception is InvalidOperationException or HttpRequestException or TaskCanceledException) {

				// AiRequestException (refused), AiLimitException (a limit
				// reached between the two requests) or a timeout.
				notice = $"The review request stopped, so nothing is ticked: {exception.Message}";

				commands = commands
					.Select(command => command.Verdict == "blocked"
						? command
						: command with { Verdict = "unreviewed", Reason = "Not reviewed - the review request stopped. Decide yourself." })
					.ToList();
			}
		}

		var total = usage.All(each => each.Cost is not null) ? usage.Sum(each => each.Cost!.Value) : (decimal?)null;

		return new CommandPlan(plan.ProfileId, plan.Provider, plan.Model, Explanation(plan.Text), commands, usage, total, notice);
	}

	private async Task<decimal?> EstimateAsync(string model, int planInput, int reviewInput, CancellationToken cancellationToken) {
		var plan = await pricing.CostAsync(model, planInput, AssumedPlanOutput, cancellationToken);
		var review = await pricing.CostAsync(model, reviewInput, AssumedReviewOutput, cancellationToken);
		return plan + review;
	}

	// Why a plan with this client mustn't be sent now, or null. A set limit
	// can't be checked against a model with no price, so that's refused too.
	private static string? Blocked(AiClientProfile profile, decimal? estimate, AiPricing.Limits limits, decimal spent) {
		try {
			AiRateLimits.EnsureAvailable(profile);
		}
		catch (AiLimitException exception) {
			return exception.Message;
		}

		if ((limits.MaxPerRequest is not null || limits.MaxPerDay is not null) && estimate is null) {
			return $"{profile.Model} has no price in ai-prices.json, so this can't be checked against your limits. Add its price, or clear the limits.";
		}

		if (limits.MaxPerRequest is { } perRequest && estimate > perRequest) {
			return $"This plan is estimated at {AiPricing.Money(estimate)}, over your per-request limit of {AiPricing.Money(perRequest)} (limits.maxPerRequest).";
		}

		if (limits.MaxPerDay is { } perDay && spent + estimate > perDay) {
			return $"Today's spending ({AiPricing.Money(spent)}) plus this plan (about {AiPricing.Money(estimate)}) would pass your daily limit of {AiPricing.Money(perDay)} (limits.maxPerDay).";
		}

		return null;
	}

	// --- the template ----------------------------------------------------------

	private string PlanTemplate(string folder) {
		var text = new StringBuilder()
			.AppendLine("You turn a request into commands for Alexander, a folder-automation shell.")
			.AppendLine($"The commands run one after another, starting in this folder: {folder}")
			.AppendLine()
			.AppendLine("What's in it now:")
			.AppendLine(Listing(folder))
			.AppendLine()
			.AppendLine("Use ONLY these commands. Each line is a command's identifier and what it does; its flags are under it:");

		foreach (var definition in Allowed) {
			text.AppendLine($"{definition.Text}  {definition.Description}");

			foreach (var flag in definition.Flags) {
				text.AppendLine($"    {flag.Text}{(flag.IsBoolean ? "" : "=<value>")}  {flag.Description}");
			}
		}

		return text
			.AppendLine()
			.AppendLine("Rules:")
			.AppendLine("- Write flags as --name=value. Quote values with spaces: --path=\"My folder\".")
			.AppendLine("- Paths are relative to the folder above, and stay inside it.")
			.AppendLine("- First say in one or two sentences what the commands will do.")
			.AppendLine("- Then put every command in ONE fenced block marked alexander, one per line, in the order to run them, e.g.")
			.AppendLine("```alexander")
			.AppendLine("/mkdir --path=notes")
			.AppendLine("/make --path=notes/todo.txt --content=\"first item\"")
			.AppendLine("```")
			.AppendLine("- If these commands can't do what's asked, say why and write no block.")
			.ToString();
	}

	private const string ReviewTemplate =
		"You review commands before they run in a folder-automation shell, for a person deciding whether to run them. " +
		"For each command decide whether it should run: does it do what the person asked, is it needed, could it lose " +
		"or overwrite something they'd want kept? Answer with ONLY a JSON array, one object per command, in order: " +
		"[{\"index\": 1, \"verdict\": \"run\", \"reason\": \"...\"}]. verdict is \"run\" or \"skip\"; reason is one plain sentence.";

	private static string Listing(string folder) {
		try {
			var entries = Directory.EnumerateDirectories(folder).Select(path => Path.GetFileName(path) + "/")
				.Concat(Directory.EnumerateFiles(folder).Select(Path.GetFileName))
				.Take(MaxListing + 1)
				.ToList();

			if (entries.Count == 0) {
				return "(empty)";
			}

			var shown = string.Join(Environment.NewLine, entries.Take(MaxListing).Select(entry => $"  {entry}"));
			return entries.Count > MaxListing ? shown + Environment.NewLine + "  (more not shown)" : shown;
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
			return "(couldn't be listed)";
		}
	}

	// --- scanning the answer ---------------------------------------------------

	[GeneratedRegex("```alexander[^\\n]*\\n(.*?)```", RegexOptions.Singleline | RegexOptions.IgnoreCase)]
	private static partial Regex CommandBlock();

	// The block's lines; a model that forgot the block still gets its
	// lines that look like commands read.
	private static List<string> Scan(string answer) {
		var blocks = CommandBlock().Matches(answer);

		var lines = blocks.Count > 0
			? blocks.SelectMany(match => match.Groups[1].Value.Split('\n'))
			: answer.Split('\n').Where(line => line.TrimStart().StartsWith('/'));

		return lines
			.Select(line => line.Trim())
			.Where(line => line.Length > 0 && !line.StartsWith('#'))
			.ToList();
	}

	private static string Explanation(string answer) {
		var text = CommandBlock().Replace(answer, "").Trim();
		return text.Length > 800 ? text[..800] + "…" : text;
	}

	// The longest catalog identifier the line starts with ("/service
	// create", not "/service"), and whether a plan may use it.
	private PlannedCommand Identify(string line) {
		var definition = catalog.Definitions
			.Where(each => line.Equals(each.Text, StringComparison.OrdinalIgnoreCase)
				|| line.StartsWith(each.Text + " ", StringComparison.OrdinalIgnoreCase))
			.MaxBy(each => each.Text.Length);

		if (definition is null) {
			return new PlannedCommand(line, null, "blocked", "Not a command in Alexander's catalog, so it isn't run.");
		}

		return Exclusion(definition.Text) is { } why
			? new PlannedCommand(line, definition.Text, "blocked", $"Left out of AI plans: {why}.")
			: new PlannedCommand(line, definition.Text, "unreviewed", "Not reviewed yet.");
	}

	// --- the review -------------------------------------------------------------

	private async Task<Dictionary<PlannedCommand, PlannedCommand>> ReviewAsync(
		string prompt,
		string folder,
		List<PlannedCommand> commands,
		string profileId,
		List<PlanUsage> usage,
		CancellationToken cancellationToken) {

		var request = new StringBuilder()
			.AppendLine($"The person asked: {prompt}")
			.AppendLine($"Folder: {folder}")
			.AppendLine("Proposed commands:");

		for (var index = 0; index < commands.Count; index++) {
			request.AppendLine($"{index + 1}. {commands[index].Text}");
		}

		var reply = await ai.AskDetailedAsync(profileId, ReviewTemplate, [new ChatMessage("user", request.ToString())], cancellationToken);
		usage.Add(await UsageAsync("review", reply, ReviewTemplate + request, cancellationToken));

		var reviewed = new Dictionary<PlannedCommand, PlannedCommand>();

		try {
			var start = reply.Text.IndexOf('[');
			var end = reply.Text.LastIndexOf(']');

			if (start < 0 || end <= start) {
				throw new JsonException("No JSON array in the answer.");
			}

			using var document = JsonDocument.Parse(reply.Text[start..(end + 1)]);

			foreach (var item in document.RootElement.EnumerateArray()) {
				var index = item.TryGetProperty("index", out var number) && number.TryGetInt32(out var value) ? value - 1 : -1;

				if (index < 0 || index >= commands.Count) {
					continue;
				}

				var verdict = item.TryGetProperty("verdict", out var said) && said.GetString() is "run" or "skip"
					? said.GetString()!
					: "unreviewed";

				var reason = item.TryGetProperty("reason", out var why) && why.GetString() is { Length: > 0 } text
					? text
					: "No reason given.";

				reviewed[commands[index]] = commands[index] with { Verdict = verdict, Reason = reason };
			}
		}
		catch (JsonException) {
			foreach (var command in commands) {
				reviewed[command] = command with { Reason = "The review's answer couldn't be read - decide yourself." };
			}
		}

		return reviewed;
	}

	private async Task<PlanUsage> UsageAsync(string pass, AiReply reply, string sent, CancellationToken cancellationToken) {
		var estimated = reply.InputTokens is null || reply.OutputTokens is null;
		var input = reply.InputTokens ?? Estimate(sent);
		var output = reply.OutputTokens ?? Estimate(reply.Text);
		return new PlanUsage(pass, input, output, estimated, await pricing.CostAsync(reply.Model, input, output, cancellationToken));
	}

	private static int Estimate(string text) {
		return (int)Math.Ceiling(text.Length / 4.0);
	}
}
