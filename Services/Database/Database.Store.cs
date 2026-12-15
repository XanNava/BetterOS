using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Alexander.Services.Database;

// The database file: JSON, one object. Tables hold their columns and their
// rows, each row as one line ({"id":3,"name":"Ann",...}) so a diff of the
// file reads. Key links and attachments (Database.Keys.cs) follow the tables as two more lists. A save goes to a temporary file that then replaces the real
// one, which is kept beside it as <file>.bak (the version before this save).
public static class DbFile {
	public const string Format = "alexander-database";
	public const int Version = 1;

	private static readonly JavaScriptEncoder Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping;

	public static DbDatabase Load(string path) {
		string text;

		try {
			text = File.ReadAllText(path, Encoding.UTF8);
		}
		catch (FileNotFoundException) {
			throw new DatabaseException($"There's no database at {path}.");
		}
		catch (DirectoryNotFoundException) {
			throw new DatabaseException($"There's no database at {path}.");
		}

		return Parse(text, path);
	}

	public static void Save(DbDatabase db, string path) {
		Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
		var temporary = path + ".tmp";
		File.WriteAllBytes(temporary, Serialize(db));

		if (File.Exists(path)) {
			File.Replace(temporary, path, path + ".bak");
		}
		else {
			File.Move(temporary, path);
		}
	}

