using System.Reflection;
using System.Runtime.Loader;

namespace Alexander.Shell;

// One instance per Core "generation." isCollectible:true is what makes
// Unload() possible at all - without it this would behave like the
// default, permanent load context.
internal sealed class PluginLoadContext : AssemblyLoadContext {
	private readonly AssemblyDependencyResolver resolver;

	public PluginLoadContext(string coreAssemblyPath)
		: base(name: $"Core-{Guid.NewGuid():N}", isCollectible: true) {

		// Reads Alexander.Platform.Core.deps.json beside the dll, so this
		// context can locate Core's own package dependencies
		// (Microsoft.Extensions.*, etc.) without Shell knowing about them.
		resolver = new AssemblyDependencyResolver(coreAssemblyPath);
	}

	protected override Assembly? Load(AssemblyName assemblyName) {
		// Contracts must resolve to the SAME assembly instance the Shell
		// already loaded into the default context - otherwise IDT here
		// and IDT there are different types and every cast fails.
		// Returning null falls back to the default context, which is
		// exactly what we want for Contracts (and anything else already
		// loaded there, e.g. framework assemblies).
		// Graphics is shared the same way, so ServiceView / IServiceViewProvider
		// from Core are the types the Shell's HostSession knows.
		if (assemblyName.Name is "Alexander.Contracts" or "Alexander.Graphics") {
			return null;
		}

		// PowerShell (Core's SystemShell) isn't built to live in an
		// unloadable context - it keeps process-wide static state and
		// loads modules through the default context - so it's loaded
		// once, from the Shell's own deps, and kept across /rebuild.
		if (IsPowerShell(assemblyName.Name)) {
			return null;
		}

		var path = resolver.ResolveAssemblyToPath(assemblyName);

		return path is null ? null : LoadUnlocked(path);
	}

	private static bool IsPowerShell(string? name) {
		return name is not null
			&& (name == "System.Management.Automation"
				|| name.StartsWith("Microsoft.PowerShell.", StringComparison.Ordinal)
				|| name.StartsWith("Microsoft.Management.Infrastructure", StringComparison.Ordinal)
				|| name.StartsWith("Microsoft.WSMan.", StringComparison.Ordinal));
	}

	// Loads from bytes, like CoreHost does for Core itself, so the files in
	// Core's bin folder stay unlocked. LoadFromAssemblyPath would hold
	// Alexander.Shared.dll, Alexander.Service.dll, ... open for the life of
	// the process, and /rebuild's "dotnet build" then can't copy the new
	// versions over them (MSB3027 "file is locked by Alexander"). The .pdb
	// goes along when present, so breakpoints and line numbers still work.
	private Assembly LoadUnlocked(string path) {
		using var assembly = new MemoryStream(File.ReadAllBytes(path));
		var symbolsPath = Path.ChangeExtension(path, ".pdb");

		if (!File.Exists(symbolsPath)) {
			return LoadFromStream(assembly);
		}

		using var symbols = new MemoryStream(File.ReadAllBytes(symbolsPath));
		return LoadFromStream(assembly, symbols);
	}

	protected override IntPtr LoadUnmanagedDll(string unmanagedDllName) {
		var path = resolver.ResolveUnmanagedDllToPath(unmanagedDllName);

		return path is null
			? IntPtr.Zero
			: LoadUnmanagedDllFromPath(path);
	}
}
