using System.Text;
using System.Text.Json.Nodes;

using Alexander.Services.AI;
using Alexander.Shared;

namespace Alexander.Services.Connections;

// What Alexander keeps about the outside services it talks to (the Services panel's tabs), under
// %AppData%\Alexander\connections - never inside the repositories, never in a .wrk file, a document or a log:
//   * ConnectionVault: secrets and sensitive data (a router's access token, the filtered bank page), each its own file,
//     encrypted for this Windows account only (DPAPI, the same KeyProtection the AI keys use). Without Windows' protection
//     nothing is saved (a refusal with the reason), never a plain copy.
//   * ConnectionConfig: the plain, harmless settings (a router's address, the receiver's port, how long page data is kept).
public sealed class ConnectionVault(AppPaths paths) {
	private readonly object gate = new();

	public string Folder => Path.Combine(paths.GlobalRoot, "connections");

	public static bool IsAvailable => KeyProtection.IsAvailable;

	private string FileFor(string name) => Path.Combine(Folder, Safe(name) + ".bin");

	// Letters, digits and dashes only: a name never reaches outside the folder.
	private static string Safe(string name) {
		var text = new string([.. name.Where(letter => char.IsAsciiLetterOrDigit(letter) || letter is '-' or '.')]).Replace("..", "", StringComparison.Ordinal);

		if (text.Length == 0) {
			throw new ArgumentException("A vault entry needs a name.", nameof(name));
		}

		return text;
	}

	public void Save(string name, string text) {
		if (!IsAvailable) {
			throw new InvalidOperationException("Saving this needs Windows' per-user data protection, which isn't available here. Nothing was saved.");
		}

		var stored = KeyProtection.Protect(text);
		var path = FileFor(name);
		var temporary = $"{path}.{Guid.NewGuid():N}.tmp";

		lock (gate) {
			Directory.CreateDirectory(Folder);
			File.WriteAllText(temporary, stored, Encoding.ASCII);
			File.Move(temporary, path, overwrite: true);
		}
	}

	// The text, or null when there is none (or it can't be read by this account).
	public string? Load(string name) {
		try {
			lock (gate) {
				var path = FileFor(name);
				return File.Exists(path) ? KeyProtection.Unprotect(File.ReadAllText(path, Encoding.ASCII).Trim()) : null;
			}
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or FormatException or System.ComponentModel.Win32Exception or PlatformNotSupportedException) {
			return null;
		}
	}

	public bool Exists(string name) {
		return File.Exists(FileFor(name));
	}

	public DateTimeOffset? WrittenAt(string name) {
		var path = FileFor(name);
		return File.Exists(path) ? new DateTimeOffset(File.GetLastWriteTimeUtc(path), TimeSpan.Zero) : null;
	}

	public void Delete(string name) {
		try {
			lock (gate) {
				var path = FileFor(name);

				if (File.Exists(path)) {
					File.Delete(path);
				}
			}
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
			throw new InvalidOperationException($"Couldn't remove '{name}': {exception.Message}");
		}
	}
}

public sealed class ConnectionConfig(AppPaths paths) {
	public const int DefaultPort = 47631;

	private readonly object gate = new();

	public string Folder => Path.Combine(paths.GlobalRoot, "connections");

	private string FilePath => Path.Combine(Folder, "settings.json");

	private JsonObject Load() {
		try {
			return File.Exists(FilePath) ? JsonNode.Parse(File.ReadAllText(FilePath)) as JsonObject ?? [] : [];
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Text.Json.JsonException) {
			return [];
		}
	}

	private void Save(JsonObject root) {
		Directory.CreateDirectory(Folder);
		var temporary = $"{FilePath}.{Guid.NewGuid():N}.tmp";
		File.WriteAllText(temporary, root.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
		File.Move(temporary, FilePath, overwrite: true);
	}

	public string? RouterAddress(string id) {
		lock (gate) {
			return Load()["routers"] is JsonObject routers && routers[id] is JsonValue value && value.TryGetValue<string>(out var address) && address.Length > 0 ? address : null;
		}
	}

	public void SetRouterAddress(string id, string? address) {
		lock (gate) {
			var root = Load();
			var routers = root["routers"] as JsonObject ?? [];

			if (address is null) {
				routers.Remove(id);
			} else {
				routers[id] = address;
			}

			root["routers"] = routers;
			Save(root);
		}
	}

	// The page reader's receiver listens on 127.0.0.1 at this port (the Chrome extension's manifest names the same one).
	public int PagePort {
		get {
			lock (gate) {
				return Load()["pagePort"] is JsonValue value && value.TryGetValue<int>(out var port) && port is > 1024 and < 65536 ? port : DefaultPort;
			}
		}
	}

	// Days a page profile's data is kept before it is dropped; the profile's own default when nothing is set.
	public int RetentionDays(string profile, int fallback) {
		lock (gate) {
			return Load()["retentionDays"] is JsonObject days && days[profile] is JsonValue value && value.TryGetValue<int>(out var number) && number is >= 1 and <= 365 ? number : fallback;
		}
	}

	// Where to ping to tell "the gateway is up but the internet isn't" from "everything is up" (public addresses: ICMP only).
	public IReadOnlyList<string> NetTargets {
		get {
			lock (gate) {
				if (Load()["netTargets"] is JsonArray array) {
					var list = array.Select(item => item is JsonValue value && value.TryGetValue<string>(out var text) ? text : "").Where(text => System.Net.IPAddress.TryParse(text, out _)).Take(4).ToList();

					if (list.Count > 0) {
						return list;
					}
				}

				return ["1.1.1.1", "8.8.8.8"];
			}
		}
	}
}
