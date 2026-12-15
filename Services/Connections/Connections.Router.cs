using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

using Microsoft.Extensions.DependencyInjection;

namespace Alexander.Services.Connections;

// The LocalRouter facade: whatever box sits on the local network and Alexander wants to look at - a local LLM gateway, the
// home router's admin page, the Comcast gateway. The Services panel (and anything else) only knows ILocalRouter, so another
// router is swapped in by writing one class and changing one registration line (AddAlexanderConnections). Networking lives
// here, in Services; the panel calls the router.* named calls (Core.ConnectionCalls.cs).
//
// Access: a token the user pastes (never typed by Alexander, never read from a page), saved only in the ConnectionVault -
// encrypted for this Windows account - and only ever sent to the address the user gave, which must be a local one
// (loopback, a private LAN address, a single-word name or .local / .lan / .home.arpa). Alexander holds no cookie, so
// "Clear access" - remove the token - ends everything: nothing is left that could act as a session.
public enum RouterKind {
	LlmGateway,
	HomeRouter,
	IspGateway
}

public sealed record RouterFact(string Label, string Value);

// What the panel shows for one router. Never the token.
// State: not-set-up (no address yet) | signed-out (an address, no token: nothing is sent) | unreachable | rejected | ok.
public sealed record RouterStatus(
	string Id,
	string Kind,
	string Label,
	string? Address,
	bool SignedIn,
	string State,
	string Headline,
	int? LatencyMs,
	string? CheckedAt,
	IReadOnlyList<RouterFact> Facts);

public interface ILocalRouter {
	string Id { get; }

	RouterKind Kind { get; }

	string Label { get; }

	// Reads how it is now. Trouble with the network is a status ("unreachable"), not an exception.
	Task<RouterStatus> StatusAsync(CancellationToken cancellationToken);

	// Saves the address and the token (validating both) and says how it answers. Refusals are InvalidOperationException
	// with a message to show.
	Task<RouterStatus> SignInAsync(string address, string token, CancellationToken cancellationToken);

	// Removes the saved token (and with it any session): the status after is signed-out. The address is kept.
	Task<RouterStatus> ClearAccessAsync(CancellationToken cancellationToken);
}

public sealed class RouterRegistry(IEnumerable<ILocalRouter> routers) {
	public IReadOnlyList<ILocalRouter> All { get; } = [.. routers];

	public ILocalRouter Find(string? id) {
		return All.FirstOrDefault(router => router.Id.Equals(id?.Trim(), StringComparison.OrdinalIgnoreCase))
			?? throw new InvalidOperationException($"There is no router named '{id}'. They are: {string.Join(", ", All.Select(router => router.Id))}.");
	}
}

// --- the shared parts ---------------------------------------------------------------------------------------------

internal static class RouterAddress {
	// scheme://host[:port][/path]: what is saved and called. Refuses anything that is not a local address.
	public static string Normalize(string? text) {
		var raw = (text ?? "").Trim();

		if (raw.Length == 0) {
			throw new InvalidOperationException("Give the router's address, for example http://192.168.0.1 or http://127.0.0.1:4000.");
		}

		if (!raw.Contains("://", StringComparison.Ordinal)) {
			raw = "http://" + raw;
		}

		if (!Uri.TryCreate(raw, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")) {
			throw new InvalidOperationException("That isn't an http or https address.");
		}

		if (uri.UserInfo.Length > 0) {
			throw new InvalidOperationException("Leave the user name and password out of the address; the access token is asked for separately.");
		}

		if (!IsLocalHost(uri.Host)) {
			throw new InvalidOperationException($"'{uri.Host}' isn't a local address. The router facade only talks to this PC, the local network (192.168.x.x, 10.x.x.x, 172.16-31.x.x) or a .local / .lan name, so a token can't be sent anywhere else.");
		}

		return uri.GetLeftPart(UriPartial.Path).TrimEnd('/');
	}

	public static bool IsLocalHost(string host) {
		var name = host.Trim('[', ']');

		if (IPAddress.TryParse(name, out var address)) {
			if (IPAddress.IsLoopback(address)) {
				return true;
			}

			if (address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6) {
				var bytes = address.GetAddressBytes();
				return address.IsIPv6LinkLocal || (bytes[0] & 0xFE) == 0xFC;
			}

			var parts = address.GetAddressBytes();

			return parts[0] == 10
				|| (parts[0] == 172 && parts[1] is >= 16 and <= 31)
				|| (parts[0] == 192 && parts[1] == 168)
				|| (parts[0] == 169 && parts[1] == 254);
		}

		var lower = name.ToLowerInvariant();

		return lower == "localhost"
			|| !lower.Contains('.', StringComparison.Ordinal)
			|| lower.EndsWith(".local", StringComparison.Ordinal)
			|| lower.EndsWith(".lan", StringComparison.Ordinal)
			|| lower.EndsWith(".home", StringComparison.Ordinal)
			|| lower.EndsWith(".home.arpa", StringComparison.Ordinal)
			|| lower.EndsWith(".internal", StringComparison.Ordinal);
	}

	public static bool IsLoopback(string address) {
		return Uri.TryCreate(address, UriKind.Absolute, out var uri) && (uri.IsLoopback || uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase));
	}
}

