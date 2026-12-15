using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Alexander.Services.Connections;

// "Is the connection (Comcast) up?", measured from this PC with no login and no account data: ping the default gateway,
// then a few public addresses (ICMP only - what is sent is an empty echo). The difference is the point:
//   ok          the internet answers
//   slow        it answers, but slowly or with some lost
//   outage      the gateway answers but the internet doesn't: most likely the provider (Comcast) is down
//   gateway-down  not even the gateway answers: a local problem (cable, Wi-Fi, the box itself)
//   offline     this PC has no network connection at all
// Every check is kept (net-history.json under %AppData%\Alexander\connections, 24 h of them) so the panel can say how
// long an outage has lasted and the uptime of the day. The panel asks every couple of minutes while it is open.
public sealed record NetCheck(
	string State,
	string Headline,
	string? Gateway,
	int? GatewayMs,
	int? InternetMs,
	string CheckedAt,
	double? Uptime24h,
	int Samples24h,
	string? OutageSince,
	string? LastOutageFrom,
	int? LastOutageMinutes,
	IReadOnlyList<string> Recent);

public sealed class NetHealth(ConnectionConfig config) {
	private const int Keep = 720;

	private static readonly object Gate = new();

	private string HistoryPath => Path.Combine(config.Folder, "net-history.json");

	public async Task<NetCheck> CheckAsync(CancellationToken cancellationToken) {
		var gateway = DefaultGateway();
		int? gatewayMs = null;
		int? internetMs = null;

		if (gateway is not null) {
			gatewayMs = await BestPingAsync([gateway.ToString()], 1500, 2, cancellationToken);
		}

		if (gateway is not null) {
			internetMs = await BestPingAsync(config.NetTargets, 2000, 2, cancellationToken);

			// Some networks drop pings: a quick TCP connect to the first address tells apart "no ICMP" from "no internet".
			if (internetMs is null && await CanConnectAsync(config.NetTargets[0], 443, cancellationToken)) {
				internetMs = 0;
			}
		}

		var (state, headline) = Classify(gateway, gatewayMs, internetMs);
		var now = DateTimeOffset.Now;

		return Record(new Sample(now.ToString("o"), state, gatewayMs, internetMs), gateway?.ToString(), headline);
	}

	private static (string State, string Headline) Classify(IPAddress? gateway, int? gatewayMs, int? internetMs) {
		if (gateway is null) {
			return ("offline", "This PC has no network connection.");
		}

		if (gatewayMs is null && internetMs is null) {
			return ("gateway-down", $"Not even the gateway ({gateway}) answers: a problem on this side (cable, Wi-Fi or the box itself), not Comcast.");
		}

		if (internetMs is null) {
			return ("outage", "The gateway answers but the internet doesn't: most likely a Comcast outage.");
		}

		if (internetMs > 150) {
			return ("slow", $"The internet answers, slowly ({internetMs} ms).");
		}

		return ("ok", internetMs == 0 ? "The internet answers." : $"The internet answers ({internetMs} ms).");
	}

	private sealed record Sample(string At, string State, int? GatewayMs, int? InternetMs);

	// Adds the sample to the history (24 h, at most Keep of them) and works out what the panel shows from it.
	private NetCheck Record(Sample sample, string? gateway, string headline) {
		lock (Gate) {
			var samples = LoadHistory();
			samples.Add(sample);
			var cutoff = DateTimeOffset.Now.AddHours(-24);
			samples = [.. samples.Where(item => DateTimeOffset.TryParse(item.At, CultureInfo.InvariantCulture, DateTimeStyles.None, out var at) && at >= cutoff).TakeLast(Keep)];
			SaveHistory(samples);

			var up = samples.Count(item => item.State is "ok" or "slow");
			string? outageSince = null;
			string? lastFrom = null;
			int? lastMinutes = null;

			// The run of bad samples at the end is an outage that is still on; the last run of them before that is the last one that ended.
			static bool Bad(Sample item) => item.State is "outage" or "gateway-down" or "offline";
			var end = samples.Count - 1;

			if (end >= 0 && Bad(samples[end])) {
				var begin = end;

				while (begin > 0 && Bad(samples[begin - 1])) {
					begin--;
				}

				outageSince = samples[begin].At;
				end = begin - 1;
			}

			while (end >= 0 && !Bad(samples[end])) {
				end--;
			}

			if (end >= 0) {
				var last = end;
				var first = end;

				while (first > 0 && Bad(samples[first - 1])) {
					first--;
				}

				lastFrom = samples[first].At;

				if (DateTimeOffset.TryParse(samples[first].At, CultureInfo.InvariantCulture, DateTimeStyles.None, out var from)
					&& DateTimeOffset.TryParse(samples[Math.Min(samples.Count - 1, last + 1)].At, CultureInfo.InvariantCulture, DateTimeStyles.None, out var to)) {

					lastMinutes = Math.Max(1, (int)Math.Round((to - from).TotalMinutes));
				}
			}

			return new NetCheck(
				sample.State,
				headline,
				gateway,
				sample.GatewayMs,
				sample.InternetMs,
				sample.At,
				samples.Count == 0 ? null : Math.Round(100.0 * up / samples.Count, 1),
				samples.Count,
				outageSince,
				lastFrom,
				lastMinutes,
				[.. samples.TakeLast(30).Select(item => item.State)]);
		}
	}

