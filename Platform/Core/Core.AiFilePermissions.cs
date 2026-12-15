using System.Text.Json.Nodes;

namespace Alexander.Core;

// Where a change lands: inside an AI folder (internal) or anywhere else in
// the step's folders (external).
public sealed record AiScope(bool Internal, bool External) {
	public static readonly AiScope Off = new(false, false);
	public static readonly AiScope On = new(true, true);
	public static readonly AiScope InternalOnly = new(true, false);

	public bool Any => Internal || External;

	public bool Both => Internal && External;

	public bool Allows(bool inside) => inside ? Internal : External;

	public string Describe() => Both ? "anywhere" : Internal ? "only inside AI folders" : External ? "only outside AI folders" : "never";

	// true / false (both) or {internal, external}; missing = fallback.
	public static AiScope From(JsonNode? node, AiScope fallback) {
		return node switch {
			JsonValue value when value.TryGetValue<bool>(out var on) => on ? On : Off,
			JsonObject scope => new AiScope(Flag(scope, "internal"), Flag(scope, "external")),
			_ => fallback
		};
	}

	private static bool Flag(JsonObject json, string key) {
		return json[key] is JsonValue value && value.TryGetValue<bool>(out var on) && on;
	}
}

// What an AI step may do with files (the worker's Permissions menus;
// unsafe mode = all of it, everywhere). Each setting is split in two:
// - internal: inside an AI folder - a folder an AI step made, marked with
//   a hidden .alexander-ai file (AiFileTools.MarkerName), and everything in it;
// - external: anywhere else in the step's folders.
// Settings:
// - Create: write_file to a new path, copy_path to a new path, create_folder.
//   A new folder whose parent is outside any AI folder becomes an AI folder
//   (one per outside folder), so what goes in it is internal.
// - Overwrite: write_file over an existing file.
// - Edit: edit_file on an existing file.
// - Rename: move_path within the same folder.
// - Move: move_path to another folder.
// - Delete: delete_path (into Alexander's trash).
// What the step itself made in this step may always be changed.
public sealed record AiFilePermissions(AiScope Create, AiScope Overwrite, AiScope Edit, AiScope Rename, AiScope Move, AiScope Delete) {
	public static readonly AiFilePermissions None = new(AiScope.Off, AiScope.Off, AiScope.Off, AiScope.Off, AiScope.Off, AiScope.Off);
	public static readonly AiFilePermissions All = new(AiScope.On, AiScope.On, AiScope.On, AiScope.On, AiScope.On, AiScope.On);

	// A worker that's never been set: anything inside AI folders, nothing outside.
	public static readonly AiFilePermissions Default = new(AiScope.InternalOnly, AiScope.InternalOnly, AiScope.InternalOnly, AiScope.InternalOnly, AiScope.InternalOnly, AiScope.InternalOnly);

	private IEnumerable<(string Name, string Tool, AiScope Scope)> Settings => [
		("create", "write_file / copy_path to a new path, create_folder", Create),
		("overwrite", "write_file over an existing file", Overwrite),
		("edit", "edit_file on an existing file", Edit),
		("rename", "move_path within the same folder", Rename),
		("move", "move_path to another folder", Move),
		("delete", "delete_path", Delete)
	];

	public bool IsAll => Settings.All(setting => setting.Scope.Both);

	public bool MayMoveOrRename => Rename.Any || Move.Any;

	// Any change to existing files outside AI folders.
	public bool AnyExternalChange => Overwrite.External || Edit.External || Rename.External || Move.External || Delete.External;

	// For the system prompt: one line per setting.
	public string Describe() {
		return string.Join("\n", Settings.Select(setting => $"  - {setting.Name} ({setting.Tool}): {setting.Scope.Describe()}"));
	}

	// From an ai.step payload: "permissions": {create, overwrite, edit,
	// rename, move, delete}, each true/false or {internal, external} (a
	// missing one: internal only); else "unsafe": true = all; else Default.
	public static AiFilePermissions FromPayload(JsonObject payload) {
		if (payload["permissions"] is JsonObject given) {
			return new AiFilePermissions(
				AiScope.From(given["create"], AiScope.InternalOnly),
				AiScope.From(given["overwrite"], AiScope.InternalOnly),
				AiScope.From(given["edit"], AiScope.InternalOnly),
				AiScope.From(given["rename"], AiScope.InternalOnly),
				AiScope.From(given["move"], AiScope.InternalOnly),
				AiScope.From(given["delete"], AiScope.InternalOnly));
		}

		return payload["unsafe"] is JsonValue flag && flag.TryGetValue<bool>(out var on) && on ? All : Default;
	}
}
