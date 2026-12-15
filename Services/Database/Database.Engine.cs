namespace Alexander.Services.Database;

// What happens to rows that still point at a row being deleted.
public enum OnReferenced {
	// Refuse the delete.
	Restrict,

	// Empty the pointing columns.
	Clear,

	// Delete the pointing rows too (and whatever points at them).
	Cascade
}

// A change to one column. Null leaves a setting alone; References is applied
// only when ChangeReferences is set ("" or null then means no reference).
public sealed class ColumnChange {
	public string? Name { get; init; }
	public ColumnType? Type { get; init; }
	public bool? Required { get; init; }
	public bool? Unique { get; init; }
	public bool ChangeReferences { get; init; }
	public string? References { get; init; }
}

// One column pointing at another table: how many rows use it, how many point nowhere.
public sealed record Relation(string From, string Column, string To, int Links, int Dangling);

public sealed record LinkOut(string Column, string Table, long Id, string Label, bool Missing);

public sealed record LinkIn(string Table, string Column, int Count, IReadOnlyList<(long Id, string Label)> Rows);

// Changing a database's tables, columns and rows. Every change checks itself
// first and throws DatabaseException with a message to show; a failed row
// change leaves the row as it was. (Whoever calls these saves the file only
// when nothing was thrown - see DatabaseService.)
public static class DbEngine {
	// --- tables ---------------------------------------------------------------

	public static DbTable CreateTable(DbDatabase db, string name, IEnumerable<DbColumn> columns, string? display = null) {
		DbValue.RequireName(name, "table");

		if (db.Table(name) is not null) {
			throw new DatabaseException($"There's already a table named '{db.Table(name)!.Name}'.");
		}

		var table = new DbTable { Name = name };

		foreach (var given in columns) {
			var column = given.Clone();
			CheckNewColumn(db, table, column);
			table.Columns.Add(column);
		}

		if (display is { Length: > 0 }) {
			table.Display = table.RequireColumn(display).Name;
		}

		db.Tables.Add(table);
		return table;
	}

	public static void DropTable(DbDatabase db, string name, bool force) {
		var table = db.RequireTable(name);
		var users = db.ReferencesTo(table.Name).Where(user => user.Table != table).ToList();

		if (users.Count > 0 && !force) {
			throw new DatabaseException(
				$"Table '{table.Name}' is still referenced by {string.Join(", ", users.Select(user => $"{user.Table.Name}.{user.Column.Name}"))}. Remove those references first, or drop it with force.");
		}

		foreach (var (_, column) in users) {
			column.References = null;
		}

		db.Tables.Remove(table);
	}

	public static void RenameTable(DbDatabase db, string name, string to) {
		var table = db.RequireTable(name);
		DbValue.RequireName(to, "table");

		if (db.Table(to) is { } other && other != table) {
			throw new DatabaseException($"There's already a table named '{other.Name}'.");
		}

		foreach (var (_, column) in db.ReferencesTo(table.Name).ToList()) {
			column.References = to;
		}

		DbKeys.TableRenamed(db, table.Name, to);
		table.Name = to;
	}

	// The column that names a row; null for the default (the first Text column).
	public static void SetDisplay(DbDatabase db, string tableName, string? column) {
		var table = db.RequireTable(tableName);
		table.Display = string.IsNullOrWhiteSpace(column) ? null : table.RequireColumn(column).Name;
	}

	// --- columns --------------------------------------------------------------

	public static void AddColumn(DbDatabase db, string tableName, DbColumn given, object? fill) {
		var table = db.RequireTable(tableName);
		var column = given.Clone();
		CheckNewColumn(db, table, column);

		var value = DbValue.Coerce(column.Type, fill, $"The value for '{column.Name}'");

		if (table.Rows.Count > 0) {
			if (column.Required && value is null) {
				throw new DatabaseException($"'{column.Name}' is required, and the {table.Rows.Count} rows already there would be empty: give a value to fill them with.");
			}

			if (column.Unique && value is not null && table.Rows.Count > 1) {
				throw new DatabaseException($"'{column.Name}' is unique, so the same value can't fill {table.Rows.Count} rows.");
			}

			if (column.References is { } target && value is long id && db.Table(target)?.Find(id) is null) {
				throw new DatabaseException($"There's no row {id} in '{target}'.");
			}
		}

		table.Columns.Add(column);

		if (value is not null) {
			foreach (var row in table.Rows) {
				row.Values[column.Name] = value;
			}
		}
	}

