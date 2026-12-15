namespace Alexander.Contracts;

// One running background service (a folder worker such as "repeat" or
// "watch"), as a host shows it. Status is the service's own word for it
// ("Running", "Stopping", "Faulted", ...).
public sealed record ServiceWorkerInfo(string Name, string Type, string Folder, string Status);

// Registered in DI by a service that runs background workers, so hosts
// can list them. The IDT that CoreEntryPoint returns implements it too,
// over every registered source; a host checks for it with "is".
public interface IServiceWorkerSource {
	IReadOnlyList<ServiceWorkerInfo> Workers { get; }
}