	public static byte[] Serialize(DbDatabase db) {
		using var stream = new MemoryStream();

		using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true, Encoder = Encoder, SkipValidation = true })) {
			using var rowStream = new MemoryStream();
			using var rowWriter = new Utf8JsonWriter(rowStream, new JsonWriterOptions { Encoder = Encoder, SkipValidation = true });

			writer.WriteStartObject();
			writer.WriteString("format", Format);
			writer.WriteNumber("version", Version);
			writer.WriteString("name", db.Name);

			if (db.Kind is { Length: > 0 }) {
				writer.WriteString("kind", db.Kind);
			}

			writer.WriteString("created", db.Created.ToString("o", CultureInfo.InvariantCulture));
			writer.WriteString("modified", db.Modified.ToString("o", CultureInfo.InvariantCulture));
			writer.WriteStartArray("tables");

			foreach (var table in db.Tables) {
				writer.WriteStartObject();
				writer.WriteString("name", table.Name);

				if (table.Group is { Length: > 0 }) {
					writer.WriteString("group", table.Group);
				}

				if (table.Display is { Length: > 0 }) {
					writer.WriteString("display", table.Display);
				}

				writer.WriteNumber("nextId", table.NextId);
				writer.WriteStartArray("columns");

				foreach (var column in table.Columns) {
					rowStream.SetLength(0);
					rowWriter.Reset(rowStream);
					rowWriter.WriteStartObject();
					rowWriter.WriteString("name", column.Name);
					rowWriter.WriteString("type", DbValue.TypeName(column.Type));

					if (column.Required) {
						rowWriter.WriteBoolean("required", true);
					}

					if (column.Unique) {
						rowWriter.WriteBoolean("unique", true);
					}

					if (column.References is not null) {
						rowWriter.WriteString("references", column.References);
					}

					rowWriter.WriteEndObject();
					rowWriter.Flush();
					writer.WriteRawValue(rowStream.ToArray(), skipInputValidation: true);
				}

				writer.WriteEndArray();
				writer.WriteStartArray("rows");

				foreach (var row in table.Rows) {
					rowStream.SetLength(0);
					rowWriter.Reset(rowStream);
					rowWriter.WriteStartObject();
					rowWriter.WriteNumber("id", row.Id);

					foreach (var column in table.Columns) {
						WriteValue(rowWriter, column.Name, row.Get(column.Name));
					}

					rowWriter.WriteEndObject();
					rowWriter.Flush();
					writer.WriteRawValue(rowStream.ToArray(), skipInputValidation: true);
				}

				writer.WriteEndArray();
				writer.WriteEndObject();
			}

			writer.WriteEndArray();

			if (db.KeyLinks.Count > 0) {
				writer.WriteStartArray("keyLinks");

				foreach (var link in db.KeyLinks) {
					writer.WriteStartObject();
					writer.WriteString("table", link.Table);
					writer.WriteString("field", link.Field);
					writer.WriteString("target", link.Target);
					writer.WriteString("targetField", link.TargetField);
					writer.WriteEndObject();
				}

				writer.WriteEndArray();
			}

			if (db.Attachments.Count > 0) {
				writer.WriteStartArray("attachments");

				foreach (var attachment in db.Attachments) {
					writer.WriteStartObject();
					writer.WriteString("table", attachment.Table);
					writer.WriteNumber("id", attachment.RowId);
					writer.WriteString("field", attachment.Field);
					writer.WriteString("other", attachment.Other);
					writer.WriteString("otherField", attachment.OtherField);
					writer.WriteEndObject();
				}

				writer.WriteEndArray();
			}

			writer.WriteEndObject();
		}

		return stream.ToArray();
	}

	private static void WriteValue(Utf8JsonWriter writer, string name, object? value) {
		switch (value) {
			case null:
				break;

			case string text:
				writer.WriteString(name, text);
				break;

			case bool flag:
				writer.WriteBoolean(name, flag);
				break;

			case long whole:
				writer.WriteNumber(name, whole);
				break;

			case double number when double.IsFinite(number):
				writer.WriteNumber(name, number);
				break;
		}
	}

	public static DbDatabase Parse(string text, string? source = null) {
		var where = source is null ? "" : $" ({source})";
		JsonObject root;

		try {
			root = JsonNode.Parse(text) as JsonObject ?? throw new DatabaseException($"That isn't a database file{where}.");
		}
		catch (JsonException exception) {
			throw new DatabaseException($"That isn't a database file{where}: {exception.Message}");
		}

		if ((string?)root["format"] != Format) {
			throw new DatabaseException($"That isn't an Alexander database file{where}.");
		}

		var db = new DbDatabase {
			Name = (string?)root["name"] ?? "",
			Kind = (string?)root["kind"],
			Created = ReadDate(root["created"]),
			Modified = ReadDate(root["modified"])
		};

		foreach (var tableNode in root["tables"] as JsonArray ?? []) {
			if (tableNode is not JsonObject tableObject) {
				continue;
			}

			var table = new DbTable {
				Name = DbValue.RequireName((string?)tableObject["name"], "table"),
				Group = (string?)tableObject["group"],
				Display = (string?)tableObject["display"]
			};

			foreach (var columnNode in tableObject["columns"] as JsonArray ?? []) {
				if (columnNode is JsonObject columnObject) {
					table.Columns.Add(new DbColumn {
						Name = DbValue.RequireName((string?)columnObject["name"], "column"),
						Type = DbValue.ParseType((string?)columnObject["type"]),
						Required = (bool?)columnObject["required"] ?? false,
						Unique = (bool?)columnObject["unique"] ?? false,
						References = (string?)columnObject["references"]
					});
				}
			}

			var highest = 0L;

			foreach (var rowNode in tableObject["rows"] as JsonArray ?? []) {
				if (rowNode is not JsonObject rowObject || rowObject["id"] is not JsonValue idValue || !idValue.TryGetValue<long>(out var id)) {
					continue;
				}

				var row = new DbRow(id);

				foreach (var column in table.Columns) {
					if (rowObject[column.Name] is { } node) {
						var value = DbValue.Coerce(column.Type, DbValue.FromJson(node, $"{table.Name}.{column.Name}"), $"{table.Name} row {id}, {column.Name}");

						if (value is not null) {
							row.Values[column.Name] = value;
						}
					}
				}

				table.Rows.Add(row);
				highest = Math.Max(highest, id);
			}

			table.NextId = Math.Max((long?)tableObject["nextId"] ?? 1, highest + 1);
			db.Tables.Add(table);
		}

		foreach (var (table, column) in db.Tables.SelectMany(table => table.Columns.Select(column => (table, column))).ToList()) {
			if (column.References is not null) {
				column.References = db.Table(column.References)?.Name;
			}
		}

		DbKeys.Restore(db, root);
		return db;
	}

	private static DateTime ReadDate(JsonNode? node) {
		return DateTime.TryParse((string?)node, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var date)
			? date
			: DateTime.UtcNow;
	}
}

