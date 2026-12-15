# Alexander.Service (the services)

Everything Alexander can do beyond the built-in file commands: AI, folder automation, Explorer rules, the little database,
router and page-data connections, learned completion for other programs, and the game watcher. One assembly, one folder per
service. Core loads it and each service plugs itself in through one DI extension method.

| | |
|---|---|
| Project file | `Alexander.Service.csproj` (net8.0) |
| Namespaces | `Alexander.Services.<Name>` (the csproj's `RootNamespace` still says `Alexander.Capabilities`, an older name) |
| References | `Alexander.Shared`, `Alexander.Graphics`, `Alexander.Contracts`; package `Microsoft.Extensions.Http` 8.0.0 |
| Level | 2, implementation |
| Loaded by | Core, inside its load context; Core references this project directly, which is the one level 2 to level 2 reference |
| Changing it costs | a Core reload (`/rebuild --confirm`, or the Shell's own watcher); in the GUI the Shells also restart by themselves once they are idle |

`AllowUnsafeBlocks` is on for `Nightreign`: the screen capture calls Direct3D through raw vtable pointers.

## The services

| Folder | Namespace | Command layer | Registered by | What it is |
|---|---|---|---|---|
| `AI\` | `Services.AI` | `/ai` | `AddAlexanderAi` | AI clients, limits and spending; usage windows |
| `Automation\` | `Services.Automation` | `/service` | `AddAlexanderFolderServices` | folder workers: `repeat` and `watch` |
| `ExplorerManager\` | `Services.Explorer` | `/explorer` | `AddAlexanderExplorer` | opens folders in File Explorer by per-group rules (Windows) |
| `ToolPacks\` | `Services.ToolPacks` | `/tool` | `AddAlexanderToolPacks` | completion for other programs, learned from their `--help` |
| `Database\` | `Services.Database` | none: the `db.*` calls | `AddAlexanderDatabase` | a database in one file, with SQL and text search |
| `Connections\` | `Services.Connections` | none: calls | `AddAlexanderConnections` | the secret vault, local router adapters, connection health, the page reader's receiver |
| `Desktop\` | `Services.Desktop` | none | `AddAlexanderDesktop` | the applications that have a window now (Windows) |
| `Nightreign\` | `Services.Nightreign` | `/game` | `AddAlexanderNightreign` | watches a game for events through small squares of its picture (Windows) |

## How a service plugs in

Core and the services touch in a handful of places, and all of them are interfaces:

1. **Registration.** `CoreEntryPoint.Build` calls each `AddAlexander...` method. A service registers its own internals and,
   if it has commands, one `IServiceCommandLayer`. That is the only line Core needs for a new command layer.
2. **Commands.** Core's catalog and dispatcher take every registered `IServiceCommandLayer`. The layer declares its
   commands without its own prefix (`ask`, not `/ai ask`); Core adds the prefix, and typing the bare prefix hands the
   layer control. See `Platform\Contracts\README.md`.
3. **Views.** A service registers an `IServiceViewProvider` (from `Alexander.Graphics`) to offer windows. Ids are namespaced by service (`ai.claude.usage`).
4. **Workers.** A service that runs background work registers an `IServiceWorkerSource`, so hosts can list what is running.
5. **Calls up.** A service reaches back to Core only through contracts: `ICurrentFolder`, `IOutputWriter`, `IAppLog`,
   `IStateStore`, `DtResult`. Services never reference Core.

Capabilities a panel needs are not exposed by the service itself. Core has an `ICallHandler` in front of them
(`Core.ConnectionCalls.cs`, `Core.DatabaseCalls.cs`, `Core.DesktopCall.cs`), and the panel uses `Host.CallAsync`.

`ReadME.txt` in this folder is the original description of the boundary (it refers to a diagram, `ServiceContractExample.png`,
that is not in the folder). Parts of it have moved on: see "Things to know" in `Platform\Core\README.md` for where Core still
names services.

## AI (`AI\`)

`AiClient` is the only way out to a provider. It checks the daily cap and the provider's own rate-limit headers first,
**never retries**, and records what a request cost (a refused one too: the provider bills it). Providers: `claude`
(Messages API, also `IAiToolProvider` for tool use), `openai` (Responses) and `openai-compatible`. Failures are classified
as `AiRequestException`, `AiRefusalException`, `AiEmptyReplyException` or `AiLimitException`.

- **Clients** are in `%AppData%\Alexander\clients.json`. Keys are encrypted with Windows' per-user data protection
  (`KeyProtection`), so the file is useless if copied; off Windows there is nothing comparable built in and keys stay plain.
  A key can also come from an environment variable (`--api-key-env`). `/ai set --id x --api-key` with no value prompts for it,
  hidden.
- **Prices and limits** are in `ai-prices.json` (`maxPerRequest`, `maxPerDay`, budget); **spending** in `ai-spend.json`.
- **Views:** `AI.AiViews.cs` offers one usage window per provider. `ClaudeAppUsage` reads what the Claude desktop app's own usage
  window says, from a file the GUI's panels write.
- The AI *steps* (a conversation with file tools, the command planner) live in Core and use this client. The tool loop and
  the permission model are described in `ARCHITECTURE.md` section 4.1.

## Automation (`Automation\`)

Folder workers. A definition (name, kind, folder, command) is saved as JSON **inside the folder it works on**
(`<folder>\.alexander\services`), so the automation travels with the folder. Kinds today: `repeat` (runs a command every
interval) and `watch` (runs it when a matching file event fires). `ServiceRegistry` owns every running instance and the
cancellation token tied to its life, so a worker with real background work has a token that reliably ends on stop.
`AutomationStatusView` is the "Folder services" window and `AutomationWorkerSource` lists the workers for hosts.

A new kind is an `IFolderService` with a `TypeName`, registered in `AddAlexanderFolderServices`.

## Explorer (`ExplorerManager\`)

The standalone "Explorer Manager" app, folded in as a command layer: given a folder and per-group rules, it focuses an
existing tab, opens a new tab, navigates a tab, or opens a window. The Shell COM calls run on the one STA thread that owns
the `ExplorerShell` (`ExplorerHost`). Its own `README.md` and `ExplorerManager.sln` are for the standalone build.

## Tool packs (`ToolPacks\`)

`/tool learn --command=git` runs a program's help, parses it (`HelpTextParser`) and saves a pack of subcommands and flags
(`%AppData%\Alexander\toolpacks`, plain JSON, so a hand-written pack works too). From then on `?git ` completes git's own
subcommands and flags. A pack only drives completion; running the command is always left to the program.

## Database (`Database\`)

A database in one file (`.adb`, JSON): tables, rows with ids, and references between tables. The pieces:

| File | Holds |
|---|---|
| `Database.Model.cs` | the types (`DbDatabase`, `DbTable`, `DbColumn`, `DbRow`) and how a value is read, shown and compared |
| `Database.Engine.cs` | changing tables, columns and rows while keeping references whole (`OnReferenced`: refuse, empty, or delete the pointing rows) |
| `Database.Store.cs` | the file, and `DatabaseService`: what Core's calls use. A save goes to a temporary file that replaces the real one, which stays beside it as `<file>.bak` |
| `Database.Sql.cs` | the lexer and the parser: `SELECT`, `INSERT`, `UPDATE`, `DELETE`, `CREATE TABLE`, `DROP TABLE`, joins, grouping, functions |
| `Database.Sql.Runner.cs` | `SqlRunner`: running a parsed statement over the tables |
| `Database.Search.cs` | scored text search over every table (phrases, `column:value`, ranges, wildcards, fuzzy) |
| `Database.Keys.cs` | key links (two fields that match) and attachments (a table shown under one row) |
| `Database.Calls.cs` | the call surface: JSON in, JSON out, every call takes `file` |
| `Database.Sample.cs` | the demo shop used by `db.new` with `sample` |

Every Shell shares a lock when it writes, and re-reads a file another Shell changed. The panel keeps nothing but what it
shows. The `db.*` calls are in `Core.DatabaseCalls.cs`; `ARCHITECTURE.md` section 6.5 lists them.

## Connections (`Connections\`)

Everything the Services panel needs from outside the GUI. **Nothing secret is ever written under a repo**: tokens, bank data
and account numbers live in `%AppData%\Alexander\connections\`, one DPAPI-protected file per secret (`ConnectionVault`).
Also here: the local router adapters (`ILocalRouter`; only local addresses are accepted), connection health (`net.check`),
and the receiver for the Chrome page reader (`PageDataReceiver`: off until a token exists, `127.0.0.1` only, a whitelist
per page profile, scrubbed text, an expiry). The full rules are in `ARCHITECTURE.md` section 4.2.

## Desktop (`Desktop\`)

`IDesktop` lists the applications that have a window (in front first) and whether a process is running at all.
`IDesktopAnnotator` lets another module add a note to an application's row (the game watcher says it is watching).
Windows only.

## Nightreign (`Nightreign\`)

Watches the game for events (yes-or-no questions) through small squares of its picture. Off until `/game start`, and when
off there is no thread at all. The watcher only knows interfaces (`IGameScreen`, `ISquareCapture`, `IEventJudge`,
`IUsageGuard`, `ISquareRecorder`, `IRecordingEncoder`), so tests give it a made-up screen; `Nightreign.Registration.cs` is
the only place they are bound to classes. The design, the recording format and the encoder are in `ARCHITECTURE.md`
section 6.4.

**Don't build or test this while the game is running** unless at idle priority and with one build node
(`-m:1 -nodeReuse:false`): a compile takes the game's frames.

## Adding a service

1. A folder under `Services\` and a class `XCommandLayer : IServiceCommandLayer` (name, description, commands, `ExecuteAsync`).
   Put each command's definition next to its handler so the two can't drift apart.
2. A static `AddAlexanderX(this IServiceCollection)` that registers the layer (and any views, workers, internals).
3. One line in `CoreEntryPoint.Build` in Core. That is the only place Core has to name the service.
4. If a panel needs it, an `ICallHandler` in Core in front of it, not a new interface member.

## Rules

- Services never reference Core. They see the current folder, output and state through contracts and Shared.
- A service owns its files under `%AppData%\Alexander` and never writes a secret under a repo.
- Nothing may outlive its Core generation: a service stopped by a reload must dispose its threads, timers and watchers.
- Explorer, Desktop, Nightreign and the key encryption (DPAPI) are Windows only; the assembly itself targets plain net8.0
  and loads everywhere.
