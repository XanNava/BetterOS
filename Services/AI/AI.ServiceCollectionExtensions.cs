using Alexander.Services.Contracts;

using Microsoft.Extensions.DependencyInjection;

namespace Alexander.Services.AI;

// Everything the AI service needs, registered by the service itself so
// Core only has to call AddAlexanderAi().
public static class AiServiceCollectionExtensions {
	public static IServiceCollection AddAlexanderAi(
		this IServiceCollection services) {

		services
			.AddHttpClient("Ai", client => {
				// The SDKs' default: a full 16,000-token reply with thinking can
				// take several minutes, and a request is never retried.
				client.Timeout = TimeSpan.FromMinutes(10);
			})
			.ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler {
				AllowAutoRedirect = false
			});

		services.AddSingleton<IAiProvider, OpenAiResponsesProvider>();
		services.AddSingleton<IAiProvider, OpenAiCompatibleProvider>();
		services.AddSingleton<IAiProvider, ClaudeProvider>();
		services.AddSingleton<IAiClient, AiClient>();
		services.AddSingleton<IAiClientStore, AiClientStore>();
		services.AddSingleton<AiPricing>();

		// Registering the layer is the whole hookup: the shell command
		// layer discovers every IServiceCommandLayer and wires in /ai and
		// its commands from it.
		services.AddSingleton<IServiceCommandLayer, AiCommandLayer>();

		// The same for its windows: the GUI lists every IServiceViewProvider's
		// views (View > Service views) - "Claude API usage" here.
		services.AddSingleton<Alexander.Graphics.IServiceViewProvider, AiViewProvider>();

		return services;
	}
}
