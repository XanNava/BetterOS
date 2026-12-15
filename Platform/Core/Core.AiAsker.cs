using System.Text;

using Alexander.Contracts;
using Alexander.Services.AI;

namespace Alexander.Core;

// IAiAsker: a Worker's AI step. The instruction goes to the default AI
// client with a short system prompt saying it's one step of a pipeline,
// plus the previous step's output when it was piped in. The per-request
// limit is checked against an estimate first; the daily limit and the
// provider's own limits are checked by AiClient before sending.
public sealed class AiAsker(IAiClient ai, IAiClientStore clients, AiPricing pricing, UndoHistory undo, Alexander.Shared.AppPaths paths) : IAiAsker {
	// For the estimate before sending; answers are usually short.
	private const int AssumedOutput = 800;

	private const string SystemPrompt =
		"You are one step in a command pipeline run by Alexander, a folder-automation tool. " +
		"Do what the instruction asks and answer with just the result, as plain text: no preamble, " +
		"and no Markdown unless the instruction asks for it. When input from the previous step is " +
		"given, work from it. Your answer may be passed on to the next step. The user may reply " +
		"to your answer; answer that in the context of the conversation so far.";

	public Task<AiAnswer> AskAsync(string prompt, string? input, string folder, CancellationToken cancellationToken) {
		return AskConversationAsync([new ChatMessage("user", prompt)], input, folder, cancellationToken);
	}

	// Rounds of "use tools, get results" in one step; the last one has to
	// answer. It's told when a few are left, and told to answer before the last.
	private const int MaxToolRounds = 50;
	private const int WarnRoundsLeft = 5;

	// An AI step that can work with files itself: with roots (the folders
	// it may use) and a client that can use tools (Claude), it gets
	// AiFileTools - look (list_folder / read_file, images and PDFs too /
	// find_in_files), make (create_folder / write_file / copy_path /
	// edit_file), run (run_command), and with its permissions change, move and
	// delete existing files (backed up first). Its changes go on /undo as
	// one step. It goes round
	// - read, think, read more - until it answers. Each round is a request
	// under the usual limits; the conversation is cached between rounds, so
	// what's been sent before costs a tenth. Without roots or tool support
	// it's a plain conversation (AskConversationAsync). Reads: what it
	// looked at, for the step's output.
	// The permissions part of the system prompt: internal (AI folders) vs
	// external, what's allowed where, the AI folders there are, and where to
	// make one (the worker's folder first).
	private static string AiFolderText(AiFilePermissions may, IReadOnlyList<string> aiFolders, string folder) {
		return "Where you may make and change things depends on AI folders. An AI folder is a folder an AI step made (it holds a hidden " + AiFileTools.MarkerName + " mark): " +
			"everything inside one is INTERNAL; everything else is EXTERNAL (the user's own files and folders).\n" +
			"This worker's permissions:\n" + may.Describe() + "\n" +
			"Files and folders you made in this step can always be changed.\n" +
			(aiFolders.Count == 0
				? "There are no AI folders here yet.\n"
				: "AI folders here: " + string.Join("; ", aiFolders) + ".\n") +
			"When you need somewhere to make things, use an AI folder: reuse one that's there, or make one with create_folder (a new folder made outside any AI folder becomes one). " +
			$"Prefer the worker's folder ({folder}) for it. Only one AI folder may be made in each folder - if that folder already has one, work inside it.\n" +
			"Each change is backed up and can be undone, but only change what the task needs. Don't use run_command to get around these permissions. " +
			"What they don't allow goes to the user in your TODO block - they can turn it on in the Permissions menu (next to Send).\n";
	}

