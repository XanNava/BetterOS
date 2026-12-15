using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Alexander.Services.Connections;

// The page reader's Alexander side. A small Chrome extension (Alexander.UI.Browser\page-reader) reads the page the user
// has open - a bank, a utility - keeps only a whitelist of fields (balances, recent transactions, an amount due ...) and
// posts them here, to 127.0.0.1 only. This file is what stands between that post and anything stored:
//   * PageDataReceiver: a tiny HTTP server on 127.0.0.1 (fixed port, ConnectionConfig.PagePort). Off until the user makes
//     a token; then it checks the Host header (no DNS-rebinding), refuses a browser page's Origin (only the extension's),
//     checks the bearer token (kept only as a salted hash, compared in constant time), size-limits the body, and
//     rate-limits (and pauses after bad tokens).
//   * PageDataFilter: whatever arrives is cut down AGAIN to the whitelist of its profile - unknown keys dropped, text
//     clipped, anything shaped like an account / routing / card number masked to its last 4, e-mails and phone numbers
//     removed - so even a changed or hostile extension cannot make Alexander keep more than the whitelist.
//   * PageDataStore: the result, encrypted for this Windows account (ConnectionVault), with an expiry (a few days by
//     default) after which it is deleted; the Services tab has a button that deletes it now.
// Read-only throughout: nothing here ever clicks, submits, transfers or pays; there is no call that sends anything out.
public sealed record PageProfile(string Id, string Label, int RetentionDays);

public static class PageProfiles {
	public static IReadOnlyList<PageProfile> All { get; } = [
		new("umpqua", "Umpqua Bank", 3),
		new("electricity", "Electricity", 14),
		new("water", "Water", 14),
		new("garbage", "Garbage", 14),
		new("comcast", "Comcast outage page", 2)
	];

	public static PageProfile? Find(string? id) {
		return All.FirstOrDefault(profile => profile.Id.Equals(id?.Trim(), StringComparison.OrdinalIgnoreCase));
	}
}

public static class PageDataFilter {
	private static readonly Regex Email = new(@"[A-Za-z0-9._%+\-]+@[A-Za-z0-9.\-]+\.[A-Za-z]{2,}", RegexOptions.Compiled);
	private static readonly Regex Phone = new(@"\(?\b\d{3}\)?[-. ]\d{3}[-. ]\d{4}\b", RegexOptions.Compiled);
	private static readonly Regex Spaced = new(@"\d(?:[ -]?\d){11,}", RegexOptions.Compiled);
	private static readonly Regex Long = new(@"\d{8,}", RegexOptions.Compiled);

	// Text that is safe to keep: no control characters, e-mails and phone numbers gone, long number runs masked, clipped.
	public static string Scrub(string? text, int max) {
		var flat = Regex.Replace(new string([.. (text ?? "").Where(letter => !char.IsControl(letter) || letter is '\t' or '\n')]), @"\s+", " ").Trim();
		flat = Email.Replace(flat, "(email)");
		flat = Phone.Replace(flat, "(phone)");
		flat = Spaced.Replace(flat, match => MaskDigits(match.Value));
		flat = Long.Replace(flat, match => MaskDigits(match.Value));
		return flat.Length <= max ? flat : flat[..(max - 1)] + "…";
	}

	private static string MaskDigits(string run) {
		var digits = new string([.. run.Where(char.IsAsciiDigit)]);
		return "••••" + (digits.Length >= 4 ? digits[^4..] : digits);
	}

	private static string? Text(JsonNode? node, int max) {
		var value = node is JsonValue json && json.TryGetValue<string>(out var text) ? text : AsDecimal(node) is { } amount ? amount.ToString(CultureInfo.InvariantCulture) : null;
		var clean = value is null ? "" : Scrub(value, max);
		return clean.Length == 0 ? null : clean;
	}

	// A JSON number of any kind (parsed text or built in code) as a decimal.
	private static decimal? AsDecimal(JsonNode? node) {
		if (node is not JsonValue value) {
			return null;
		}

		if (value.TryGetValue<decimal>(out var exact)) {
			return exact;
		}

		if (value.TryGetValue<double>(out var real) && double.IsFinite(real) && Math.Abs(real) < 1e12) {
			return (decimal)real;
		}

		if (value.TryGetValue<long>(out var whole)) {
			return whole;
		}

		return value.TryGetValue<int>(out var small) ? small : null;
	}

