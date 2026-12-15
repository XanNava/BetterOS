using System.Text.Json;
using System.Text.Json.Nodes;

using Alexander.Contracts;

namespace Alexander.Core;

// One named call (ICoreCalls): JSON in, JSON out. To add a capability the
// GUI's panels can use, write one of these and register it in
// AddAlexanderCore - Core rebuilds with /rebuild, so nothing else (the
// protocol, the Shell, the GUI) changes or restarts.
internal interface ICallHandler {
	string Name { get; }

	Task<string?> HandleAsync(string? payloadJson, CancellationToken cancellationToken);
}

// Finds the handler by name. Unknown names and bad payloads throw
// InvalidOperationException with a message the caller can show.
internal sealed class CallDispatcher(IEnumerable<ICallHandler> handlers) {
	private readonly Dictionary<string, ICallHandler> byName =
		handlers.ToDictionary(handler => handler.Name, StringComparer.OrdinalIgnoreCase);

	public IReadOnlyList<string> Names => byName.Keys.Order(StringComparer.OrdinalIgnoreCase).ToList();

	public Task<string?> CallAsync(string name, string? payloadJson, CancellationToken cancellationToken) {
		if (!byName.TryGetValue(name.Trim(), out var handler)) {
			throw new InvalidOperationException(
				$"Core has no call named '{name}'. It knows: {string.Join(", ", Names)}.");
		}

		return handler.HandleAsync(payloadJson, cancellationToken);
	}

	// The payload as a JSON object (empty for none); anything else is refused.
	public static JsonObject Payload(string? payloadJson) {
		if (string.IsNullOrWhiteSpace(payloadJson)) {
			return [];
		}

		try {
			return JsonNode.Parse(payloadJson) as JsonObject
				?? throw new InvalidOperationException("The call's payload must be a JSON object.");
		}
		catch (JsonException exception) {
			throw new InvalidOperationException($"The call's payload isn't valid JSON: {exception.Message}");
		}
	}

	public static string? Text(JsonObject payload, string key) {
		return payload.TryGetPropertyValue(key, out var value) && value is JsonValue text && text.TryGetValue<string>(out var result)
			? result
			: null;
	}
}

// "calls.list" -> ["ai.ask", "calls.list", ...]: what this Core answers.
internal sealed class ListCallsHandler(IServiceProvider services) : ICallHandler {
	public string Name => "calls.list";

	public Task<string?> HandleAsync(string? payloadJson, CancellationToken cancellationToken) {
		// Resolved here, not injected: the dispatcher itself depends on this handler.
		var names = ((CallDispatcher)services.GetService(typeof(CallDispatcher))!).Names;
		return Task.FromResult<string?>(JsonSerializer.Serialize(names));
	}
}

// "ai.budget" {set?: dollars} -> where the AI budget stands: {max, spent,
// remaining, today, maxPerDay, since, fraction, exhausted, text, exitCode}.
// exitCode is 1 once it's used up, so a worker's Call step checking it fails.
internal sealed class BudgetCallHandler(Alexander.Services.AI.AiPricing pricing) : ICallHandler {
	private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

	public string Name => "ai.budget";

	public async Task<string?> HandleAsync(string? payloadJson, CancellationToken cancellationToken) {
		var payload = CallDispatcher.Payload(payloadJson);

		if (payload.TryGetPropertyValue("set", out var set) && set is JsonValue value && value.TryGetValue<decimal>(out var dollars)) {
			await pricing.SetBudgetAsync(dollars > 0 ? dollars : null, cancellationToken);
		}

		var budget = await pricing.BudgetAsync(cancellationToken);

		return JsonSerializer.Serialize(new {
			budget.Max,
			budget.Spent,
			budget.Remaining,
			budget.Today,
			budget.MaxPerDay,
			budget.Since,
			budget.Fraction,
			budget.Exhausted,
			Text = budget.Describe(),
			ExitCode = budget.Exhausted ? 1 : 0
		}, Json);
	}
}

