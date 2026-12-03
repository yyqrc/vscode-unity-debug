# Unity Legacy Debugger

A VS Code extension for debugging **Unity 4.x / 5.x** projects via the Mono Soft Debugger (SDB) protocol. Attach a C# debugger to Unity Editor and Players directly from VS Code.

> **Note:** For Unity 2018+ projects, use the official [Unity extension for Visual Studio Code](https://marketplace.visualstudio.com/items?itemName=visualstudiotoolsforunity.vstuc) instead.

## Improvements Over Archived `unity-debug`

Built on the archived `Unity-Technologies/vscode-unity-debug` extension and hardened for **Unity 4.x / 5.x (Mono SDB protocol 2.1)**:

- **Mono 2.1 / Unity 5.x stability fixes**
  - Prevents Unity from freezing on breakpoint hit on Mono protocol `< 2.47` (skips unsupported `GetPdbBlob` calls).
  - Fixes intermittent hangs during Step In / Step Over / Step Out when Mono 2.1 rejects a step request.
  - Fixes race conditions where concurrent non-break events (`ThreadStart`, `ThreadDeath`, `TypeLoad`) or `suspend=n` attach startup prematurely resumed the VM while paused on a breakpoint.
  - Synchronously resumes and detaches the target VM on disconnect or EOF so Unity Editor does not hang after ending a debug session.
- **Performance optimizations**
  - Pipelines SDB metadata and mirror reads (`RequestBatch` with `TCP_NODELAY`) for faster multi-frame call stacks and object/string/array inspection.
  - Lazily indexes local `.mdb` symbols on Mono `< 2.9` to avoid full `EventType.TypeLoad` pauses during attach and breakpoint binding, with automatic fallback when local symbols are unavailable.
  - Fast-path evaluation for simple local/member/array-index expressions, lazy expansion for nested variable children, and lazy `PlayerConnection` discovery when attaching to Unity Editor.
- **Usability**
  - Case-insensitive `.cs` breakpoint path matching.
  - Diagnostic logs written to the system temp directory instead of the extension `bin/` directory.

## Features

- Attach C# debugger to Unity Editor and Players (Windows, macOS, Linux, iOS, Android, Xbox One, PS4, Nintendo Switch)
- Conditional breakpoints, hit-count breakpoints, and function breakpoints
- Variable inspection, hover evaluation, Watch expressions, and runtime variable editing
- Exception breakpoint configuration (`Always` / `Never`) in the Debug sidebar
- Multi-instance Unity Editor selection via QuickPick (with optional `EditorInstance.json` support)

## Requirements

- VS Code `1.47+`
- [C# extension](https://marketplace.visualstudio.com/items?itemName=ms-dotnettools.csharp)
- **Windows:** .NET Framework 4.8 (pre-installed on Windows 10 1903+ and Windows 11; runs natively)
- **macOS / Linux:** Mono runtime (`mono` available on `PATH`)

## Usage

Add a debug configuration in `.vscode/launch.json` and start debugging (`F5`):

```json
{
    "name": "Unity Editor",
    "type": "unity-legacy",
    "request": "launch"
}
```

When multiple Unity Editor instances are running, a QuickPick list prompts you to choose which process to attach to.

You can also open the Command Palette (`Ctrl+Shift+P` / `Cmd+Shift+P`) and run **Unity Attach Debugger** to pick from all discoverable Unity Editor and Player processes.

## Supported Targets

| Target | Config name |
|--------|-------------|
| Unity Editor | `Unity Editor` |
| Windows Player | `Windows Player` |
| macOS Player | `OSX Player` |
| Linux Player | `Linux Player` |
| iOS Player | `iOS Player` |
| Android Player | `Android Player` |
| Xbox One | `Xbox One Player` |
| PS4 | `PS4 Player` |
| Nintendo Switch | `SwitchPlayer` |

## Troubleshooting & Environment Variables

Diagnostic logs are written to `<System Temp>/unity-legacy-debug/UnityDebug-log.txt` (for example, `%TEMP%\unity-legacy-debug\UnityDebug-log.txt` on Windows).

| Environment Variable | Value | Purpose |
|----------------------|-------|---------|
| `UNITY_DEBUG_LOG_DIR` | Directory path | Override the diagnostic log output directory. |
| `UNITY_DEBUG_DIAG` | `1` or `true` | Enable verbose `[DIAG]` adapter and SoftDebugger logs. |
| `UNITY_DEBUG_DISABLE_PIPELINING` | `1` | Disable SDB request pipelining (compatibility fallback). |
| `UNITY_DEBUG_LEGACY_TYPELOAD` | `1` or `true` | Force legacy `TypeLoad`-based breakpoint resolution on Mono `< 2.9`. |

## Known Limitations

- Designed for Unity 4.x and 5.x (Mono protocol version 2.1). Not tested with Unity 2017+.
- Logpoints and Hot Reload / Edit and Continue are not supported.

## Credits

Based on the archived [unity-debug](https://github.com/Unity-Technologies/vscode-unity-debug) extension by Unity Technologies (MIT License).

## License

MIT