	public async Task<(AiAnswer Answer, IReadOnlyList<string> Reads, IReadOnlyList<(string Path, string Action)> Files)> AskStepAsync(
		IReadOnlyList<ChatMessage> turns,
		string? input,
		string folder,
		IReadOnlyList<string> roots,
		CancellationToken cancellationToken,
		AiFilePermissions? permissions = null,
		AiCompaction? compaction = null) {

		var may = permissions ?? AiFilePermissions.Default;
		var tools = new AiFileTools(roots, may, Path.Combine(paths.GlobalRoot, "trash"), cancellationToken);

		// The step's autocompact setting (its gear line): the older turns are shortened once the
		// conversation is estimated over the limit - for the model it names, or every model.
		// What was done goes in the step's output with the things it looked at.
		var notes = new List<string>();
		var profile = await clients.ResolveAsync(null, cancellationToken);

		if (compaction is not null && compaction.AppliesTo(profile.Model)) {
			var (shortenedTurns, shortened, left) = AiCompactor.Turns(turns, compaction.AtTokens);

			if (shortened > 0) {
				turns = shortenedTurns;
				notes.Add(AiCompactor.Note(shortened, left));
			}
		}
		else {
			compaction = null;
		}

		if (!tools.HasRoots || !await ai.SupportsToolsAsync(null, cancellationToken)) {
			return (await AskConversationAsync(turns, input, folder, cancellationToken), notes, []);
		}

		var system = SystemPrompt + "\n\n" +
			"You can work with the user's files yourself, only inside: " + string.Join("; ", tools.Roots) + ".\n" +
			"- Look: list_folder, read_file (images and PDFs too), find_in_files. Look before you ask: don't ask the user for anything you can read or search.\n" +
			"- Make: create_folder, write_file, copy_path (a file or a whole folder, to a new path), edit_file. " +
			"When the instruction asks you to create, copy, change or set something up, do it with these rather than describing it.\n" +
			"- Run: run_command runs a command line (builds, tests, git...) and gives you its output - use it to check your work.\n" +
			AiFolderText(may, tools.AiFolders(), folder) +
			$"Work efficiently: this step has at most {MaxToolRounds} rounds of tool calls. Make independent calls together in one reply (several reads, copies or edits at once), " +
			"and copy a whole folder with one copy_path when its layout can stay as it is. " +
			"Everything you change with the file tools can be undone by the user; commands you run can't. When you're done, give your answer, saying what you made, changed and ran.";

		var history = new System.Text.Json.Nodes.JsonArray();

		foreach (var message in BuildMessages(turns, input, folder)) {
			history.Add(new System.Text.Json.Nodes.JsonObject { ["role"] = message.Role, ["content"] = message.Content });
		}

		var definitions = AiFileTools.Definitions(may);
		var (inputTokens, outputTokens, cost, model, profileId) = (0, 0, (decimal?)0m, profile.Model, profile.Id);
		var sentChars = 0;

		try {
			for (var round = 1; ; round++) {
				var last = round >= MaxToolRounds;

				// Estimate: what's new since the last round at full price, the
				// cached rest at a tenth.
				// Images and PDFs count as their token estimate, not their base64.
				var allChars = (int)Math.Max(0, system.Length + history.ToJsonString().Length - tools.MediaDataChars + tools.MediaTokens * 4L);
				// Autocompact: over its limit, the older tool results are shortened (the newest
				// rounds stay as they are). What was sent before isn't cached any more then.
				if (compaction is not null && (allChars + 3) / 4 >= compaction.AtTokens) {
					var (shortened, left) = AiCompactor.History(history, compaction.AtTokens, (allChars + 3) / 4);

					if (shortened > 0) {
						notes.Add(AiCompactor.Note(shortened, left));
						allChars = (int)Math.Max(0, system.Length + history.ToJsonString().Length - tools.MediaDataChars + tools.MediaTokens * 4L);
						sentChars = 0;
					}
				}

				var estimateTokens = Estimate(new string(' ', Math.Max(0, allChars - sentChars))) + (int)Math.Ceiling(Estimate(new string(' ', Math.Min(sentChars, allChars))) * 0.1);
				var estimate = await pricing.CostAsync(profile.Model, estimateTokens, AssumedOutput, cancellationToken);

				if ((await pricing.LimitsAsync(cancellationToken)).MaxPerRequest is { } cap) {
					if (estimate is null) {
						throw new AiLimitException($"{profile.Model} has no price in ai-prices.json, so this can't be checked against your per-request limit. Nothing was sent.");
					}

					if (estimate > cap) {
						throw new AiLimitException($"Round {round} of this AI step is estimated at {AiPricing.Money(estimate)}, over your per-request limit of {AiPricing.Money(cap)}. It stopped there.");
					}
				}

				await pricing.EnforceBudgetAsync(estimate, cancellationToken);

				var reply = await ai.SendToolRoundAsync(null, system, history, definitions, last, cancellationToken);
				sentChars = allChars;

				inputTokens += reply.EffectiveInputTokens;
				outputTokens += reply.Usage.OutputTokens ?? 0;
				(model, profileId) = (reply.Usage.Model, reply.Usage.ProfileId);
				var roundCost = await pricing.CostAsync(reply.Usage.Model, reply.EffectiveInputTokens, reply.Usage.OutputTokens ?? 0, cancellationToken);
				cost = cost is null || roundCost is null ? null : cost + roundCost;

				// Back unchanged - thinking blocks included - then the results.
				history.Add(new System.Text.Json.Nodes.JsonObject { ["role"] = "assistant", ["content"] = reply.Content.DeepClone() });

				var calls = reply.Content
					.OfType<System.Text.Json.Nodes.JsonObject>()
					.Where(block => (string?)block["type"] == "tool_use")
					.ToList();

				if (reply.StopReason == "tool_use" && calls.Count > 0 && !last) {
					var results = new System.Text.Json.Nodes.JsonArray();

					foreach (var call in calls) {
						var (result, isError) = await tools.RunAsync((string?)call["name"] ?? "", call["input"] as System.Text.Json.Nodes.JsonObject);
						var block = new System.Text.Json.Nodes.JsonObject {
							["type"] = "tool_result",
							["tool_use_id"] = (string?)call["id"],
							["content"] = result
						};

						if (isError) {
							block["is_error"] = true;
						}

						results.Add(block);
					}

					// Near the end: say how many rounds are left, and before the
					// last (which can't use tools) that it must answer now.
					var left = MaxToolRounds - round - 1;

					if (left <= WarnRoundsLeft) {
						results.Add(new System.Text.Json.Nodes.JsonObject {
							["type"] = "text",
							["text"] = left <= 0
								? "(That was your last round of tools - no more can run. Write your answer now: what you made, changed and ran, and in your TODO block what's still left to do.)"
								: $"({left} round{(left == 1 ? "" : "s")} of tools left in this step - finish up, and leave room to write your answer.)"
						});
					}

					history.Add(new System.Text.Json.Nodes.JsonObject { ["role"] = "user", ["content"] = results });
					continue;
				}

				var text = string.Join(Environment.NewLine, reply.Content
					.OfType<System.Text.Json.Nodes.JsonObject>()
					.Where(block => (string?)block["type"] == "text")
					.Select(block => (string?)block["text"] ?? "")).Trim();

				// No answer, but it did things: don't lose them - say what it
				// did, with a TODO to carry on (so Carry on picks it up).
				if (text.Length == 0 && tools.Log.Count > 0) {
					text = Unfinished(round, reply.StopReason, tools.Log);
				}

				if (text.Length == 0) {
					throw new InvalidOperationException(reply.StopReason == "max_tokens"
						? $"The AI used its whole {ClaudeProvider.MaxTokens:N0}-token allowance thinking and was cut off before it wrote an answer, after {round} round{(round == 1 ? "" : "s")} of looking at files. Ask for less in one step, or try again."
						: $"The AI finished without writing an answer (stop reason: {reply.StopReason ?? "none"}), after {round} round{(round == 1 ? "" : "s")}.");
				}

				return (new AiAnswer(text, profileId, model, inputTokens, outputTokens, false, cost), [.. notes, .. tools.Log], tools.Files);
			}
		}
		finally {
			// What it made (if anything) goes on /undo as one step - also when
			// it stopped part way.
			if (tools.Changes is { Count: > 0 } made) {
				undo.Push($"AI step: {made.Count} change{(made.Count == 1 ? "" : "s")}, starting at {made[0].Path}", _ => Task.FromResult(AiFileTools.Undo(made)));
			}
		}
	}

