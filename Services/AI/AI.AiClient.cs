using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

using Alexander.Shared;

namespace Alexander.Services.AI;

//
// AI - START
#region AI

public sealed partial class AiClient(
	IAiClientStore clientStore,
	IEnumerable<IAiProvider> providers,
	AiPricing pricing,
	IOutputWriter output,
	IAppLog log) : IAiClient {

	private readonly Dictionary<string, IAiProvider> providersByName =
		providers.ToDictionary(
			provider => provider.Name,
			StringComparer.OrdinalIgnoreCase);

	public async Task<string> AskAsync(
		string? clientId,
		IReadOnlyList<ChatMessage> messages,
		CancellationToken cancellationToken) {

		var profile = await clientStore.ResolveAsync(clientId, cancellationToken);
		return (await SendAsync(profile, messages, printGuidance: true, cancellationToken)).Text;
	}

	// As AskAsync (the profile's own system prompt, the 429 guidance
	// printed), with the reply's token usage.
	public async Task<AiReply> AskWithUsageAsync(
		string? clientId,
		IReadOnlyList<ChatMessage> messages,
		CancellationToken cancellationToken) {

		var profile = await clientStore.ResolveAsync(clientId, cancellationToken);
		return await SendAsync(profile, messages, printGuidance: true, cancellationToken);
	}

	public async Task<AiReply> AskDetailedAsync(
		string? clientId,
		string systemPrompt,
		IReadOnlyList<ChatMessage> messages,
		CancellationToken cancellationToken) {

		var profile = (await clientStore.ResolveAsync(clientId, cancellationToken)).WithSystemPrompt(systemPrompt);
		return await SendAsync(profile, messages, printGuidance: false, cancellationToken);
	}

	// Every AI request goes through here. Limits are checked first, and a
	// request that would break one isn't sent: today's spending against
	// the daily cap (ai-prices.json), and the provider's own request and
	// token limits as its last response reported them. A refused request
	// is not retried: the caller stops, and AiRequestException.Failure
	// says why (rate limited, overloaded, out of credit). What a request
	// cost is added to today's spend - a refused one too (the provider
	// bills it), which is also logged with its request ID.
	private async Task<AiReply> SendAsync(
		AiClientProfile profile,
		IReadOnlyList<ChatMessage> messages,
		bool printGuidance,
		CancellationToken cancellationToken) {

		var provider = ResolveProvider(profile);

		AiHttp.ValidateProfile(profile);
		await pricing.EnforceDailyCapAsync(cancellationToken);
		AiRateLimits.EnsureAvailable(profile);

		try {
			var reply = await provider.SendAsync(profile, messages, cancellationToken);
			await pricing.RecordAsync(reply.Model, reply.InputTokens, reply.OutputTokens, cancellationToken);
			return reply;
		}
		catch (AiRefusalException refusal) {
			log.WriteLine(refusal.Describe());

			// Not cancellable: it's been billed, so it's counted either way.
			await pricing.RecordAsync(refusal.Usage.Model, refusal.Usage.InputTokens, refusal.Usage.OutputTokens, CancellationToken.None);
			throw;
		}
		catch (AiEmptyReplyException empty) {
			// No answer, but billed all the same (thinking tokens): counted and logged.
			log.WriteLine(empty.Describe());
			await pricing.RecordAsync(empty.Usage.Model, empty.Usage.InputTokens, empty.Usage.OutputTokens, CancellationToken.None);
			throw;
		}
		catch (AiRequestException exception) {
			// The 429 guidance is about going too fast - wrong for a
			// used-up quota, whose message already says what to do.
			if (printGuidance && exception.Failure != AiFailure.OutOfCredit) {
				await ProviderGuidanceWriter.PrintIfAvailableAsync(
					output, provider, profile, exception.StatusCode);
			}

			throw;
		}
	}

	public async Task<IReadOnlyList<string>> ListModelsAsync(
		AiClientProfile profile,
		CancellationToken cancellationToken) {

		var provider = ResolveProvider(profile);

		AiHttp.ValidateProfile(profile);

		try {
			return await provider.ListModelsAsync(profile, cancellationToken);
		}
		catch (AiRequestException exception) {
			await ProviderGuidanceWriter.PrintIfAvailableAsync(
				output, provider, profile, exception.StatusCode);
			throw;
		}
	}

	// Whether this client's provider can run tool rounds (file tools).
	public async Task<bool> SupportsToolsAsync(string? clientId, CancellationToken cancellationToken) {
		var profile = await clientStore.ResolveAsync(clientId, cancellationToken);
		return providersByName.TryGetValue(profile.Provider, out var provider) && provider is IAiToolProvider;
	}

	// One round of a tool-using conversation, under the same rules as any
	// request: limits first, never retried, billed tokens (cache writes and
	// reads weighed in) added to the spend, a refusal logged and counted.
	public async Task<AiToolRound> SendToolRoundAsync(
		string? clientId,
		string systemPrompt,
		System.Text.Json.Nodes.JsonArray messages,
		System.Text.Json.Nodes.JsonArray tools,
		bool noMoreTools,
		CancellationToken cancellationToken) {

		var profile = (await clientStore.ResolveAsync(clientId, cancellationToken)).WithSystemPrompt(systemPrompt);

		if (ResolveProvider(profile) is not IAiToolProvider provider) {
			throw new InvalidOperationException($"{profile.Provider} clients can't use file tools.");
		}

		AiHttp.ValidateProfile(profile);
		await pricing.EnforceDailyCapAsync(cancellationToken);
		AiRateLimits.EnsureAvailable(profile);

		try {
			var round = await provider.SendToolRoundAsync(profile, messages, tools, noMoreTools, cancellationToken);
			await pricing.RecordAsync(round.Usage.Model, round.EffectiveInputTokens, round.Usage.OutputTokens, cancellationToken);
			return round;
		}
		catch (AiRefusalException refusal) {
			log.WriteLine(refusal.Describe());
			await pricing.RecordAsync(refusal.Usage.Model, refusal.Usage.InputTokens, refusal.Usage.OutputTokens, CancellationToken.None);
			throw;
		}
	}

	private IAiProvider ResolveProvider(AiClientProfile profile) {
		if (!providersByName.TryGetValue(profile.Provider, out var provider)) {
			throw new InvalidOperationException(
				$"Unsupported provider '{profile.Provider}'. " +
				$"Registered providers: {string.Join(", ", providersByName.Keys)}.");
		}

		return provider;
	}
}

