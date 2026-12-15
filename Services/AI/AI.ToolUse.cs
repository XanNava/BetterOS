using System.Text.Json.Nodes;

namespace Alexander.Services.AI;

// One round of a conversation where the AI can use tools (Anthropic's tool
// use): the reply's content blocks exactly as the API sent them - thinking
// blocks included, which must go back unchanged in the next round - why it
// stopped ("tool_use": it wants tool results; anything else: it's done),
// and what it used. Cache counts are the tokens read from / written to the
// prompt cache (the conversation so far is cached between rounds).
public sealed record AiToolRound(
	JsonArray Content,
	string? StopReason,
	AiReply Usage,
	int CacheReadTokens,
	int CacheWriteTokens) {

	// What the round costs as plain input tokens: a cache write costs 1.25x,
	// a cache read 0.1x - for pricing, which knows only input and output.
	public int EffectiveInputTokens =>
		(Usage.InputTokens ?? 0) + (int)Math.Ceiling(CacheWriteTokens * 1.25 + CacheReadTokens * 0.1);
}

// A provider that can run tool rounds (Claude's Messages API). Others can't,
// and an AI step then goes without file tools.
public interface IAiToolProvider {
	// messages: [{role, content}] as the API takes them (content a string or
	// blocks). noMoreTools: answer now (tool_choice none) - the last round.
	Task<AiToolRound> SendToolRoundAsync(
		AiClientProfile profile,
		JsonArray messages,
		JsonArray tools,
		bool noMoreTools,
		CancellationToken cancellationToken);
}
