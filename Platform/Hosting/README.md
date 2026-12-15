# Alexander.Hosting

The protocol between the GUI and a Shell started with `--host`: newline-delimited JSON on the Shell's stdin and stdout.
Every command window in the GUI owns one Shell process and talks to it this way.

| | |
|---|---|
| Project file | `Alexander.Hosting.csproj` (net8.0, namespace `Alexander.Hosting`) |
| References | `Alexander.Graphics` (the protocol carries `DrawOp`s) |
| Level | 1, plumbing |
| Used by | `Alexander.Shell` and `Alexander.Gui`, and nothing else: Core never sees it |
| Changing it costs | a Shell restart (it is part of the Shell itself); the GUI needs a rebuild and restart |

## The one file

`Hosting.HostProtocol.cs` holds everything:

| Type | What it is |
|---|---|
| `HostMessage` | the one envelope for every message; each type uses the fields it needs |
| `HostMessageTypes` | the `type` strings |
| `HostStages` | `progress.stage` values: `building`, `loading`, `ready`, `failed` (the last two end a start or a rebuild) |
| `ViewInputKinds`, `ViewToolFlags` | input kinds for a view (`move`, `down`, `up`, `leave`, `wheel`, `key`, `settings`, `refresh`) and which tab-bar buttons it shows |
| `SessionState`, `ViewDescriptor`, `ServiceWorkerState` | what the Shell reports about itself (prompt, folder, active layer, views, workers) |
| `PlannerInfoState`, `CommandPlanState`, `AiAnswerState` | the AI planner's and AI step's data, as the GUI sees it |
| `HostProtocol` | `Version` (1), `HostArgument` (`--host`), the JSON options, `Serialize`, `TryParse` |

## Messages

```
GUI -> Shell                                 Shell -> GUI
  init        metrics, theme                   progress    stage?, text, isError   (build, load, rebuild)
  input       id, text                         output      text, isError           (command output)
  complete    id, text                         echo        text                    (a command a view ran)
  openView    viewInstance, viewId, w, h       result      id, action, text        (input finished)
  resizeView  viewInstance, w, h               completions id, items
  viewInput   viewInstance, text=kind, ...     state       state                   (prompt, folder, layer, views, workers)
  closeView   viewInstance                     frame       viewInstance, ops, text=title
  shutdown                                     viewClosed  viewInstance, text=reason

  planInfo    id, text, folder                 planInfo    id, plannerInfo         (estimate, AI clients)
  plan        id, text, folder, profile        plan        id, plan                (commands, review, cost)
  ask         id, text, input, folder          ask         id, answer              (a Worker's AI step)
  call        id, name, payload                call        id, payload | error     (a named Core call)
                                               error       id, text                (a request failed)
```

- A request carries an `id`; the answer carries the same one. `id` 0 is for messages nobody asked for.
- Requests are answered asynchronously. The GUI never waits on the Shell from its UI thread.
- `call` is the generic route: `Name` and `Payload` (JSON) in, `Payload` (JSON) back, or `error`. It is why new
  capabilities don't change this file.
- Commands run one at a time on a command lane; views render on their own lane, so a long command never freezes a view.

## Reading and writing

- Names are camel case, matching is case-insensitive, and default values are left out, so a message only holds what it uses.
- `TryParse` returns null for any line that isn't a protocol line. That matters: until the Shell takes over stdout,
  `dotnet run` may print build chatter, and the GUI must not choke on it.
- Nothing may write to the console before the Shell has attached the protocol, because stdout *is* the protocol.

## Compatibility

Older and newer ends meet whenever a Shell starts before the GUI is rebuilt or the other way round, so new fields are
optional. `ViewDescriptor` shows the pattern: `Icon` and `Group` have defaults, and an older Shell or GUI on the other end
still works.

## Changing it

Prefer not to. A new capability is a Core call (`call`), not a new message type. If a message type really is needed:

1. add its name to `HostMessageTypes` and any fields to `HostMessage` (optional, with defaults);
2. handle it in the Shell (`Shell.HostSession.cs`) and send or handle it in the GUI (`Gui.ShellSession.cs`);
3. build both: the Shells restart by themselves, the GUI needs View > Panels > Rebuild and restart GUI.
