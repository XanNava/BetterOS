using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

using Alexander.Services.AI;
using Alexander.Services.Connections;

using Microsoft.Extensions.DependencyInjection;

namespace Alexander.Core;

// The named calls the Services panel makes (ARCHITECTURE section 5). Networking and storage are in Services\Connections and
// Services\AI; these only turn JSON into calls and back. Nothing here ever returns, logs or echoes a token.
//   ai.usage              {}                      the AI spending records without any key: budget, days, hours, models, clients
//   router.list           {}                      every router's status (the LocalRouter facade)
//   router.connect        {id, address, token}    save the address + token, check them, say how it answers
//   router.clear          {id}                    remove the saved token (and with it any session): signed out
//   net.check             {}                      ping the gateway and the internet; the verdict and the day's history
//   pagedata.status       {}                      the page reader's receiver (listening? token?) and what is kept per profile
//   pagedata.get          {profile}               what the extension last sent for a profile (filtered, not expired)
//   pagedata.clear        {profile?}              delete that profile's kept data (all of it with no profile)
//   pagedata.token.new    {}                      a new extension token (returned this once); starts the receiver
//   pagedata.token.clear  {}                      forget the token: the receiver stops, the extension is locked out
internal sealed class FuncCallHandler(string name, Func<JsonObject, CancellationToken, Task<JsonNode?>> run) : ICallHandler {
	public string Name => name;

	public async Task<string?> HandleAsync(string? payloadJson, CancellationToken cancellationToken) {
		var payload = CallDispatcher.Payload(payloadJson);

		try {
			return (await run(payload, cancellationToken))?.ToJsonString();
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
			throw new InvalidOperationException($"{name}: a file couldn't be read or written ({exception.Message}).");
		}
	}
}

internal static class ConnectionCallRegistration {
	private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

	private static JsonNode Node<T>(T value) => JsonSerializer.SerializeToNode(value, Web)!;

	public static IServiceCollection AddAlexanderConnectionCalls(this IServiceCollection services) {
		void Add(string name, Func<IServiceProvider, JsonObject, CancellationToken, Task<JsonNode?>> run) {
			services.AddSingleton<ICallHandler>(provider => new FuncCallHandler(name, (payload, token) => run(provider, payload, token)));
		}

		Add("ai.usage", AiUsageAsync);

		Add("router.list", async (provider, _, token) => {
			var registry = provider.GetRequiredService<RouterRegistry>();
			var statuses = await Task.WhenAll(registry.All.Select(router => router.StatusAsync(token)));
			return new JsonObject { ["routers"] = Node(statuses) };
		});

		Add("router.connect", async (provider, payload, token) => {
			var router = provider.GetRequiredService<RouterRegistry>().Find(CallDispatcher.Text(payload, "id"));
			return Node(await router.SignInAsync(CallDispatcher.Text(payload, "address") ?? "", CallDispatcher.Text(payload, "token") ?? "", token));
		});

		Add("router.clear", async (provider, payload, token) => {
			var router = provider.GetRequiredService<RouterRegistry>().Find(CallDispatcher.Text(payload, "id"));
			return Node(await router.ClearAccessAsync(token));
		});

		Add("net.check", async (provider, _, token) => Node(await provider.GetRequiredService<NetHealth>().CheckAsync(token)));

		Add("pagedata.status", (provider, _, _) => Task.FromResult<JsonNode?>(PageStatus(provider)));

		Add("pagedata.get", (provider, payload, _) => {
			var profile = PageProfiles.Find(CallDispatcher.Text(payload, "profile"))
				?? throw new InvalidOperationException($"pagedata.get needs a \"profile\": {string.Join(", ", PageProfiles.All.Select(item => item.Id))}.");

			var record = provider.GetRequiredService<PageDataStore>().Get(profile.Id);

			return Task.FromResult<JsonNode?>(new JsonObject {
				["profile"] = profile.Id,
				["label"] = profile.Label,
				["hasData"] = record is not null,
				["receivedAt"] = record?["receivedAt"]?.DeepClone(),
				["expiresAt"] = record?["expiresAt"]?.DeepClone(),
				["host"] = record?["host"]?.DeepClone(),
				["data"] = record?["data"]?.DeepClone()
			});
		});

		Add("pagedata.clear", (provider, payload, _) => {
			var wanted = CallDispatcher.Text(payload, "profile");

			if (wanted is not null && PageProfiles.Find(wanted) is not { } profile) {
				throw new InvalidOperationException($"There is no page profile '{wanted}'.");
			}

			provider.GetRequiredService<PageDataStore>().Clear(wanted);
			return Task.FromResult<JsonNode?>(PageStatus(provider));
		});

		Add("pagedata.token.new", (provider, _, _) => {
			if (!ConnectionVault.IsAvailable) {
				throw new InvalidOperationException("Kept page data is encrypted with Windows' per-user data protection, which isn't available here, so the receiver stays off.");
			}

			var made = provider.GetRequiredService<PageDataToken>().Create();
			var receiver = provider.GetRequiredService<PageDataReceiver>();
			receiver.EnsureStarted();

			return Task.FromResult<JsonNode?>(new JsonObject { ["token"] = made, ["port"] = receiver.Port });
		});

		Add("pagedata.token.clear", (provider, _, _) => {
			provider.GetRequiredService<PageDataToken>().Clear();
			provider.GetRequiredService<PageDataReceiver>().Stop();
			return Task.FromResult<JsonNode?>(PageStatus(provider));
		});

		return services;
	}