public sealed class AiClientProfile {
	public string Id { get; set; } = "";
	public string Provider { get; set; } = "openai";
	public string BaseUrl { get; set; } = "https://api.openai.com";
	// The key, in memory. clients.json holds it encrypted instead
	// (ApiKeyProtected); a plain one found there is from before that, and
	// is encrypted the next time the file is read.
	public string? ApiKey { get; set; }

	// The saved key, encrypted for this Windows account (KeyProtection).
	public string? ApiKeyProtected { get; set; }

	public string? ApiKeyEnvironmentVariable { get; set; }

	// A saved key this account can't decrypt (the file came from another
	// account or PC): it has to be set again.
	[System.Text.Json.Serialization.JsonIgnore]
	public bool KeyUnreadable { get; set; }
	public string Model { get; set; } = "gpt-4.1-mini";
	public string? OrganizationId { get; set; }
	public string? ProjectId { get; set; }

	public string SystemPrompt { get; set; } =
		"You are a concise, helpful assistant, callable from the command " +
		"line of a folder-automation tool. When given file content, focus " +
		"your answer on it.";

	// The same client for one request with another system prompt (a
	// task's template); the saved profile is untouched.
	public AiClientProfile WithSystemPrompt(string systemPrompt) {
		var copy = Copy();
		copy.SystemPrompt = systemPrompt;
		return copy;
	}

	public AiClientProfile Copy() {
		return (AiClientProfile)MemberwiseClone();
	}
}

// A provider's answer: its text, the tokens it billed when it says (null
// when it doesn't), and which client and model answered.
public sealed record AiReply(string Text, int? InputTokens, int? OutputTokens, string ProfileId, string Provider, string Model);

public interface IAiClient {
	// clientId null means "use the configured default" (AppState.DefaultAiClientId).
	Task<string> AskAsync(
		string? clientId,
		IReadOnlyList<ChatMessage> messages,
		CancellationToken cancellationToken);

	// AskAsync with the reply's token usage (for printing what it cost).
	Task<AiReply> AskWithUsageAsync(
		string? clientId,
		IReadOnlyList<ChatMessage> messages,
		CancellationToken cancellationToken);

	// systemPrompt replaces the profile's own for this request; the reply
	// carries token usage, for showing what a request cost. Nothing is
	// printed on failure: the caller shows the exception's reason.
	Task<AiReply> AskDetailedAsync(
		string? clientId,
		string systemPrompt,
		IReadOnlyList<ChatMessage> messages,
		CancellationToken cancellationToken);

