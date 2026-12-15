using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Alexander.Services.Database;

// The SQL the database understands - the usual core, case-insensitive:
//   SELECT [DISTINCT] <expressions | * | t.*> [AS name] [FROM table [alias]
//          [INNER | LEFT] JOIN table [alias] ON <condition> ...]
//          [WHERE ..] [GROUP BY ..] [HAVING ..] [ORDER BY .. [ASC|DESC]] [LIMIT n [OFFSET m]]
//   INSERT INTO t [(columns)] VALUES (...), (...)
//   UPDATE t SET column = expression, ... [WHERE ..]
//   DELETE FROM t [WHERE ..] [CASCADE | SET NULL]
//   CREATE TABLE t (column type [REQUIRED | NOT NULL] [UNIQUE] [REFERENCES table], ...)
//   DROP TABLE t [FORCE]      SHOW TABLES      DESCRIBE t
// Expressions: numbers, 'text', TRUE / FALSE / NULL, columns (name, table.name,
// alias.name; every table also has id), + - * / % and || , comparisons, AND / OR / NOT,
// [NOT] LIKE ('%' and '_'), [NOT] IN (...), [NOT] BETWEEN .. AND .., IS [NOT] NULL, and
// COUNT / SUM / AVG / MIN / MAX, UPPER, LOWER, LENGTH, TRIM, ABS, ROUND, FLOOR, CEIL,
// COALESCE, CONCAT, SUBSTR, YEAR, MONTH. Names that aren't plain words can be quoted:
// "name", `name` or [name].

public sealed class SqlResult {
	// "rows" (a SELECT, SHOW, DESCRIBE) or "change" (anything that changed the database).
	public string Kind { get; init; } = "rows";

	public List<string> Columns { get; } = [];
	public List<object?[]> Rows { get; } = [];

	// For a SELECT of a single table: where each row came from, so a result row can be opened.
	public List<(string Table, long Id)>? Sources { get; set; }

	public int Affected { get; set; }
	public string Message { get; set; } = "";

	// More rows matched than were returned.
	public bool Truncated { get; set; }

	// The database was changed (and needs saving).
	public bool Changed { get; set; }
}

internal enum Tk {
	Word,
	Quoted,
	Number,
	Text,
	Symbol,
	End
}

internal sealed record Token(Tk Kind, string Text, int Start, int End) {
	public bool IsWord(string word) => Kind == Tk.Word && Text.Equals(word, StringComparison.OrdinalIgnoreCase);

	public bool IsSymbol(string symbol) => Kind == Tk.Symbol && Text == symbol;
}

internal static class SqlLexer {
	private static readonly string[] TwoLetter = ["<=", ">=", "<>", "!=", "==", "||"];