	public static void DropColumn(DbDatabase db, string tableName, string name) {
		var table = db.RequireTable(tableName);
		var column = table.RequireColumn(name);
		table.Columns.Remove(column);

		foreach (var row in table.Rows) {
			row.Values.Remove(column.Name);
		}

		if (string.Equals(table.Display, column.Name, StringComparison.OrdinalIgnoreCase)) {
			table.Display = null;
		}
	}

	public static void AlterColumn(DbDatabase db, string tableName, string name, ColumnChange change) {
		var table = db.RequireTable(tableName);
		var column = table.RequireColumn(name);

		var newName = change.Name is { Length: > 0 } ? change.Name : column.Name;

		if (!string.Equals(newName, column.Name, StringComparison.Ordinal)) {
			DbValue.RequireName(newName, "column");

			if (newName.Equals("id", StringComparison.OrdinalIgnoreCase)) {
				throw new DatabaseException("'id' is every row's own id: pick another column name.");
			}

			if (table.Column(newName) is { } other && other != column) {
				throw new DatabaseException($"Table '{table.Name}' already has a column '{other.Name}'.");
			}
		}

		var references = column.References;

		if (change.ChangeReferences) {
			references = string.IsNullOrWhiteSpace(change.References) ? null : db.RequireTable(change.References).Name;
		}

		var type = change.Type ?? column.Type;

		if (references is not null) {
			if (change.Type is { } asked && asked != ColumnType.Integer) {
				throw new DatabaseException("A column that references another table holds that table's row ids, so it has to be an integer.");
			}

			type = ColumnType.Integer;
		}

		var required = change.Required ?? column.Required;
		var unique = change.Unique ?? column.Unique;
		var target = references is null ? null : db.Table(references);

		// Work out every value first, so nothing changes if one of them doesn't fit.
		var converted = new List<(DbRow Row, object? Value)>(table.Rows.Count);
		var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

		foreach (var row in table.Rows) {
			var value = row.Values.GetValueOrDefault(column.Name);

			if (type != column.Type) {
				value = DbValue.Coerce(type, value, $"Row {row.Id}, '{column.Name}'");
			}

			if (required && value is null) {
				throw new DatabaseException($"Row {row.Id} has nothing in '{column.Name}', so it can't be required.");
			}

			if (target is not null && value is long pointed && target.Find(pointed) is null) {
				throw new DatabaseException($"Row {row.Id}: '{column.Name}' is {pointed}, and there's no row {pointed} in '{target.Name}'.");
			}

			if (unique && value is not null && !seen.Add(DbValue.Format(value))) {
				throw new DatabaseException($"'{column.Name}' can't be unique: {DbValue.Format(value)} is in more than one row.");
			}

			converted.Add((row, value));
		}

		var oldName = column.Name;

		foreach (var (row, value) in converted) {
			row.Values.Remove(oldName);

			if (value is not null) {
				row.Values[newName] = value;
			}
		}

		if (!string.Equals(oldName, newName, StringComparison.Ordinal)) {
			DbKeys.ColumnRenamed(db, table.Name, oldName, newName);
		}

		column.Name = newName;
		column.Type = type;
		column.Required = required;
		column.Unique = unique;
		column.References = references;

		if (string.Equals(table.Display, oldName, StringComparison.OrdinalIgnoreCase)) {
			table.Display = newName;
		}
	}

