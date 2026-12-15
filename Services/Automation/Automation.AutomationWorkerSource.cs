using Alexander.Contracts;

namespace Alexander.Services.Automation;

// The running folder services, for hosts that list service workers (the
// GUI's Services panel).
internal sealed class AutomationWorkerSource(IServiceRegistry registry) : IServiceWorkerSource {
	public IReadOnlyList<ServiceWorkerInfo> Workers =>
		registry.RunningInstances
			.OrderBy(instance => instance.Name, StringComparer.OrdinalIgnoreCase)
			.Select(instance => new ServiceWorkerInfo(instance.Name, instance.TypeName, instance.Folder, instance.Status.ToString()))
			.ToArray();
}