	private static JsonNode PageStatus(IServiceProvider provider) {
		var token = provider.GetRequiredService<PageDataToken>();
		var receiver = provider.GetRequiredService<PageDataReceiver>();
		receiver.EnsureStarted();

		return new JsonObject {
			["protected"] = ConnectionVault.IsAvailable,
			["tokenSet"] = token.IsSet,
			["tokenCreated"] = token.CreatedAt?.ToString("o"),
			["port"] = receiver.Port,
			["listening"] = receiver.Listening,
			["lastError"] = receiver.LastError,
			["lastReceived"] = receiver.LastReceived?.ToString("o"),
			["profiles"] = provider.GetRequiredService<PageDataStore>().Summary()
		};
	}

	// The records the usage windows read, without any key: the budget, the last days and hours, spending per model, and which
	// clients exist (id, provider, model - never the key) so a provider's tab can say whether it is set up.
	private static async Task<JsonNode?> AiUsageAsync(IServiceProvider provider, JsonObject payload, CancellationToken token) {
		var pricing = provider.GetRequiredService<AiPricing>();
		var clients = provider.GetRequiredService<IAiClientStore>();

		var budget = await pricing.BudgetAsync(token);
		var ledger = await pricing.LedgerAsync(token);
		string? defaultId = null;

		try {
			defaultId = (await clients.ResolveAsync(null, token)).Id;
		}
		catch (Exception exception) when (exception is not OperationCanceledException) {
			// No default client set up: said by the tab.
		}

		var profiles = await clients.LoadAllAsync(token);

		return new JsonObject {
			["budget"] = new JsonObject {
				["max"] = budget.Max,
				["spent"] = budget.Spent,
				["remaining"] = budget.Remaining,
				["today"] = budget.Today,
				["maxPerDay"] = budget.MaxPerDay,
				["since"] = budget.Since,
				["fraction"] = budget.Fraction,
				["exhausted"] = budget.Exhausted,
				["text"] = budget.Describe()
			},
			["days"] = Node(ledger.Days),
			["hours"] = Node(ledger.Hours ?? []),
			["hoursSince"] = ledger.HoursSince,
			["models"] = Node(ledger.Models ?? []),
			["modelsSince"] = ledger.ModelsSince,
			["clients"] = new JsonArray([.. profiles.Select(profile => (JsonNode?)new JsonObject {
				["id"] = profile.Id,
				["provider"] = profile.Provider,
				["model"] = profile.Model,
				["isDefault"] = string.Equals(profile.Id, defaultId, StringComparison.OrdinalIgnoreCase)
			})])
		};
	}
}
