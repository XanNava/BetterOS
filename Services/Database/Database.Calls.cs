using System.Diagnostics;
using System.Text.Json.Nodes;

namespace Alexander.Services.Database;

// The database as JSON in, JSON out: what the Core's "db.*" calls are (Core.DatabaseCalls
// registers one handler per name here). Every call takes "file" - a path, or a name that
// lives in the databases folder; none means Database.adb there. A call that changes
// something has saved the file when it returns, and one that fails changes nothing.
//
//   db.info          {file}                              -> the tables, their columns, the relations, the databases folder
//   db.list          {}                                  -> the databases in the folder
//   db.new           {file, name?, sample?, overwrite?}  -> a new file (sample: the demo shop); returns db.info
//   db.load          {file, name?, kind?, tables:[{name, group?, display?, columns:[...], rows:[{column: value}]}]}
//                    -> the whole database made again from this (one write; the rows go in the order given, so a
//                       row that is pointed at comes before the rows that point at it); returns db.info + changed
//   db.saveas        {file, to, overwrite?}              -> a copy under another name; returns db.info of the copy
//   db.save          {file}                              -> writes it again (the version before goes to .bak)
//   db.table.create  {file, name, columns:[{name,type,required?,unique?,references?}], display?}
//   db.table.drop    {file, name, force?}
//   db.table.rename  {file, name, to}
//   db.table.display {file, name, column?}              -> which column names a row
//   db.column.add    {file, table, column:{...}, fill?}
//   db.column.alter  {file, table, name, to?, type?, required?, unique?, references? (null: none)}
//   db.column.drop   {file, table, name}
//   db.rows          {file, table, offset?, limit?, sort?, desc?, filter?, focus?} -> {total, offset, rows:[{id, values}], labels, attached}
//                    (attached: {rowId: [{field, other, otherField, count}]} for the rows on the page that have a table under them)
//                    (focus: a row id - the offset is moved to the page that holds it)
//   db.row.add       {file, table, values}               -> the row
//   db.row.update    {file, table, id, values}           -> the row
//   db.row.delete    {file, table, ids, onReferenced?: restrict | clear | cascade} -> {deleted, cleared}
//   db.labels        {file, table, ids?, filter?, limit?} -> {items:[{id, label}], total}
//   db.links         {file, table, id}                   -> what the row points at, and what points at it
//   db.key.add       {file, table, field, target, targetField}  -> two fields match (a key link); a field is a column or "id"
//   db.key.remove    {file, table, field, target, targetField}
//   db.attach.add    {file, table, id, field, other, otherField} -> shows Other's matching rows under that one row
//   db.attach.remove {file, table, id, field, other, otherField}
//   db.matches       {file, table, id, field, other, otherField, limit?} -> {table, total, canAdd, value, rows, labels}
//   db.query         {file, sql, limit?}                 -> {kind, columns, rows, sources, message, ...}
//   db.search        {file, q, tables?, limit?}          -> {total, hits, facets, warnings}
public sealed partial class DatabaseService {
	public static IReadOnlyList<string> CallNames { get; } = [
		"db.info", "db.list", "db.new", "db.load", "db.saveas", "db.save",
		"db.table.create", "db.table.drop", "db.table.rename", "db.table.display",
		"db.column.add", "db.column.alter", "db.column.drop",
		"db.rows", "db.row.add", "db.row.update", "db.row.delete",
		"db.key.add", "db.key.remove", "db.attach.add", "db.attach.remove", "db.matches",
		"db.labels", "db.links", "db.query", "db.search"
	];

	private const int DefaultPage = 100;
	private const int MaxPage = 2000;