// One GET: how it answered, how fast, and the first bytes of the body. Never throws for network trouble.
internal sealed record RouterProbe(int? Status, int Milliseconds, string? Error, string? Server, string? Location, string Body);

internal static class RouterHttp {
	private const int MaxBody = 64 * 1024;

	public static async Task<RouterProbe> GetAsync(string url, string? bearer, CancellationToken cancellationToken) {
		var started = Stopwatch.GetTimestamp();

		try {
			// Per call and no cookies, no redirects followed: Alexander keeps no session and a login page's redirect is just reported.
			using var handler = new SocketsHttpHandler {
				UseCookies = false,
				AllowAutoRedirect = false,
				ConnectTimeout = TimeSpan.FromSeconds(3),
				PooledConnectionLifetime = TimeSpan.Zero
			};

			using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(6) };
			using var request = new HttpRequestMessage(HttpMethod.Get, url);
			request.Headers.UserAgent.ParseAdd("Alexander");
			request.Headers.Accept.ParseAdd("application/json, text/html;q=0.8, */*;q=0.5");

			if (bearer is not null) {
				request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
			}

			using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
			var elapsed = (int)Stopwatch.GetElapsedTime(started).TotalMilliseconds;
			var body = "";

			try {
				await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
				var buffer = new byte[MaxBody];
				var total = 0;
				int read;

				while (total < buffer.Length && (read = await stream.ReadAsync(buffer.AsMemory(total), cancellationToken)) > 0) {
					total += read;
				}

				body = Encoding.UTF8.GetString(buffer, 0, total);
			}
			catch (Exception exception) when (exception is IOException or HttpRequestException or InvalidOperationException) {
				// Headers were enough.
			}

			return new RouterProbe(
				(int)response.StatusCode,
				elapsed,
				null,
				response.Headers.Server.ToString() is { Length: > 0 } server ? Clip(server, 60) : null,
				response.Headers.Location is { } location ? (location.IsAbsoluteUri ? location.Host : location.OriginalString) : null,
				body);
		}
		catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) {
			throw;
		}
		catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or IOException or InvalidOperationException) {
			return new RouterProbe(null, (int)Stopwatch.GetElapsedTime(started).TotalMilliseconds, Why(exception), null, null, "");
		}
	}

	private static string Why(Exception exception) {
		var inner = exception;

		while (inner.InnerException is { } deeper) {
			inner = deeper;
		}

		return inner switch {
			TaskCanceledException => "didn't answer within 6 seconds",
			System.Security.Authentication.AuthenticationException => "its HTTPS certificate isn't trusted (a router's own certificate usually isn't: use its http:// address)",
			System.Net.Sockets.SocketException socket when socket.SocketErrorCode == System.Net.Sockets.SocketError.ConnectionRefused => "nothing is listening at that address and port",
			System.Net.Sockets.SocketException socket when socket.SocketErrorCode == System.Net.Sockets.SocketError.HostNotFound => "that name isn't known on this network",
			_ => Clip(inner.Message, 140)
		};
	}

	public static string Clip(string text, int length) {
		var flat = Regex.Replace(text, @"\s+", " ").Trim();
		return flat.Length <= length ? flat : flat[..(length - 1)] + "…";
	}
}