	// A money amount or a quantity: a JSON number or text like "$1,234.56", "(12.00)" or "-3.5"; two decimals, within a billion.
	private static decimal? Number(JsonNode? node) {
		decimal parsed;

		if (AsDecimal(node) is { } direct) {
			parsed = direct;
		} else if (node is JsonValue text && text.TryGetValue<string>(out var raw) && raw.Length <= 40) {
			var negative = raw.Contains('(', StringComparison.Ordinal) || raw.TrimStart().StartsWith('-') || raw.Contains("−", StringComparison.Ordinal);
			var digits = Regex.Replace(raw, @"[^0-9.]", "");

			if (digits.Length == 0 || !decimal.TryParse(digits, NumberStyles.Number, CultureInfo.InvariantCulture, out parsed)) {
				return null;
			}

			parsed = negative ? -parsed : parsed;
		} else {
			return null;
		}

		return Math.Abs(parsed) < 1_000_000_000m ? Math.Round(parsed, 2) : null;
	}

	private static string? Date(JsonNode? node) {
		var raw = Text(node, 24);

		if (raw is null) {
			return null;
		}

		if (DateTime.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) && date.Year is >= 2000 and <= 2100) {
			return date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
		}

		return Regex.IsMatch(raw, @"^[A-Za-z0-9 ,/\-]{1,24}$") ? raw : null;
	}

	// "••1234" from whatever the page showed, or null when it didn't show four digits.
	private static string? Mask(JsonNode? node) {
		var raw = node is JsonValue json && json.TryGetValue<string>(out var text) ? text : null;

		if (raw is null) {
			return null;
		}

		var digits = new string([.. raw.Where(char.IsAsciiDigit)]);
		return digits.Length >= 4 ? "••" + digits[^4..] : null;
	}

	private static void Put(JsonObject target, string key, string? value) {
		if (value is not null) {
			target[key] = value;
		}
	}

	private static void Put(JsonObject target, string key, decimal? value) {
		if (value is { } number) {
			target[key] = number;
		}
	}

	// The whitelist of each profile. Returns only what the profile allows; throws when nothing usable is left.
	public static JsonObject Clean(string profile, JsonObject? data) {
		if (data is null) {
			throw new InvalidOperationException("The post has no data.");
		}

		var result = new JsonObject();

		switch (profile) {
			case "umpqua":
				var accounts = new JsonArray();

				foreach (var item in (data["accounts"] as JsonArray ?? []).OfType<JsonObject>().Take(12)) {
					var account = new JsonObject();
					Put(account, "name", Text(item["name"], 60));
					Put(account, "mask", Mask(item["mask"]) ?? Mask(item["name"]));
					Put(account, "balance", Number(item["balance"]));
					Put(account, "available", Number(item["available"]));

					if (account.Count > 0) {
						accounts.Add(account);
					}
				}

				var transactions = new JsonArray();

				foreach (var item in (data["transactions"] as JsonArray ?? []).OfType<JsonObject>().Take(60)) {
					var transaction = new JsonObject();
					Put(transaction, "date", Date(item["date"]));
					Put(transaction, "description", Text(item["description"], 80));
					Put(transaction, "amount", Number(item["amount"]));

					if (transaction["amount"] is not null) {
						transactions.Add(transaction);
					}
				}

				if (accounts.Count > 0) {
					result["accounts"] = accounts;
				}

				if (transactions.Count > 0) {
					result["transactions"] = transactions;
				}

				break;

			case "electricity" or "water":
				Put(result, "amountDue", Number(data["amountDue"]));
				Put(result, "dueDate", Date(data["dueDate"]));
				Put(result, "lastBill", Number(data["lastBill"]));
				Put(result, "statementDate", Date(data["statementDate"]));

				if (data["usage"] is JsonObject usage && Number(usage["value"]) is { } amount) {
					var unit = Regex.Replace(Text(usage["unit"], 12) ?? "", @"[^A-Za-z³ ]", "");
					result["usage"] = new JsonObject { ["value"] = amount, ["unit"] = unit };
				}

				break;

			case "garbage":
				Put(result, "nextPickup", Date(data["nextPickup"]));
				Put(result, "serviceDay", Text(data["serviceDay"], 12));
				Put(result, "note", Text(data["note"], 120));
				var items = new JsonArray();

				foreach (var entry in (data["items"] as JsonArray ?? []).Take(6)) {
					if (Text(entry, 30) is { } name) {
						items.Add(name);
					}
				}

				if (items.Count > 0) {
					result["items"] = items;
				}

				break;

			case "comcast":
				Put(result, "status", Text(data["status"], 120));
				var messages = new JsonArray();

				foreach (var entry in (data["messages"] as JsonArray ?? []).Take(3)) {
					if (Text(entry, 200) is { } line) {
						messages.Add(line);
					}
				}

				if (messages.Count > 0) {
					result["messages"] = messages;
				}

				break;

			default:
				throw new InvalidOperationException($"There is no page profile '{profile}'.");
		}

		if (result.Count == 0) {
			throw new InvalidOperationException("Nothing usable was left after filtering (none of the fields this profile keeps was in the post).");
		}

		return result;
	}

	public static string? Host(JsonNode? node) {
		var text = node is JsonValue value && value.TryGetValue<string>(out var raw) ? raw.Trim().ToLowerInvariant() : null;
		return text is { Length: > 0 and <= 100 } && Regex.IsMatch(text, @"^[a-z0-9.\-]+$") ? text : null;
	}
}