	public static List<Token> Lex(string sql) {
		var tokens = new List<Token>();
		var i = 0;

		while (i < sql.Length) {
			var c = sql[i];

			if (char.IsWhiteSpace(c)) {
				i++;
				continue;
			}

			if (c == '-' && i + 1 < sql.Length && sql[i + 1] == '-') {
				while (i < sql.Length && sql[i] != '\n') {
					i++;
				}

				continue;
			}

			if (c == '/' && i + 1 < sql.Length && sql[i + 1] == '*') {
				var close = sql.IndexOf("*/", i + 2, StringComparison.Ordinal);
				i = close < 0 ? sql.Length : close + 2;
				continue;
			}

			var start = i;

			if (char.IsLetter(c) || c == '_') {
				while (i < sql.Length && (char.IsLetterOrDigit(sql[i]) || sql[i] == '_')) {
					i++;
				}

				tokens.Add(new Token(Tk.Word, sql[start..i], start, i));
			}
			else if (char.IsDigit(c) || (c == '.' && i + 1 < sql.Length && char.IsDigit(sql[i + 1]))) {
				while (i < sql.Length && char.IsDigit(sql[i])) {
					i++;
				}

				if (i < sql.Length && sql[i] == '.') {
					i++;

					while (i < sql.Length && char.IsDigit(sql[i])) {
						i++;
					}
				}

				if (i < sql.Length && (sql[i] is 'e' or 'E')) {
					var look = i + 1;

					if (look < sql.Length && (sql[look] is '+' or '-')) {
						look++;
					}

					if (look < sql.Length && char.IsDigit(sql[look])) {
						i = look;

						while (i < sql.Length && char.IsDigit(sql[i])) {
							i++;
						}
					}
				}

				tokens.Add(new Token(Tk.Number, sql[start..i], start, i));
			}
			else if (c == '\'') {
				var text = new StringBuilder();
				i++;

				while (true) {
					if (i >= sql.Length) {
						throw new DatabaseException($"The text starting at position {start + 1} never ends: add the closing '.");
					}

					if (sql[i] == '\'') {
						if (i + 1 < sql.Length && sql[i + 1] == '\'') {
							text.Append('\'');
							i += 2;
							continue;
						}

						i++;
						break;
					}

					text.Append(sql[i++]);
				}

				tokens.Add(new Token(Tk.Text, text.ToString(), start, i));
			}
			else if (c is '"' or '`' or '[') {
				var end = c == '[' ? ']' : c;
				var close = sql.IndexOf(end, i + 1);

				if (close < 0) {
					throw new DatabaseException($"The name starting at position {start + 1} never ends: add the closing {end}.");
				}

				tokens.Add(new Token(Tk.Quoted, sql[(i + 1)..close], start, close + 1));
				i = close + 1;
			}
			else {
				var two = i + 1 < sql.Length ? sql.Substring(i, 2) : "";

				if (TwoLetter.Contains(two)) {
					tokens.Add(new Token(Tk.Symbol, two == "==" ? "=" : two == "!=" ? "<>" : two, start, i + 2));
					i += 2;
				}
				else if ("(),.*+-/%=<>;".Contains(c)) {
					tokens.Add(new Token(Tk.Symbol, c.ToString(), start, i + 1));
					i++;
				}
				else {
					throw new DatabaseException($"Unexpected '{c}' at position {i + 1}.");
				}
			}
		}

		tokens.Add(new Token(Tk.End, "", sql.Length, sql.Length));
		return tokens;
	}
}

// --- the tree a statement is read into --------------------------------------------

internal abstract record Expr;

internal sealed record Lit(object? Value) : Expr;

internal sealed record Col(string? Table, string Name) : Expr;

internal sealed record Un(string Op, Expr Operand) : Expr;

internal sealed record Bin(string Op, Expr Left, Expr Right) : Expr;

internal sealed record Fn(string Name, IReadOnlyList<Expr> Args, bool Star, bool Distinct) : Expr;

internal sealed record InExpr(Expr Value, IReadOnlyList<Expr> Items, bool Not) : Expr;

internal sealed record BetweenExpr(Expr Value, Expr Low, Expr High, bool Not) : Expr;

internal sealed record IsNullExpr(Expr Value, bool Not) : Expr;

internal sealed record LikeExpr(Expr Value, Expr Pattern, bool Not) : Expr;

internal abstract record Statement;

internal sealed record SelectItem(Expr? Value, bool Star, string? StarTable, string Name);

internal sealed record TableRef(string Table, string Alias);

internal sealed record JoinRef(bool Left, TableRef Table, Expr On);

internal sealed record OrderItem(Expr Value, bool Desc);

internal sealed record SelectStmt(
	bool Distinct,
	IReadOnlyList<SelectItem> Items,
	TableRef? From,
	IReadOnlyList<JoinRef> Joins,
	Expr? Where,
	IReadOnlyList<Expr> GroupBy,
	Expr? Having,
	IReadOnlyList<OrderItem> Order,
	long? Limit,
	long Offset) : Statement;

