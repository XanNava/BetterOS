using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Alexander.Services.Database;

// A database that lives in one file (JSON, ".adb"): tables of rows, an id for
// every row, and references - a column that holds the ids of another table's
// rows. The parts:
//   Database.Model.cs   - the types (this file) and how a value is read / shown / compared
//   Database.Engine.cs  - changing tables, columns and rows, keeping references whole
//   Database.Store.cs   - the file, and DatabaseService: what the Core calls use
//   Database.Sql.cs     - SELECT / INSERT / UPDATE / DELETE / CREATE TABLE / DROP TABLE
//   Database.Search.cs  - text search over every table, scored (Elasticsearch-style)
//   Database.Keys.cs    - key links (two fields that match) and attachments (a table shown under one row)

public enum ColumnType {
	Text,
	Integer,
	Number,
	Boolean,
	Date
}

// Anything wrong with what was asked (a bad name, a value that doesn't fit,
// a row that's still referenced...). The message is meant to be shown as is.
public sealed class DatabaseException(string message) : InvalidOperationException(message);

public sealed class DbColumn {
	public string Name { get; set; } = "";
	public ColumnType Type { get; set; } = ColumnType.Text;
	public bool Required { get; set; }
	public bool Unique { get; set; }

	// The table whose row ids this column holds (the column is an Integer), or null.
	public string? References { get; set; }

	public DbColumn Clone() => (DbColumn)MemberwiseClone();
}

public sealed class DbRow(long id) {
	// Assigned by the table when the row is added; never changes, never reused.
	public long Id { get; } = id;

	public Dictionary<string, object?> Values { get; } = new(StringComparer.OrdinalIgnoreCase);

	// A column's value (null for none); "id" is the row's id.
	public object? Get(string column) {
		if (string.Equals(column, "id", StringComparison.OrdinalIgnoreCase)) {
			return Id;
		}

		return Values.TryGetValue(column, out var value) ? value : null;
	}
}

public sealed class DbTable {
	private Dictionary<long, DbRow>? index;

	public string Name { get; set; } = "";

	// The group of tables it belongs to - the concept or service the tables stand for together ("Output",
	// "Settings"). Tables of different groups needn't point at each other; the database's Keys table (the
	// root) lists every table with its group. Null: not grouped.
	public string? Group { get; set; }

	// The column that names a row ("name", "title"): shown where a row is
	// pointed at. Null: the first Text column with something in it.
	public string? Display { get; set; }

	public long NextId { get; set; } = 1;
	public List<DbColumn> Columns { get; } = [];
	public List<DbRow> Rows { get; } = [];

	public DbColumn? Column(string name) {
		return Columns.FirstOrDefault(column => string.Equals(column.Name, name, StringComparison.OrdinalIgnoreCase));
	}

	public DbColumn RequireColumn(string name) {
		return Column(name) ?? throw new DatabaseException(
			$"Table '{Name}' has no column '{name}'. Its columns: id, {string.Join(", ", Columns.Select(column => column.Name))}.");
	}

	public DbRow? Find(long id) {
		index ??= Rows.ToDictionary(row => row.Id);
		return index.GetValueOrDefault(id);
	}

	internal DbRow Add(DbRow row) {
		Rows.Add(row);

		if (index is not null) {
			index[row.Id] = row;
		}

		return row;
	}

	internal void Remove(DbRow row) {
		Rows.Remove(row);
		index?.Remove(row.Id);
	}

	internal void RemoveWhere(Func<DbRow, bool> match) {
		Rows.RemoveAll(row => match(row));
		index = null;
	}

	// What a row is called: the Display column, else the first Text column
	// that has a value, else "#id".
	public string Label(DbRow row) {
		var named = Display is { Length: > 0 } && Column(Display) is { } shown ? shown : null;

		if (named is not null && DbValue.Format(row.Get(named.Name)) is { Length: > 0 } text) {
			return text;
		}

		foreach (var column in Columns) {
			if (column.Type == ColumnType.Text && column.References is null && DbValue.Format(row.Get(column.Name)) is { Length: > 0 } first) {
				return first;
			}
		}

		return $"#{row.Id}";
	}
}

public sealed class DbDatabase {
	public string Name { get; set; } = "";

	// What kind of database it is, when it is a special one: "alexander" (the application's own state) or
	// "panel" (one open panel's). Null for an ordinary one. The Folders panel draws the special ones apart.
	public string? Kind { get; set; }
	public DateTime Created { get; set; } = DateTime.UtcNow;
	public DateTime Modified { get; set; } = DateTime.UtcNow;
	public List<DbTable> Tables { get; } = [];
	public List<DbKeyLink> KeyLinks { get; } = [];
	public List<DbAttachment> Attachments { get; } = [];

	public DbTable? Table(string name) {
		return Tables.FirstOrDefault(table => string.Equals(table.Name, name, StringComparison.OrdinalIgnoreCase));
	}

	public DbTable RequireTable(string name) {
		return Table(name) ?? throw new DatabaseException(
			Tables.Count == 0
				? $"There's no table named '{name}': this database has no tables yet."
				: $"There's no table named '{name}'. Tables: {string.Join(", ", Tables.Select(table => table.Name))}.");
	}

	// Every column (in any table) that holds the ids of this table's rows.
	public IEnumerable<(DbTable Table, DbColumn Column)> ReferencesTo(string table) {
		foreach (var other in Tables) {
			foreach (var column in other.Columns) {
				if (string.Equals(column.References, table, StringComparison.OrdinalIgnoreCase)) {
					yield return (other, column);
				}
			}
		}
	}
}

