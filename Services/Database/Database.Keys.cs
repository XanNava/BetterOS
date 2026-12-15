using System.Text.Json.Nodes;

namespace Alexander.Services.Database;

// Key links and attachments: matching rows of one table with rows of another by the values of two
// fields, and showing the matching rows of a table under one row of another.
//
// A key link says two fields belong together: Customers.email and Orders.contact, say. Where a row's
// value in one is equal to a row's value in the other, the two rows match (either way round). Either
// field can be "id", a row's own id. A reference column is such a link already (Orders.customer_id and
// Customers.id), so it needs none; key links are for every other pair of fields.
//
// An attachment puts one table under one row: row 3 of Customers has Orders attached through
// (id, Orders, customer_id), and shows the rows of Orders that match it. Only that row has it.

public sealed class DbKeyLink {
	public string Table { get; set; } = "";
	public string Field { get; set; } = "";
	public string Target { get; set; } = "";
	public string TargetField { get; set; } = "";
}

public sealed class DbAttachment {
	public string Table { get; set; } = "";
	public long RowId { get; set; }
	public string Field { get; set; } = "";
	public string Other { get; set; } = "";
	public string OtherField { get; set; } = "";
}

// One way a table's rows match another table's: this table's Field equals Other's OtherField.
// Kind is "reference" (a reference column) or "key" (a key link).
public sealed record MatchRule(string Field, string Other, string OtherField, string Kind);

public static class DbKeys {
	public const string Reference = "reference";
	public const string Key = "key";