public sealed record DbFileInfo(string Name, string Path, long Bytes, DateTime Modified);

// The databases the Core calls work on. Files are kept in memory once read
// and written back after every change (no "unsaved" state to lose when a
// Shell restarts). Each call checks the file first: a change made by another
// Shell (or by hand) is read again, and a change takes a lock that every
// Shell on this computer shares, so two windows can't write over each other.
public sealed partial class DatabaseService(string root) {
	public const string Extension = ".adb";

	private readonly ConcurrentDictionary<string, Entry> entries = new(StringComparer.OrdinalIgnoreCase);

	// Where databases go when a name (not a path) is given.
	public string Folder { get; } = Path.Combine(root, "databases");

	private sealed class Entry {
		public readonly object Gate = new();
		public DbDatabase? Db;
		public long Stamp;
	}

	// A name or a path, as the full path of the file: no folder means the
	// databases folder, no extension means ".adb", nothing at all "Database.adb".
	public string Resolve(string? file) {
		var text = string.IsNullOrWhiteSpace(file) ? "Database" : file.Trim().Trim('"');

		if (text.IndexOfAny(Path.GetInvalidPathChars()) >= 0) {
			throw new DatabaseException($"'{text}' isn't a usable file name.");
		}

		var full = Path.GetFullPath(text, Folder);
		return Path.GetExtension(full).Length == 0 ? full + Extension : full;
	}

	public IReadOnlyList<DbFileInfo> Files() {
		if (!Directory.Exists(Folder)) {
			return [];
		}

		return [.. Directory.EnumerateFiles(Folder, "*" + Extension)
			.Select(path => new FileInfo(path))
			.OrderBy(info => info.Name, StringComparer.OrdinalIgnoreCase)
			.Select(info => new DbFileInfo(info.Name, info.FullName, info.Length, info.LastWriteTime))];
	}

	public bool Exists(string? file) => File.Exists(Resolve(file));

	// Reads: the action sees the database as the file has it now.
	public T Read<T>(string? file, Func<DbDatabase, T> action) {
		var path = Resolve(file);
		var entry = entries.GetOrAdd(path, _ => new Entry());

		lock (entry.Gate) {
			return action(Fresh(path, entry));
		}
	}

	// Changes: the action changes the database; if it throws, nothing is kept
	// (the half-changed copy is dropped and the file stays as it was), else
	// the file is written before this returns.
	public T Write<T>(string? file, Func<DbDatabase, T> action) {
		var path = Resolve(file);
		var entry = entries.GetOrAdd(path, _ => new Entry());

		lock (entry.Gate) {
			using var guard = Lock(path);
			var db = Fresh(path, entry);

			try {
				var result = action(db);
				DbKeys.Prune(db);
				db.Modified = DateTime.UtcNow;
				Store(path, db, entry);
				return result;
			}
			catch {
				entry.Db = null;
				throw;
			}
		}
	}

	// A new database file. Fails when there's one already, unless overwrite.
	public string Create(string? file, string? name, bool sample, bool overwrite) {
		var path = Resolve(file);
		var entry = entries.GetOrAdd(path, _ => new Entry());

		lock (entry.Gate) {
			using var guard = Lock(path);

			if (File.Exists(path) && !overwrite) {
				throw new DatabaseException($"There's already a database at {path}.");
			}

			var title = string.IsNullOrWhiteSpace(name) ? Path.GetFileNameWithoutExtension(path) : name.Trim();
			Store(path, sample ? DbSample.Build(title) : new DbDatabase { Name = title }, entry);
			return path;
		}
	}