// What every router adapter shares: the address (plain) and the token (vault) bookkeeping, and the statuses that need no
// network (not set up, signed out). A subclass says how its box is read.
public abstract class WebRouterAdapter(string id, RouterKind kind, string label, ConnectionVault vault, ConnectionConfig config) : ILocalRouter {
	public string Id => id;

	public RouterKind Kind => kind;

	public string Label => label;

	protected string VaultName => $"router-{id}";

	protected string? Token => vault.Load(VaultName);

	// What this router's box says when it is asked and the token was accepted (or none is needed to know).
	protected abstract Task<RouterStatus> ReadAsync(string address, string token, CancellationToken cancellationToken);

	protected RouterStatus Make(string? address, bool signedIn, string state, string headline, int? latency = null, IReadOnlyList<RouterFact>? facts = null) {
		return new RouterStatus(id, kind.ToString(), label, address, signedIn, state, headline, latency, DateTimeOffset.Now.ToString("o"), facts ?? []);
	}

	public async Task<RouterStatus> StatusAsync(CancellationToken cancellationToken) {
		var address = config.RouterAddress(id);

		if (address is null) {
			return Make(null, false, "not-set-up", "Not set up yet: sign in with its address and an access token.");
		}

		var token = Token;

		if (token is null) {
			return Make(address, false, "signed-out", "Signed out: no access token is saved, so nothing is sent to it.");
		}

		return await ReadAsync(address, token, cancellationToken);
	}

	public async Task<RouterStatus> SignInAsync(string address, string token, CancellationToken cancellationToken) {
		var clean = RouterAddress.Normalize(address);
		var secret = (token ?? "").Trim();

		if (secret.Length == 0) {
			throw new InvalidOperationException("Paste the access token.");
		}

		if (secret.Length > 4096 || secret.Any(char.IsControl) || secret.Any(char.IsWhiteSpace)) {
			throw new InvalidOperationException("That doesn't look like an access token (it has spaces or line breaks, or is far too long).");
		}

		vault.Save(VaultName, secret);
		config.SetRouterAddress(id, clean);

		var status = await ReadAsync(clean, secret, cancellationToken);

		// A token the box itself refused is not kept.
		if (status.State == "rejected") {
			vault.Delete(VaultName);
			return Make(clean, false, "signed-out", $"{status.Headline} The token was not saved.", status.LatencyMs, status.Facts);
		}

		return status;
	}

	public Task<RouterStatus> ClearAccessAsync(CancellationToken cancellationToken) {
		vault.Delete(VaultName);
		return StatusAsync(cancellationToken);
	}

	protected static IReadOnlyList<RouterFact> Plain(string address) {
		return Uri.TryCreate(address, UriKind.Absolute, out var uri) && uri.Scheme == "http" && !RouterAddress.IsLoopback(address)
			? [new RouterFact("Connection", "plain http on your local network (the token is not encrypted on the wire)")]
			: [];
	}
}

// A local LLM gateway: anything that speaks the OpenAI-style API (LiteLLM, LM Studio, Ollama's /v1, LocalAI ...).
// Read: GET <address>/v1/models with the token as a bearer key - the models it offers, how fast it answers.
public sealed class LlmGatewayRouter(string id, string label, ConnectionVault vault, ConnectionConfig config)
	: WebRouterAdapter(id, RouterKind.LlmGateway, label, vault, config) {

	protected override async Task<RouterStatus> ReadAsync(string address, string token, CancellationToken cancellationToken) {
		var probe = await RouterHttp.GetAsync(address + "/v1/models", token, cancellationToken);
		var facts = new List<RouterFact>(Plain(address));

		if (probe.Status is null) {
			return Make(address, true, "unreachable", $"Can't reach it: {probe.Error}.", null, facts);
		}

		facts.Add(new RouterFact("Answered in", $"{probe.Milliseconds} ms"));

		if (probe.Status is 401 or 403) {
			return Make(address, true, "rejected", $"It refused the token (HTTP {probe.Status}).", probe.Milliseconds, facts);
		}

		if (probe.Status is < 200 or >= 300) {
			return Make(address, true, "unreachable", $"It answered HTTP {probe.Status} for /v1/models: not an OpenAI-style gateway at that address?", probe.Milliseconds, facts);
		}

		try {
			using var document = JsonDocument.Parse(probe.Body);
			var ids = document.RootElement.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array
				? data.EnumerateArray().Select(item => item.TryGetProperty("id", out var name) && name.ValueKind == JsonValueKind.String ? name.GetString() ?? "" : "").Where(name => name.Length > 0).ToList()
				: [];

			facts.Insert(0, new RouterFact("Models offered", ids.Count.ToString(System.Globalization.CultureInfo.InvariantCulture)));

			if (ids.Count > 0) {
				facts.Add(new RouterFact("Some of them", string.Join(", ", ids.Take(5).Select(name => RouterHttp.Clip(name, 40)))));
			}

			return Make(address, true, "ok", ids.Count == 1 ? "Answering: 1 model offered." : $"Answering: {ids.Count} models offered.", probe.Milliseconds, facts);
		}
		catch (JsonException) {
			return Make(address, true, "unreachable", "It answered, but not with a model list: not an OpenAI-style gateway at that address?", probe.Milliseconds, facts);
		}
	}
}

