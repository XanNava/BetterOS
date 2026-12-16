using Microsoft.Extensions.DependencyInjection;

namespace BetterOS.Services.Connections;

// The only place the connections module's interfaces are bound to classes (compare AddBetterOSNightreign).
public static class ConnectionsServiceCollectionExtensions {
	public static IServiceCollection AddBetterOSConnections(this IServiceCollection services) {
		services.AddSingleton<ConnectionVault>();
		services.AddSingleton<ConnectionConfig>();
		services.AddSingleton<NetHealth>();
		services.AddSingleton<PageDataToken>();
		services.AddSingleton<PageDataStore>();
		services.AddSingleton<PageDataReceiver>();
		services.AddBetterOSRouters();
		return services;
	}
}