	public JsonNode? Call(string name, JsonObject payload) {
		var file = Str(payload, "file");

		switch (name) {
			case "db.info":
				return Info(file);

			case "db.list":
				return new JsonObject { ["folder"] = Folder, ["files"] = FilesJson() };

			case "db.new":
				return Info(Create(file, Str(payload, "name"), Flag(payload, "sample"), Flag(payload, "overwrite")));

			case "db.load":
				return Load(file, payload);

			case "db.saveas":
				return Info(SaveAs(file, Need(payload, "to"), Flag(payload, "overwrite")));

			case "db.save":
				Flush(file);
				return Info(file);

			case "db.table.create":
				return Changed(file, db => DbEngine.CreateTable(db, Need(payload, "name"), Columns(payload["columns"]), Str(payload, "display")));

			case "db.table.drop":
				return Changed(file, db => DbEngine.DropTable(db, Need(payload, "name"), Flag(payload, "force")));

			case "db.table.rename":
				return Changed(file, db => DbEngine.RenameTable(db, Need(payload, "name"), Need(payload, "to")));

			case "db.table.display":
				return Changed(file, db => DbEngine.SetDisplay(db, Need(payload, "name"), Str(payload, "column")));

			case "db.column.add":
				return Changed(file, db => DbEngine.AddColumn(db, Need(payload, "table"), ColumnOf(payload["column"]), DbValue.FromJson(payload["fill"], "The fill value")));

			case "db.column.alter":
				return Changed(file, db => DbEngine.AlterColumn(db, Need(payload, "table"), Need(payload, "name"), new ColumnChange {
					Name = Str(payload, "to"),
					Type = Str(payload, "type") is { Length: > 0 } type ? DbValue.ParseType(type) : null,
					Required = Bool(payload, "required"),
					Unique = Bool(payload, "unique"),
					ChangeReferences = payload.ContainsKey("references"),
					References = Str(payload, "references")
				}));

			case "db.column.drop":
				return Changed(file, db => DbEngine.DropColumn(db, Need(payload, "table"), Need(payload, "name")));

			case "db.rows":
				return Rows(file, payload);

			case "db.row.add":
				return Write(file, db => {
					var table = db.RequireTable(Need(payload, "table"));
					return RowResult(db, table, DbEngine.AddRow(db, table.Name, Values(payload["values"])));
				});

			case "db.row.update":
				return Write(file, db => {
					var table = db.RequireTable(Need(payload, "table"));
					return RowResult(db, table, DbEngine.UpdateRow(db, table.Name, Id(payload), Values(payload["values"])));
				});

			case "db.row.delete":
				return Write(file, db => {
					var ids = (payload["ids"] as JsonArray ?? []).Select(node => (long?)node).OfType<long>().ToList();
					var mode = (Str(payload, "onReferenced") ?? "restrict").ToLowerInvariant() switch {
						"restrict" => OnReferenced.Restrict,
						"clear" => OnReferenced.Clear,
						"cascade" => OnReferenced.Cascade,
						var other => throw new DatabaseException($"onReferenced is restrict, clear or cascade, not '{other}'.")
					};

					var (deleted, cleared) = DbEngine.DeleteRows(db, Need(payload, "table"), ids, mode);
					return (JsonNode)new JsonObject { ["deleted"] = deleted, ["cleared"] = cleared };
				});

			case "db.key.add":
				return Changed(file, db => DbKeys.AddKeyLink(db, Need(payload, "table"), Need(payload, "field"), Need(payload, "target"), Need(payload, "targetField")));

			case "db.key.remove":
				return Changed(file, db => DbKeys.RemoveKeyLink(db, Need(payload, "table"), Need(payload, "field"), Need(payload, "target"), Need(payload, "targetField")));

			case "db.attach.add":
				return Changed(file, db => DbKeys.Attach(db, Need(payload, "table"), Id(payload), Need(payload, "field"), Need(payload, "other"), Need(payload, "otherField")));

			case "db.attach.remove":
				return Changed(file, db => DbKeys.Detach(db, Need(payload, "table"), Id(payload), Need(payload, "field"), Need(payload, "other"), Need(payload, "otherField")));

			case "db.matches":
				return Matches(file, payload);

			case "db.labels":
				return Labels(file, payload);

			case "db.links":
				return Links(file, payload);

			case "db.query":
				return Query(file, payload);

			case "db.search":
				return Search(file, payload);
		}

		throw new DatabaseException($"There's no database call named '{name}'.");
	}

	// --- reading the payload -----------------------------------------------------------------

	private static string? Str(JsonObject payload, string key) {
		return payload[key] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
	}

	private static string Need(JsonObject payload, string key) {
		return Str(payload, key) is { Length: > 0 } text ? text : throw new DatabaseException($"This call needs \"{key}\".");
	}

	private static bool Flag(JsonObject payload, string key) => Bool(payload, key) == true;

	private static bool? Bool(JsonObject payload, string key) {
		return payload[key] is JsonValue value && value.TryGetValue<bool>(out var flag) ? flag : null;
	}

	private static long? Whole(JsonObject payload, string key) {
		return payload[key] is JsonValue value && value.TryGetValue<long>(out var number) ? number : null;
	}