// The token the extension presents. Only a salted hash is kept (a token cannot be read back: a lost one is replaced).
public sealed class PageDataToken(ConnectionConfig config) {
	private readonly object gate = new();

	private string FilePath => Path.Combine(config.Folder, "pagedata-token.json");

	private JsonObject? Read() {
		try {
			return File.Exists(FilePath) ? JsonNode.Parse(File.ReadAllText(FilePath)) as JsonObject : null;
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException) {
			return null;
		}
	}

	public bool IsSet => Read() is { } file && file["hash"] is not null;

	public DateTimeOffset? CreatedAt => Read()?["created"] is JsonValue value && value.TryGetValue<string>(out var text) && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var at) ? at : null;

	// A new token (the only time it exists in the open): the old one stops working.
	public string Create() {
		var token = "alx_" + Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
		var salt = RandomNumberGenerator.GetBytes(16);

		lock (gate) {
			Directory.CreateDirectory(config.Folder);
			var file = new JsonObject { ["salt"] = Convert.ToBase64String(salt), ["hash"] = Convert.ToBase64String(Hash(salt, token)), ["created"] = DateTimeOffset.Now.ToString("o") };
			var temporary = $"{FilePath}.{Guid.NewGuid():N}.tmp";
			File.WriteAllText(temporary, file.ToJsonString());
			File.Move(temporary, FilePath, overwrite: true);
		}

		return token;
	}

	public bool Verify(string? presented) {
		if (string.IsNullOrEmpty(presented) || presented.Length > 200 || Read() is not { } file
			|| file["salt"]?.GetValue<string>() is not { } salt || file["hash"]?.GetValue<string>() is not { } hash) {

			return false;
		}

		try {
			return CryptographicOperations.FixedTimeEquals(Hash(Convert.FromBase64String(salt), presented), Convert.FromBase64String(hash));
		}
		catch (FormatException) {
			return false;
		}
	}

	public void Clear() {
		lock (gate) {
			if (File.Exists(FilePath)) {
				File.Delete(FilePath);
			}
		}
	}

	private static byte[] Hash(byte[] salt, string token) {
		return SHA256.HashData([.. salt, .. Encoding.UTF8.GetBytes(token)]);
	}
}

public sealed class PageDataStore(ConnectionVault vault, ConnectionConfig config) {
	private static string Name(string profile) => "pagedata-" + profile;

	public void Save(PageProfile profile, string? host, JsonObject cleaned) {
		var now = DateTimeOffset.Now;

		var record = new JsonObject {
			["profile"] = profile.Id,
			["host"] = host,
			["receivedAt"] = now.ToString("o"),
			["expiresAt"] = now.AddDays(config.RetentionDays(profile.Id, profile.RetentionDays)).ToString("o"),
			["data"] = cleaned
		};

		vault.Save(Name(profile.Id), record.ToJsonString());
	}

