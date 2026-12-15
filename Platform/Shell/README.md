# Alexander.Shell

The program you run. It owns the process: it finds and builds Core, loads it into a collectible load context, swaps it when
Core changes, and either runs a console prompt or, with `--host`, talks to the GUI over stdin and stdout.

| | |
|---|---|
| Project file | `Alexander.Shell.csproj` (net8.0, exe) |
| Assembly | `Alexander` (so `Alexander.exe`); namespace `Alexander.Shell` |
| References | `Alexander.Contracts`, `Alexander.Core`, `Alexander.Graphics`, `Alexander.Hosting` |
| Level | 3, host |
| Started by | you (console mode) or the GUI (`--host`, one process per command window) |
| Changing it costs | a Shell restart (the GUI restarts them by itself once they are idle) |

## Two modes

- **Console** (`Shell.Program.cs`): prints the prompt (`<folder> >`), reads a line with `ConsoleLineReader` (completion comes
  from Core's `GetCompletions` on every keystroke), hands it to `IDT.HandleInputAsync`, and acts on the `DtResult`:
  continue, exit, or rebuild.
- **Host** (`Shell.HostSession.cs`, `--host`): the GUI's command window. Anything written to the console becomes a protocol
  message (a `progress` line until Core is ready, `output` after that). Commands run one at a time on a command lane;
  service views render on their own lane, so a long command never freezes a view. Views live here, next to Core: the GUI
  receives their drawings as display lists and sends input back. Nothing may touch the console before `HostSession` attaches,
  because stdout is the protocol. See `Alexander.Hosting`.

## What is in it

| File | What it does |
|---|---|
| `Shell.Program.cs` | entry point, console loop, building Core, `/rebuild` |
| `Shell.HostSession.cs` | host mode: the protocol, views, `call`/`ask`/`plan` requests, reloading Core by itself |
| `Shell.Host.Session.Lanes.cs` | the rest of `HostSession`: the command lane, the view lane, writing to the GUI, `ViewHost`, `ForwardingWriter` |
| `Shell.CoreHost.cs` | `LoadAsync` (build a context, read Core from bytes, find the entry point), `SwapAsync` (load the new, dispose the old, unload its context) |
| `Shell.PluginLoadContext.cs` | the collectible context; decides which assemblies Core shares with the Shell |
| `Shell.CoreSourceWatcher.cs` | watches the sources and says when a burst of saves has settled |
| `Shell.CoreBuildLock.cs` | a lock file so two Shells never run `dotnet build` on Core at the same moment |
| `Shell.ConsoleCompletion.cs` | the line editor: ghost text, Tab, Right, Up/Down, Shift+Space |
| `Shell.ConsoleSecret.cs` | reads a secret (an API key) with `*` echo; Esc cancels |
| `TODO.txt` | one line: shorten `Shell.HostSession` |

## How Core is found, built and loaded

1. The Shell finds the solution root from its own folder (`FindSolutionRoot`), then Core's project
   (`Platform\Core\Alexander.Core.csproj`) and the built assembly
   (`Platform\Core\bin\<Debug|Release>\net8.0\Alexander.Core.dll`). Debug or Release follows how the Shell itself was
   built: they must match.
2. In console mode, if the assembly isn't there it runs `dotnet build` on Core first. Host mode builds Core at start too.
   `/rebuild --confirm` does the same and swaps. Every build holds `CoreBuildLock`, so Shells in separate command windows
   take turns.
3. `CoreHost.LoadAsync` reads `Alexander.Core.dll` (and its `.pdb`) into memory and loads it from the stream into a new
   `PluginLoadContext`, so no file in Core's `bin` stays locked and the next build can overwrite them. It then calls
   `Alexander.Core.CoreEntryPoint.Create` (or `CreateWithOutput` in host mode) by reflection.
4. `SwapAsync` loads the new generation first, then disposes the old instance and unloads its context.

### What the context shares

`PluginLoadContext` returns `null` (meaning: use the Shell's copy) for `Alexander.Contracts` and `Alexander.Graphics`,
because a type is the same type on both sides only if both load it from the same place. It does the same for the PowerShell
assemblies, which keep process-wide state and don't unload. Everything else is resolved from the folder beside
`Alexander.Core.dll` and loaded from bytes.

The PowerShell hand-off needs the Shell's own dependency list to contain PowerShell. It does: `Alexander.deps.json` lists
`System.Management.Automation`, and the Shell has no package of its own, so it comes in through the project reference to
Core. The reference is therefore not only a build convenience.

## Reloading by itself (host mode)

`CoreSourceWatcher` watches the solution's sources (`.cs`, `.csproj`, `.props`, `.targets`; `bin`, `obj` and dot folders
are ignored) and raises one event once nothing has been saved for a moment.

| What was saved | What the Shell does |
|---|---|
| `Platform\Core`, `Platform\Shared`, `Services` | builds Core and swaps it in; services that were running are stopped by the swap |
| `Platform\Contracts`, `Platform\Graphics`, `Platform\Hosting`, `Platform\Shell` | tells you to restart this Shell, and stops reloading by itself until you do: a new Core can't bring a new copy of what the Shell already holds |
| a `.props` or `.targets` at the solution root | counts as shared |

Separately, the GUI's `Gui.ShellUpdates` watches the same sources, trial-builds the Shell into a scratch folder, waits until
nothing is running and restarts every Shell.

## Rules

- **Talk to Core only through `IDT` and the optional interfaces found with `is`.** The project reference to Core would
  let Shell code compile against `Alexander.Core` types, but they would be a different type from the ones in the loaded
  context, and every cast would fail.
- **Don't write to the console in host mode.** Use the session's output.
- Build to a scratch folder (`dotnet build -p:OutDir=<scratch>\`), never over a running Shell's files.

## Known mismatch

The comment in `Alexander.Shell.csproj` and a comment in `Program.cs` say the Shell deliberately has no reference to Core.
The project file does reference Core (with Graphics and Hosting). The PowerShell hand-off above and the Shell's
`deps.json` rely on that, so the comments are the part that is out of date.
