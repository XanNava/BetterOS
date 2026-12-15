namespace Alexander.Contracts;

// Turns a plain-language request into Alexander commands with an AI: the
// request is wrapped in a template listing the commands Alexander has
// (from its live catalog), the answer is scanned for them, and a second
// AI pass reviews each before anything runs. Nothing is run here - the
// host shows the plan and runs what the person confirms. Implemented by
// the IDT CoreEntryPoint returns; a host checks for it with "is".
public interface ICommandPlanner {
	// Before sending: the estimated load, and the saved AI clients to
	// choose from with what each would roughly cost.
	Task<PlannerInfo> DescribeAsync(string prompt, string folder, CancellationToken cancellationToken);

	// profileId null uses the default client (/ai use). Throws, with nothing
	// sent, when a limit would be broken; throws with the provider's
	// classified reason when the plan request is refused. No retries: the
	// caller shows why and the person decides.
	Task<CommandPlan> PlanAsync(string prompt, string folder, string? profileId, CancellationToken cancellationToken);
}

// Tokens are estimates (about 4 characters each) until a reply reports them.
// The limits are Alexander's own (ai-prices.json; null = none) and today's
// spending so far.
public sealed record PlannerInfo(
	int EstimatedInputTokens,
	int AssumedOutputTokens,
	IReadOnlyList<PlannerProfile> Profiles,
	IReadOnlyList<string> AllowedCommands,
	decimal? MaxPerRequest,
	decimal? MaxPerDay,
	decimal SpentToday);

// EstimatedCost covers both passes; null when the model has no price.
// ProviderLimits: the provider's request/token limits as its last response
// reported them, or null before this client's first request. Blocked: why
// a plan with this client wouldn't be sent right now, or null.
public sealed record PlannerProfile(
	string Id,
	string Provider,
	string Model,
	bool IsDefault,
	decimal? EstimatedCost,
	string? ProviderLimits,
	string? Blocked);

// Verdict: "run" or "skip" from the review pass; "blocked" when the line
// isn't an allowed Alexander command (it never reaches the review);
// "unreviewed" when the review's answer couldn't be read.
public sealed record PlannedCommand(string Text, string? Identifier, string Verdict, string Reason);

// One AI request of the plan ("plan" or "review").
public sealed record PlanUsage(string Pass, int InputTokens, int OutputTokens, bool Estimated, decimal? Cost);

// Notice: why the plan stopped short (the review request failed or a limit
// was reached) - its commands are then all unreviewed and unticked.
public sealed record CommandPlan(
	string ProfileId,
	string Provider,
	string Model,
	string Explanation,
	IReadOnlyList<PlannedCommand> Commands,
	IReadOnlyList<PlanUsage> Usage,
	decimal? TotalCost,
	string? Notice);