	// What is kept for the profile, or null when there is nothing (or it has expired - then it is deleted now).
	public JsonObject? Get(string profile) {
		if (vault.Load(Name(profile)) is not { } text) {
			return null;
		}

		try {
			if (JsonNode.Parse(text) is not JsonObject record) {
				return null;
			}

			if (record["expiresAt"] is JsonValue expires && expires.TryGetValue<string>(out var until)
				&& DateTimeOffset.TryParse(until, CultureInfo.InvariantCulture, DateTimeStyles.None, out var at) && at <= DateTimeOffset.Now) {

				vault.Delete(Name(profile));
				return null;
			}

			return record;
		}
		catch (JsonException) {
			return null;
		}
	}

	public void Clear(string? profile) {
		foreach (var item in PageProfiles.All.Where(item => profile is null || item.Id.Equals(profile, StringComparison.OrdinalIgnoreCase))) {
			vault.Delete(Name(item.Id));
		}
	}

	public JsonArray Summary() {
		var list = new JsonArray();

		foreach (var profile in PageProfiles.All) {
			var record = Get(profile.Id);

			list.Add(new JsonObject {
				["id"] = profile.Id,
				["label"] = profile.Label,
				["hasData"] = record is not null,
				["receivedAt"] = record?["receivedAt"]?.DeepClone(),
				["expiresAt"] = record?["expiresAt"]?.DeepClone(),
				["retentionDays"] = config.RetentionDays(profile.Id, profile.RetentionDays)
			});
		}

		return list;
	}
}

public sealed class PageDataReceiver(ConnectionConfig config, PageDataToken token, PageDataStore store) : IDisposable {
	private const int MaxBody = 64 * 1024;
	private const int MaxHeaders = 8 * 1024;

	private readonly object gate = new();
	private readonly Queue<DateTimeOffset> recent = new();
	private CancellationTokenSource? stop;
	private Task? loop;
	private TcpListener? listener;
	private int badTokens;
	private DateTimeOffset badSince = DateTimeOffset.MinValue;
	private DateTimeOffset pausedUntil = DateTimeOffset.MinValue;

	public bool Listening => listener is not null;

	public int Port => config.PagePort;

	public string? LastError { get; private set; }

	public DateTimeOffset? LastReceived { get; private set; }

	// Opt-in: nothing listens until a token exists. Safe to call as often as you like.
	public void EnsureStarted() {
		if (!token.IsSet) {
			return;
		}

		lock (gate) {
			if (loop is not null) {
				return;
			}

			stop = new CancellationTokenSource();
			var cancel = stop.Token;
			loop = Task.Run(() => RunAsync(cancel));
		}
	}

	public void Stop() {
		lock (gate) {
			stop?.Cancel();
			listener?.Stop();
			listener = null;
			loop = null;
			stop = null;
		}
	}

	public void Dispose() {
		Stop();
	}

	// Another Shell may hold the port (only one can); this one tries again every 15 seconds, so it takes over when that one closes.
	private async Task RunAsync(CancellationToken cancellationToken) {
		while (!cancellationToken.IsCancellationRequested) {
			TcpListener? trying = null;

			try {
				trying = new TcpListener(IPAddress.Loopback, config.PagePort) { ExclusiveAddressUse = true };
				trying.Start(8);
				lock (gate) {
					listener = trying;
				}

				LastError = null;

				while (!cancellationToken.IsCancellationRequested) {
					var client = await trying.AcceptTcpClientAsync(cancellationToken);
					_ = Task.Run(() => HandleAsync(client, cancellationToken), CancellationToken.None);
				}
			}
			catch (OperationCanceledException) {
				break;
			}
			catch (SocketException exception) {
				LastError = exception.SocketErrorCode == SocketError.AddressAlreadyInUse
					? $"Port {config.PagePort} is held by another Alexander Shell (or another program); trying again."
					: $"Can't listen on 127.0.0.1:{config.PagePort}: {exception.Message}";
			}
			catch (ObjectDisposedException) {
				break;
			}
			finally {
				lock (gate) {
					if (ReferenceEquals(listener, trying)) {
						listener = null;
					}
				}

				trying?.Stop();
			}

			try {
				await Task.Delay(TimeSpan.FromSeconds(15), cancellationToken);
			}
			catch (OperationCanceledException) {
				break;
			}
		}
	}

