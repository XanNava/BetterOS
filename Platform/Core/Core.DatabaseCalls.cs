using Alexander.Services.Database;

using Microsoft.Extensions.DependencyInjection;

namespace Alexander.Core;

// The "db.*" named calls: the database module (Services\Database) for the
// GUI's Database panel - db.info, db.rows, db.query, db.search and the rest;
// the list and what each takes is at the top of Database.Calls.cs. One
// handler per name, all handing the payload to DatabaseService.Call.
internal sealed class DatabaseCallHandler(string name, DatabaseService database) : ICallHandler {
	public string Name => name;

	public Task<string?> HandleAsync(string? payloadJson, CancellationToken cancellationToken) {
		var payload = CallDispatcher.Payload(payloadJson);

		return Task.Run<string?>(() => {
			try {
				return database.Call(name, payload)?.ToJsonString();
			}
			catch (Exception exception) when (exception is IOException or UnauthorizedAccessException) {
				throw new InvalidOperationException($"The database file couldn't be read or written: {exception.Message}");
			}
			catch (Exception exception) when (exception is InvalidCastException or FormatException or OverflowException) {
				throw new InvalidOperationException($"{name}: a value in the call isn't the kind it should be ({exception.Message}).");
			}
		}, cancellationToken);
	}
}

internal static class DatabaseCallRegistration {
	public static IServiceCollection AddAlexanderDatabaseCalls(this IServiceCollection services) {
		foreach (var name in DatabaseService.CallNames) {
			services.AddSingleton<ICallHandler>(provider =>
				new DatabaseCallHandler(name, provider.GetRequiredService<DatabaseService>()));
		}

		return services;
	}
}
