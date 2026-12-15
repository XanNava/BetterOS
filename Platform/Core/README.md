# Alexander.Core

The command layer and everything the Shell hands over to it: it parses a line, finds the command, runs it, logs it, and
answers panels' named calls. The Shell loads it from bytes into a collectible load context and can throw it away and load
a newer build while it runs (`/rebuild --confirm`).

| | |
|---|---|
| Project file | `Alexander.Core.csproj` (net8.0; assembly and namespace `Alexander.Core`) |
| References | `Alexander.Service` (Services), `Alexander.Contracts`, `Alexander.Shared`, `Alexander.Graphics` |
| Packages | `Microsoft.Extensions.DependencyInjection` and `.Http` 8.0.0, `Microsoft.PowerShell.SDK` 7.4.22 |
| Level | 2, implementation |
| Loaded by | `Alexander.Shell`, from `Platform\Core\bin\<Debug or Release>\net8.0\Alexander.Core.dll`, one `PluginLoadContext` per generation |
| Changing it costs | a Core reload (`/rebuild --confirm`, or the Shell's own watcher does it on a save); in the GUI the Shells also restart by themselves once they are idle |

`CopyLocalLockFileAssemblies` is on so every dependency lands beside `Alexander.Core.dll`: the plugin context resolves
siblings from that folder, not from the Shell's. The csproj comments still use older names (`Alexander.Platform.Core`,
`Alexander.Capabilities`); the names above are the ones the code and the Shell use.

## The entry point

The Shell finds `Alexander.Core.CoreEntryPoint` by name and calls one of two static methods, also by name (that is why
the second is not an overload):

- `Create(launchFolder, shellBaseDirectory)`: output goes to the console.
- `CreateWithOutput(launchFolder, shellBaseDirectory, IOutputSink)`: output goes to the host, as in the GUI.

Both build a DI container (`AddAlexanderShared`, `AddAlexanderCore`, then one `AddAlexander...` per service, then
`AddAlexanderCommandHandlers`), register the output writer last so it is what `IOutputWriter` resolves to, and return a
`CoreInstance`. That is an `IDT` that also implements `ISessionInfo`, `IServiceViewProvider`, `IServiceWorkerSource`,
`ICommandPlanner`, `IAiAsker` and `ICoreCalls`, which a host discovers with `is`.

## What happens to a line

```
Shell: IDT.HandleInputAsync(line)
  CommandLayer.RouteAsync            which layer has control? ("?" lines go to SystemShell, a PowerShell runspace)
  CommandDispatcher.DispatchAsync    parse (ParsedCommand), find the handler, check the flags against the definition
  ICommandHandler.ExecuteAsync       a built-in command group, or
  ServiceLayerHandler                wraps a service's IServiceCommandLayer: "/ai ask" becomes "ask" inside the layer
```

