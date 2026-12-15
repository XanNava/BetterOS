using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Alexander.Services.Database;

// Text search over every table at once, scored - the Elasticsearch / Lucene way
// of asking, next to SQL's exact way. What a query can hold (words are
// separated by spaces; all of them must match unless OR is between):
//   ann                 a word: whole words match, and so do words that start with it
//   "fountain pen"      a phrase: those words next to each other
//   status:open         only in that column (id and table work too: table:Orders)
//   price:>50           >, >=, <, <= (numbers, dates, text)      price:[10 TO 50]  a range
//   ann*  p?n           wildcards (* any letters, ? one letter)  jon~  fuzzy (a typo or two)
//   name:*              the column has something in it
//   -cancelled  NOT x   rows that don't have it
//   desk OR chair       either
// A word is looked for in every column, and for a column that points at another
// table also in that row's name (so "ann" finds the orders of Ann). The score is
// how much of the row matches, weighted by how rare the word is in its table.

public sealed record SearchHit(string Table, long Id, double Score, string Label, IReadOnlyList<string> Matched, DbRow Row);

public sealed class SearchResult {
	public List<SearchHit> Hits { get; } = [];

	// How many rows matched in all (Hits is the best of them).
	public int Total { get; set; }

	// Matches per table, in table order.
	public List<(string Table, int Count)> Facets { get; } = [];

	public List<string> Warnings { get; } = [];
	public long Milliseconds { get; set; }
}

public static partial class DbSearch {
	private enum Kind {
		Term,
		Exact,
		Phrase,
		Wildcard,
		Fuzzy,
		Compare,
		Range,
		Exists
	}

	private sealed class Clause {
		public bool Not;
		public string? Field;
		public Kind Kind;
		public string[] Tokens = [];
		public Regex? Pattern;
		public int Distance;
		public string Op = "";
		public string Low = "";
		public string High = "";
		public string Source = "";
	}

	private sealed class Field(string name, ColumnType? type, object? value, string[] tokens, double weight, bool searchable) {
		public readonly string Name = name;
		public readonly ColumnType? Type = type;
		public readonly object? Value = value;
		public readonly string[] Tokens = tokens;
		public readonly double Weight = weight;
		public readonly bool Searchable = searchable;
	}

	private sealed class Doc(DbRow row, List<Field> fields) {
		public readonly DbRow Row = row;
		public readonly List<Field> Fields = fields;
	}

	public static SearchResult Run(DbDatabase db, string query, IReadOnlyCollection<string>? tables, int limit = 100) {
		var stopwatch = Stopwatch.StartNew();
		var groups = Parse(query);

		if (groups.All(group => group.Count == 0)) {
			throw new DatabaseException("Type something to look for, e.g. ann, status:open, price:>50 or \"fountain pen\".");
		}

		var scope = tables is { Count: > 0 } ? tables.Select(db.RequireTable).Distinct().ToList() : db.Tables;
		var result = new SearchResult();
		var hits = new List<SearchHit>();
		var knownFields = new HashSet<string>(["id", "table", "_table"], StringComparer.OrdinalIgnoreCase);

		foreach (var table in scope) {
			foreach (var column in table.Columns) {
				knownFields.Add(column.Name);
			}

			var docs = table.Rows.Select(row => Build(db, table, row)).ToList();
			var rowScores = new double[docs.Count];
			var matches = new bool[docs.Count];
			var matchedFields = new HashSet<string>[docs.Count];

			foreach (var group in groups.Where(group => group.Count > 0)) {
				// Each clause against each row, then how rare each clause is in this table.
				var strengths = group.Select(clause => docs.Select(doc => Strength(clause, doc, out _)).ToArray()).ToList();
				var weights = new double[group.Count];

				for (var c = 0; c < group.Count; c++) {
					var found = strengths[c].Count(strength => strength > 0);
					var rare = group[c].Kind is Kind.Compare or Kind.Range or Kind.Exists || group[c].Field is "table" or "_table" or "id";
					weights[c] = rare ? 1 : Math.Log(1 + (docs.Count - found + 0.5) / (found + 0.5));
				}

				for (var d = 0; d < docs.Count; d++) {
					var score = 0.0;
					var ok = true;
					var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
					var positives = 0;

					for (var c = 0; c < group.Count && ok; c++) {
						var strength = strengths[c][d];

						if (group[c].Not) {
							ok = strength == 0;
							continue;
						}

						positives++;

						if (strength <= 0) {
							ok = false;
							continue;
						}

						score += weights[c] * strength;
						Strength(group[c], docs[d], out var fieldNames);

						foreach (var name in fieldNames) {
							names.Add(name);
						}
					}

					if (!ok) {
						continue;
					}

					if (positives == 0) {
						score = 0.01;
					}

					if (!matches[d] || score > rowScores[d]) {
						rowScores[d] = score;
					}

					matches[d] = true;
					matchedFields[d] ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
					matchedFields[d].UnionWith(names);
				}
			}

			var count = 0;

			for (var d = 0; d < docs.Count; d++) {
				if (matches[d]) {
					count++;
					hits.Add(new SearchHit(table.Name, docs[d].Row.Id, Math.Round(rowScores[d], 3), table.Label(docs[d].Row), [.. matchedFields[d] ?? []], docs[d].Row));
				}
			}

			result.Facets.Add((table.Name, count));
		}

		foreach (var clause in groups.SelectMany(group => group).Where(clause => clause.Field is not null && !knownFields.Contains(clause.Field)).DistinctBy(clause => clause.Field)) {
			result.Warnings.Add($"'{clause.Field}' isn't a column of the tables searched, so '{clause.Source}' matches nothing.");
		}

		result.Total = hits.Count;
		result.Hits.AddRange(hits.OrderByDescending(hit => hit.Score).ThenBy(hit => hit.Table, StringComparer.OrdinalIgnoreCase).ThenBy(hit => hit.Id).Take(Math.Max(1, limit)));
		result.Milliseconds = stopwatch.ElapsedMilliseconds;
		return result;
	}

