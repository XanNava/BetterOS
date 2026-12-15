using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

using Alexander.Shared;

namespace Alexander.Services.AI;

public sealed class OpenAiResponsesProvider(
	IHttpClientFactory httpClientFactory) : IAiProvider {

	public string Name => "openai";
	public string DefaultBaseUrl => "https://api.openai.com";

	private static readonly IReadOnlyDictionary<HttpStatusCode, StatusGuidance> Guidance =
		new Dictionary<HttpStatusCode, StatusGuidance> {
			[HttpStatusCode.Unauthorized] = new StatusGuidance(
				"OpenAI rejected the request with HTTP 401: the API key is " +
					"missing, invalid, or has been revoked.",
				"Get a current key: https://platform.openai.com/api-keys",
				"--api-key=sk-... (or --api-key-env=OPENAI_API_KEY)"),
			[HttpStatusCode.TooManyRequests] = new StatusGuidance(
				"OpenAI rejected the request with HTTP 429: you're sending " +
					"requests faster than your current rate limit or quota allows.",
				"Wait a few seconds and retry, or check your limits: " +
					"https://platform.openai.com/account/limits",
				null)
		};

	private static readonly StatusGuidance ServerErrorGuidance = new(
		"OpenAI returned a server error - this is on their end, not your " +
			"configuration.",
		"Check https://status.openai.com, then try again shortly.",
		null);

	public StatusGuidance? DescribeStatus(HttpStatusCode statusCode) {
		return StatusGuidanceLookup.Resolve(Guidance, ServerErrorGuidance, statusCode);
	}

	public async Task<AiReply> SendAsync(
		AiClientProfile profile,
		IReadOnlyList<ChatMessage> messages,
		CancellationToken cancellationToken) {

		var history = AiHttp.BuildMessages(profile, messages);

		var payload = new {
			model = profile.Model,
			input = history.Select(message => new {
				role = message.Role,
				content = message.Content
			}).ToArray()
		};

		using var document = await AiHttp.PostAsync(
			httpClientFactory,
			profile,
			"responses",
			payload,
			cancellationToken);

		var root = document.RootElement;

		if (root.TryGetProperty("status", out var status)
			&& status.GetString() is "failed" or "cancelled" or "incomplete") {

			throw new InvalidOperationException(
				$"Provider returned response status '{status.GetString()}'.");
		}

		if (root.TryGetProperty("output_text", out var directText)
			&& directText.ValueKind == JsonValueKind.String
			&& !string.IsNullOrWhiteSpace(directText.GetString())) {

			return AiHttp.Reply(profile, directText.GetString()!.Trim(), root, "input_tokens", "output_tokens");
		}

		var parts = new List<string>();

		if (root.TryGetProperty("output", out var output)
			&& output.ValueKind == JsonValueKind.Array) {

			foreach (var item in output.EnumerateArray()) {
				if (!item.TryGetProperty("content", out var contentArray)
					|| contentArray.ValueKind != JsonValueKind.Array) {

					continue;
				}

				foreach (var contentItem in contentArray.EnumerateArray()) {
					if (contentItem.TryGetProperty("text", out var text)
						&& text.ValueKind == JsonValueKind.String) {

						parts.Add(text.GetString() ?? "");
					}
				}
			}
		}

		if (parts.Count == 0) {
			throw new InvalidOperationException(
				"The provider returned no text response.");
		}

		return AiHttp.Reply(profile, string.Join(Environment.NewLine, parts).Trim(), root, "input_tokens", "output_tokens");
	}

	public async Task<IReadOnlyList<string>> ListModelsAsync(
		AiClientProfile profile,
		CancellationToken cancellationToken) {

		using var document = await AiHttp.GetAsync(
			httpClientFactory,
			profile,
			"models",
			cancellationToken);

		return AiHttp.ParseModelIds(document);
	}
}

