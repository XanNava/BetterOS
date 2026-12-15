using Alexander.Services.Contracts;

using Microsoft.Extensions.DependencyInjection;

namespace Alexander.Services.ToolPacks;

// Everything tool packs need, registered by the service itself so Core
// only has to call AddAlexanderToolPacks(). Core's SystemShell reads
// IToolPackStore for "?" completion.
public static class ToolPackServiceCollectionExtensions {
	public static IServiceCollection AddAlexanderToolPacks(
		this IServiceCollection services) {

		services.AddSingleton<IToolPackStore, ToolPackStore>();
		services.AddSingleton<ToolPackLearner>();
		services.AddSingleton<IServiceCommandLayer, ToolPackCommandLayer>();

		return services;
	}
}