	// --- reading the query -----------------------------------------------------------------

	[GeneratedRegex(@"^\[\s*(?<low>\S+)\s+TO\s+(?<high>\S+)\s*\]$", RegexOptions.IgnoreCase)]
	private static partial Regex RangePattern();

	// OR splits the query into groups; the clauses inside a group all have to match.
	private static List<List<Clause>> Parse(string query) {
		var groups = new List<List<Clause>> { new() };
		var negateNext = false;

		foreach (var raw in Split(query)) {
			if (raw is "OR" or "||") {
				groups.Add([]);
				continue;
			}

			if (raw is "AND" or "&&") {
				continue;
			}

			if (raw == "NOT") {
				negateNext = true;
				continue;
			}

			var clause = ParseClause(raw);

			if (clause is null) {
				continue;
			}

			clause.Not ^= negateNext;
			negateNext = false;
			groups[^1].Add(clause);
		}

		return groups;
	}

	// The words of a query: split at spaces, but a "quoted phrase" and a [range with spaces] stay whole.
	private static List<string> Split(string query) {
		var parts = new List<string>();
		var current = new StringBuilder();
		var quoted = false;
		var ranged = false;

		foreach (var letter in query) {
			if (letter == '"' && !ranged) {
				quoted = !quoted;
			}
			else if (letter == '[' && !quoted) {
				ranged = true;
			}
			else if (letter == ']' && !quoted) {
				ranged = false;
			}

			if (char.IsWhiteSpace(letter) && !quoted && !ranged) {
				if (current.Length > 0) {
					parts.Add(current.ToString());
					current.Clear();
				}

				continue;
			}

			current.Append(letter);
		}

		if (current.Length > 0) {
			parts.Add(current.ToString());
		}

		return parts;
	}