	// profile is passed directly (not a clientId) so the caller can query
	// a provider ad hoc, before ever saving a client profile for it.
	Task<IReadOnlyList<string>> ListModelsAsync(
		AiClientProfile profile,
		CancellationToken cancellationToken);

	// Tool use (file tools for AI steps): whether the client can, and one
	// round. Defaults for clients that can't (test fakes, older code).
	Task<bool> SupportsToolsAsync(string? clientId, CancellationToken cancellationToken) {
		return Task.FromResult(false);
	}

	Task<AiToolRound> SendToolRoundAsync(
		string? clientId,
		string systemPrompt,
		System.Text.Json.Nodes.JsonArray messages,
		System.Text.Json.Nodes.JsonArray tools,
		bool noMoreTools,
		CancellationToken cancellationToken) {

		throw new InvalidOperationException("This AI client can't use file tools.");
	}
}

public interface IAiProvider {
	string Name { get; }

	// Auto-fills a sensible host when a profile's --provider changes.
	// Owned by the provider itself, not the profile data model, so
	// adding a provider is a single self-contained addition.
	string DefaultBaseUrl { get; }

	Task<AiReply> SendAsync(
		AiClientProfile profile,
		IReadOnlyList<ChatMessage> messages,
		CancellationToken cancellationToken);

	Task<IReadOnlyList<string>> ListModelsAsync(
		AiClientProfile profile,
		CancellationToken cancellationToken);

	// Returns step-by-step guidance for a failed HTTP status this provider
	// has something specific to say about (401, 429, a 5xx outage, ...),
	// or null for anything it has no special advice for.
	StatusGuidance? DescribeStatus(HttpStatusCode statusCode);
}

// One status code's worth of guidance. ApiKeyFlagExample is null for
// non-credential problems (a 429 or 500 isn't fixed by rotating a key),
// in which case the writer skips the "/ai set" step entirely.
public sealed record StatusGuidance(
	string Explanation,
	string FirstStep,
	string? ApiKeyFlagExample);

public sealed record AiClientProfileFile(
	IReadOnlyList<AiClientProfile> Clients);

public interface IAiClientStore {
	IReadOnlyList<string> ProviderNames { get; }
	bool SupportsProvider(string name);
	string DefaultBaseUrl(string provider);

	Task<IReadOnlyList<AiClientProfile>> LoadAllAsync(
		CancellationToken cancellationToken);

	Task<AiClientProfile?> LoadAsync(
		string id,
		CancellationToken cancellationToken);

	// id null resolves AppState.DefaultAiClientId instead; throws a clear
	// message if neither is set, pointing at /ai set and /ai use.
	Task<AiClientProfile> ResolveAsync(
		string? id,
		CancellationToken cancellationToken);

	Task SaveAsync(AiClientProfile profile, CancellationToken cancellationToken);
}

