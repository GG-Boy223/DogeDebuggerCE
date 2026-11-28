# Lua 回调输出与 MemoryRecord 销毁生命周期

日期：2026-11-28。构建：Visual Studio 2026 / x64 / Release。此批继续 CE-12/CE-15，完整 CE 事件/API 矩阵仍未完成。

## CE 源码依据

用户提供的 `<CE_SOURCE_ROOT>` 中：

- `MemoryRecordUnit.pas / TMemoryRecord.destroy`：先移出描述查找缓存，在对象及其子项仍存在时调用 OnDestroy，然后释放资源和子项。
- `LuaMemoryRecord.pas / memoryrecord_onDestroy`：接受函数或函数名；nil 取消事件；保留 legacy 全局入口。
- 已有激活顺序仍按 pre → before → 实际激活/停用 → post → after；此批补齐独立触发时的输出和清理边界。

## 回调输出

原先 print 使用显式 Execute 的临时输出缓冲，因此 UI 或热键触发 OnActivate 时会报“仅脚本执行时可用”。现在所有最外层原生调用都拥有 64 KiB 输出缓冲：表脚本、值/偏移表达式、激活/销毁回调和 VM 释放期间的终结器输出都能采集。嵌套调用共享外层缓冲，外层返回时统一发送，显式 Execute 的原有 OutputText 返回值保持不变，不重复发送嵌套日志。

输出通过仅传递 UTF-8 数据的 native callback 汇入 `LuaOutputJournal`，不从原生回调直接操作 WPF。普通输出先记录，错误随后记录；文本长度独立传递，保留内嵌 NUL。每个表的日志最多 1024 条、256 Ki 个 UTF-16 字符；移除或截断旧输出时保留计数，不静默无限增长。

“表脚本…”窗口每 150 ms 读取日志快照，只有版本变化才刷新文本。窗口关闭停止自己的刷新计时器，日志仍属于地址表；重新打开可查看之前 UI/热键触发的输出。增加“清空输出”，异常条目带错误标记。保留显式执行的 F5、停止、保存和取消行为。

日志不是完整主 Lua 控制台的替代品：主控制台仍为 MoonSharp；此批统一的是当前地址表的原生运行输出。历史仅在内存中保留，不跨应用重启保存。

## OnDestroy 与对象所有权

新增 OnDestroy 属性、函数名注册及 `memoryrecord_onActivate`、`memoryrecord_onDeactivate`、`memoryrecord_onDestroy` legacy 入口。

删除采用以下阶段：

1. 固定本次删除的完整节点集合，禁止删除同一正在求值、激活或销毁的对象。
2. 从子项向父项停用活动条目。若停用被否决，不移除任何对象、运行时或回调；已经成功停用的其他条目保持停用，外部副作用不宣称回滚。
3. 再检查一次全部节点是否仍已停用，防止后续回调重新激活前面已检查的子项。
4. 按父项到子项调用 OnDestroy。此时可读取对象及子项，当前已通知节点不再通过描述查找到；禁止销毁过程中的重入删除、激活、改定义和移动，以免对象重新进入活动状态。
5. 即使某个 OnDestroy 抛错，也完成整个集合的资源释放、回调取消和结构移除，之后报告 `MemoryRecordDestructionException`，明确说明删除已完成并附带回调错误。

UI 删除/清空捕获这种“已完成但回调失败”的结果后重新读取表快照，立即移除已删除行并显示具体原因。Lua delete 调用也得到明确错误；旧 userdata 已失效。整表替换在释放旧 VM 前通知旧对象，释放阶段禁止终结器重新创建旧表条目。

普通 UI 编辑不是销毁：保留 UpdateAsync 的替换定义接口，同时把 Lua 身份映射转移到新定义，原有 userdata、激活回调和 OnDestroy 都保留，不触发虚假的销毁通知。

## 可恢复关闭

此前 DisposeAsync 在停用检查之前已取消冻结循环，回调拒绝停用后表虽然仍在，冻结却停止了。现在先取消正在运行的表脚本，再取得队列所有权并进行停用/销毁；只有清理可以完成时才停止冻结计时器、解绑目标事件并释放原生状态和句柄。

停用被拒绝会保持表、Lua 环境和冻结工作循环可用，用户可以修正回调后再次关闭。UI 的数值刷新计时器也只在底层成功关闭后停止。

最后释放时 OnDestroy 的错误记录在表日志中，但不会阻止已经决定释放的资源完成清理。正常 Remove/Load 仍报告带明确完成状态的异常。文件 I/O 等同步宿主调用仍只能在回调边界观察取消，未宣称可中断任意同步系统调用。

## 验证与产物

`LuaEventVerification.cs` 覆盖真实 x64/x86 目标：

- UI、热键、值表达式和嵌套脚本的输出；无重复发送；错误前输出保留。
- 普通编辑保留 Lua 身份和回调，不触发 OnDestroy。
- 父子销毁顺序、描述索引移除、旧引用失效、函数名/legacy 注册、回调失败后的完整清理。
- 子项停用否决和后续回调重新激活，均在结构移除前停止删除。
- 整表替换、终结器创建条目的限制、有界日志与显式清空。
- 关闭被否决后，真实目标被外部改值，后台冻结仍恢复原值；修正回调后再次关闭成功。
- OnDestroy 出错后的最终释放，以及关闭时取消正在执行的原生脚本。

WPF 验证实际脚本窗口自动显示回调日志、重开恢复历史、删除错误后行与提示同步。已检查 `artifacts/ce-lua-events/ui/lua-callback-output.png` 的实际渲染。

```powershell
.\verification\Run-Smoke.ps1 -IncludeX86 -ArtifactsDirectory artifacts/ce-lua-events
dotnet artifacts/ce-lua-events/DebuggerSmoke.dll verification/NativeFixture/fixture-x64.exe --lua-events
dotnet artifacts/ce-lua-events/DebuggerSmoke.dll verification/NativeFixture/fixture-x64.exe --table-ui artifacts/ce-lua-events/ui
dotnet artifacts/ce-lua-events/DebuggerSmoke.dll verification/NativeFixture/fixture-x86.exe --table-ui artifacts/ce-lua-events/ui-x86
```

最终证据：构建 0 警告、0 错误；全量 x64/x86 回归 1553 项通过，本批事件专项各 39 项；两个目标均输出 ALL CHECKS PASSED。WPF 两种目标各 47 项通过，两份绑定错误日志均为 0 字节。主程序和原生 DLL 的 PE Machine 均为 AMD64；git diff --check 与 UTF-8 No BOM 检查通过。

日志位于 `verification/ce-lua-events-build.log`、`ce-lua-events-smoke.log`、`ce-lua-events-ui.log`、`ce-lua-events-ui-x86.log`，产物为 `artifacts/ce-lua-events/`。

## 仍需继续

选择集合和多选、MemoryRecordHotkey 对象及全部事件、完整 Lua 调试/主控制台共享、VM warning channel、全部终结器异常、异步 Auto Assembler 生命周期、跨表环境和长时间并发压力仍未齐。销毁期间禁止重新激活/移动对象及完成清理后再报告错误，是明确的生命周期约束；未将 CE 所有异常分支或任意重入副作用宣称为等价。
