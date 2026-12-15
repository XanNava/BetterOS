using System.Text.Json;
using System.Text.Json.Serialization;

using Alexander.Graphics;

namespace Alexander.Hosting;

// GUI -> Shell                                 Shell -> GUI
//   init        metrics, theme                   progress    stage?, text, isError  (build/load/rebuild)
//   input       id, text                         output      text, isError          (command output)
//   complete    id, text                         echo        text                   (command a view ran)
//   openView    viewInstance, viewId, w, h       result      id, action, text       (input finished)
//   resizeView  viewInstance, w, h               completions id, items
//   viewInput   viewInstance, text=kind, ...     state       state                  (prompt/folder/layer/views)
//   closeView   viewInstance                     frame       viewInstance, ops, text=title
//   shutdown                                     viewClosed  viewInstance, text=reason
//                                                (state is also resent when service workers change)
//   planInfo    id, text=prompt, folder          planInfo    id, plannerInfo        (estimate, AI clients)
//   plan        id, text=prompt, folder, profile plan        id, plan               (commands, review, cost)
//   ask         id, text=prompt, input, folder   ask         id, answer             (a Worker's AI step)
//                                                error       id, text               (request failed)
//
// The Shell owns everything about Core - building, loading, /rebuild -
// and only reports progress. Requests are answered asynchronously; the
// GUI never waits on the Shell from its UI thread.
public static class HostMessageTypes {
	public const string Init = "init";
	public const string Input = "input";
	public const string Complete = "complete";
	public const string OpenView = "openView";
	public const string ResizeView = "resizeView";
	public const string ViewInput = "viewInput";
	public const string CloseView = "closeView";
	public const string Shutdown = "shutdown";

	// Both ways: the request, and its answer under the same id.
	public const string PlanInfo = "planInfo";
	public const string Plan = "plan";
	public const string Ask = "ask";

	// A named Core call (ICoreCalls): Name and Payload (JSON) in, Payload
	// (JSON) back - or Error. The generic route for new capabilities, so
	// adding one never changes this protocol again.
	public const string Call = "call";

	public const string Progress = "progress";
	public const string Output = "output";
	public const string Echo = "echo";
	public const string Result = "result";
	public const string Completions = "completions";
	public const string State = "state";
	public const string Frame = "frame";
	public const string ViewClosed = "viewClosed";
	public const string Error = "error";
}

// progress.stage values. Ready and Failed end a startup or rebuild.
public static class HostStages {
	public const string Building = "building";
	public const string Loading = "loading";
	public const string Ready = "ready";
	public const string Failed = "failed";
}

// viewInput kinds (carried in Text).
public static class ViewInputKinds {
	public const string Move = "move";
	public const string Down = "down";
	public const string Up = "up";
	public const string Leave = "leave";
	public const string Wheel = "wheel";
	public const string Key = "key";

	// The window's tab bar: its gear (open/close the settings) and refresh.
	public const string Settings = "settings";
	public const string Refresh = "refresh";
}

// frame: what the view's tab-bar buttons show (ViewTools, flags).
[Flags]
public enum ViewToolFlags {
	None = 0,
	HasSettings = 1,
	SettingsOpen = 2,
	Refreshing = 4
}

// One envelope for every message; each type uses the fields it needs.
public sealed class HostMessage {
	public string Type { get; set; } = "";

	// Correlates a request with its reply; 0 for unsolicited messages.
	public long Id { get; set; }

	public string? Text { get; set; }
	public bool IsError { get; set; }
	public string? Stage { get; set; }

	// result: "continue", "exit" or "rebuild" (DtAction, lower-case).
	public string? Action { get; set; }

	public SessionState? State { get; set; }
	public List<string>? Items { get; set; }