public sealed class AiClientStore(
	AppPaths paths,
	IStateStore stateStore,
	IEnumerable<IAiProvider> providers) : IAiClientStore {

	private readonly Dictionary<string, IAiProvider> providersByName =
		providers.ToDictionary(
			provider => provider.Name,
			StringComparer.OrdinalIgnoreCase);

	public IReadOnlyList<string> ProviderNames { get; } =
		providers.Select(provider => provider.Name).ToArray();

	public bool SupportsProvider(string name) {
		return ProviderNames.Contains(name, StringComparer.OrdinalIgnoreCase);
	}

	public string DefaultBaseUrl(string provider) {
		return providersByName.TryGetValue(provider, out var match)
			? match.DefaultBaseUrl
			: "https://api.openai.com";
	}

	// Keys come back decrypted (in memory only). A plain key still in the
	// file (saved before encryption) is encrypted there now.
	public async Task<IReadOnlyList<AiClientProfile>> LoadAllAsync(
		CancellationToken cancellationToken) {

		var file = await JsonFiles.ReadAsync<AiClientProfileFile>(
			paths.ClientsFile,
			cancellationToken);

		var clients = file?.Clients ?? Array.Empty<AiClientProfile>();
		var plainOnDisk = false;

		foreach (var client in clients) {
			if (KeyProtection.IsProtected(client.ApiKeyProtected)) {
				try {
					client.ApiKey = KeyProtection.Unprotect(client.ApiKeyProtected!);
				}
				catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or FormatException or PlatformNotSupportedException) {
					client.ApiKey = null;
					client.KeyUnreadable = true;
				}
			} else if (!string.IsNullOrWhiteSpace(client.ApiKey)) {
				plainOnDisk = true;
			}
		}

		if (plainOnDisk && KeyProtection.IsAvailable) {
			await WriteAsync(clients, cancellationToken);
		}

		return clients;
	}

	// Never writes a key in plain text where it can encrypt it; a key it
	// couldn't decrypt is kept as it was, for the account that can.
	private async Task WriteAsync(
		IReadOnlyList<AiClientProfile> clients,
		CancellationToken cancellationToken) {

		var stored = clients.Select(client => {
			var copy = client.Copy();

			if (client.KeyUnreadable) {
				copy.ApiKey = null;
			} else if (!string.IsNullOrWhiteSpace(client.ApiKey) && KeyProtection.IsAvailable) {
				copy.ApiKeyProtected = KeyProtection.Protect(client.ApiKey);
				copy.ApiKey = null;
			} else if (string.IsNullOrWhiteSpace(client.ApiKey)) {
				copy.ApiKey = null;
				copy.ApiKeyProtected = null;
			}

			return copy;
		}).ToList();

		await JsonFiles.WriteAsync(
			paths.ClientsFile,
			new AiClientProfileFile(stored),
			cancellationToken);
	}

	public async Task<AiClientProfile?> LoadAsync(
		string id,
		CancellationToken cancellationToken) {

		var clients = await LoadAllAsync(cancellationToken);

		return clients.FirstOrDefault(client =>
			string.Equals(client.Id, id, StringComparison.OrdinalIgnoreCase));
	}

	public async Task<AiClientProfile> ResolveAsync(
		string? id,
		CancellationToken cancellationToken) {

		var resolvedId = id;

		if (string.IsNullOrWhiteSpace(resolvedId)) {
			var state = await stateStore.LoadAsync(cancellationToken);
			resolvedId = state.DefaultAiClientId;
		}

		if (string.IsNullOrWhiteSpace(resolvedId)) {
			throw new InvalidOperationException(
				"No AI client is configured. Use /ai set to create one, " +
				"then /ai use to make it the default (or pass --id explicitly).");
		}

		return await LoadAsync(resolvedId, cancellationToken)
			?? throw new InvalidOperationException(
				$"AI client '{resolvedId}' not found. Use /ai list.");
	}

	public async Task SaveAsync(
		AiClientProfile profile,
		CancellationToken cancellationToken) {

		var clients = (await LoadAllAsync(cancellationToken)).ToList();

		var index = clients.FindIndex(client =>
			string.Equals(client.Id, profile.Id, StringComparison.OrdinalIgnoreCase));

		if (index >= 0) {
			clients[index] = profile;
		} else {
			clients.Add(profile);
		}

		// A new key (or none) replaces one that couldn't be read.
		if (profile.ApiKey is not null || profile.ApiKeyEnvironmentVariable is not null) {
			profile.KeyUnreadable = false;
		}

		await WriteAsync(clients, cancellationToken);
	}
}

// Shared by every provider's DescribeStatus: check the specific codes it
// has something to say about, then fall back to a generic "this is a
// server-side outage" guidance for any other 5xx.
internal static class StatusGuidanceLookup {
	public static StatusGuidance? Resolve(
		IReadOnlyDictionary<HttpStatusCode, StatusGuidance> specific,
		StatusGuidance? serverErrorFallback,
		HttpStatusCode statusCode) {

		if (specific.TryGetValue(statusCode, out var guidance)) {
			return guidance;
		}

		return (int)statusCode >= 500 ? serverErrorFallback : null;
	}
}

// Carries the HTTP status code so callers can branch on it (e.g. 401 ->
// run the provider's walkthrough) without parsing the message string.
public sealed class AiRequestException(
	HttpStatusCode statusCode,
	string message,
	AiFailure failure = AiFailure.Other,
	string? errorType = null,
	TimeSpan? retryAfter = null) : InvalidOperationException(message) {

	public HttpStatusCode StatusCode { get; } = statusCode;

	// What kind of refusal it was, so callers (and people) know whether
	// waiting helps.
	public AiFailure Failure { get; } = failure;

	// The provider's own error type, e.g. rate_limit_error or
	// insufficient_quota - only the type, never its message text.
	public string? ErrorType { get; } = errorType;

	// How long the provider asked to wait (its retry-after header).
	public TimeSpan? RetryAfter { get; } = retryAfter;
}

