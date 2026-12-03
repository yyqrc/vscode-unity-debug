# Unity Legacy Debugger

专为 **Unity 4.x / 5.x** 打造的 VS Code C# 调试扩展，通过 Mono Soft Debugger（SDB）协议直接附加到 Unity Editor 与各平台 Player 进行断点调试。

> **注意**：Unity 2018 及以上版本请使用官方的 [Unity extension for Visual Studio Code](https://marketplace.visualstudio.com/items?itemName=visualstudiotoolsforunity.vstuc)。

## 相比归档原版的核心改进

基于已归档的 `Unity-Technologies/vscode-unity-debug`，针对 **Unity 4.x / 5.x（Mono SDB 2.1 协议）** 做了深度稳定性修复与性能优化：

- **Mono 2.1 / Unity 5.x 稳定性修复**
  - 修复 Mono 协议 `< 2.47` 命中断点后因调用不支持的 `GetPdbBlob` 导致的 Unity 冻死问题。
  - 修复 Mono 2.1 下单步调试（Step In / Over / Out）偶发卡死的问题。
  - 修复暂停期间并发非断点事件（`ThreadStart` / `ThreadDeath` / `TypeLoad`）或 `suspend=n` 附加时序导致的误续跑竞态。
  - 断开调试或通道关闭（EOF）时同步恢复并分离目标 VM，避免结束调试后 Unity Editor 卡死。
- **性能优化**
  - 引入 SDB 请求管道化（`RequestBatch`）并启用 `TCP_NODELAY`，显著加快多帧调用栈读取及对象/字符串/数组展开速度。
  - 在 Mono `< 2.9` 上通过本地 `.mdb` 符号按需索引跳过全量 `EventType.TypeLoad` 暂停，加快附加与断点解析（本地符号不可用时自动回退）。
  - 简单局部变量/成员/数组下标表达式走无副作用直读快路径，嵌套变量子节点按需懒加载，附加 Unity Editor 时懒初始化 `PlayerConnection` 广播发现。
- **使用体验改进**
  - 支持 `.cs` 断点路径大小写不敏感匹配。
  - 诊断日志改写至系统临时目录，不再污染扩展安装目录的 `bin/` 文件夹。

## 功能特性

- 为 Unity Editor 和各平台 Players（Windows、macOS、Linux、iOS、Android、Xbox One、PS4、Switch）附加 C# 调试器
- 条件断点、命中次数断点与函数断点
- 变量查看、悬停求值、监视表达式与运行时修改变量值
- 调试侧边栏异常断点配置（`Always` / `Never`）
- 通过 QuickPick 进程选择器支持多 Unity Editor 实例附加（同时兼容 `EditorInstance.json`）

## 系统要求

- VS Code `1.47+`
- [C# 扩展](https://marketplace.visualstudio.com/items?itemName=ms-dotnettools.csharp)
- **Windows**：.NET Framework 4.8（Windows 10 1903+ 与 Windows 11 默认自带，原生运行）
- **macOS / Linux**：Mono 运行时（需确保 `mono` 在 `PATH` 中）

## 使用方法

在 `.vscode/launch.json` 中添加调试配置后按 `F5` 开始调试：

```json
{
    "name": "Unity Editor",
    "type": "unity-legacy",
    "request": "launch"
}
```

当同时运行多个 Unity Editor 实例时，会自动弹出进程选择列表供你选择要附加的目标。

也可以打开命令面板（`Ctrl+Shift+P` / `Cmd+Shift+P`），运行 **Unity Attach Debugger** 从所有已发现的 Unity Editor 和 Player 进程中选择附加。

## 支持的目标平台

| 目标平台 | 配置名称 |
|---------|---------|
| Unity Editor | `Unity Editor` |
| Windows Player | `Windows Player` |
| macOS Player | `OSX Player` |
| Linux Player | `Linux Player` |
| iOS Player | `iOS Player` |
| Android Player | `Android Player` |
| Xbox One | `Xbox One Player` |
| PS4 | `PS4 Player` |
| Nintendo Switch | `SwitchPlayer` |

## 排障与环境变量

诊断日志默认输出到 `<系统临时目录>/unity-legacy-debug/UnityDebug-log.txt`（Windows 下通常为 `%TEMP%\unity-legacy-debug\UnityDebug-log.txt`）。

| 环境变量 | 取值 | 说明 |
|---------|------|------|
| `UNITY_DEBUG_LOG_DIR` | 目录路径 | 自定义日志输出目录。 |
| `UNITY_DEBUG_DIAG` | `1` 或 `true` | 开启详细的 `[DIAG]` 适配器与 SoftDebugger 诊断日志。 |
| `UNITY_DEBUG_DISABLE_PIPELINING` | `1` | 关闭 SDB 请求管道化（用于兼容排障回退）。 |
| `UNITY_DEBUG_LEGACY_TYPELOAD` | `1` 或 `true` | 在 Mono `< 2.9` 上强制回退到传统 `TypeLoad` 断点解析模式。 |

## 已知限制

- 专为 Unity 4.x 和 5.x（Mono 协议版本 2.1）设计，未在 Unity 2017+ 上测试。
- 不支持日志断点（Logpoints）与热重载 / 编辑并继续（Edit and Continue）。

## 致谢

基于 Unity Technologies 归档的 [unity-debug](https://github.com/Unity-Technologies/vscode-unity-debug) 扩展（MIT License）。

## 许可证

MIT
