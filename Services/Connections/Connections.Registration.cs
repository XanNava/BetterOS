using Microsoft.Extensions.DependencyInjection;

namespace Alexander.Services.Connections;

// The only place the connections module's interfaces are bound to classes (compare AddAlexanderNightreign).
public static class ConnectionsServiceCollectionExtensions {
	public static IServiceCollection AddAlexanderConnections(this IServiceCollection services) {
		services.AddSingleton<ConnectionVault>();
		services.AddSingleton<ConnectionConfig>();
		services.AddSingleton<NetHealth>();
		services.AddSingleton<PageDataToken>();
		services.AddSingleton<PageDataStore>();
		services.AddSingleton<PageDataReceiver>();
		services.AddAlexanderRouters();
		return services;
	}
}