// Talks to Anthropic's native Messages API (api.anthropic.com/v1/messages).
public sealed class ClaudeProvider(
	IHttpClientFactory httpClientFactory) : IAiProvider, IAiToolProvider {

	// The Messages API requires max_tokens; there is no server-side default.
	// Current models (Opus 5.5...) always think first, and the thinking
	// counts toward this: too low, and a hard question uses it all up
	// thinking, with no answer written (stop_reason max_tokens). 16,000 is
	// the recommended ceiling for a request that isn't streamed. It's a
	// ceiling, not a charge: only what's written is billed.
	public const int MaxTokens = 16000;
	private const string ApiVersion = "2023-06-01";

	public string Name => "claude";
	public string DefaultBaseUrl => "https://api.anthropic.com";

	private static readonly IReadOnlyDictionary<HttpStatusCode, StatusGuidance> Guidance =
		new Dictionary<HttpStatusCode, StatusGuidance> {
			[HttpStatusCode.Unauthorized] = new StatusGuidance(
				"Anthropic rejected the request with HTTP 401: the x-api-key " +
					"header is missing, invalid, or has been revoked.",
				"Get a current key: https://console.anthropic.com/settings/keys",
				"--api-key=sk-ant-... (or --api-key-env=ANTHROPIC_API_KEY)"),
			[HttpStatusCode.TooManyRequests] = new StatusGuidance(
				"Anthropic rejected the request with HTTP 429: you're sending " +
					"requests faster than your current rate limit allows.",
				"Wait a few seconds and retry, or check your limits: " +
					"https://console.anthropic.com/settings/limits",
				null)
		};

	private static readonly StatusGuidance ServerErrorGuidance = new(
		"Anthropic returned a server error - this is on their end, not " +
			"your configuration.",
		"Check https://status.anthropic.com, then try again shortly.",
		null);

	public StatusGuidance? DescribeStatus(HttpStatusCode statusCode) {
		return StatusGuidanceLookup.Resolve(Guidance, ServerErrorGuidance, statusCode);
	}

	// One tool round (IAiToolProvider). The conversation is cached
	// (top-level cache_control), so each round re-reads earlier ones at a
	// tenth of the price. The reply's content goes back unchanged -
	// thinking blocks must be passed back as they came.
	public async Task<AiToolRound> SendToolRoundAsync(
		AiClientProfile profile,
		System.Text.Json.Nodes.JsonArray messages,
		System.Text.Json.Nodes.JsonArray tools,
		bool noMoreTools,
		CancellationToken cancellationToken) {

		var payload = new System.Text.Json.Nodes.JsonObject {
			["model"] = profile.Model,
			["max_tokens"] = MaxTokens,
			["messages"] = messages.DeepClone(),
			["tools"] = tools.DeepClone(),
			["cache_control"] = new System.Text.Json.Nodes.JsonObject { ["type"] = "ephemeral" }
		};

		if (!string.IsNullOrWhiteSpace(profile.SystemPrompt)) {
			payload["system"] = profile.SystemPrompt;
		}

		if (noMoreTools) {
			payload["tool_choice"] = new System.Text.Json.Nodes.JsonObject { ["type"] = "none" };
		}

		string? requestId = null;

		using var document = await AiHttp.PostAsync(
			httpClientFactory,
			profile,
			"messages",
			payload,
			cancellationToken,
			request => request.Headers.Add("anthropic-version", ApiVersion),
			response => requestId = AiHttp.RequestId(response));

		var root = document.RootElement;
		var stopReason = root.TryGetProperty("stop_reason", out var reason) && reason.ValueKind == JsonValueKind.String ? reason.GetString() : null;
		var content = root.TryGetProperty("content", out var blocks) && blocks.ValueKind == JsonValueKind.Array
			? (System.Text.Json.Nodes.JsonNode.Parse(blocks.GetRawText()) as System.Text.Json.Nodes.JsonArray ?? [])
			: [];

		var text = string.Join(Environment.NewLine, content
			.OfType<System.Text.Json.Nodes.JsonObject>()
			.Where(block => (string?)block["type"] == "text")
			.Select(block => (string?)block["text"] ?? "")).Trim();

		var usage = AiHttp.Reply(profile, text, root, "input_tokens", "output_tokens");

		if (stopReason == "refusal") {
			var usual = new HashSet<string>(StringComparer.Ordinal) { "id", "type", "role", "model", "content", "stop_reason", "stop_sequence", "usage", "container" };
			var extra = string.Join(", ", root.EnumerateObject()
				.Where(property => !usual.Contains(property.Name) && property.Value.ValueKind != JsonValueKind.Null)
				.Select(property => $"{property.Name}: {property.Value.GetRawText()}"));

			throw new AiRefusalException(usage, requestId, root.TryGetProperty("id", out var id) ? id.GetString() : null, stopReason, extra.Length == 0 ? null : extra, text);
		}

		int Count(string name) {
			return root.TryGetProperty("usage", out var counts) && counts.ValueKind == JsonValueKind.Object
				&& counts.TryGetProperty(name, out var value) && value.TryGetInt32(out var number) ? number : 0;
		}

		return new AiToolRound(content, stopReason, usage, Count("cache_read_input_tokens"), Count("cache_creation_input_tokens"));
	}

	public async Task<AiReply> SendAsync(
		AiClientProfile profile,
		IReadOnlyList<ChatMessage> messages,
		CancellationToken cancellationToken) {

		var history = messages
			.Where(message => message.Role != "system")
			.Select(message => {
				var role = message.Role.ToLowerInvariant();

				if (role is not ("user" or "assistant")) {
					throw new InvalidOperationException(
						"An unsupported message role was passed to the provider.");
				}

				return new {
					role,
					content = message.Content
				};
			})
			.ToArray();

		var payload = new {
			model = profile.Model,
			max_tokens = MaxTokens,
			system = string.IsNullOrWhiteSpace(profile.SystemPrompt)
				? null
				: profile.SystemPrompt,
			messages = history
		};

		string? requestId = null;

		using var document = await AiHttp.PostAsync(
			httpClientFactory,
			profile,
			"messages",
			payload,
			cancellationToken,
			request => {
				request.Headers.Add("anthropic-version", ApiVersion);
			},
			response => requestId = AiHttp.RequestId(response));

		var root = document.RootElement;
		var parts = new List<string>();

		if (root.TryGetProperty("content", out var content)
			&& content.ValueKind == JsonValueKind.Array) {

			foreach (var item in content.EnumerateArray()) {
				if (item.TryGetProperty("type", out var type)
					&& type.GetString() == "text"
					&& item.TryGetProperty("text", out var text)
					&& text.ValueKind == JsonValueKind.String) {

					parts.Add(text.GetString() ?? "");
				}
			}
		}

		var answer = string.Join(Environment.NewLine, parts).Trim();

		// Declined: billed all the same, so the usage goes with it; and
		// whatever else the reply says about why (any fields beyond the
		// usual ones), for the log.
		if (root.TryGetProperty("stop_reason", out var stopReason)
			&& stopReason.ValueKind == JsonValueKind.String
			&& stopReason.GetString() == "refusal") {

			var usual = new HashSet<string>(StringComparer.Ordinal) {
				"id", "type", "role", "model", "content", "stop_reason", "stop_sequence", "usage", "container"
			};

			var extra = string.Join(", ", root.EnumerateObject()
				.Where(property => !usual.Contains(property.Name) && property.Value.ValueKind != JsonValueKind.Null)
				.Select(property => {
					var raw = property.Value.GetRawText();
					return $"{property.Name}: {(raw.Length <= 2000 ? raw : raw[..2000] + " …")}";
				}));

			throw new AiRefusalException(
				AiHttp.Reply(profile, answer, root, "input_tokens", "output_tokens"),
				requestId,
				root.TryGetProperty("id", out var id) ? id.GetString() : null,
				stopReason.GetString(),
				extra.Length == 0 ? null : extra,
				answer);
		}

		// No text at all - typically the whole allowance went on thinking
		// (stop_reason max_tokens). Billed, so counted and logged, and the
		// message says which it was.
		if (parts.Count == 0 || answer.Length == 0) {
			var blocks = content.ValueKind == JsonValueKind.Array
				? string.Join(", ", content.EnumerateArray()
					.Select(item => item.TryGetProperty("type", out var type) ? type.GetString() ?? "?" : "?"))
				: "";

			throw new AiEmptyReplyException(
				AiHttp.Reply(profile, "", root, "input_tokens", "output_tokens"),
				requestId,
				root.TryGetProperty("id", out var id) ? id.GetString() : null,
				root.TryGetProperty("stop_reason", out var reason) && reason.ValueKind == JsonValueKind.String ? reason.GetString() : null,
				blocks.Length == 0 ? "nothing" : blocks,
				MaxTokens);
		}

		return AiHttp.Reply(profile, answer, root, "input_tokens", "output_tokens");
	}

	public async Task<IReadOnlyList<string>> ListModelsAsync(
		AiClientProfile profile,
		CancellationToken cancellationToken) {

		using var document = await AiHttp.GetAsync(
			httpClientFactory,
			profile,
			"models",
			cancellationToken,
			request => {
				request.Headers.Add("anthropic-version", ApiVersion);
			});

		return AiHttp.ParseModelIds(document);
	}
}

