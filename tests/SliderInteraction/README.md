# Slider pointer regression

This runner compiles the real `modern_ui/MainWindow.axaml` and code behind with
Avalonia.Headless 11.2.5 and the Fluent slider template. Mouse events travel through
the real input system, including track buttons, thumb, capture and routed events.
The game service and elevation helper are substitutes: no game process is read or
written, and no desktop window is created.

The 36 scenarios cover slider capture/release behavior, the update overlay and the custom title bar:
maximize/restore state and labels, title-bar double click, fixed-size behavior,
minimize, close and Alt+F4. Native window movement, resize borders and the Windows
system menu use the platform API and are not simulated by the headless runner.
Update checks use an in-memory HTTP substitute and a temporary cache; no release
server is contacted and no real installer is launched.
The update cases also verify that a failed check can retry and report the current
version as latest without offering an installation.
Automatic update prompts appear only for new versions, remain dismissed for the
same version during a run, and stay closed for current versions or failed checks.
Performance cases hold a substitute game read in flight to verify that concurrent
refreshes share one read and closing waits to dispose the service without updating
the closed window. They also verify that minimizing or hiding pauses polling,
restoring refreshes immediately, and unavailable games use a slower polling interval.
An apply performed during an existing read must perform a fresh read afterward,
so the displayed environment reflects the completed operation.
Preset and restore checks keep the clock independent, simulate ignored changes and
exceptions, and verify that closing or restarting the game drops queued requests.

Run from the workspace root:

```powershell
.\_deps\dotnet8\sdk\dotnet.exe restore tests/SliderInteraction/SliderInteraction.csproj --source https://api.nuget.org/v3/index.json
.\_deps\dotnet8\sdk\dotnet.exe run --project tests/SliderInteraction/SliderInteraction.csproj --no-restore
```

An optional command line substring selects test names. The MSBuild property
`MainWindowCodeBehind` can point to a saved earlier code behind to check that the
same scenarios reproduce a regression.

The runner loads the same dark theme and fonts as the shipped window.
To render its default size, minimum size, locked and waiting states offscreen:

```powershell
.\_deps\dotnet8\sdk\dotnet.exe run --project tests/SliderInteraction/SliderInteraction.csproj --no-restore -- --render _case/ui_previews
```

Rendering uses Skia with a headless window, validates that the key controls fit
inside the window without text clipping or overlap, and saves PNGs without
opening a desktop window or reading the game. The minimum preview uses the
window's declared minimum width and height.