// "ai.chat" {messages: [{role: "user"|"assistant", text}], folder?} ->
// {text, model, profileId, inputTokens, outputTokens, cost, budget}: one
// turn of a conversation about a folder, with what's in the folder (names,
// sizes) as context - the AI can't read the files themselves. Held to the
// usual limits and the budget, checked against an estimate first.
internal sealed class ChatCallHandler(
	Alexander.Services.AI.IAiClient ai,
	Alexander.Services.AI.IAiClientStore clients,
	Alexander.Services.AI.AiPricing pricing,
	CurrentFolderState folderState) : ICallHandler {

	private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
	private const int AssumedOutput = 1000;
	private const int MaxListed = 200;
	private const int MaxTurns = 40;

	public string Name => "ai.chat";

	public async Task<string?> HandleAsync(string? payloadJson, CancellationToken cancellationToken) {
		var payload = CallDispatcher.Payload(payloadJson);
		var folder = CallDispatcher.Text(payload, "folder") is { Length: > 0 } where ? where : folderState.Folder;

		var messages = (payload["messages"] as JsonArray ?? [])
			.OfType<JsonObject>()
			.Select(item => new Alexander.Services.AI.ChatMessage(
				CallDispatcher.Text(item, "role") == "assistant" ? "assistant" : "user",
				CallDispatcher.Text(item, "text") ?? ""))
			.Where(message => message.Content.Length > 0)
			.TakeLast(MaxTurns)
			.ToList();

		if (messages.Count == 0 || messages[^1].Role != "user") {
			throw new InvalidOperationException("ai.chat needs \"messages\" ending with the user's.");
		}

		var system = SystemPrompt(folder);
		var profile = await clients.ResolveAsync(null, cancellationToken);
		var inputEstimate = (system.Length + messages.Sum(message => message.Content.Length)) / 4;
		var estimate = await pricing.CostAsync(profile.Model, inputEstimate, AssumedOutput, cancellationToken);

		if ((await pricing.LimitsAsync(cancellationToken)).MaxPerRequest is { } cap && estimate is { } cost && cost > cap) {
			throw new Alexander.Services.AI.AiLimitException(
				$"This message is estimated at {Alexander.Services.AI.AiPricing.Money(cost)}, over your per-request limit of {Alexander.Services.AI.AiPricing.Money(cap)}. Nothing was sent.");
		}

		await pricing.EnforceBudgetAsync(estimate, cancellationToken);

		var reply = await ai.AskDetailedAsync(profile.Id, system, messages, cancellationToken);
		var inputTokens = reply.InputTokens ?? inputEstimate;
		var outputTokens = reply.OutputTokens ?? reply.Text.Length / 4;
		var budget = await pricing.BudgetAsync(cancellationToken);

		return JsonSerializer.Serialize(new {
			reply.Text,
			reply.Model,
			reply.ProfileId,
			InputTokens = inputTokens,
			OutputTokens = outputTokens,
			Cost = await pricing.CostAsync(reply.Model, inputTokens, outputTokens, cancellationToken),
			Budget = new { budget.Max, budget.Spent, budget.Remaining, budget.Fraction, budget.Exhausted, Text = budget.Describe() }
		}, Json);
	}

	// Who it is, and what's in the folder: folders, then files with sizes.
	private static string SystemPrompt(string folder) {
		var prompt = new System.Text.StringBuilder()
			.AppendLine("You are the AI assistant in Alexander, a folder-automation tool, talking with its user about one folder.")
			.AppendLine("Be concise and practical. You can't open or change files; you see their names and sizes below.")
			.AppendLine("When you need something only the user knows, ask for it plainly.")
			.AppendLine()
			.AppendLine($"Folder: {folder}");

		try {
			var directory = new DirectoryInfo(folder);
			var entries = directory.EnumerateFileSystemInfos()
				.Where(entry => !entry.Attributes.HasFlag(FileAttributes.Hidden) && !entry.Attributes.HasFlag(FileAttributes.System))
				.OrderBy(entry => entry is FileInfo)
				.ThenBy(entry => entry.Name, StringComparer.OrdinalIgnoreCase)
				.ToList();

			prompt.AppendLine($"It holds {entries.Count(entry => entry is DirectoryInfo)} folders and {entries.Count(entry => entry is FileInfo)} files:");

			foreach (var entry in entries.Take(MaxListed)) {
				prompt.AppendLine(entry is FileInfo file ? $"  {file.Name}  ({file.Length:N0} bytes)" : $"  {entry.Name}\\");
			}

			if (entries.Count > MaxListed) {
				prompt.AppendLine($"  … and {entries.Count - MaxListed} more");
			}
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Security.SecurityException) {
			prompt.AppendLine($"(Its contents couldn't be listed: {exception.Message})");
		}

		return prompt.ToString();
	}
}