- A bare `/ai` (or any layer's prefix) hands control to that layer (`ActiveLayerState`); un-slashed text then runs as the
  layer's commands, and text that is no command goes to its `HandleTextAsync`. `/exit` hands control back.
- Flags are checked against the `CommandDefinition` before the handler sees them: an unknown flag, or a bare flag the
  definition didn't mark boolean, is refused with a message rather than ignored.
- Every command is logged to `%AppData%\Alexander\state\logs.txt` (secret flags redacted) and, with its output, appended
  to `.terminal.log` in the folder it ran in (`TerminalLog`). A folder that can't be written to still runs commands; it
  just has no log.
- File changes made by commands can be undone with `/undo` (`/mkdir`, `/make`, `/rm`, `/copy`, `/move`, `/cd`;
  `UndoHistory`). The history belongs to the generation: a `/rebuild` starts it empty.

Built-in commands: `/help`, `/state`, `/version`, `/pwd`, `/cd`, `/ls`, `/cat`, `/make`, `/mkdir`, `/rm`, `/copy`,
`/move`, `/undo`, `/run`, `/exec`, `/rebuild`, `/exit`, `/quit`. The service layers add `/ai`, `/service`, `/explorer`,
`/tool` and others. `Core.CommandCatalog.cs` is the list; `/help` prints it.

## What is in it

| Area | Files |
|---|---|
| Wiring | `Core.CoreEntryPoint.cs`, `Core.ServiceCollectionExtensions.cs`, `(Core.GlobalUsings).cs` |
| Input path | `Core.CommandLayer.cs`, `Core.CommandDispatcher.cs`, `Core.CommandCatalog.cs` (with `CommandSections`), `Core.CommandTrie.cs` (completion), `Core.ICommandHandler.cs`, `Core.ServiceLayerHandler.cs`, `Core.ActiveLayerState.cs`, `Core.SystemShell.cs` |
| Built-in commands | `Core.CoreCommandHandlers.cs`, `Core.FileCommandHandlers.cs`, `Core.LifecycleCommandHandlers.cs` |
| State | `Core.CurrentFolderState.cs`, `Core.UndoHistory.cs`, `Core.VersionStore.cs`, `Core.TerminalLog.cs`, `Core.SinkOutputWriter.cs` |
| AI | `Core.AiAsker.cs`, `Core.AiFileTools.cs` (+ `Core.Ai.File.Changes.cs`: making and changing files, running, input), `Core.AiFilePermissions.cs`, `Core.AiCompaction.cs`, `Core.CommandPlanner.cs` |
| Named calls | `Core.Calls.cs`, `Core.ConnectionCalls.cs`, `Core.DatabaseCalls.cs`, `Core.DesktopCall.cs`, `Core.TerminalGroup.cs` |

### State that survives a reload

The current folder is saved to `state.json` (`AppState.CurrentFolder`), but that file is one for every Shell, so it is only
where a *new* Shell starts. Each Shell process also keeps its own folder in an environment variable, so a reload stays
where that Shell was. Services that were running before a `/rebuild` are stopped by the swap (they live in the context
being thrown away); their definitions are on disk, so `/service list` shows what to start again.

### AI

`AiAsker` runs a Worker's AI step (one answer, or a tool loop with file tools confined to the step's roots);
`CommandPlanner` turns a plain-language request into a reviewed list of commands without running anything. Both go through
the Services' `AiClient`, which checks the limits first and never retries. The tool loop, the permissions model and the
undo trail are described in `ARCHITECTURE.md` section 4.1.

## Named calls

A panel reaches Core with `Host.CallAsync("area.verb", json)`. The call arrives as an `ICallHandler` (internal, in
`Core.Calls.cs`), found by `CallDispatcher` by `Name`. It returns JSON, or throws `InvalidOperationException` with a message
fit to show. Answering now: `calls.list`, `ai.ask`, `ai.step`, `ai.chat`, `ai.budget`, `terminal.group`, `desktop.apps`;
the connections calls (`ai.usage`, `router.*`, `net.check`, `pagedata.*`); and the database calls (`db.*`). `calls.list`
returns whatever is registered right now.

## Adding things

| To add | Do this | Reloads by itself |
|---|---|---|
| a named call | a class `XCallHandler : ICallHandler` with `Name` and `HandleAsync`, registered in `AddAlexanderCore` | yes |
| a built-in command | an entry in `CommandCatalog`, a handler in a class implementing `ICommandHandler` (`HandledCommands` must name it), registered in `AddAlexanderCommandHandlers`. A catalog entry with no handler is caught when Core loads | yes |
| a service's commands | in the service: an `IServiceCommandLayer` registered by its `AddAlexander...`; in Core: one line in `CoreEntryPoint.Build` | yes |

## Things to know

- **Core is not supposed to name services, but it does in a few places.** `CoreEntryPoint` registers each service;
  `AiAsker`, `AiCompaction` and `CommandPlanner` use the AI client; `ConnectionCalls`, `DatabaseCalls`, `DesktopCall` and
  `SystemShell` (tool packs) use their services; and `CommandLayer` and `CoreCommandHandlers` use the automation service's
  registry (`/state`, and stopping workers at shutdown). `Services\ReadME.txt` describes the original design and proposes
  closing the last two with optional members on `IServiceCommandLayer`.
- **PowerShell stays loaded across reloads.** `PluginLoadContext` hands the PowerShell assemblies to the Shell's default
  context because PowerShell keeps process-wide state and doesn't unload. Don't hold a PowerShell object across a
  generation.
- **Nothing Core builds may outlive its generation.** A static field, a timer or a thread that survives keeps the old
  context from unloading. Dispose what you start in `DisposeAsync`.
- **Build Core before saving a broken intermediate.** The Shells rebuild and reload on every save, and a half-edited file
  prints errors in everyone's command windows. Edit in a scratch copy, build there, then save.
