using System.Collections.Concurrent;
using System.Globalization;
using System.Text.RegularExpressions;

namespace Alexander.Services.AI;

// The provider's own request and token limits for each AI client, as its
// latest response reported them in headers:
//   Anthropic  anthropic-ratelimit-{requests,tokens}-{remaining,reset}  (reset: a timestamp)
//   OpenAI     x-ratelimit-{remaining,reset}-{requests,tokens}          (reset: a duration, "6m0s")
// A refusal's retry-after counts too. Before each request, a limit that's
// used up and not yet reset stops it from being sent at all.
//
// Known only once a client has made a request since Core started; until
// then there's nothing to check, and the provider is the judge.
public static partial class AiRateLimits {
	public sealed record State(
		int? RequestsRemaining,
		DateTimeOffset? RequestsReset,
		int? TokensRemaining,
		DateTimeOffset? TokensReset,
		DateTimeOffset Seen);

	private static readonly ConcurrentDictionary<string, State> States = new(StringComparer.OrdinalIgnoreCase);

	public static State? For(string profileId) {
		return States.TryGetValue(profileId, out var state) ? state : null;
	}

	// Throws AiLimitException, without sending anything, while a limit
	// the provider reported is used up.
	public static void EnsureAvailable(AiClientProfile profile) {
		if (For(profile.Id) is not { } state) {
			return;
		}

		var now = DateTimeOffset.UtcNow;

		if (state.RequestsRemaining <= 0 && state.RequestsReset > now) {
			throw new AiLimitException(
				$"{profile.Id}'s request limit at its provider is used up until {state.RequestsReset.Value.ToLocalTime():HH:mm:ss}. Nothing was sent.");
		}

		if (state.TokensRemaining <= 0 && state.TokensReset > now) {
			throw new AiLimitException(
				$"{profile.Id}'s token limit at its provider is used up until {state.TokensReset.Value.ToLocalTime():HH:mm:ss}. Nothing was sent.");
		}
	}

	// One line for a person, or null when nothing is known yet.
	public static string? Describe(string profileId) {
		if (For(profileId) is not { } state) {
			return null;
		}

		var parts = new List<string>();

		if (state.RequestsRemaining is { } requests) {
			parts.Add($"{requests:N0} requests left{Reset(state.RequestsReset)}");
		}

		if (state.TokensRemaining is { } tokens) {
			parts.Add($"{tokens:N0} tokens left{Reset(state.TokensReset)}");
		}

		return parts.Count == 0 ? null : $"{string.Join(", ", parts)} (as of {state.Seen.ToLocalTime():HH:mm:ss})";

		static string Reset(DateTimeOffset? reset) {
			return reset is { } when ? $", resets {when.ToLocalTime():HH:mm:ss}" : "";
		}
	}

	internal static void Record(AiClientProfile profile, HttpResponseMessage response, TimeSpan? retryAfter = null) {
		var now = DateTimeOffset.UtcNow;
		var headers = response.Headers;

		var requests = Number(headers, "anthropic-ratelimit-requests-remaining") ?? Number(headers, "x-ratelimit-remaining-requests");
		var requestsReset = Time(headers, "anthropic-ratelimit-requests-reset") ?? Duration(headers, "x-ratelimit-reset-requests", now);

		// Anthropic may report tokens as a whole or as input tokens; the
		// lower is the one that will stop a request.
		var tokens = Min(
			Number(headers, "anthropic-ratelimit-tokens-remaining") ?? Number(headers, "x-ratelimit-remaining-tokens"),
			Number(headers, "anthropic-ratelimit-input-tokens-remaining"));

		var tokensReset = Time(headers, "anthropic-ratelimit-tokens-reset")
			?? Time(headers, "anthropic-ratelimit-input-tokens-reset")
			?? Duration(headers, "x-ratelimit-reset-tokens", now);

		// A rate-limit refusal that named a wait: nothing more until then.
		if (retryAfter is { } wait && (int)response.StatusCode == 429) {
			requests = 0;
			requestsReset = now + wait;
		}

		if (requests is null && tokens is null) {
			return;
		}

		States[profile.Id] = new State(requests, requestsReset, tokens, tokensReset, now);
	}

	private static int? Min(int? first, int? second) {
		return first is null ? second : second is null ? first : Math.Min(first.Value, second.Value);
	}

	private static string? Header(System.Net.Http.Headers.HttpResponseHeaders headers, string name) {
		return headers.TryGetValues(name, out var values) ? values.FirstOrDefault() : null;
	}

	private static int? Number(System.Net.Http.Headers.HttpResponseHeaders headers, string name) {
		return int.TryParse(Header(headers, name), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? value : null;
	}

	private static DateTimeOffset? Time(System.Net.Http.Headers.HttpResponseHeaders headers, string name) {
		return DateTimeOffset.TryParse(Header(headers, name), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var value) ? value : null;
	}

	// "1s", "6m0s", "20ms", "1h2m3.5s".
	[GeneratedRegex(@"(\d+(?:\.\d+)?)(ms|h|m|s)")]
	private static partial Regex DurationPart();

	private static DateTimeOffset? Duration(System.Net.Http.Headers.HttpResponseHeaders headers, string name, DateTimeOffset now) {
		if (Header(headers, name) is not { Length: > 0 } text) {
			return null;
		}

		var total = TimeSpan.Zero;
		var matched = false;

		foreach (Match part in DurationPart().Matches(text)) {
			matched = true;
			var amount = double.Parse(part.Groups[1].Value, CultureInfo.InvariantCulture);

			total += part.Groups[2].Value switch {
				"ms" => TimeSpan.FromMilliseconds(amount),
				"h" => TimeSpan.FromHours(amount),
				"m" => TimeSpan.FromMinutes(amount),
				_ => TimeSpan.FromSeconds(amount)
			};
		}

		return matched ? now + total : null;
	}
}