	// The checks for a column about to join a table: a name that fits, a
	// table that exists to point at. A reference column is an Integer.
	private static void CheckNewColumn(DbDatabase db, DbTable table, DbColumn column) {
		DbValue.RequireName(column.Name, "column");

		if (column.Name.Equals("id", StringComparison.OrdinalIgnoreCase)) {
			throw new DatabaseException("'id' is every row's own id: pick another column name.");
		}

		if (table.Column(column.Name) is { } twin) {
			throw new DatabaseException($"Table '{table.Name}' already has a column '{twin.Name}'.");
		}

		if (string.IsNullOrWhiteSpace(column.References)) {
			column.References = null;
			return;
		}

		// A table may point at itself (a manager, a parent).
		if (string.Equals(column.References, table.Name, StringComparison.OrdinalIgnoreCase)) {
			column.References = table.Name;
		}
		else {
			column.References = db.RequireTable(column.References).Name;
		}

		column.Type = ColumnType.Integer;
	}

	// --- rows -----------------------------------------------------------------

	public static DbRow AddRow(DbDatabase db, string tableName, IReadOnlyDictionary<string, object?> values) {
		var table = db.RequireTable(tableName);
		var row = new DbRow(table.NextId);

		foreach (var (key, raw) in values) {
			Set(table, row, key, raw);
		}

		Validate(db, table, row);
		table.NextId++;
		table.Add(row);
		return row;
	}

	public static DbRow UpdateRow(DbDatabase db, string tableName, long id, IReadOnlyDictionary<string, object?> values) {
		var table = db.RequireTable(tableName);
		var row = table.Find(id) ?? throw new DatabaseException($"Table '{table.Name}' has no row {id}.");
		var before = new Dictionary<string, object?>(row.Values, StringComparer.OrdinalIgnoreCase);

		try {
			foreach (var (key, raw) in values) {
				Set(table, row, key, raw);
			}

			Validate(db, table, row);
		}
		catch {
			row.Values.Clear();

			foreach (var (key, value) in before) {
				row.Values[key] = value;
			}

			throw;
		}

		return row;
	}

	private static void Set(DbTable table, DbRow row, string key, object? raw) {
		if (key.Equals("id", StringComparison.OrdinalIgnoreCase)) {
			throw new DatabaseException("A row's id is given by the table and can't be set: leave id out.");
		}

		var column = table.RequireColumn(key);
		var value = DbValue.Coerce(column.Type, raw, $"{table.Name}.{column.Name}");

		if (value is null) {
			row.Values.Remove(column.Name);
		}
		else {
			row.Values[column.Name] = value;
		}
	}

	// Required, unique and references, for one row (already holding its new values).
	private static void Validate(DbDatabase db, DbTable table, DbRow row) {
		foreach (var column in table.Columns) {
			var value = row.Get(column.Name);

			if (value is null) {
				if (column.Required) {
					throw new DatabaseException($"{table.Name}.{column.Name} is required.");
				}

				continue;
			}

			if (column.Unique && table.Rows.Any(other => other != row && DbValue.Compare(other.Get(column.Name), value) == 0)) {
				throw new DatabaseException($"{table.Name}.{column.Name} is unique, and another row already has {DbValue.Format(value)}.");
			}

			if (column.References is { } target && value is long pointed
				&& db.Table(target) is { } targetTable && targetTable.Find(pointed) is null) {
				throw new DatabaseException($"{table.Name}.{column.Name}: there's no row {pointed} in '{target}'.");
			}
		}
	}