	private sealed record Request(string Method, string Path, Dictionary<string, string> Headers, byte[] Body);

	private async Task HandleAsync(TcpClient client, CancellationToken cancellationToken) {
		using (client) {
			try {
				client.ReceiveTimeout = client.SendTimeout = 5000;
				await using var stream = client.GetStream();
				using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
				limit.CancelAfter(TimeSpan.FromSeconds(8));

				var (status, body) = await HandleRequestAsync(stream, limit.Token);
				var bytes = Encoding.UTF8.GetBytes(body.ToJsonString());

				var head = $"HTTP/1.1 {status} {Reason(status)}\r\nContent-Type: application/json; charset=utf-8\r\nContent-Length: {bytes.Length}\r\nCache-Control: no-store\r\nX-Content-Type-Options: nosniff\r\nConnection: close\r\n\r\n";
				await stream.WriteAsync(Encoding.ASCII.GetBytes(head), limit.Token);
				await stream.WriteAsync(bytes, limit.Token);
				await stream.FlushAsync(limit.Token);
			}
			catch (Exception exception) when (exception is IOException or SocketException or OperationCanceledException or ObjectDisposedException or InvalidOperationException) {
				// A client that went away, or was too slow: nothing to answer.
			}
		}
	}

	private static string Reason(int status) => status switch {
		200 => "OK",
		400 => "Bad Request",
		401 => "Unauthorized",
		403 => "Forbidden",
		404 => "Not Found",
		405 => "Method Not Allowed",
		411 => "Length Required",
		413 => "Payload Too Large",
		429 => "Too Many Requests",
		_ => "Error"
	};

	private static JsonObject Error(string message) => new() { ["ok"] = false, ["error"] = message };

	private async Task<(int Status, JsonObject Body)> HandleRequestAsync(NetworkStream stream, CancellationToken cancellationToken) {
		Request? request;

		try {
			request = await ReadAsync(stream, cancellationToken);
		}
		catch (InvalidDataException exception) {
			return (exception.Message.Contains("large", StringComparison.OrdinalIgnoreCase) ? 413 : 400, Error(exception.Message));
		}

		if (request is null) {
			return (400, Error("Not a request."));
		}

		// Only a request meant for this port by name: a web page tricked into resolving another name to 127.0.0.1 is turned away.
		if (!request.Headers.TryGetValue("host", out var host) || !host.Equals($"127.0.0.1:{config.PagePort}", StringComparison.OrdinalIgnoreCase)) {
			return (400, Error("Wrong Host header."));
		}

		// A browser page always sends its own Origin; only the extension's is let in (the extension may send none).
		if (request.Headers.TryGetValue("origin", out var origin) && !origin.StartsWith("chrome-extension://", StringComparison.Ordinal)) {
			return (403, Error("Not allowed from a web page."));
		}

		if (request.Method == "OPTIONS") {
			return (403, Error("No cross-site access."));
		}

		var now = DateTimeOffset.Now;

		lock (gate) {
			while (recent.Count > 0 && now - recent.Peek() > TimeSpan.FromMinutes(1)) {
				recent.Dequeue();
			}

			if (now < pausedUntil || recent.Count >= 60) {
				return (429, Error("Too many requests; wait a minute."));
			}

			recent.Enqueue(now);
		}

		var presented = request.Headers.TryGetValue("authorization", out var auth) && auth.StartsWith("Bearer ", StringComparison.Ordinal) ? auth[7..].Trim() : null;

		if (!token.Verify(presented)) {
			lock (gate) {
				if (now - badSince > TimeSpan.FromMinutes(1)) {
					badSince = now;
					badTokens = 0;
				}

				if (++badTokens >= 5) {
					pausedUntil = now.AddMinutes(1);
				}
			}

			return (401, Error("The token is wrong or has been replaced: paste Alexander's current one into the extension."));
		}

		if (request.Method == "GET" && request.Path == "/v1/ping") {
			return (200, new JsonObject { ["ok"] = true, ["app"] = "Alexander", ["profiles"] = new JsonArray([.. PageProfiles.All.Select(profile => (JsonNode?)JsonValue.Create(profile.Id))]) });
		}

		if (request.Method == "POST" && request.Path == "/v1/page") {
			return Accept(request);
		}

		return (request.Path is "/v1/ping" or "/v1/page" ? 405 : 404, Error("Unknown request."));
	}