internal sealed record InsertStmt(string Table, IReadOnlyList<string>? Columns, IReadOnlyList<IReadOnlyList<Expr>> Rows) : Statement;

internal sealed record UpdateStmt(string Table, IReadOnlyList<(string Column, Expr Value)> Sets, Expr? Where) : Statement;

internal sealed record DeleteStmt(string Table, Expr? Where, OnReferenced Mode) : Statement;

internal sealed record CreateStmt(string Table, IReadOnlyList<DbColumn> Columns) : Statement;

internal sealed record DropStmt(string Table, bool Force) : Statement;

internal sealed record ShowStmt : Statement;

internal sealed record DescribeStmt(string Table) : Statement;

// --- reading ------------------------------------------------------------------------

internal sealed partial class SqlParser {
	// Words that end a select item or a table name, so they're not taken for an alias.
	private static readonly HashSet<string> Clauses = new(StringComparer.OrdinalIgnoreCase) {
		"from", "where", "group", "order", "having", "limit", "offset", "join", "inner", "left", "right", "outer",
		"cross", "on", "set", "values", "union", "as", "and", "or", "not", "cascade", "force"
	};

	private readonly string sql;
	private readonly List<Token> tokens;
	private int position;

	public SqlParser(string sql) {
		this.sql = sql;
		tokens = SqlLexer.Lex(sql);
	}

	private Token Peek => tokens[position];

	private Token PeekAt(int ahead) => tokens[Math.Min(position + ahead, tokens.Count - 1)];

	private Token Take() {
		var token = tokens[position];

		if (token.Kind != Tk.End) {
			position++;
		}

		return token;
	}

	private DatabaseException Error(string expected) {
		var found = Peek.Kind == Tk.End ? "the end" : $"'{Peek.Text}' (position {Peek.Start + 1})";
		return new DatabaseException($"Expected {expected}, found {found}.");
	}

	private bool Accept(string word) {
		if (Peek.IsWord(word)) {
			position++;
			return true;
		}

		return false;
	}

	private bool AcceptSymbol(string symbol) {
		if (Peek.IsSymbol(symbol)) {
			position++;
			return true;
		}

		return false;
	}

	private void Expect(string word) {
		if (!Accept(word)) {
			throw Error(word.ToUpperInvariant());
		}
	}

	private void ExpectSymbol(string symbol) {
		if (!AcceptSymbol(symbol)) {
			throw Error($"'{symbol}'");
		}
	}

	private string Name(string what) {
		if (Peek.Kind is Tk.Word or Tk.Quoted) {
			return Take().Text;
		}

		throw Error(what);
	}

	public Statement Parse() {
		Statement statement;

		if (Accept("select")) {
			statement = ParseSelect();
		}
		else if (Accept("insert")) {
			statement = ParseInsert();
		}
		else if (Accept("update")) {
			statement = ParseUpdate();
		}
		else if (Accept("delete")) {
			statement = ParseDelete();
		}
		else if (Accept("create")) {
			statement = ParseCreate();
		}
		else if (Accept("drop")) {
			Expect("table");
			var table = Name("a table name");
			statement = new DropStmt(table, Accept("force"));
		}
		else if (Accept("show")) {
			if (!Accept("tables")) {
				throw Error("TABLES");
			}

			statement = new ShowStmt();
		}
		else if (Accept("describe") || Accept("desc")) {
			statement = new DescribeStmt(Name("a table name"));
		}
		else {
			throw new DatabaseException(
				"Start with SELECT, INSERT, UPDATE, DELETE, CREATE TABLE, DROP TABLE, SHOW TABLES or DESCRIBE <table>.");
		}

		AcceptSymbol(";");

		if (Peek.Kind != Tk.End) {
			throw new DatabaseException($"Unexpected '{Peek.Text}' at position {Peek.Start + 1}.");
		}

		return statement;
	}