	private List<Sample> LoadHistory() {
		try {
			if (!File.Exists(HistoryPath)) {
				return [];
			}

			return JsonNode.Parse(File.ReadAllText(HistoryPath)) is JsonArray array
				? [.. array.OfType<JsonObject>().Select(item => new Sample(
					item["at"]?.GetValue<string>() ?? "",
					item["state"]?.GetValue<string>() ?? "ok",
					item["gatewayMs"]?.GetValue<int?>(),
					item["internetMs"]?.GetValue<int?>()))]
				: [];
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or FormatException) {
			return [];
		}
	}

	private void SaveHistory(List<Sample> samples) {
		try {
			Directory.CreateDirectory(config.Folder);
			var array = new JsonArray();

			foreach (var item in samples) {
				array.Add(new JsonObject { ["at"] = item.At, ["state"] = item.State, ["gatewayMs"] = item.GatewayMs, ["internetMs"] = item.InternetMs });
			}

			var temporary = $"{HistoryPath}.{Guid.NewGuid():N}.tmp";
			File.WriteAllText(temporary, array.ToJsonString());
			File.Move(temporary, HistoryPath, overwrite: true);
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
			// The check still answers; the history just isn't kept this time.
		}
	}

	// The first IPv4 default gateway of a connection that is up (not loopback, not a tunnel).
	private static IPAddress? DefaultGateway() {
		try {
			return NetworkInterface.GetAllNetworkInterfaces()
				.Where(adapter => adapter.OperationalStatus == OperationalStatus.Up && adapter.NetworkInterfaceType is not (NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel))
				.SelectMany(adapter => adapter.GetIPProperties().GatewayAddresses)
				.Select(entry => entry.Address)
				.FirstOrDefault(address => address.AddressFamily == AddressFamily.InterNetwork && !address.Equals(IPAddress.Any));
		}
		catch (Exception exception) when (exception is NetworkInformationException or PlatformNotSupportedException) {
			return null;
		}
	}

	// The fastest answer in milliseconds among the addresses (tried in turn, a few echoes each), null when none answered.
	private static async Task<int?> BestPingAsync(IEnumerable<string> addresses, int timeoutMs, int tries, CancellationToken cancellationToken) {
		using var ping = new Ping();
		int? best = null;

		foreach (var address in addresses) {
			for (var attempt = 0; attempt < tries; attempt++) {
				cancellationToken.ThrowIfCancellationRequested();

				try {
					var reply = await ping.SendPingAsync(address, timeoutMs);

					if (reply.Status == IPStatus.Success) {
						best = best is { } current ? Math.Min(current, (int)reply.RoundtripTime) : (int)reply.RoundtripTime;
						break;
					}
				}
				catch (Exception exception) when (exception is PingException or InvalidOperationException or ArgumentException) {
					// This echo failed; the next one tries again.
				}
			}

			if (best is not null) {
				return best;
			}
		}

		return best;
	}

	private static async Task<bool> CanConnectAsync(string address, int port, CancellationToken cancellationToken) {
		try {
			using var client = new TcpClient();
			using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
			limit.CancelAfter(TimeSpan.FromSeconds(2));
			await client.ConnectAsync(address, port, limit.Token);
			return true;
		}
		catch (Exception exception) when (exception is SocketException or OperationCanceledException or IOException) {
			cancellationToken.ThrowIfCancellationRequested();
			return false;
		}
	}
}