// Supports services implementing the OpenAI Chat Completions protocol.
// Native provider APIs can be added as separate IAiProvider implementations.
public sealed class OpenAiCompatibleProvider(
	IHttpClientFactory httpClientFactory) : IAiProvider {

	public string Name => "openai-compatible";
	public string DefaultBaseUrl => "https://api.openai.com";

	private static readonly IReadOnlyDictionary<HttpStatusCode, StatusGuidance> Guidance =
		new Dictionary<HttpStatusCode, StatusGuidance> {
			[HttpStatusCode.Unauthorized] = new StatusGuidance(
				"The endpoint rejected the request with HTTP 401: the key " +
					"it expects is missing, invalid, or in a format it " +
					"doesn't recognize. Since this is a custom endpoint, " +
					"there's no single dashboard to point at.",
				"Check that endpoint's own docs for the key it expects " +
					"(some self-hosted servers need no key at all).",
				"--api-key=... (or --api-key-env=SOME_ENV_VAR)"),
			[HttpStatusCode.TooManyRequests] = new StatusGuidance(
				"The endpoint rejected the request with HTTP 429: you're " +
					"sending requests faster than it allows.",
				"Wait a few seconds and retry, or check that endpoint's " +
					"own rate-limit docs.",
				null)
		};

	private static readonly StatusGuidance ServerErrorGuidance = new(
		"The endpoint returned a server error - check whether it's up " +
			"and reachable.",
		"Check that endpoint's status page or logs, then try again shortly.",
		null);

	public StatusGuidance? DescribeStatus(HttpStatusCode statusCode) {
		return StatusGuidanceLookup.Resolve(Guidance, ServerErrorGuidance, statusCode);
	}

	public async Task<AiReply> SendAsync(
		AiClientProfile profile,
		IReadOnlyList<ChatMessage> messages,
		CancellationToken cancellationToken) {

		var history = AiHttp.BuildMessages(profile, messages);

		var payload = new {
			model = profile.Model,
			messages = history.Select(message => new {
				role = message.Role,
				content = message.Content
			}).ToArray()
		};

		using var document = await AiHttp.PostAsync(
			httpClientFactory,
			profile,
			"chat/completions",
			payload,
			cancellationToken);

		var root = document.RootElement;

		if (root.TryGetProperty("choices", out var choices)
			&& choices.ValueKind == JsonValueKind.Array) {

			foreach (var choice in choices.EnumerateArray()) {
				if (choice.TryGetProperty("message", out var message)
					&& message.TryGetProperty("content", out var content)
					&& content.ValueKind == JsonValueKind.String
					&& !string.IsNullOrWhiteSpace(content.GetString())) {

					return AiHttp.Reply(profile, content.GetString()!.Trim(), root, "prompt_tokens", "completion_tokens");
				}
			}
		}

		throw new InvalidOperationException(
			"The provider returned no text response.");
	}

	public async Task<IReadOnlyList<string>> ListModelsAsync(
		AiClientProfile profile,
		CancellationToken cancellationToken) {

		using var document = await AiHttp.GetAsync(
			httpClientFactory,
			profile,
			"models",
			cancellationToken);

		return AiHttp.ParseModelIds(document);
	}
}