	private static Clause? ParseClause(string raw) {
		var text = raw;
		var not = false;

		if (text.Length > 1 && (text[0] == '-' || text[0] == '!')) {
			not = true;
			text = text[1..];
		}
		else if (text.Length > 1 && text[0] == '+') {
			text = text[1..];
		}

		string? field = null;
		var colon = text.IndexOf(':');

		if (colon > 0 && DbValue.IsName(text[..colon])) {
			field = text[..colon];
			text = text[(colon + 1)..];
		}

		if (text.Length == 0) {
			return null;
		}

		var clause = new Clause { Not = not, Field = field, Source = raw };

		if (text.StartsWith('"')) {
			clause.Tokens = Tokenize(text.Trim('"'));
			clause.Kind = clause.Tokens.Length == 1 ? Kind.Exact : Kind.Phrase;
			return clause.Tokens.Length == 0 ? null : clause;
		}

		if (text.StartsWith('[') && RangePattern().Match(text) is { Success: true } range) {
			clause.Kind = Kind.Range;
			clause.Low = range.Groups["low"].Value;
			clause.High = range.Groups["high"].Value;
			return clause;
		}

		foreach (var op in new[] { ">=", "<=", ">", "<", "=" }) {
			if (text.StartsWith(op, StringComparison.Ordinal) && text.Length > op.Length) {
				clause.Kind = Kind.Compare;
				clause.Op = op;
				clause.Low = text[op.Length..];
				return clause;
			}
		}

		if (text == "*" && field is not null) {
			clause.Kind = Kind.Exists;
			return clause;
		}

		if (text.Contains('*') || text.Contains('?')) {
			var pattern = new StringBuilder("^");

			foreach (var letter in text.ToLowerInvariant()) {
				pattern.Append(letter switch { '*' => ".*", '?' => ".", _ => Regex.Escape(letter.ToString()) });
			}

			clause.Kind = Kind.Wildcard;
			clause.Pattern = new Regex(pattern + "$", RegexOptions.CultureInvariant | RegexOptions.Singleline);
			return clause;
		}

		var tilde = text.LastIndexOf('~');

		if (tilde > 0 && text[(tilde + 1)..].All(char.IsDigit)) {
			var word = Tokenize(text[..tilde]);

			if (word.Length == 1) {
				clause.Kind = Kind.Fuzzy;
				clause.Tokens = word;
				clause.Distance = tilde + 1 < text.Length ? int.Parse(text[(tilde + 1)..], CultureInfo.InvariantCulture) : (word[0].Length <= 2 ? 0 : word[0].Length <= 5 ? 1 : 2);
				return clause;
			}
		}

		clause.Tokens = Tokenize(text);

		if (clause.Tokens.Length == 0) {
			return null;
		}

		clause.Kind = clause.Tokens.Length == 1 ? Kind.Term : Kind.Phrase;
		return clause;
	}

	private static string[] Tokenize(string text) {
		var tokens = new List<string>();
		var word = new StringBuilder();

		foreach (var letter in text) {
			if (char.IsLetterOrDigit(letter)) {
				word.Append(char.ToLowerInvariant(letter));
			}
			else if (word.Length > 0) {
				tokens.Add(word.ToString());
				word.Clear();
			}
		}

		if (word.Length > 0) {
			tokens.Add(word.ToString());
		}

		return [.. tokens];
	}

	// --- one row as something to search ------------------------------------------------------

	private static Doc Build(DbDatabase db, DbTable table, DbRow row) {
		var fields = new List<Field> {
			new("_table", ColumnType.Text, table.Name, Tokenize(table.Name), 1, false),
			new("id", ColumnType.Integer, row.Id, Tokenize(row.Id.ToString(CultureInfo.InvariantCulture)), 1, false)
		};

		foreach (var column in table.Columns) {
			var value = row.Get(column.Name);

			if (value is null) {
				fields.Add(new Field(column.Name, column.Type, null, [], 1, true));
				continue;
			}

			// A reference is found by the name of what it points at.
			var shown = column.References is not null && db.Table(column.References) is { } target && value is long pointed && target.Find(pointed) is { } linked
				? target.Label(linked)
				: DbValue.Format(value);

			fields.Add(new Field(column.Name, column.Type, value, Tokenize(shown), column.Type == ColumnType.Text ? 1 : 0.8, true));
		}

		return new Doc(row, fields);
	}

	// --- one clause against one row -----------------------------------------------------------------

	// 0 for no match; more for more of the row matching. fields: where it matched.
	private static double Strength(Clause clause, Doc doc, out List<string> fields) {
		fields = [];
		var total = 0.0;
		var field = clause.Field;

		foreach (var candidate in doc.Fields) {
			var wanted = field is null
				? candidate.Searchable
				: candidate.Name.Equals(field, StringComparison.OrdinalIgnoreCase) || (field.Equals("table", StringComparison.OrdinalIgnoreCase) && candidate.Name == "_table");

			if (!wanted) {
				continue;
			}

			var strength = Match(clause, candidate);

			if (strength > 0) {
				total += strength;
				fields.Add(candidate.Name == "_table" ? "table" : candidate.Name);
			}
		}

		return total;
	}