	private SelectStmt ParseSelect() {
		var distinct = Accept("distinct");
		var items = new List<SelectItem>();

		do {
			if (AcceptSymbol("*")) {
				items.Add(new SelectItem(null, true, null, "*"));
				continue;
			}

			if (Peek.Kind is Tk.Word or Tk.Quoted && PeekAt(1).IsSymbol(".") && PeekAt(2).IsSymbol("*")) {
				var table = Take().Text;
				position += 2;
				items.Add(new SelectItem(null, true, table, table + ".*"));
				continue;
			}

			var first = Peek;
			var value = ParseExpression();
			var text = sql[first.Start..tokens[position - 1].End];
			var name = text;

			if (Accept("as")) {
				name = Name("a name for the column");
			}
			else if (Peek.Kind is Tk.Word or Tk.Quoted && !(Peek.Kind == Tk.Word && Clauses.Contains(Peek.Text))) {
				name = Take().Text;
			}
			else if (value is Col column) {
				name = column.Name;
			}

			items.Add(new SelectItem(value, false, null, name));
		}
		while (AcceptSymbol(","));

		TableRef? from = null;
		var joins = new List<JoinRef>();

		if (Accept("from")) {
			from = ParseTableRef();

			while (true) {
				var left = false;

				if (Accept("left")) {
					Accept("outer");
					left = true;
				}
				else if (!Accept("inner") && !Peek.IsWord("join")) {
					break;
				}

				Expect("join");
				var joined = ParseTableRef();
				Expect("on");
				joins.Add(new JoinRef(left, joined, ParseExpression()));
			}
		}

		var where = Accept("where") ? ParseExpression() : null;
		var groupBy = new List<Expr>();

		if (Accept("group")) {
			Expect("by");

			do {
				groupBy.Add(ParseExpression());
			}
			while (AcceptSymbol(","));
		}

		var having = Accept("having") ? ParseExpression() : null;
		var order = new List<OrderItem>();

		if (Accept("order")) {
			Expect("by");

			do {
				var value = ParseExpression();
				var desc = Accept("desc");

				if (!desc) {
					Accept("asc");
				}

				order.Add(new OrderItem(value, desc));
			}
			while (AcceptSymbol(","));
		}

		long? limit = null;
		long offset = 0;

		if (Accept("limit")) {
			limit = ParseCount("a number after LIMIT");

			if (Accept("offset")) {
				offset = ParseCount("a number after OFFSET");
			}
		}
		else if (Accept("offset")) {
			offset = ParseCount("a number after OFFSET");
		}

		return new SelectStmt(distinct, items, from, joins, where, groupBy, having, order, limit, offset);
	}

	private long ParseCount(string expected) {
		if (Peek.Kind == Tk.Number && long.TryParse(Peek.Text, NumberStyles.None, CultureInfo.InvariantCulture, out var count)) {
			position++;
			return count;
		}

		throw Error(expected);
	}

	private TableRef ParseTableRef() {
		var table = Name("a table name");
		var alias = table;

		if (Accept("as")) {
			alias = Name("an alias");
		}
		else if (Peek.Kind is Tk.Word or Tk.Quoted && !(Peek.Kind == Tk.Word && Clauses.Contains(Peek.Text))) {
			alias = Take().Text;
		}

		return new TableRef(table, alias);
	}

	private InsertStmt ParseInsert() {
		Expect("into");
		var table = Name("a table name");
		List<string>? columns = null;

		if (AcceptSymbol("(")) {
			columns = [];

			do {
				columns.Add(Name("a column name"));
			}
			while (AcceptSymbol(","));

			ExpectSymbol(")");
		}

		Expect("values");
		var rows = new List<IReadOnlyList<Expr>>();

		do {
			ExpectSymbol("(");
			var values = new List<Expr>();

			do {
				values.Add(ParseExpression());
			}
			while (AcceptSymbol(","));

			ExpectSymbol(")");
			rows.Add(values);
		}
		while (AcceptSymbol(","));

		return new InsertStmt(table, columns, rows);
	}