// The invariant "look up guidance, print it if there is any" skeleton
// AiClient calls for every failed request, regardless of status code.
public static class ProviderGuidanceWriter {
	public static Task PrintIfAvailableAsync(
		IOutputWriter output,
		IAiProvider provider,
		AiClientProfile profile,
		HttpStatusCode statusCode) {

		var guidance = provider.DescribeStatus(statusCode);

		if (guidance is null) {
			return Task.CompletedTask;
		}

		output.WriteLine(
			$"--- {(int)statusCode} {statusCode}: {profile.Id} ({provider.Name}) ---");
		output.WriteLine(guidance.Explanation);

		if (guidance.ApiKeyFlagExample is not null) {
			output.WriteLine(AiHttp.DescribeKeySource(profile));
		}

		output.WriteLine();
		output.WriteLine("To fix it:");
		output.WriteLine($"  1. {guidance.FirstStep}");

		if (guidance.ApiKeyFlagExample is not null) {
			output.WriteLine(
				$"  2. Update this profile: /ai set --id={profile.Id} " +
				guidance.ApiKeyFlagExample);
			output.WriteLine(
				$"  3. Verify it works: /ai models --id={profile.Id}");
		}

		output.WriteLine("---");
		output.WriteLine();

		return Task.CompletedTask;
	}
}