	private (int Status, JsonObject Body) Accept(Request request) {
		if (!request.Headers.TryGetValue("content-type", out var type) || !type.Contains("application/json", StringComparison.OrdinalIgnoreCase)) {
			return (400, Error("The post must be JSON."));
		}

		JsonObject? envelope;

		try {
			envelope = JsonNode.Parse(request.Body, null, new JsonDocumentOptions { MaxDepth = 8 }) as JsonObject;
		}
		catch (JsonException) {
			return (400, Error("The post isn't valid JSON."));
		}

		if (envelope is null || PageProfiles.Find(envelope["profile"] is JsonValue name && name.TryGetValue<string>(out var id) ? id : null) is not { } profile) {
			return (400, Error("The post names no known profile."));
		}

		try {
			var cleaned = PageDataFilter.Clean(profile.Id, envelope["data"] as JsonObject);
			store.Save(profile, PageDataFilter.Host(envelope["host"]), cleaned);
			LastReceived = DateTimeOffset.Now;

			return (200, new JsonObject {
				["ok"] = true,
				["profile"] = profile.Id,
				["kept"] = new JsonObject(cleaned.Select(pair => new KeyValuePair<string, JsonNode?>(pair.Key, pair.Value is JsonArray array ? array.Count : 1)))
			});
		}
		catch (InvalidOperationException exception) {
			return (400, Error(exception.Message));
		}
	}

	// Request line, headers (at most MaxHeaders bytes) and a body of the length it says (at most MaxBody). No chunked bodies, no keep-alive.
	private static async Task<Request?> ReadAsync(NetworkStream stream, CancellationToken cancellationToken) {
		var buffer = new byte[MaxHeaders + MaxBody + 16];
		var total = 0;
		var headerEnd = -1;

		while (headerEnd < 0) {
			if (total >= MaxHeaders) {
				throw new InvalidDataException("Headers too large.");
			}

			var read = await stream.ReadAsync(buffer.AsMemory(total, Math.Min(2048, MaxHeaders - total)), cancellationToken);

			if (read == 0) {
				return null;
			}

			total += read;
			headerEnd = IndexOfHeaderEnd(buffer, total);
		}

		var lines = Encoding.ASCII.GetString(buffer, 0, headerEnd).Split("\r\n");
		var first = lines[0].Split(' ');

		if (first.Length != 3 || !first[2].StartsWith("HTTP/1.", StringComparison.Ordinal)) {
			return null;
		}

		var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

		foreach (var line in lines.Skip(1).Take(40)) {
			var colon = line.IndexOf(':', StringComparison.Ordinal);

			if (colon > 0) {
				headers[line[..colon].Trim()] = line[(colon + 1)..].Trim();
			}
		}

		if (headers.ContainsKey("transfer-encoding")) {
			throw new InvalidDataException("Chunked bodies aren't accepted.");
		}

		var length = 0;

		if (headers.TryGetValue("content-length", out var text)) {
			if (!int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out length) || length < 0) {
				throw new InvalidDataException("Bad Content-Length.");
			}

			if (length > MaxBody) {
				throw new InvalidDataException("The body is too large (64 KB at most).");
			}
		} else if (first[0] == "POST") {
			throw new InvalidDataException("A POST needs a Content-Length.");
		}

		var bodyStart = headerEnd + 4;

		while (total - bodyStart < length) {
			var read = await stream.ReadAsync(buffer.AsMemory(total, Math.Min(4096, buffer.Length - total)), cancellationToken);

			if (read == 0) {
				throw new InvalidDataException("The body ended early.");
			}

			total += read;
		}

		return new Request(first[0], first[1].Split('?')[0], headers, buffer[bodyStart..(bodyStart + length)]);
	}

	private static int IndexOfHeaderEnd(byte[] buffer, int count) {
		for (var index = 0; index + 3 < count; index++) {
			if (buffer[index] == 13 && buffer[index + 1] == 10 && buffer[index + 2] == 13 && buffer[index + 3] == 10) {
				return index;
			}
		}

		return -1;
	}
}