	private static bool Same(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

	private static bool Same(MatchRule rule, string field, string other, string otherField) {
		return Same(rule.Field, field) && Same(rule.Other, other) && Same(rule.OtherField, otherField);
	}

	// The spelling a table gives a field ("id" or a column), or null when it has none.
	public static string? FieldOf(DbTable table, string? field) {
		if (string.IsNullOrWhiteSpace(field)) {
			return null;
		}

		return field.Trim().Equals("id", StringComparison.OrdinalIgnoreCase) ? "id" : table.Column(field.Trim())?.Name;
	}

	private static string RequireField(DbTable table, string? field) {
		return FieldOf(table, field) ?? throw new DatabaseException(
			$"Table '{table.Name}' has no field '{field}'. Its fields: id, {string.Join(", ", table.Columns.Select(column => column.Name))}.");
	}

	// Every way the rows of this table can match another table's: references out and in, then key links.
	public static List<MatchRule> RulesFor(DbDatabase db, string tableName) {
		var table = db.RequireTable(tableName);
		var rules = new List<MatchRule>();

		void Add(MatchRule rule) {
			if (!rules.Any(known => Same(known, rule.Field, rule.Other, rule.OtherField))) {
				rules.Add(rule);
			}
		}

		foreach (var column in table.Columns.Where(column => column.References is not null)) {
			Add(new MatchRule(column.Name, column.References!, "id", Reference));
		}

		foreach (var (other, column) in db.ReferencesTo(table.Name)) {
			Add(new MatchRule("id", other.Name, column.Name, Reference));
		}

		foreach (var link in db.KeyLinks) {
			if (Same(link.Table, table.Name)) {
				Add(new MatchRule(link.Field, link.Target, link.TargetField, Key));
			}

			if (Same(link.Target, table.Name)) {
				Add(new MatchRule(link.TargetField, link.Table, link.Field, Key));
			}
		}

		return rules;
	}

	public static MatchRule RequireRule(DbDatabase db, string tableName, string field, string other, string otherField) {
		var table = db.RequireTable(tableName);

		return RulesFor(db, table.Name).FirstOrDefault(rule => Same(rule, field, other, otherField))
			?? throw new DatabaseException($"{table.Name}.{field} isn't matched with {other}.{otherField}: match those two fields first (right-click a field).");
	}

	// --- key links ---------------------------------------------------------------------------------

	public static DbKeyLink AddKeyLink(DbDatabase db, string tableName, string field, string targetName, string targetField) {
		var table = db.RequireTable(tableName);
		var target = db.RequireTable(targetName);
		var from = RequireField(table, field);
		var to = RequireField(target, targetField);

		if (Same(table.Name, target.Name) && Same(from, to) && from == "id") {
			throw new DatabaseException("A row's id can't be matched with itself.");
		}

		if (RulesFor(db, table.Name).FirstOrDefault(rule => Same(rule, from, target.Name, to)) is { } known) {
			throw new DatabaseException($"{table.Name}.{from} and {target.Name}.{to} are matched already{(known.Kind == Reference ? " (by a reference)" : "")}.");
		}

		var link = new DbKeyLink { Table = table.Name, Field = from, Target = target.Name, TargetField = to };
		db.KeyLinks.Add(link);
		return link;
	}

	public static void RemoveKeyLink(DbDatabase db, string tableName, string field, string targetName, string targetField) {
		var table = db.RequireTable(tableName);
		var target = db.RequireTable(targetName);

		var link = db.KeyLinks.FirstOrDefault(known =>
			(Same(known.Table, table.Name) && Same(known.Field, field) && Same(known.Target, target.Name) && Same(known.TargetField, targetField))
			|| (Same(known.Target, table.Name) && Same(known.TargetField, field) && Same(known.Table, target.Name) && Same(known.Field, targetField)));

		if (link is null) {
			throw new DatabaseException($"{table.Name}.{field} isn't matched with {target.Name}.{targetField} by a key link (a reference is changed with Columns…).");
		}

		db.KeyLinks.Remove(link);
	}

	// --- matching ----------------------------------------------------------------------------------

	// The rows of the rule's other table whose field holds what this row's field does.
	public static List<DbRow> Matches(DbDatabase db, DbTable table, DbRow row, MatchRule rule) {
		var value = row.Get(rule.Field);

		if (value is null || db.Table(rule.Other) is not { } other) {
			return [];
		}

		return [.. other.Rows.Where(candidate => !ReferenceEquals(candidate, row) && candidate.Get(rule.OtherField) is { } found && DbValue.Compare(value, found) == 0)];
	}

	// --- attachments -------------------------------------------------------------------------------

	public static List<DbAttachment> AttachmentsOf(DbDatabase db, string tableName, long rowId) {
		return [.. db.Attachments.Where(attachment => Same(attachment.Table, tableName) && attachment.RowId == rowId)];
	}

	public static void Attach(DbDatabase db, string tableName, long rowId, string field, string other, string otherField) {
		var table = db.RequireTable(tableName);

		if (table.Find(rowId) is null) {
			throw new DatabaseException($"Table '{table.Name}' has no row {rowId}.");
		}

		var rule = RequireRule(db, table.Name, field, other, otherField);

		if (AttachmentsOf(db, table.Name, rowId).Any(attachment => Same(rule, attachment.Field, attachment.Other, attachment.OtherField))) {
			return;
		}

		db.Attachments.Add(new DbAttachment { Table = table.Name, RowId = rowId, Field = rule.Field, Other = rule.Other, OtherField = rule.OtherField });
	}

	public static void Detach(DbDatabase db, string tableName, long rowId, string field, string other, string otherField) {
		db.Attachments.RemoveAll(attachment => Same(attachment.Table, tableName) && attachment.RowId == rowId
			&& Same(attachment.Field, field) && Same(attachment.Other, other) && Same(attachment.OtherField, otherField));
	}

	// --- keeping them whole ------------------------------------------------------------------------

	// After any change: key links and attachments whose tables, fields or rows are gone go too.
	public static void Prune(DbDatabase db) {
		if (db.KeyLinks.Count == 0 && db.Attachments.Count == 0) {
			return;
		}

		bool Has(string table, string field) => db.Table(table) is { } found && FieldOf(found, field) is not null;

		db.KeyLinks.RemoveAll(link => !Has(link.Table, link.Field) || !Has(link.Target, link.TargetField));

		var rules = new Dictionary<string, List<MatchRule>>(StringComparer.OrdinalIgnoreCase);

		db.Attachments.RemoveAll(attachment => {
			if (db.Table(attachment.Table) is not { } table || table.Find(attachment.RowId) is null) {
				return true;
			}

			if (!rules.TryGetValue(table.Name, out var known)) {
				rules[table.Name] = known = RulesFor(db, table.Name);
			}

			return !known.Any(rule => Same(rule, attachment.Field, attachment.Other, attachment.OtherField));
		});
	}

	public static void TableRenamed(DbDatabase db, string name, string to) {
		foreach (var link in db.KeyLinks) {
			if (Same(link.Table, name)) {
				link.Table = to;
			}

			if (Same(link.Target, name)) {
				link.Target = to;
			}
		}

		foreach (var attachment in db.Attachments) {
			if (Same(attachment.Table, name)) {
				attachment.Table = to;
			}

			if (Same(attachment.Other, name)) {
				attachment.Other = to;
			}
		}
	}

	public static void ColumnRenamed(DbDatabase db, string table, string name, string to) {
		foreach (var link in db.KeyLinks) {
			if (Same(link.Table, table) && Same(link.Field, name)) {
				link.Field = to;
			}

			if (Same(link.Target, table) && Same(link.TargetField, name)) {
				link.TargetField = to;
			}
		}

		foreach (var attachment in db.Attachments) {
			if (Same(attachment.Table, table) && Same(attachment.Field, name)) {
				attachment.Field = to;
			}

			if (Same(attachment.Other, table) && Same(attachment.OtherField, name)) {
				attachment.OtherField = to;
			}
		}
	}

	// --- the file ----------------------------------------------------------------------------------

	public static JsonObject LinkJson(DbKeyLink link) {
		return new JsonObject { ["table"] = link.Table, ["field"] = link.Field, ["target"] = link.Target, ["targetField"] = link.TargetField };
	}

	public static JsonObject RuleJson(MatchRule rule) {
		return new JsonObject { ["field"] = rule.Field, ["other"] = rule.Other, ["otherField"] = rule.OtherField, ["kind"] = rule.Kind };
	}

	// What the file says, read back: names given their real spelling, entries that point nowhere left out.
	public static void Restore(DbDatabase db, JsonObject root) {
		foreach (var node in root["keyLinks"] as JsonArray ?? []) {
			if (node is JsonObject link
				&& db.Table((string?)link["table"] ?? "") is { } from && db.Table((string?)link["target"] ?? "") is { } to
				&& FieldOf(from, (string?)link["field"]) is { } fromField && FieldOf(to, (string?)link["targetField"]) is { } toField) {
				db.KeyLinks.Add(new DbKeyLink { Table = from.Name, Field = fromField, Target = to.Name, TargetField = toField });
			}
		}

		foreach (var node in root["attachments"] as JsonArray ?? []) {
			if (node is JsonObject attachment
				&& db.Table((string?)attachment["table"] ?? "") is { } table && db.Table((string?)attachment["other"] ?? "") is { } other
				&& attachment["id"] is JsonValue idValue && idValue.TryGetValue<long>(out var id)
				&& FieldOf(table, (string?)attachment["field"]) is { } field && FieldOf(other, (string?)attachment["otherField"]) is { } otherField) {
				db.Attachments.Add(new DbAttachment { Table = table.Name, RowId = id, Field = field, Other = other.Name, OtherField = otherField });
			}
		}

		Prune(db);
	}
}