	private static long Id(JsonObject payload) => Whole(payload, "id") ?? throw new DatabaseException("This call needs \"id\".");

	private static DbColumn ColumnOf(JsonNode? node) {
		var column = node as JsonObject ?? throw new DatabaseException("A column is {name, type, required?, unique?, references?}.");

		return new DbColumn {
			Name = Str(column, "name") ?? "",
			Type = DbValue.ParseType(Str(column, "type") ?? "text"),
			Required = Flag(column, "required"),
			Unique = Flag(column, "unique"),
			References = Str(column, "references") is { Length: > 0 } target ? target : null
		};
	}

	private static List<DbColumn> Columns(JsonNode? node) {
		return [.. (node as JsonArray ?? []).Select(ColumnOf)];
	}

	private static Dictionary<string, object?> Values(JsonNode? node) {
		var values = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);

		foreach (var (key, value) in node as JsonObject ?? throw new DatabaseException("This call needs \"values\": {column: value, ...}.")) {
			values[key] = DbValue.FromJson(value, key);
		}

		return values;
	}

	// --- the answers ----------------------------------------------------------------------------

	private JsonNode Load(string? file, JsonObject payload) {
		var tables = payload["tables"] as JsonArray ?? throw new DatabaseException("This call needs \"tables\": [{name, columns, rows}, ...].");
		var title = Str(payload, "name");
		var kind = Str(payload, "kind");
		var fileName = Path.GetFileNameWithoutExtension(Resolve(file));
		var (path, changed) = Replace(file, () => BuildLoaded(fileName, title, kind, tables));
		var info = Info(path);
		info["changed"] = changed;
		return info;
	}

	// The database a db.load describes. Two passes over the tables so they may point at each other (a column
	// that references a table is made once every table is there); the rows go in the order given.
	private static DbDatabase BuildLoaded(string fileName, string? title, string? kind, JsonArray tables) {
		var db = new DbDatabase {
			Name = string.IsNullOrWhiteSpace(title) ? fileName : title.Trim(),
			Kind = string.IsNullOrWhiteSpace(kind) ? null : kind.Trim()
		};

		var pointers = new List<(string Table, string Column, string Target)>();

		foreach (var node in tables) {
			var given = node as JsonObject ?? throw new DatabaseException("A table is {name, group?, columns, rows}.");
			var name = Need(given, "name");
			var columns = Columns(given["columns"]);

			foreach (var column in columns.Where(column => column.References is not null)) {
				pointers.Add((name, column.Name, column.References!));
				column.References = null;
			}

			var table = DbEngine.CreateTable(db, name, columns, null);
			table.Group = Str(given, "group") is { Length: > 0 } group ? group : null;
		}

		foreach (var (tableName, columnName, target) in pointers) {
			var column = db.RequireTable(tableName).RequireColumn(columnName);
			column.References = (db.Table(target) ?? throw new DatabaseException($"A column points at the table '{target}', which isn't in the call.")).Name;
			column.Type = ColumnType.Integer;
		}

		foreach (var node in tables) {
			var given = (JsonObject)node!;
			var table = db.RequireTable(Need(given, "name"));

			if (Str(given, "display") is { Length: > 0 } display) {
				table.Display = table.RequireColumn(display).Name;
			}

			foreach (var row in given["rows"] as JsonArray ?? []) {
				DbEngine.AddRow(db, table.Name, Values(row));
			}
		}

		return db;
	}

	private JsonNode Changed(string? file, Action<DbDatabase> change) {
		Write<object?>(file, db => {
			change(db);
			return null;
		});

		return new JsonObject { ["ok"] = true };
	}

	private JsonArray FilesJson() {
		return [.. Files().Select(info => (JsonNode)new JsonObject {
			["name"] = info.Name,
			["path"] = info.Path,
			["bytes"] = info.Bytes,
			["modified"] = info.Modified.ToString("o")
		})];
	}

	private JsonObject Info(string? file) {
		var path = Resolve(file);
		var exists = File.Exists(path);

		var result = new JsonObject {
			["file"] = path,
			["folder"] = Folder,
			["exists"] = exists,
			["files"] = FilesJson(),
			["tables"] = new JsonArray(),
			["relations"] = new JsonArray()
		};

		if (!exists) {
			return result;
		}

		Read(path, db => {
			result["name"] = db.Name;
			result["kind"] = db.Kind;
			result["created"] = db.Created.ToString("o");
			result["modified"] = db.Modified.ToString("o");
			result["bytes"] = new FileInfo(path).Length;
			result["backup"] = File.Exists(path + ".bak");

			var tables = new JsonArray();

			foreach (var table in db.Tables) {
				var columns = new JsonArray();

				foreach (var column in table.Columns) {
					columns.Add(new JsonObject {
						["name"] = column.Name,
						["type"] = DbValue.TypeName(column.Type),
						["required"] = column.Required,
						["unique"] = column.Unique,
						["references"] = column.References
					});
				}

				var label = table.Display is { Length: > 0 } shown && table.Column(shown) is not null
					? table.Display
					: table.Columns.FirstOrDefault(column => column.Type == ColumnType.Text && column.References is null)?.Name;

				var rules = new JsonArray(DbKeys.RulesFor(db, table.Name).Select(rule => (JsonNode)DbKeys.RuleJson(rule)).ToArray());

				tables.Add(new JsonObject {
					["name"] = table.Name,
					["group"] = table.Group,
					["rows"] = table.Rows.Count,
					["display"] = table.Display,
					["label"] = label,
					["columns"] = columns,
					["rules"] = rules
				});
			}

			var relations = new JsonArray();

			foreach (var relation in DbEngine.Relations(db)) {
				relations.Add(new JsonObject {
					["from"] = relation.From,
					["column"] = relation.Column,
					["to"] = relation.To,
					["links"] = relation.Links,
					["dangling"] = relation.Dangling
				});
			}

			result["tables"] = tables;
			result["relations"] = relations;
			result["keys"] = new JsonArray(db.KeyLinks.Select(link => (JsonNode)DbKeys.LinkJson(link)).ToArray());
			return 0;
		});

		return result;
	}

	private static JsonObject RowJson(DbTable table, DbRow row) {
		var values = new JsonObject();

		foreach (var column in table.Columns) {
			if (row.Get(column.Name) is { } value) {
				values[column.Name] = DbValue.ToJson(value);
			}
		}

		return new JsonObject { ["id"] = row.Id, ["values"] = values };
	}

	// The names of the rows that reference columns point at: {column: {id: name}}.
	private static JsonObject LabelsOf(DbDatabase db, DbTable table, IReadOnlyCollection<DbRow> rows) {
		var labels = new JsonObject();

		foreach (var column in table.Columns.Where(column => column.References is not null)) {
			if (db.Table(column.References!) is not { } target) {
				continue;
			}

			var names = new JsonObject();

			foreach (var id in rows.Select(row => row.Get(column.Name)).OfType<long>().Distinct()) {
				if (target.Find(id) is { } found) {
					names[id.ToString(System.Globalization.CultureInfo.InvariantCulture)] = target.Label(found);
				}
			}

			labels[column.Name] = names;
		}

		return labels;
	}

	private static JsonNode RowResult(DbDatabase db, DbTable table, DbRow row) {
		var result = RowJson(table, row);
		result["labels"] = LabelsOf(db, table, [row]);
		return result;
	}

	private static bool Contains(DbDatabase db, DbTable table, DbRow row, string text) {
		if (DbValue.Format(row.Id).Contains(text, StringComparison.OrdinalIgnoreCase)) {
			return true;
		}

		foreach (var column in table.Columns) {
			var value = row.Get(column.Name);

			if (value is null) {
				continue;
			}

			if (DbValue.Format(value).Contains(text, StringComparison.OrdinalIgnoreCase)) {
				return true;
			}

			if (column.References is not null && value is long id && db.Table(column.References) is { } target
				&& target.Find(id) is { } linked && target.Label(linked).Contains(text, StringComparison.OrdinalIgnoreCase)) {
				return true;
			}
		}

		return false;
	}

	private JsonNode Rows(string? file, JsonObject payload) {
		return Read(file, db => {
			var table = db.RequireTable(Need(payload, "table"));
			var filter = Str(payload, "filter")?.Trim();
			IEnumerable<DbRow> rows = table.Rows;

			if (!string.IsNullOrEmpty(filter)) {
				rows = rows.Where(row => Contains(db, table, row, filter));
			}

			var matching = rows.ToList();

			if (Str(payload, "sort") is { Length: > 0 } sort) {
				var column = sort.Equals("id", StringComparison.OrdinalIgnoreCase) ? null : table.RequireColumn(sort);
				var descending = Flag(payload, "desc");
				var keyed = matching.Select(row => (Row: row, Key: row.Get(column?.Name ?? "id"))).ToList();

				keyed.Sort((a, b) => {
					var compared = DbValue.Compare(a.Key, b.Key);

					if (compared != 0) {
						return descending ? -compared : compared;
					}

					return a.Row.Id.CompareTo(b.Row.Id);
				});

				matching = [.. keyed.Select(pair => pair.Row)];
			}

			var offset = (int)Math.Max(0, Whole(payload, "offset") ?? 0);
			var limit = (int)Math.Clamp(Whole(payload, "limit") ?? DefaultPage, 1, MaxPage);

			// "focus": a row id - the page that has it (when the filter and sort keep it).
			if (Whole(payload, "focus") is { } focus && matching.FindIndex(row => row.Id == focus) is var at and >= 0) {
				offset = at / limit * limit;
			}

			var page = matching.Skip(offset).Take(limit).ToList();

			return (JsonNode)new JsonObject {
				["table"] = table.Name,
				["total"] = matching.Count,
				["offset"] = offset,
				["rows"] = new JsonArray(page.Select(row => (JsonNode)RowJson(table, row)).ToArray()),
				["labels"] = LabelsOf(db, table, page),
				["attached"] = AttachedJson(db, table, page)
			};
		});
	}

	// {rowId: [{field, other, otherField, count}]}: the tables under the rows of a page, and how many rows each has.
	private static JsonObject AttachedJson(DbDatabase db, DbTable table, IEnumerable<DbRow> page) {
		var result = new JsonObject();

		if (db.Attachments.Count == 0) {
			return result;
		}

		var rules = DbKeys.RulesFor(db, table.Name);

		foreach (var row in page) {
			var list = new JsonArray();

			foreach (var attachment in DbKeys.AttachmentsOf(db, table.Name, row.Id)) {
				var rule = rules.FirstOrDefault(known => known.Field.Equals(attachment.Field, StringComparison.OrdinalIgnoreCase)
					&& known.Other.Equals(attachment.Other, StringComparison.OrdinalIgnoreCase)
					&& known.OtherField.Equals(attachment.OtherField, StringComparison.OrdinalIgnoreCase));

				if (rule is not null) {
					list.Add(new JsonObject {
						["field"] = rule.Field,
						["other"] = rule.Other,
						["otherField"] = rule.OtherField,
						["kind"] = rule.Kind,
						["count"] = DbKeys.Matches(db, table, row, rule).Count
					});
				}
			}

			if (list.Count > 0) {
				result[row.Id.ToString(System.Globalization.CultureInfo.InvariantCulture)] = list;
			}
		}

		return result;
	}

	// The rows of another table that match one row (db.matches): what sits under that row once the table is attached.
	private JsonNode Matches(string? file, JsonObject payload) {
		return Read(file, db => {
			var table = db.RequireTable(Need(payload, "table"));
			var row = table.Find(Id(payload)) ?? throw new DatabaseException($"Table '{table.Name}' has no row {Id(payload)}.");
			var rule = DbKeys.RequireRule(db, table.Name, Need(payload, "field"), Need(payload, "other"), Need(payload, "otherField"));
			var other = db.RequireTable(rule.Other);
			var found = DbKeys.Matches(db, table, row, rule);
			var limit = (int)Math.Clamp(Whole(payload, "limit") ?? 200, 1, MaxPage);
			var page = found.Take(limit).ToList();
			var value = row.Get(rule.Field);

			return (JsonNode)new JsonObject {
				["table"] = other.Name,
				["field"] = rule.Field,
				["otherField"] = rule.OtherField,
				["total"] = found.Count,
				["value"] = DbValue.ToJson(value),
				// A row made under this one gets the value in the other field; a row's id can't be given, so none then.
				["canAdd"] = value is not null && !rule.OtherField.Equals("id", StringComparison.OrdinalIgnoreCase),
				["rows"] = new JsonArray(page.Select(match => (JsonNode)RowJson(other, match)).ToArray()),
				["labels"] = LabelsOf(db, other, page)
			};
		});
	}

	private JsonNode Labels(string? file, JsonObject payload) {
		return Read(file, db => {
			var table = db.RequireTable(Need(payload, "table"));
			var limit = (int)Math.Clamp(Whole(payload, "limit") ?? 200, 1, MaxPage);
			var filter = Str(payload, "filter")?.Trim();
			IEnumerable<DbRow> rows;

			if (payload["ids"] is JsonArray ids) {
				rows = ids.Select(node => (long?)node).OfType<long>().Select(table.Find).OfType<DbRow>();
			}
			else {
				rows = table.Rows;
			}

			var matching = string.IsNullOrEmpty(filter)
				? rows.ToList()
				: rows.Where(row => table.Label(row).Contains(filter, StringComparison.OrdinalIgnoreCase) || row.Id.ToString().Equals(filter)).ToList();

			return (JsonNode)new JsonObject {
				["total"] = matching.Count,
				["items"] = new JsonArray(matching.Take(limit).Select(row => (JsonNode)new JsonObject { ["id"] = row.Id, ["label"] = table.Label(row) }).ToArray())
			};
		});
	}

	private JsonNode Links(string? file, JsonObject payload) {
		return Read(file, db => {
			var (outgoing, incoming) = DbEngine.Links(db, Need(payload, "table"), Id(payload));

			return (JsonNode)new JsonObject {
				["out"] = new JsonArray(outgoing.Select(link => (JsonNode)new JsonObject {
					["column"] = link.Column,
					["table"] = link.Table,
					["id"] = link.Id,
					["label"] = link.Label,
					["missing"] = link.Missing
				}).ToArray()),
				["in"] = new JsonArray(incoming.Select(link => (JsonNode)new JsonObject {
					["table"] = link.Table,
					["column"] = link.Column,
					["count"] = link.Count,
					["rows"] = new JsonArray(link.Rows.Select(row => (JsonNode)new JsonObject { ["id"] = row.Id, ["label"] = row.Label }).ToArray())
				}).ToArray())
			};
		});
	}

	private JsonNode Query(string? file, JsonObject payload) {
		var sql = Need(payload, "sql");
		var limit = (int)Math.Clamp(Whole(payload, "limit") ?? 5000, 1, 50000);
		var stopwatch = Stopwatch.StartNew();
		var outcome = DbSql.IsWrite(sql) ? Write(file, db => DbSql.Run(db, sql, limit)) : Read(file, db => DbSql.Run(db, sql, limit));

		var rows = new JsonArray();

		foreach (var row in outcome.Rows) {
			rows.Add(new JsonArray(row.Select(DbValue.ToJson).ToArray()));
		}

		return new JsonObject {
			["kind"] = outcome.Kind,
			["columns"] = new JsonArray(outcome.Columns.Select(column => (JsonNode)column).ToArray()),
			["rows"] = rows,
			["sources"] = outcome.Sources is null
				? null
				: new JsonArray(outcome.Sources.Select(source => (JsonNode)new JsonObject { ["table"] = source.Table, ["id"] = source.Id }).ToArray()),
			["affected"] = outcome.Affected,
			["message"] = outcome.Message,
			["truncated"] = outcome.Truncated,
			["changed"] = outcome.Changed,
			["ms"] = stopwatch.ElapsedMilliseconds
		};
	}

	private JsonNode Search(string? file, JsonObject payload) {
		var query = Need(payload, "q");
		var tables = (payload["tables"] as JsonArray ?? []).Select(node => (string?)node).OfType<string>().ToList();
		var limit = (int)Math.Clamp(Whole(payload, "limit") ?? 100, 1, 1000);

		return Read(file, db => {
			var found = DbSearch.Run(db, query, tables, limit);
			var hits = new JsonArray();

			foreach (var hit in found.Hits) {
				var table = db.RequireTable(hit.Table);
				var row = RowJson(table, hit.Row);

				hits.Add(new JsonObject {
					["table"] = hit.Table,
					["id"] = hit.Id,
					["score"] = hit.Score,
					["label"] = hit.Label,
					["matched"] = new JsonArray(hit.Matched.Select(name => (JsonNode)name).ToArray()),
					["values"] = row["values"]!.DeepClone(),
					["labels"] = LabelsOf(db, table, [hit.Row])
				});
			}

			return (JsonNode)new JsonObject {
				["total"] = found.Total,
				["ms"] = found.Milliseconds,
				["hits"] = hits,
				["facets"] = new JsonArray(found.Facets.Select(facet => (JsonNode)new JsonObject { ["table"] = facet.Table, ["count"] = facet.Count }).ToArray()),
				["warnings"] = new JsonArray(found.Warnings.Select(warning => (JsonNode)warning).ToArray())
			};
		});
	}
}