	private UpdateStmt ParseUpdate() {
		var table = Name("a table name");
		Expect("set");
		var sets = new List<(string, Expr)>();

		do {
			var column = Name("a column name");
			ExpectSymbol("=");
			sets.Add((column, ParseExpression()));
		}
		while (AcceptSymbol(","));

		return new UpdateStmt(table, sets, Accept("where") ? ParseExpression() : null);
	}

	private DeleteStmt ParseDelete() {
		Expect("from");
		var table = Name("a table name");
		var where = Accept("where") ? ParseExpression() : null;
		var mode = OnReferenced.Restrict;

		if (Accept("cascade")) {
			mode = OnReferenced.Cascade;
		}
		else if (Accept("set")) {
			Expect("null");
			mode = OnReferenced.Clear;
		}

		return new DeleteStmt(table, where, mode);
	}

	private CreateStmt ParseCreate() {
		Expect("table");
		var table = Name("a table name");
		ExpectSymbol("(");
		var columns = new List<DbColumn>();

		do {
			var name = Name("a column name");
			var type = DbValue.ParseType(Name("a column type"));
			var column = new DbColumn { Name = name, Type = type };

			// (n) or (n, m) after a type name, as in varchar(40) / decimal(10, 2), is ignored.
			if (AcceptSymbol("(")) {
				while (!AcceptSymbol(")")) {
					if (Take().Kind == Tk.End) {
						throw Error("')'");
					}
				}
			}

			while (true) {
				if (Accept("required")) {
					column.Required = true;
				}
				else if (Peek.IsWord("not") && PeekAt(1).IsWord("null")) {
					position += 2;
					column.Required = true;
				}
				else if (Accept("unique")) {
					column.Unique = true;
				}
				else if (Peek.IsWord("primary") && PeekAt(1).IsWord("key")) {
					position += 2;
				}
				else if (Accept("references")) {
					column.References = Name("a table name");

					if (AcceptSymbol("(")) {
						Name("a column name");
						ExpectSymbol(")");
					}
				}
				else {
					break;
				}
			}

			// Every table has its own id: a column called id is that.
			if (!name.Equals("id", StringComparison.OrdinalIgnoreCase)) {
				columns.Add(column);
			}
		}
		while (AcceptSymbol(","));

		ExpectSymbol(")");
		return new CreateStmt(table, columns);
	}

	// --- expressions, loosest to tightest ----------------------------------------------

	private Expr ParseExpression() => ParseOr();

	private Expr ParseOr() {
		var left = ParseAnd();

		while (Accept("or")) {
			left = new Bin("or", left, ParseAnd());
		}

		return left;
	}

	private Expr ParseAnd() {
		var left = ParseNot();

		while (Accept("and")) {
			left = new Bin("and", left, ParseNot());
		}

		return left;
	}

	private Expr ParseNot() {
		return Accept("not") ? new Un("not", ParseNot()) : ParseComparison();
	}

	private Expr ParseComparison() {
		var left = ParseAdditive();

		while (true) {
			if (Peek.Kind == Tk.Symbol && Peek.Text is "=" or "<>" or "<" or ">" or "<=" or ">=") {
				var op = Take().Text;
				left = new Bin(op, left, ParseAdditive());
				continue;
			}

			if (Accept("is")) {
				var not = Accept("not");
				Expect("null");
				left = new IsNullExpr(left, not);
				continue;
			}

			var negated = Peek.IsWord("not") && (PeekAt(1).IsWord("like") || PeekAt(1).IsWord("in") || PeekAt(1).IsWord("between"));

			if (negated) {
				position++;
			}

			if (Accept("like")) {
				left = new LikeExpr(left, ParseAdditive(), negated);
			}
			else if (Accept("in")) {
				ExpectSymbol("(");
				var items = new List<Expr>();

				do {
					items.Add(ParseExpression());
				}
				while (AcceptSymbol(","));

				ExpectSymbol(")");
				left = new InExpr(left, items, negated);
			}
			else if (Accept("between")) {
				var low = ParseAdditive();
				Expect("and");
				left = new BetweenExpr(left, low, ParseAdditive(), negated);
			}
			else {
				return left;
			}
		}
	}