// A box with a web admin page (the home router, the Comcast gateway). Until its product is named this reads only what any
// admin page shows without logging in: that it answers, how fast, and whether it sends you to a login page - the token is
// saved (and sent as a bearer header) so a product-specific adapter can take over by replacing this class's registration.
public sealed class WebAdminRouter(string id, RouterKind kind, string label, ConnectionVault vault, ConnectionConfig config)
	: WebRouterAdapter(id, kind, label, vault, config) {

	protected override async Task<RouterStatus> ReadAsync(string address, string token, CancellationToken cancellationToken) {
		var probe = await RouterHttp.GetAsync(address + "/", token, cancellationToken);
		var facts = new List<RouterFact>(Plain(address));

		if (probe.Status is null) {
			return Make(address, true, "unreachable", $"Can't reach it: {probe.Error}.", null, facts);
		}

		facts.Add(new RouterFact("Answered in", $"{probe.Milliseconds} ms"));
		facts.Add(new RouterFact("HTTP status", probe.Status.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)));

		if (probe.Server is not null) {
			facts.Add(new RouterFact("Server", probe.Server));
		}

		var title = Regex.Match(probe.Body, @"<title[^>]*>(?<t>.*?)</title>", RegexOptions.IgnoreCase | RegexOptions.Singleline);

		if (title.Success && RouterHttp.Clip(WebUtility.HtmlDecode(title.Groups["t"].Value), 80) is { Length: > 0 } page) {
			facts.Add(new RouterFact("Page title", page));
		}

		if (probe.Status is 401 or 403) {
			return Make(address, true, "rejected", $"It refused the token (HTTP {probe.Status}).", probe.Milliseconds, facts);
		}

		if (probe.Status is >= 300 and < 400) {
			facts.Add(new RouterFact("Redirects to", probe.Location ?? "(another page)"));
			return Make(address, true, "ok", "The admin page answers and sends you on (usually to its login page).", probe.Milliseconds, facts);
		}

		if (probe.Status >= 500) {
			return Make(address, true, "unreachable", $"It answered, but with an error (HTTP {probe.Status}).", probe.Milliseconds, facts);
		}

		return Make(address, true, "ok", "The admin page answers.", probe.Milliseconds, facts);
	}
}

public static class RouterRegistration {
	// The three boxes. To use another router, give its adapter's class here (same id, so its saved address and token carry over).
	public static IServiceCollection AddAlexanderRouters(this IServiceCollection services) {
		services.AddSingleton<ILocalRouter>(provider => new LlmGatewayRouter("gateway", "Local LLM gateway", provider.GetRequiredService<ConnectionVault>(), provider.GetRequiredService<ConnectionConfig>()));
		services.AddSingleton<ILocalRouter>(provider => new WebAdminRouter("router", RouterKind.HomeRouter, "Home router", provider.GetRequiredService<ConnectionVault>(), provider.GetRequiredService<ConnectionConfig>()));
		services.AddSingleton<ILocalRouter>(provider => new WebAdminRouter("comcast", RouterKind.IspGateway, "Comcast gateway", provider.GetRequiredService<ConnectionVault>(), provider.GetRequiredService<ConnectionConfig>()));
		services.AddSingleton<RouterRegistry>();
		return services;
	}
}