public enum AiFailure {
	Other,

	// Too many requests for now; waiting helps.
	RateLimited,

	// The provider is busy; trying again shortly helps.
	Overloaded,

	// Out of credit, over the plan, or over a spending limit; waiting
	// doesn't help - the account needs topping up or the limit raising.
	OutOfCredit
}

// Alexander's own limits (ai-prices.json) refused the request before it
// was sent.
public sealed class AiLimitException(string message) : InvalidOperationException(message);

// The provider answered but declined to (Anthropic's stop_reason
// "refusal"). It still bills the tokens, so Usage comes along for the spend
// to count; the rest goes to logs.txt, to look into why. Still an
// InvalidOperationException, so callers that show why an AI step stopped
// carry on as before.
public sealed class AiRefusalException(
	AiReply usage,
	string? requestId,
	string? messageId,
	string? stopReason,
	string? extraFields,
	string? partialText)
	: InvalidOperationException(
		"The provider refused this request." +
		(requestId is null ? "" : $" Request ID {requestId}.") +
		$" Details are in {LogFile}") {

	// Where FileAppLog writes (AppPaths.LogsFile); the full path, so the
	// GUI can show it as a link.
	public static string LogFile => Path.Combine(
		Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Alexander", "state", "logs.txt");

	public AiReply Usage { get; } = usage;
	public string? RequestId { get; } = requestId;

	// For logs.txt, one entry. Partial text: what it had written before it
	// stopped, if anything (cut short).
	public string Describe() {
		const int MaxPartial = 500;

		var lines = new List<string> {
			$"AI refusal: {Usage.Provider} {Usage.Model} (client {Usage.ProfileId}), stop_reason {stopReason ?? "?"}",
			$"  request ID: {RequestId ?? "(none sent)"}, message ID: {messageId ?? "(none)"}",
			$"  tokens: {Usage.InputTokens?.ToString() ?? "?"} in, {Usage.OutputTokens?.ToString() ?? "?"} out (counted in the spend)"
		};

		if (!string.IsNullOrWhiteSpace(extraFields)) {
			lines.Add($"  other fields in the reply: {extraFields}");
		}

		lines.Add(string.IsNullOrWhiteSpace(partialText)
			? "  partial text: (none)"
			: $"  partial text ({partialText.Length:N0} chars): {(partialText.Length <= MaxPartial ? partialText : partialText[..MaxPartial] + " …").ReplaceLineEndings(" / ")}");

		return string.Join(Environment.NewLine, lines);
	}
}

// The provider answered with no text - Anthropic's reply held only a
// thinking block, or nothing. Usually stop_reason "max_tokens": it spent
// the whole allowance thinking before writing anything. Billed like any
// reply, so Usage comes along for the spend; the details go to logs.txt.
public sealed class AiEmptyReplyException(
	AiReply usage,
	string? requestId,
	string? messageId,
	string? stopReason,
	string blocks,
	int maxTokens)
	: InvalidOperationException(Explain(usage, requestId, stopReason, maxTokens)) {

	public AiReply Usage { get; } = usage;

	private static string Explain(AiReply usage, string? requestId, string? stopReason, int maxTokens) {
		var billed = usage.OutputTokens is { } output ? $" It was billed for {output:N0} output tokens." : "";
		var id = requestId is null ? "" : $" Request ID {requestId}.";

		return stopReason == "max_tokens"
			? $"The AI used its whole {maxTokens:N0}-token allowance thinking and was cut off before it wrote an answer.{billed} " +
				$"Ask for less in one step (split it into smaller ones), or try again.{id}"
			: $"The provider returned no text (stop reason: {stopReason ?? "none given"}).{billed}{id} Details are in {AiRefusalException.LogFile}";
	}

	public string Describe() {
		return string.Join(Environment.NewLine,
			$"AI empty reply: {Usage.Provider} {Usage.Model} (client {Usage.ProfileId}), stop_reason {stopReason ?? "?"}, max_tokens {maxTokens}",
			$"  request ID: {requestId ?? "(none sent)"}, message ID: {messageId ?? "(none)"}",
			$"  tokens: {Usage.InputTokens?.ToString() ?? "?"} in, {Usage.OutputTokens?.ToString() ?? "?"} out (counted in the spend)",
			$"  content blocks: {blocks}");
	}
}

#endregion
// AI - END
//
