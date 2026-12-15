using System.Text.Json.Nodes;

using Alexander.Services.AI;

namespace Alexander.Core;

// An AI step's autocompact setting (the gear line under an AI step, in the Worker
// window and in the command window's workers list): once the conversation is
// estimated at AtTokens or more, the oldest of it is shortened before it is sent.
// Model: only when the step runs on that model (null = every model).
// From an ai.step payload: "compact": {atTokens, model?}. No "compact" = never (the
// model's own window - up to 1M tokens - is all there is).
public sealed record AiCompaction(int AtTokens, string? Model = null) {
	public bool AppliesTo(string? model) {
		return AtTokens > 0 && (string.IsNullOrEmpty(Model) || string.Equals(Model, model, StringComparison.OrdinalIgnoreCase));
	}

	public static AiCompaction? FromPayload(JsonObject payload) {
		if (payload["compact"] is not JsonObject compact
			|| compact["atTokens"] is not JsonValue at
			|| !at.TryGetValue<int>(out var tokens)
			|| tokens <= 0) {
			return null;
		}

		return new AiCompaction(tokens, compact["model"] is JsonValue model && model.TryGetValue<string>(out var name) && name.Length > 0 ? name : null);
	}
}

// What shortening means. Nothing is asked of the AI for it (that would be a request
// of its own, with its own cost): the oldest answers and tool results are cut down to
// their first lines, with a note saying how much was left out; the instruction (the
// first turn) and the latest turns are never touched. Cheap, and the same every time.
public static class AiCompactor {
	// How much of a shortened turn or result is kept (characters), and the least that is
	// worth shortening - a stub is about this long itself.
	public const int KeepChars = 400;
	public const int WorthShortening = KeepChars + 200;

	// The newest turns (of a conversation) and messages (of a tool loop) left as they are.
	public const int KeepRecentTurns = 4;
	public const int KeepRecentMessages = 4;

	public static int Tokens(string text) => (text.Length + 3) / 4;

	// The turns of a conversation, the oldest answers first, until it is under the limit.
	// Returns the turns (the same ones when nothing needed to be done), how many were
	// shortened and about how many tokens that left out.
	public static (IReadOnlyList<ChatMessage> Turns, int Shortened, int TokensLeftOut) Turns(IReadOnlyList<ChatMessage> turns, int atTokens) {
		var total = turns.Sum(turn => Tokens(turn.Content));

		if (atTokens <= 0 || total < atTokens) {
			return (turns, 0, 0);
		}

		var result = turns.ToList();
		var (shortened, left) = (0, 0);

		for (var index = 1; index < result.Count - KeepRecentTurns && total >= atTokens; index++) {
			var content = result[index].Content;

			if (content.Length < WorthShortening) {
				continue;
			}

			var cut = Stub(content);
			var saved = Tokens(content) - Tokens(cut);
			result[index] = result[index] with { Content = cut };
			total -= saved;
			left += saved;
			shortened++;
		}

		return (shortened == 0 ? turns : result, shortened, left);
	}

	// A tool loop's messages (the API's own shape): the text results of the older rounds,
	// oldest first, until the whole is under the limit. Changes the array. Assistant
	// blocks (their thinking too) and images and PDFs are never touched.
	public static (int Shortened, int TokensLeftOut) History(JsonArray history, int atTokens, int total) {
		var (shortened, left) = (0, 0);

		for (var index = 1; index < history.Count - KeepRecentMessages && total >= atTokens; index++) {
			if (history[index] is not JsonObject { } message
				|| (string?)message["role"] != "user"
				|| message["content"] is not JsonArray blocks) {
				continue;
			}

			foreach (var block in blocks.OfType<JsonObject>()) {
				if ((string?)block["type"] != "tool_result"
					|| block["content"] is not JsonValue value
					|| !value.TryGetValue<string>(out var text)
					|| text.Length < WorthShortening) {
					continue;
				}

				var cut = Stub(text);
				var saved = Tokens(text) - Tokens(cut);
				block["content"] = cut;
				total -= saved;
				left += saved;
				shortened++;
			}
		}

		return (shortened, left);
	}

	private static string Stub(string text) {
		var kept = text[..KeepChars].TrimEnd();
		var lastBreak = kept.LastIndexOf('\n');

		if (lastBreak > KeepChars / 2) {
			kept = kept[..lastBreak];
		}

		return kept + $"\n[... shortened by autocompact: about {Tokens(text) - Tokens(kept)} more tokens of this earlier turn left out ...]";
	}

	// For the step's output ("looked at ..." lines).
	public static string Note(int shortened, int tokensLeftOut) {
		return $"autocompact: shortened {shortened} older {(shortened == 1 ? "part" : "parts")} of the conversation (about {tokensLeftOut:N0} tokens left out)";
	}
}