	public string? ViewId { get; set; }
	public long ViewInstance { get; set; }
	public double Width { get; set; }
	public double Height { get; set; }
	public double X { get; set; }
	public double Y { get; set; }
	public double Delta { get; set; }
	public string? Button { get; set; }
	public string? Key { get; set; }
	public int Modifiers { get; set; }
	public List<DrawOp>? Ops { get; set; }

	// frame: ViewToolFlags - whether it has settings, they're open, it's refreshing.
	public int ViewTools { get; set; }

	public TextMetrics? Metrics { get; set; }
	public string? Theme { get; set; }
	public int Version { get; set; }

	// planInfo / plan.
	public string? Folder { get; set; }
	public string? Profile { get; set; }
	public PlannerInfoState? PlannerInfo { get; set; }
	public CommandPlanState? Plan { get; set; }

	// ask: the previous step's output, and the answer.
	public string? Input { get; set; }
	public AiAnswerState? Answer { get; set; }

	// call: which Core call, and its JSON payload (the result coming back).
	public string? Name { get; set; }
	public string? Payload { get; set; }
}

public sealed record AiAnswerState(
	string Text,
	string ProfileId,
	string Model,
	int InputTokens,
	int OutputTokens,
	bool Estimated,
	decimal? Cost);

// What an AI command plan would load and cost, per saved AI client, and
// the limits it's held to (Alexander's own; null = none).
public sealed record PlannerInfoState(
	int EstimatedInputTokens,
	int AssumedOutputTokens,
	List<PlannerProfileState> Profiles,
	List<string> AllowedCommands,
	decimal? MaxPerRequest,
	decimal? MaxPerDay,
	decimal SpentToday);

// ProviderLimits: the provider's remaining requests/tokens, when known.
// Blocked: why a plan with this client wouldn't be sent now.
public sealed record PlannerProfileState(
	string Id,
	string Provider,
	string Model,
	bool IsDefault,
	decimal? EstimatedCost,
	string? ProviderLimits,
	string? Blocked);

// Verdict: run, skip, blocked (not an allowed command), unreviewed.
public sealed record PlannedCommandState(string Text, string? Identifier, string Verdict, string Reason);

public sealed record PlanUsageState(string Pass, int InputTokens, int OutputTokens, bool Estimated, decimal? Cost);

public sealed record CommandPlanState(
	string ProfileId,
	string Provider,
	string Model,
	string Explanation,
	List<PlannedCommandState> Commands,
	List<PlanUsageState> Usage,
	decimal? TotalCost,
	string? Notice);

public sealed class SessionState {
	public string Prompt { get; set; } = "";
	public string Folder { get; set; } = "";
	public string? Layer { get; set; }
	public List<ViewDescriptor> Views { get; set; } = [];

	// Running service workers. Sent again whenever the list changes.
	public List<ServiceWorkerState> Services { get; set; } = [];
}

// A service view the Shell offers. Icon: a Segoe MDL2 Assets code point for its tab (0 = none);
// Group: "system", "application" or "automation" - which colour the tab icon gets (ServiceViewInfo).
// Both optional, so an older Shell or GUI on the other end still works.
public sealed record ViewDescriptor(string Id, string Title, string Description, int Icon = 0, string Group = "");

public sealed record ServiceWorkerState(string Name, string Type, string Folder, string Status);

public static class HostProtocol {
	public const int Version = 1;

	// The Shell's command-line switch for host mode.
	public const string HostArgument = "--host";

	public static readonly JsonSerializerOptions Json = new() {
		PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
		PropertyNameCaseInsensitive = true,
		DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault
	};

	public static string Serialize(HostMessage message) {
		return JsonSerializer.Serialize(message, Json);
	}

	// Null for anything that isn't a protocol line (e.g. "dotnet run"
	// build chatter before the Shell takes over stdout).
	public static HostMessage? TryParse(string line) {
		if (!line.StartsWith('{')) {
			return null;
		}

		try {
			return JsonSerializer.Deserialize<HostMessage>(line, Json);
		}
		catch (JsonException) {
			return null;
		}
	}
}
