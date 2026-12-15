namespace Alexander.Contracts;

// One plain AI request for a host - a Worker's AI step: an instruction,
// optionally with the previous step's output as its input, answered by
// the default AI client (/ai use) under the same limits as everything
// else (ai-prices.json caps, the provider's own limits). Nothing is
// retried: a refusal throws, with the reason. Implemented by the IDT
// CoreEntryPoint returns; a host checks for it with "is".
public interface IAiAsker {
	Task<AiAnswer> AskAsync(string prompt, string? input, string folder, CancellationToken cancellationToken);
}

// Tokens are the provider's counts, or estimates (about 4 characters a
// token) when it didn't report them; Cost is null when the model has no price.
public sealed record AiAnswer(
	string Text,
	string ProfileId,
	string Model,
	int InputTokens,
	int OutputTokens,
	bool Estimated,
	decimal? Cost);