// "ai.step" {messages: [{role: "user"|"assistant", text}], input?, folder?, roots?, permissions?, unsafe?, compact?}
// -> the same as "ai.ask": a Worker AI step as a conversation - the
// instruction, the AI's answers and your replies as turns, so a reply is
// answered in context rather than the whole thing sent again as one prompt.
internal sealed class AiStepCallHandler(AiAsker asker, CurrentFolderState folderState) : ICallHandler {
	private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
	private const int MaxTurns = 41;

	public string Name => "ai.step";

	public async Task<string?> HandleAsync(string? payloadJson, CancellationToken cancellationToken) {
		var payload = CallDispatcher.Payload(payloadJson);

		var turns = (payload["messages"] as JsonArray ?? [])
			.OfType<JsonObject>()
			.Select(item => new Alexander.Services.AI.ChatMessage(
				CallDispatcher.Text(item, "role") == "assistant" ? "assistant" : "user",
				CallDispatcher.Text(item, "text") ?? ""))
			.ToList();

		// The instruction stays first; the rest is the most recent.
		if (turns.Count > MaxTurns) {
			turns = [turns[0], .. turns.Skip(turns.Count - (MaxTurns - 1)).SkipWhile(turn => turn.Role != "assistant")];
		}

		var folder = CallDispatcher.Text(payload, "folder") is { Length: > 0 } where ? where : folderState.Folder;
		// "roots": the folders its file tools may read (Claude clients look
		// at files themselves); "reads" in the answer says what it looked at.
		var roots = (payload["roots"] as JsonArray ?? [])
			.OfType<JsonValue>()
			.Select(value => value.TryGetValue<string>(out var root) ? root : null)
			.OfType<string>()
			.ToList();

		// "permissions": {overwrite, edit, rename, move, delete} - what its AI
		// steps may do to existing files (the Permissions panel); else
		// "unsafe": true (the worker's Unsafe button) = all of them.
		var permissions = AiFilePermissions.FromPayload(payload);

		// "compact": {atTokens, model?} - the step's autocompact setting (its gear line): the older
		// turns and tool results are shortened once the conversation is estimated at that many
		// tokens (only on that model, when one is named). None = the model's own window is all there is.
		var compaction = AiCompaction.FromPayload(payload);

		var (answer, reads, files) = await asker.AskStepAsync(turns, CallDispatcher.Text(payload, "input"), folder, roots, cancellationToken, permissions, compaction);

		var result = JsonSerializer.SerializeToNode(answer, Json)!.AsObject();
		result["reads"] = new JsonArray(reads.Select(read => (JsonNode)read).ToArray());

		// "files": what it made or changed - [{path, action}] - for the step's file log.
		result["files"] = new JsonArray(files
			.Select(file => (JsonNode)new JsonObject { ["path"] = file.Path, ["action"] = file.Action })
			.ToArray());
		return result.ToJsonString();
	}
}

// "ai.ask" {prompt, input?, folder?} -> {text, profileId, model,
// inputTokens, outputTokens, estimated, cost}: one plain AI request under
// the usual limits (AiAsker). folder defaults to the Shell's current one.
internal sealed class AskAiCallHandler(AiAsker asker, CurrentFolderState folderState) : ICallHandler {
	private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

	public string Name => "ai.ask";

	public async Task<string?> HandleAsync(string? payloadJson, CancellationToken cancellationToken) {
		var payload = CallDispatcher.Payload(payloadJson);

		var prompt = CallDispatcher.Text(payload, "prompt") is { Length: > 0 } given
			? given
			: throw new InvalidOperationException("ai.ask needs a \"prompt\".");

		var folder = CallDispatcher.Text(payload, "folder") is { Length: > 0 } where ? where : folderState.Folder;
		var answer = await asker.AskAsync(prompt, CallDispatcher.Text(payload, "input"), folder, cancellationToken);

		return JsonSerializer.Serialize(answer, Json);
	}
}