	private Expr ParseAdditive() {
		var left = ParseMultiplicative();

		while (Peek.Kind == Tk.Symbol && Peek.Text is "+" or "-" or "||") {
			var op = Take().Text;
			left = new Bin(op, left, ParseMultiplicative());
		}

		return left;
	}

	private Expr ParseMultiplicative() {
		var left = ParseUnary();

		while (Peek.Kind == Tk.Symbol && Peek.Text is "*" or "/" or "%") {
			var op = Take().Text;
			left = new Bin(op, left, ParseUnary());
		}

		return left;
	}

	private Expr ParseUnary() {
		if (AcceptSymbol("-")) {
			return new Un("neg", ParseUnary());
		}

		AcceptSymbol("+");
		return ParsePrimary();
	}

	private Expr ParsePrimary() {
		var token = Peek;

		switch (token.Kind) {
			case Tk.Number:
				position++;

				if (long.TryParse(token.Text, NumberStyles.None, CultureInfo.InvariantCulture, out var whole)) {
					return new Lit(whole);
				}

				return new Lit(double.Parse(token.Text, NumberStyles.Float, CultureInfo.InvariantCulture));

			case Tk.Text:
				position++;
				return new Lit(token.Text);

			case Tk.Symbol when token.Text == "(":
				position++;
				var inner = ParseExpression();
				ExpectSymbol(")");
				return inner;

			case Tk.Word when token.IsWord("null"):
				position++;
				return new Lit(null);

			case Tk.Word when token.IsWord("true"):
				position++;
				return new Lit(true);

			case Tk.Word when token.IsWord("false"):
				position++;
				return new Lit(false);

			case Tk.Word when PeekAt(1).IsSymbol("("):
				position += 2;
				var distinct = Accept("distinct");
				var args = new List<Expr>();
				var star = false;

				if (AcceptSymbol("*")) {
					star = true;
				}
				else if (!Peek.IsSymbol(")")) {
					do {
						args.Add(ParseExpression());
					}
					while (AcceptSymbol(","));
				}

				ExpectSymbol(")");
				return new Fn(token.Text.ToLowerInvariant(), args, star, distinct);

			case Tk.Word or Tk.Quoted:
				// A clause word where a value should be is a mistake in the statement ("SELECT FROM t"); a
				// column that has such a name has to be quoted.
				if (token.Kind == Tk.Word && Clauses.Contains(token.Text) && !PeekAt(1).IsSymbol(".")) {
					throw Error("a value or a column name");
				}

				position++;

				if (AcceptSymbol(".")) {
					return new Col(token.Text, Name("a column name"));
				}

				return new Col(null, token.Text);
		}

		throw Error("a value or a column name");
	}
}

// --- running ------------------------------------------------------------------------

public static class DbSql {
	// Whether the statement changes the database (so the caller takes the write path).
	public static bool IsWrite(string sql) {
		var first = SqlLexer.Lex(sql).FirstOrDefault();
		return first is not null && first.Kind == Tk.Word && first.Text.ToLowerInvariant() is "insert" or "update" or "delete" or "create" or "drop";
	}

	public static SqlResult Run(DbDatabase db, string sql, int maxRows = 5000) {
		if (string.IsNullOrWhiteSpace(sql)) {
			throw new DatabaseException("Type a statement, e.g. SELECT * FROM Customers.");
		}

		return new SqlRunner(db, maxRows).Run(new SqlParser(sql).Parse());
	}
}