	// The answer for a step that stopped without writing one: what it made
	// and ran (and how much it looked at), and a TODO to finish the job.
	private static string Unfinished(int rounds, string? stopReason, IReadOnlyList<string> log) {
		var did = log.Where(line => AiFileToolsChange(line)).ToList();
		var looked = log.Count - did.Count;
		var text = new StringBuilder()
			.Append($"(The AI stopped after {rounds} round{(rounds == 1 ? "" : "s")} without writing its answer")
			.Append(stopReason == "max_tokens" ? ", out of tokens" : "")
			.AppendLine(" - Alexander wrote this from what it did.)")
			.AppendLine();

		if (did.Count > 0) {
			text.AppendLine("What it made, changed and ran:");

			foreach (var line in did.Take(80)) {
				text.AppendLine($"- {line}");
			}

			if (did.Count > 80) {
				text.AppendLine($"- … and {did.Count - 80} more");
			}
		} else {
			text.AppendLine("It didn't make or change anything.");
		}

		text.AppendLine($"It looked at {looked} thing{(looked == 1 ? "" : "s")}.")
			.AppendLine()
			.AppendLine("```todo")
			.AppendLine("Carry on with the job: check what's already been made, then finish what's left")
			.Append("```");

		return text.ToString();
	}

	private static bool AiFileToolsChange(string line) {
		return line.Split(' ')[0] is "created" or "wrote" or "copied" or "edited" or "replaced" or "moved" or "deleted" or "ran";
	}