public static class AiHttp {
	// The reply plus the provider's usage block, when it sent one: each
	// API names the two counts its own way (usage.input_tokens/output_tokens
	// for Anthropic and OpenAI Responses, prompt_tokens/completion_tokens
	// for Chat Completions).
	public static AiReply Reply(AiClientProfile profile, string text, JsonElement root, string inputName, string outputName) {
		int? Count(string name) {
			return root.TryGetProperty("usage", out var usage)
				&& usage.ValueKind == JsonValueKind.Object
				&& usage.TryGetProperty(name, out var value)
				&& value.TryGetInt32(out var count)
					? count
					: null;
		}

		return new AiReply(text, Count(inputName), Count(outputName), profile.Id, profile.Provider, profile.Model);
	}

	public static void ValidateProfile(AiClientProfile profile) {
		if (string.IsNullOrWhiteSpace(profile.Model)) {
			throw new InvalidOperationException("A model is required.");
		}

		_ = Endpoint(profile.BaseUrl, "responses");
	}

	public static Uri Endpoint(string baseUrl, string resource) {
		if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri)
			|| (uri.Scheme != Uri.UriSchemeHttps
				&& uri.Scheme != Uri.UriSchemeHttp)
			|| !string.IsNullOrEmpty(uri.Query)
			|| !string.IsNullOrEmpty(uri.Fragment)
			|| !string.IsNullOrEmpty(uri.UserInfo)) {

			throw new InvalidOperationException(
				"Base URL must be an absolute HTTP(S) URL " +
				"without credentials, a query, or a fragment.");
		}

		var url = uri.AbsoluteUri.TrimEnd('/');

		// A host-only URL receives /v1. Explicit API paths such as /v1
		// or /openai/v1 are preserved.
		if (string.IsNullOrEmpty(uri.AbsolutePath.Trim('/'))) {
			url += "/v1";
		}

		return new Uri($"{url}/{resource}");
	}

	public static List<ChatMessage> BuildMessages(
		AiClientProfile profile,
		IReadOnlyList<ChatMessage> messages) {

		var result = new List<ChatMessage>();

		if (!string.IsNullOrWhiteSpace(profile.SystemPrompt)) {
			result.Add(new ChatMessage("system", profile.SystemPrompt));
		}

		foreach (var message in messages) {
			var role = message.Role.ToLowerInvariant();

			if (role == "system") {
				continue;
			}

			if (role is not ("user" or "assistant" or "developer")) {
				throw new InvalidOperationException(
					"An unsupported message role was passed to the provider.");
			}

			result.Add(new ChatMessage(role, message.Content));
		}

		return result;
	}

	// Never prints the key itself - only where it's supposed to come from,
	// and (for an env var) whether this process can actually see it right
	// now, which is the single most common cause of "it's set but still
	// 401s" (set in a different shell/session than the one running this).
	public static string DescribeKeySource(AiClientProfile profile) {
		if (!string.IsNullOrWhiteSpace(profile.ApiKeyEnvironmentVariable)) {
			var isSet = !string.IsNullOrWhiteSpace(
				Environment.GetEnvironmentVariable(profile.ApiKeyEnvironmentVariable));

			return $"This profile reads its key from the environment " +
				$"variable {profile.ApiKeyEnvironmentVariable}, which is " +
				(isSet
					? "set in this process."
					: "NOT set in this process - that's likely the problem. " +
						"Setting it in another terminal doesn't reach an " +
						"already-running Alexander.");
		}

		if (!string.IsNullOrWhiteSpace(profile.ApiKey)) {
			return KeyProtection.IsAvailable
				? "This profile has a key saved, encrypted for this Windows account (value hidden)."
				: "This profile has a literal key saved (value hidden).";
		}

		if (profile.KeyUnreadable) {
			return "This profile's saved key was encrypted by another Windows account or PC and can't be read here - set it again.";
		}

		return "This profile has no key configured at all.";
	}

	// The provider's ID for one request, for its support or logs: Anthropic's
	// "request-id", OpenAI's "x-request-id".
	public static string? RequestId(HttpResponseMessage response) {
		foreach (var name in new[] { "request-id", "x-request-id" }) {
			if (response.Headers.TryGetValues(name, out var values) && values.FirstOrDefault() is { Length: > 0 } id) {
				return id;
			}
		}

		return null;
	}

	public static async Task<JsonDocument> PostAsync(
		IHttpClientFactory httpClientFactory,
		AiClientProfile profile,
		string resource,
		object payload,
		CancellationToken cancellationToken,
		Action<HttpRequestMessage>? configureRequest = null,
		Action<HttpResponseMessage>? inspectResponse = null) {

		using var client = httpClientFactory.CreateClient("Ai");

		using var request = new HttpRequestMessage(
			HttpMethod.Post,
			Endpoint(profile.BaseUrl, resource)) {

			Content = JsonContent.Create(payload)
		};

		ApplyAuthentication(request, profile);
		configureRequest?.Invoke(request);

		return await SendAsync(client, request, profile, cancellationToken, inspectResponse);
	}

	public static async Task<JsonDocument> GetAsync(
		IHttpClientFactory httpClientFactory,
		AiClientProfile profile,
		string resource,
		CancellationToken cancellationToken,
		Action<HttpRequestMessage>? configureRequest = null) {

		using var client = httpClientFactory.CreateClient("Ai");

		using var request = new HttpRequestMessage(
			HttpMethod.Get,
			Endpoint(profile.BaseUrl, resource));

		ApplyAuthentication(request, profile);
		configureRequest?.Invoke(request);

		return await SendAsync(client, request, profile, cancellationToken);
	}

	// Pulls the "id" field out of a { "data": [ { "id": "..." }, ... ] }
	// response - the shape both the OpenAI and Anthropic /v1/models
	// endpoints share.
	public static IReadOnlyList<string> ParseModelIds(JsonDocument document) {
		var ids = new List<string>();

		if (document.RootElement.TryGetProperty("data", out var data)
			&& data.ValueKind == JsonValueKind.Array) {

			foreach (var item in data.EnumerateArray()) {
				if (item.TryGetProperty("id", out var id)
					&& id.ValueKind == JsonValueKind.String
					&& !string.IsNullOrWhiteSpace(id.GetString())) {

					ids.Add(id.GetString()!);
				}
			}
		}

		ids.Sort(StringComparer.OrdinalIgnoreCase);
		return ids;
	}

	// Resolves the API key (literal or from an environment variable) and
	// attaches whatever headers this provider's auth scheme needs. Shared
	// by every request kind (send, list models, ...) so they can never
	// drift out of sync with each other.
	private static void ApplyAuthentication(
		HttpRequestMessage request,
		AiClientProfile profile) {

		var apiKey = profile.ApiKey;

		if (!string.IsNullOrWhiteSpace(profile.ApiKeyEnvironmentVariable)) {
			apiKey = Environment.GetEnvironmentVariable(
				profile.ApiKeyEnvironmentVariable);

			if (string.IsNullOrWhiteSpace(apiKey)) {
				throw new InvalidOperationException(
					$"Environment variable '{profile.ApiKeyEnvironmentVariable}' " +
					"is missing or empty.");
			}
		}

		var isClaude = string.Equals(
			profile.Provider,
			"claude",
			StringComparison.OrdinalIgnoreCase);

		if (string.IsNullOrWhiteSpace(apiKey) && profile.KeyUnreadable) {
			throw new InvalidOperationException(
				$"The key saved for '{profile.Id}' was encrypted by another Windows account or PC and can't be read here. " +
				$"Set it again: /ai set --id {profile.Id} --api-key (you'll be asked for it, hidden).");
		}

		if (string.IsNullOrWhiteSpace(apiKey)
			&& (isClaude
				|| string.Equals(
					profile.Provider,
					"openai",
					StringComparison.OrdinalIgnoreCase))) {

			throw new InvalidOperationException(
				isClaude
					? "No API key is configured. Set ANTHROPIC_API_KEY " +
						"or configure the selected client profile."
					: "No API key is configured. Set OPENAI_API_KEY " +
						"or configure the selected client profile.");
		}

		if (isClaude) {
			// The Anthropic API authenticates via a plain header, not Bearer.
			if (!string.IsNullOrWhiteSpace(apiKey)) {
				request.Headers.Add("x-api-key", apiKey);
			}
		} else {
			if (!string.IsNullOrWhiteSpace(apiKey)) {
				request.Headers.Authorization =
					new AuthenticationHeaderValue("Bearer", apiKey);
			}

			if (!string.IsNullOrWhiteSpace(profile.OrganizationId)) {
				request.Headers.Add(
					"OpenAI-Organization",
					profile.OrganizationId);
			}

			if (!string.IsNullOrWhiteSpace(profile.ProjectId)) {
				request.Headers.Add("OpenAI-Project", profile.ProjectId);
			}
		}
	}

	private static async Task<JsonDocument> SendAsync(
		HttpClient client,
		HttpRequestMessage request,
		AiClientProfile profile,
		CancellationToken cancellationToken,
		Action<HttpResponseMessage>? inspectResponse = null) {

		using var response = await client.SendAsync(request, cancellationToken);

		if (!response.IsSuccessStatusCode) {
			var failure = await FailureAsync(response, cancellationToken);
			AiRateLimits.Record(profile, response, failure.RetryAfter);
			throw failure;
		}

		AiRateLimits.Record(profile, response);
		inspectResponse?.Invoke(response);

		var body = await response.Content.ReadAsStringAsync(cancellationToken);

		return JsonDocument.Parse(body);
	}

	// Says what kind of refusal it was and whether waiting helps. Only the
	// provider's error type is shown, never its message text (it can echo
	// request content or account details); the message is only searched
	// for the out-of-credit wording, since Anthropic reports a low balance
	// as a plain 400 invalid_request_error.
	private static async Task<AiRequestException> FailureAsync(HttpResponseMessage response, CancellationToken cancellationToken) {
		var status = response.StatusCode;
		string? type = null;
		var mentionsCredit = false;

		try {
			var body = await response.Content.ReadAsStringAsync(cancellationToken);

			if (body.Length < 65_536) {
				using var document = JsonDocument.Parse(body);

				if (document.RootElement.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object) {
					// OpenAI puts the specific reason in code, Anthropic in type.
					type = Text(error, "code") ?? Text(error, "type");

					mentionsCredit = Text(error, "message") is { } said
						&& (said.Contains("credit balance", StringComparison.OrdinalIgnoreCase)
							|| said.Contains("billing", StringComparison.OrdinalIgnoreCase)
							|| said.Contains("quota", StringComparison.OrdinalIgnoreCase));
				}
			}
		}
		catch (JsonException) {
			// Not JSON: the status code alone has to do.
		}

		type = type is not null && type.Length <= 64 && type.All(character => char.IsLetterOrDigit(character) || character is '_' or '-' or '.')
			? type
			: null;

		var failure =
			(int)status == 402 || mentionsCredit || type is "insufficient_quota" or "billing_hard_limit_reached" or "billing_not_active"
				? AiFailure.OutOfCredit
			: status == HttpStatusCode.TooManyRequests || type is "rate_limit_error" or "rate_limit_exceeded"
				? AiFailure.RateLimited
			: (int)status is 529 or 503 || type is "overloaded_error"
				? AiFailure.Overloaded
			: AiFailure.Other;

		var retryAfter = response.Headers.RetryAfter is { } header
			? header.Delta ?? (header.Date is { } date ? date - DateTimeOffset.UtcNow : null)
			: null;

		if (retryAfter < TimeSpan.Zero) {
			retryAfter = TimeSpan.Zero;
		}

		var code = $"HTTP {(int)status}{(type is null ? "" : $", {type}")}";

		var message = failure switch {
			AiFailure.OutOfCredit =>
				$"The AI provider says this account is out of credit or over its plan or spending limit ({code}). " +
				"Waiting won't help: add credit or raise the limit in the provider's console.",
			AiFailure.RateLimited =>
				$"The AI provider's rate limit was reached ({code}). " +
				(retryAfter is { } wait ? $"It asks to wait {Math.Ceiling(wait.TotalSeconds):0} s before trying again." : "Wait a little and try again."),
			AiFailure.Overloaded =>
				$"The AI provider is overloaded right now ({code}). Try again shortly.",
			_ =>
				$"AI request failed with {code} ({status})."
		};

		return new AiRequestException(status, message, failure, type, retryAfter);

		static string? Text(JsonElement element, string name) {
			return element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
		}
	}
}
