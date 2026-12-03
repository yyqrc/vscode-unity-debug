# Changelog

All notable changes to **Unity Legacy Debugger** are documented in this file.

## [3.3.3] - 2026-12-03

### Fixes
- Fixed remaining `"type": "unity"` debugger type references in `Unity Attach Debugger` command (`startSession`) and console launch configuration snippets (`Xbox One Player`, `PS4 Player`, `SwitchPlayer`) so they use `"unity-legacy"`.

### Documentation & Packaging
- Updated `README.md` with Unity 4.x / 5.x (Mono 2.1) improvements, `.NET Framework 4.8` runtime notes, diagnostic log location, and environment variables; removed inaccurate capability notes.
- Added `CHANGELOG.md` to the VSIX package for the Visual Studio Marketplace Changelog tab and expanded extension search keywords.

## [3.3.2] - 2026-12-03

### Performance
- **SDB request pipelining**: Pipelined metadata and mirror reads (`RequestBatch` over multiplexed `packet_id`s, compatible with SDB 2.1+) to speed up multi-frame `stackTrace` and object/string/array `variables` expansion. Set `UNITY_DEBUG_DISABLE_PIPELINING=1` to disable.
- **Fast local `.mdb` symbol lookup on Mono < 2.9**: Lazily indexes local `.mdb` symbols (`MdbSourceIndex`) and resolves types across all active AppDomains instead of triggering full `EventType.TypeLoad` pauses on Unity 5.x (SDB 2.1), with automatic fallback when local symbols are unavailable. Set `UNITY_DEBUG_LEGACY_TYPELOAD=1` to force legacy mode.
- **Fast-path expression evaluation**: Direct evaluation for simple local/member/array-index paths in `Evaluate`, falling back to NRefactory for complex expressions and side-effecting getters.
- **Lazy expansion & discovery**: Lazily expand nested object children (`VariableHandle`) on `variables`/`setVariable` instead of eager `GetAllChildren()`, and lazily initialize `PlayerConnection` discovery when attaching to Unity Editor.
- **Lower overhead I/O & transport**: Enabled `TCP_NODELAY` on SDB sockets, kept a persistent `FileStream` in `Log.cs`, gated hot-path `[DIAG]` logging behind `UNITY_DEBUG_DIAG=1`, eliminated redundant `GetAssemblyObject().Domain` RPCs on Mono `< 2.45`, cleaned `type_to_source` on domain unload, and fast-pathed `ResolveBreakpoints` when no breakpoints are pending.

### Stability & Fixes
- Fixed Mono 2.1 / Unity 5.x race where concurrent non-break events (`ThreadStart`, `ThreadDeath`, `TypeLoad`) prematurely resumed the VM while paused on a breakpoint.
- Fixed `suspend=n` attach race where `HandleEventSet(VMStart)` could resume a breakpoint hit right after `OnStarted()` bound it.
- Synchronously resume and detach the target VM on DAP `disconnect` and stdin EOF before closing the transport.
- Synchronously emit `continued` and invalidate stale frame/variable handles via `TargetStarted` on continue/step.
- Returned proper DAP error responses for invalid frame handles, non-stopped execution requests, and invalid `setVariable` arguments; fixed duplicate DAP error responses.
- Supported case-insensitive `.cs` file extensions for Mono breakpoints.

### Runtime & Packaging
- Upgraded target framework of `UnityDebug` adapter and Mono debugger libraries to **.NET Framework 4.8**.
- Moved adapter and SoftDebugger diagnostic logs to `UNITY_DEBUG_LOG_DIR` or `<System Temp>/unity-legacy-debug/` instead of writing into the extension `bin/` directory.

## [3.3.1] - 2026-03-12

- Published **Unity Legacy Debugger** (`ashiqi.unity-legacy-debug`) with debugger type `unity-legacy` to avoid conflicts with official Unity extensions.
- Fixed intermittent Step In / Step Over / Step Out hang on Unity 5.x (Mono protocol 2.1) when `Step()` throws `CommandException`.
- Fixed Unity Editor freeze on breakpoint hit with Mono protocol `< 2.47` (guarded `GetPdbBlob()` calls).
- Added progress indicator (`Searching for Unity processes...`) when using the **Unity Attach Debugger** command.

## Earlier History (<= 3.0.2)

- Forked from the archived `Unity-Technologies/vscode-unity-debug` extension (MIT License). See `Changelog.txt` in the repository for historical upstream releases (`0.1.0` – `3.0.2`).
