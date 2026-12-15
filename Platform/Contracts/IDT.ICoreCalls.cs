namespace Alexander.Contracts;

// Named calls into Core, with JSON in and out: the one generic way for a
// host (and through it the GUI's hot panels) to reach a Core capability.
// A new capability is then just a Core handler - Core rebuilds while the
// Shell runs (/rebuild) - with no change to this interface, the host
// protocol, the Shell or the GUI, none of which can reload in place.
// Implemented by the IDT CoreEntryPoint returns; a host checks with "is".
public interface ICoreCalls {
	// The names Core answers right now ("calls.list" lists them too).
	IReadOnlyList<string> CallNames { get; }

	// The handler's JSON result (null for none). Throws
	// InvalidOperationException for an unknown name or a refused call,
	// with a message fit to show.
	Task<string?> CallAsync(string name, string? payloadJson, CancellationToken cancellationToken);
}