	// The whole file made again from what build gives (the database as it should be now): one write, and
	// nothing of what was there kept but when it was created. build runs under the file's lock; if it
	// throws, the file stays as it was. When the result is the file as it is already (timestamps aside)
	// nothing is written, so a database rebuilt from the application's state often doesn't touch the disk
	// (Changed = false).
	public (string Path, bool Changed) Replace(string? file, Func<DbDatabase> build) {
		var path = Resolve(file);
		var entry = entries.GetOrAdd(path, _ => new Entry());

		lock (entry.Gate) {
			using var guard = Lock(path);
			var db = build();
			DbDatabase? before = null;

			if (File.Exists(path)) {
				try {
					before = Fresh(path, entry);
				}
				catch (DatabaseException) {
					// A file that isn't a database any more is replaced.
				}
			}

			if (before is not null) {
				db.Created = before.Created;
				db.Modified = before.Modified;

				if (File.ReadAllBytes(path).AsSpan().SequenceEqual(DbFile.Serialize(db))) {
					return (path, false);
				}
			}

			db.Modified = DateTime.UtcNow;
			Store(path, db, entry);
			return (path, true);
		}
	}

	// Writes a copy to another file (and returns its path); the database keeps its content.
	public string SaveAs(string? file, string? to, bool overwrite) {
		var target = Resolve(to);

		if (string.Equals(target, Resolve(file), StringComparison.OrdinalIgnoreCase)) {
			throw new DatabaseException("That's the file already open: pick another name.");
		}

		var bytes = Read(file, DbFile.Serialize);
		var entry = entries.GetOrAdd(target, _ => new Entry());

		lock (entry.Gate) {
			using var guard = Lock(target);

			if (File.Exists(target) && !overwrite) {
				throw new DatabaseException($"There's already a database at {target}.");
			}

			Store(target, DbFile.Parse(Encoding.UTF8.GetString(bytes)), entry);
			return target;
		}
	}

	// Writes the file again as it is (a copy of the one before goes to .bak).
	public void Flush(string? file) {
		Write<object?>(file, _ => null);
	}

	private static long StampOf(string path) {
		var info = new FileInfo(path);
		return info.LastWriteTimeUtc.Ticks ^ (info.Length << 1);
	}

	private static DbDatabase Fresh(string path, Entry entry) {
		if (!File.Exists(path)) {
			entry.Db = null;
			throw new DatabaseException($"There's no database at {path}.");
		}

		var stamp = StampOf(path);

		if (entry.Db is null || entry.Stamp != stamp) {
			entry.Db = DbFile.Load(path);
			entry.Stamp = stamp;
		}

		return entry.Db;
	}

	private static void Store(string path, DbDatabase db, Entry entry) {
		DbFile.Save(db, path);
		entry.Db = db;
		entry.Stamp = StampOf(path);
	}

	// One lock per file, shared by every process of this user (a named mutex).
	private static IDisposable Lock(string path) {
		Mutex? mutex = null;

		try {
			var hash = Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(path.ToLowerInvariant())))[..16];
			mutex = new Mutex(false, "Alexander.Database." + hash);

			bool taken;

			try {
				taken = mutex.WaitOne(TimeSpan.FromSeconds(15));
			}
			catch (AbandonedMutexException) {
				taken = true;
			}

			if (!taken) {
				mutex.Dispose();
				throw new DatabaseException("Another Alexander window has been changing this database for a while: try again in a moment.");
			}

			return new Release(mutex);
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or WaitHandleCannotBeOpenedException) {
			mutex?.Dispose();
			return new Release(null);
		}
	}

	private sealed class Release(Mutex? mutex) : IDisposable {
		public void Dispose() {
			if (mutex is not null) {
				try {
					mutex.ReleaseMutex();
				}
				catch (ApplicationException) {
					// Not ours any more.
				}

				mutex.Dispose();
			}
		}
	}
}