// Reading, showing, comparing values. A value in a row is one of: null,
// string (Text and Date), long (Integer), double (Number) or bool (Boolean).
public static partial class DbValue {
	[GeneratedRegex("^[A-Za-z_][A-Za-z0-9_]{0,63}$")]
	private static partial Regex NamePattern();

	public static bool IsName(string? name) => name is not null && NamePattern().IsMatch(name);

	public static string RequireName(string? name, string what) {
		if (!IsName(name)) {
			throw new DatabaseException(
				$"'{name}' isn't a valid {what} name: use letters, digits and _ (not starting with a digit), up to 64 characters.");
		}

		return name!;
	}

	public static ColumnType ParseType(string? text) {
		return (text ?? "").Trim().ToLowerInvariant() switch {
			"text" or "string" or "varchar" or "char" or "nvarchar" => ColumnType.Text,
			"integer" or "int" or "long" or "bigint" or "smallint" => ColumnType.Integer,
			"number" or "real" or "float" or "double" or "decimal" or "numeric" => ColumnType.Number,
			"boolean" or "bool" or "bit" => ColumnType.Boolean,
			"date" or "datetime" or "timestamp" or "time" => ColumnType.Date,
			_ => throw new DatabaseException($"'{text}' isn't a column type. Use text, integer, number, boolean or date.")
		};
	}

	public static string TypeName(ColumnType type) => type.ToString().ToLowerInvariant();

	// Makes raw (what came in: JSON, SQL, a text box) the type the column holds.
	// Empty text for any type but Text means "nothing". what names the value in errors.
	public static object? Coerce(ColumnType type, object? raw, string what) {
		if (raw is null) {
			return null;
		}

		raw = raw switch {
			int small => (long)small,
			short tiny => (long)tiny,
			float single => (double)single,
			decimal money => (double)money,
			_ => raw
		};

		if (raw is string blank && blank.Trim().Length == 0 && type != ColumnType.Text) {
			return null;
		}

		switch (type) {
			case ColumnType.Text:
				return raw switch {
					string text => text,
					bool flag => flag ? "true" : "false",
					_ => Format(raw)
				};

			case ColumnType.Integer:
				switch (raw) {
					case long whole:
						return whole;

					case double fraction when fraction == Math.Floor(fraction) && Math.Abs(fraction) < 9e18:
						return (long)fraction;

					case string text when long.TryParse(text.Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var parsed):
						return parsed;

					case string text when double.TryParse(text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var number)
						&& number == Math.Floor(number) && Math.Abs(number) < 9e18:
						return (long)number;
				}

				break;

			case ColumnType.Number:
				switch (raw) {
					case double number:
						return number;

					case long whole:
						return (double)whole;

					case string text when double.TryParse(text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed):
						return parsed;
				}

				break;

			case ColumnType.Boolean:
				switch (raw) {
					case bool flag:
						return flag;

					case long whole when whole is 0 or 1:
						return whole == 1;

					case string text:
						switch (text.Trim().ToLowerInvariant()) {
							case "true" or "yes" or "y" or "1" or "on":
								return true;

							case "false" or "no" or "n" or "0" or "off":
								return false;
						}

						break;
				}

				break;

			case ColumnType.Date:
				if (raw is string dateText && DateTime.TryParse(dateText.Trim(), CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces, out var date)) {
					var hasTime = dateText.Contains(':') || dateText.Contains('T');
					return hasTime ? date.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture) : date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
				}

				break;
		}

		throw new DatabaseException($"{what}: '{Format(raw)}' isn't a valid {TypeName(type)}.");
	}

	// How a value reads as text ("" for nothing).
	public static string Format(object? value) {
		return value switch {
			null => "",
			string text => text,
			bool flag => flag ? "true" : "false",
			long whole => whole.ToString(CultureInfo.InvariantCulture),
			double number => number.ToString("R", CultureInfo.InvariantCulture),
			_ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? ""
		};
	}

	public static bool IsNumber(object? value) => value is long or double or int;

	public static double ToDouble(object? value) {
		return value switch {
			long whole => whole,
			double number => number,
			int small => small,
			_ => double.NaN
		};
	}

	// Order for sorting and comparing: nothing first, numbers by size, booleans
	// false before true, anything else as text (case ignored).
	public static int Compare(object? left, object? right) {
		if (left is null || right is null) {
			return left is null ? (right is null ? 0 : -1) : 1;
		}

		if (IsNumber(left) && IsNumber(right)) {
			return left is long a && right is long b ? a.CompareTo(b) : ToDouble(left).CompareTo(ToDouble(right));
		}

		if (left is bool first && right is bool second) {
			return first.CompareTo(second);
		}

		return string.Compare(Format(left), Format(right), StringComparison.OrdinalIgnoreCase);
	}

	// A value as JSON (null stays null).
	public static JsonNode? ToJson(object? value) {
		return value switch {
			null => null,
			string text => JsonValue.Create(text),
			bool flag => JsonValue.Create(flag),
			long whole => JsonValue.Create(whole),
			double number when double.IsFinite(number) => JsonValue.Create(number),
			double => null,
			int small => JsonValue.Create(small),
			_ => JsonValue.Create(Format(value))
		};
	}

	// A JSON value as a row value; objects and arrays are refused.
	public static object? FromJson(JsonNode? node, string what) {
		if (node is null) {
			return null;
		}

		if (node is JsonValue value) {
			switch (value.GetValueKind()) {
				case JsonValueKind.String:
					return value.GetValue<string>();

				case JsonValueKind.Number:
					return value.TryGetValue<long>(out var whole) ? whole : value.GetValue<double>();

				case JsonValueKind.True:
					return true;

				case JsonValueKind.False:
					return false;

				case JsonValueKind.Null:
					return null;
			}
		}

		throw new DatabaseException($"{what}: a value has to be text, a number, true / false or null.");
	}
}