	private static double Match(Clause clause, Field field) {
		switch (clause.Kind) {
			case Kind.Term: {
				var word = clause.Tokens[0];
				var exact = 0;
				var prefix = 0;

				foreach (var token in field.Tokens) {
					if (token == word) {
						exact++;
					}
					else if (token.StartsWith(word, StringComparison.Ordinal)) {
						prefix++;
					}
				}

				return Saturate(2 * exact + prefix, field.Weight);
			}

			case Kind.Exact:
				return Saturate(2 * field.Tokens.Count(token => token == clause.Tokens[0]), field.Weight);

			case Kind.Phrase:
				return Saturate(2 * Occurrences(field.Tokens, clause.Tokens), field.Weight);

			case Kind.Wildcard:
				return Saturate(field.Tokens.Count(token => clause.Pattern!.IsMatch(token)), field.Weight);

			case Kind.Fuzzy:
				return Saturate(field.Tokens.Count(token => Math.Abs(token.Length - clause.Tokens[0].Length) <= clause.Distance && Distance(token, clause.Tokens[0]) <= clause.Distance), field.Weight);

			case Kind.Exists:
				return field.Value is null ? 0 : 1;

			case Kind.Compare:
				return field.Value is not null && Compare(field, clause.Low) is { } compared && Holds(clause.Op, compared) ? 1 : 0;

			case Kind.Range:
				return field.Value is not null
					&& (clause.Low == "*" || (Compare(field, clause.Low) is { } low && low >= 0))
					&& (clause.High == "*" || (Compare(field, clause.High) is { } high && high <= 0))
					? 1 : 0;
		}

		return 0;
	}

	private static double Saturate(double count, double weight) => count <= 0 ? 0 : weight * count / (count + 1.2);

	private static int Occurrences(string[] tokens, string[] phrase) {
		var found = 0;

		for (var start = 0; start + phrase.Length <= tokens.Length; start++) {
			var all = true;

			for (var i = 0; i < phrase.Length && all; i++) {
				all = i == phrase.Length - 1 ? tokens[start + i].StartsWith(phrase[i], StringComparison.Ordinal) : tokens[start + i] == phrase[i];
			}

			if (all) {
				found++;
			}
		}

		return found;
	}

	// The field's value against what the query gave: <0, 0, >0 - or null when they can't be compared.
	private static int? Compare(Field field, string operand) {
		switch (field.Value) {
			case long or double:
				return double.TryParse(operand, NumberStyles.Float, CultureInfo.InvariantCulture, out var number)
					? DbValue.ToDouble(field.Value).CompareTo(number)
					: null;

			case bool flag:
				return DbValue.Coerce(ColumnType.Boolean, operand, "") is bool wanted ? flag.CompareTo(wanted) : null;

			default:
				if (field.Type == ColumnType.Date) {
					try {
						return string.CompareOrdinal(DbValue.Format(field.Value), (string?)DbValue.Coerce(ColumnType.Date, operand, ""));
					}
					catch (DatabaseException) {
						return null;
					}
				}

				return string.Compare(DbValue.Format(field.Value), operand, StringComparison.OrdinalIgnoreCase);
		}
	}

	private static bool Holds(string op, int compared) {
		return op switch {
			">" => compared > 0,
			">=" => compared >= 0,
			"<" => compared < 0,
			"<=" => compared <= 0,
			_ => compared == 0
		};
	}

	// Edits (insert, delete, change a letter, swap two next to each other) from a to b.
	private static int Distance(string a, string b) {
		var table = new int[a.Length + 1, b.Length + 1];

		for (var i = 0; i <= a.Length; i++) {
			table[i, 0] = i;
		}

		for (var j = 0; j <= b.Length; j++) {
			table[0, j] = j;
		}

		for (var i = 1; i <= a.Length; i++) {
			for (var j = 1; j <= b.Length; j++) {
				var cost = a[i - 1] == b[j - 1] ? 0 : 1;
				table[i, j] = Math.Min(Math.Min(table[i - 1, j] + 1, table[i, j - 1] + 1), table[i - 1, j - 1] + cost);

				if (i > 1 && j > 1 && a[i - 1] == b[j - 2] && a[i - 2] == b[j - 1]) {
					table[i, j] = Math.Min(table[i, j], table[i - 2, j - 2] + 1);
				}
			}
		}

		return table[a.Length, b.Length];
	}
}