	// A step's conversation, as a chat: the first turn is the instruction
	// (with the folder, and the previous step's input), then the answers
	// and replies in order, ending with the user's. Turns in a row from the
	// same side are joined into one (the API wants them to alternate).
	public async Task<AiAnswer> AskConversationAsync(IReadOnlyList<ChatMessage> turns, string? input, string folder, CancellationToken cancellationToken) {
		var messages = BuildMessages(turns, input, folder);
		return await SendConversationAsync(messages, cancellationToken);
	}

	// The turns as the API wants them: the folder and the piped input in the
	// first, turns in a row from the same side joined (they must alternate).
	private static List<ChatMessage> BuildMessages(IReadOnlyList<ChatMessage> turns, string? input, string folder) {
		var cleaned = turns
			.Select(turn => new ChatMessage(turn.Role == "assistant" ? "assistant" : "user", turn.Content.Trim()))
			.Where(turn => turn.Content.Length > 0)
			.ToList();

		if (cleaned.Count == 0 || cleaned[0].Role != "user" || cleaned[^1].Role != "user") {
			throw new InvalidOperationException("An AI step's conversation has to start and end with the user's turn.");
		}

		var first = new StringBuilder()
			.AppendLine($"Folder: {folder}")
			.AppendLine()
			.AppendLine(cleaned[0].Content);

		if (!string.IsNullOrEmpty(input)) {
			first
				.AppendLine()
				.AppendLine("Input from the previous step:")
				.AppendLine("```")
				.AppendLine(input.TrimEnd())
				.AppendLine("```");
		}

		cleaned[0] = new ChatMessage("user", first.ToString());

		var messages = new List<ChatMessage>();

		foreach (var turn in cleaned) {
			if (messages.Count > 0 && messages[^1].Role == turn.Role) {
				messages[^1] = new ChatMessage(turn.Role, messages[^1].Content.TrimEnd() + "\n\n" + turn.Content);
			} else {
				messages.Add(turn);
			}
		}

		return messages;
	}

	private async Task<AiAnswer> SendConversationAsync(List<ChatMessage> messages, CancellationToken cancellationToken) {
		var text = string.Concat(messages.Select(message => message.Content));
		var profile = await clients.ResolveAsync(null, cancellationToken);
		var estimate = await pricing.CostAsync(profile.Model, Estimate(SystemPrompt + text), AssumedOutput, cancellationToken);

		if ((await pricing.LimitsAsync(cancellationToken)).MaxPerRequest is { } cap) {
			if (estimate is null) {
				throw new AiLimitException($"{profile.Model} has no price in ai-prices.json, so this can't be checked against your per-request limit. Nothing was sent.");
			}

			if (estimate > cap) {
				throw new AiLimitException($"This AI step is estimated at {AiPricing.Money(estimate)}, over your per-request limit of {AiPricing.Money(cap)}. Nothing was sent.");
			}
		}

		await pricing.EnforceBudgetAsync(estimate, cancellationToken);

		var reply = await ai.AskDetailedAsync(profile.Id, SystemPrompt, messages, cancellationToken);

		var estimated = reply.InputTokens is null || reply.OutputTokens is null;
		var inputTokens = reply.InputTokens ?? Estimate(SystemPrompt + text);
		var outputTokens = reply.OutputTokens ?? Estimate(reply.Text);

		return new AiAnswer(
			reply.Text,
			reply.ProfileId,
			reply.Model,
			inputTokens,
			outputTokens,
			estimated,
			await pricing.CostAsync(reply.Model, inputTokens, outputTokens, cancellationToken));
	}

	private static int Estimate(string text) {
		return (int)Math.Ceiling(text.Length / 4.0);
	}
}