	// Deletes rows, minding the rows that point at them (see OnReferenced).
	// Returns how many rows went and how many pointing values were emptied.
	public static (int Deleted, int Cleared) DeleteRows(DbDatabase db, string tableName, IEnumerable<long> ids, OnReferenced mode) {
		var table = db.RequireTable(tableName);
		var doomed = new Dictionary<DbTable, HashSet<long>>();

		void Collect(DbTable at, IEnumerable<long> rowIds) {
			if (!doomed.TryGetValue(at, out var set)) {
				doomed[at] = set = [];
			}

			var fresh = rowIds.Where(id => at.Find(id) is not null && set.Add(id)).ToHashSet();

			if (fresh.Count == 0 || mode != OnReferenced.Cascade) {
				return;
			}

			foreach (var (other, column) in db.ReferencesTo(at.Name)) {
				var pointing = other.Rows
					.Where(row => row.Get(column.Name) is long pointed && fresh.Contains(pointed))
					.Select(row => row.Id)
					.ToList();

				Collect(other, pointing);
			}
		}

		Collect(table, ids);

		if (doomed[table].Count == 0) {
			return (0, 0);
		}

		// What still points at a doomed row, and from a row that stays.
		var toClear = new List<(DbRow Row, DbColumn Column)>();

		foreach (var (at, rowIds) in doomed) {
			foreach (var (other, column) in db.ReferencesTo(at.Name)) {
				doomed.TryGetValue(other, out var going);

				foreach (var row in other.Rows) {
					if (row.Get(column.Name) is not long pointed || !rowIds.Contains(pointed) || going?.Contains(row.Id) == true) {
						continue;
					}

					if (mode == OnReferenced.Restrict) {
						var count = other.Rows.Count(r => r.Get(column.Name) is long p && rowIds.Contains(p) && going?.Contains(r.Id) != true);
						throw new DatabaseException(
							$"Can't delete {at.Name} '{at.Label(at.Find(pointed)!)}': {count} row(s) of {other.Name}.{column.Name} still point to it. Delete those first, clear them, or delete with cascade.");
					}

					if (column.Required) {
						throw new DatabaseException($"{other.Name}.{column.Name} is required, so row {row.Id} can't be left pointing at nothing: delete it too (cascade).");
					}

					toClear.Add((row, column));
				}
			}
		}

		foreach (var (row, column) in toClear) {
			row.Values.Remove(column.Name);
		}

		var deleted = 0;

		foreach (var (at, rowIds) in doomed) {
			deleted += rowIds.Count;
			at.RemoveWhere(row => rowIds.Contains(row.Id));
		}

		return (deleted, toClear.Count);
	}

	// --- how tables point at each other ----------------------------------------

	public static List<Relation> Relations(DbDatabase db) {
		var found = new List<Relation>();

		foreach (var table in db.Tables) {
			foreach (var column in table.Columns.Where(column => column.References is not null)) {
				var target = db.Table(column.References!);
				var links = 0;
				var dangling = 0;

				foreach (var row in table.Rows) {
					if (row.Get(column.Name) is long pointed) {
						links++;

						if (target?.Find(pointed) is null) {
							dangling++;
						}
					}
				}

				found.Add(new Relation(table.Name, column.Name, column.References!, links, dangling));
			}
		}

		return found;
	}

	// One row's connections: what it points at, and which rows point at it.
	public static (List<LinkOut> Out, List<LinkIn> In) Links(DbDatabase db, string tableName, long id, int sample = 25) {
		var table = db.RequireTable(tableName);
		var row = table.Find(id) ?? throw new DatabaseException($"Table '{table.Name}' has no row {id}.");

		var outgoing = new List<LinkOut>();

		foreach (var column in table.Columns.Where(column => column.References is not null)) {
			if (row.Get(column.Name) is long pointed) {
				var target = db.Table(column.References!);
				var found = target?.Find(pointed);
				outgoing.Add(new LinkOut(column.Name, column.References!, pointed, found is null ? $"#{pointed}" : target!.Label(found), found is null));
			}
		}

		var incoming = new List<LinkIn>();

		foreach (var (other, column) in db.ReferencesTo(table.Name)) {
			var pointing = other.Rows.Where(r => r.Get(column.Name) is long pointed && pointed == id).ToList();

			if (pointing.Count > 0) {
				incoming.Add(new LinkIn(other.Name, column.Name, pointing.Count, pointing.Take(sample).Select(r => (r.Id, other.Label(r))).ToList()));
			}
		}

		return (outgoing, incoming);
	}
}
