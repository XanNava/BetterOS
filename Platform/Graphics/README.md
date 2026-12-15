# Alexander.Graphics

A drawing surface that knows no UI framework, and the "service view" windows built on it. A service draws its own window
against `IGraphics`; the drawing is recorded where the service lives (the Shell) and replayed by the GUI.

| | |
|---|---|
| Project file | `Alexander.Graphics.csproj` (net8.0, namespace `Alexander.Graphics`) |
| References | nothing |
| Level | 1, plumbing |
| Loaded by | the Shell and the GUI (default contexts); Core's context borrows the Shell's copy |
| Changing it costs | a Shell restart (the Shell holds the one copy); the GUI needs a rebuild and restart |

## How a view reaches the screen

```
Service (in Core)                Shell                           GUI
ServiceView.Render(g) ──► RecordingGraphics ──► DrawOp list ──► replayed on Skia (Gui.SkiaGraphics.cs)
OnPointerDown, OnKeyDown ◄──────────────── viewInput messages ◄── pointer and keys in the window
```

The view never knows. It draws against `IGraphics` either way. Text is measured without a UI framework through
`ITextMeasurer` (`TextMetrics`, which the GUI sends in its `init` message), so a view can lay itself out inside the Shell.
The protocol messages that carry all this (`openView`, `frame`, `viewInput`, ...) are in `Alexander.Hosting`.

## What is in it

| File | What it holds |
|---|---|
| `Graphics.IGraphics.cs` | `IGraphics`: `Clear`, `FillRect`, `DrawRect`, `DrawLine`, `FillEllipse`, `DrawEllipse`, `DrawText`, `MeasureText`, `PushClip`, `PopClip`; coordinates are device-independent pixels, `(0,0)` at the view's top left |
| `Graphics.Primitives.cs` | `Color`, `Point`, `Size`, `Rect`, `TextStyle`, `ViewTheme` (the palette a view draws with, so it matches the GUI in light and dark) |
| `Graphics.DisplayList.cs` | `DrawOp`, `RecordingGraphics`, `ITextMeasurer`, `TextMetrics`, `DisplayList`: the recorded form |
| `Graphics.ServiceView.cs` | `ServiceView` (the base class), `IServiceViewProvider`, `ServiceViewInfo`, `ViewGroup`, `IViewHost`, and the input records (`PointerEvent`, `WheelEvent`, `KeyEvent`) |
| `Graphics.ViewSettings.cs` | a view's settings: `ViewSettingsPage`, `ViewSetting`, `ViewSettingChoice`, `ViewIcon`, `ViewSettingsStore` |
| `Graphics.ViewSettingsSheet.cs` | `ViewSettingsSheet`: draws a settings page in place of a window's content, the same for every window |
| `Graphics.Widgets.cs` | `ViewButton` and `ViewText` (trim text to a width): small immediate-mode helpers |

## Writing a view

1. Subclass `ServiceView`. Give it a `Title`, and draw in `Render(IGraphics)`. Lay out in `Render`, keep your buttons as
   fields, and hit-test them in `OnPointerDown`.
2. Call `Invalidate()` (safe from any thread) when something changed. For a live view set `RefreshInterval`.
3. Offer it from the service: register an `IServiceViewProvider` in the service's `AddAlexander...` method, with a view id
   namespaced by service (`ai.usage`, not `usage`). The GUI lists every provider's views under View > Service views and in
   a command window's Views menu.
4. `ServiceViewInfo` carries the id, title, description, an `Icon` (a code point of the Segoe MDL2 Assets font; `0` is
   none) and a `ViewGroup` (`System` blue, `Application` grey, `Automation` purple; the colours are the GUI theme's, so a
   view names a group, never a colour).
5. `IViewHost` is what a view may ask of its window: `CurrentFolder`, and `RunCommandAsync(input)` to run a command as if
   typed in the owning command window.

Refresh and settings are opt-in. Override `OnRefreshAsync` for what the tab bar's refresh button does (it also runs every
`AutoRefreshInterval`, an hour by default), and give `SettingsPage` a `ViewSettingsPage` for the gear; draw with
`RenderWithSettings` and pass pointer input to `SettingsPointerDown` / `SettingsPointerMove` first.

Chosen values are kept in `%AppData%\Alexander\view-settings.json` as `{ "<view>": { "<key>": "<value>" } }`, the same for
every view of that kind and every Shell. The GUI's panels keep theirs in the same file under `panel:<key>`, and draw them
with the same `ViewSettingsSheet`.

## Rules

- `Render` runs on the Shell's view lane (not the command lane), possibly while a command is running: read shared service
  state the thread-safe way any other caller would, and never block. (The comment on `ServiceView` still says "GUI thread";
  that was true before views were rendered in the Shell.)
- Clips must be balanced; the host pops any left over after `Render`.
- A `DrawOp` has a fixed shape per kind (`DrawOp`'s comment lists which fields each kind uses). Adding a kind means the GUI's
  replay must learn it too, which is a GUI rebuild.
- No UI framework, no reference to anything. Keep it that way: it is what lets the Shell draw without a window.
