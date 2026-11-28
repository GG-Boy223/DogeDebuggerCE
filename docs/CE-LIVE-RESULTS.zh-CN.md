# CE 可见结果的实时值刷新

日期：2026-11-28。用户要求对标全部 CE 本地用户态功能、实现细节和使用行为，并要求布局美观。本批修正结果列表“当前值”一直停留在扫描时刻的行为，接通可见行实时读取、独立历史值和生命周期控制。整个 CE 重构目标仍未完成。

后续显示进展见 [结果基数显示](CE-RESULT-RADIX.zh-CN.md)：默认/十六进制或十进制菜单、比较列同步格式化及原始自定义历史值可见转换已接入；本文记录保留为此前检查点。全部显示类型覆盖、全局有符号设置等仍未完成。

## CE 源码追踪

基线：`<CE_SOURCE_ROOT>`。下表仅表示本批审查的调用分支，不表示整个文件已审完。

| 文件（相对 Cheat Engine/） | 核对依据 | SHA-256 |
|---|---|---|
| `foundlisthelper.pas` | `RefetchValueList` 读取可见区并清除值缓存；`GetAddress` 按结果具体类型读取当前目标；分组按已保存的偏移逐元素读取 | `0116ed85b5ed2595f62763ad5f917d8422ccae835c6f0eeacbb01d6fe3c6d8df` |
| `byteinterpreter.pas` | `readAndParseAddress` 的数值/浮点/字符串/AOB/自定义读取，失败显示 `???`；二进制 found-list 独立路径使用 `??` | `68f3c90def489ffe5eddb8fab740cdca2a922379b07b4289a3855457d0f3b832` |
| `MainUnit.pas` | found-list 当前值来自 `GetAddress`，历史列由保存扫描处理器获取；`UpdateFoundlisttimerTimer` 调用刷新 | `a54579b23260efbebd9913d54aab0381dc7a784fb851de054c83547c9c35c489` |
| `MainUnit.lfm` | `UpdateFoundlisttimer.Interval = 500` | `3b8b12033c679d73851d1c1124ca634d0b8248c8264195c815b31c9eb99f1bfc` |

另外核对 `formsettingsunit.pas` 的 `editUpdatefoundInterval` 正整数检查和保存/应用，以及 `MainUnit2.pas` 的 `Update Foundaddress list Interval` 恢复。该刷新间隔与地址表刷新、冻结间隔独立。

## 实现与所有权

`MemoryValueMatch.DisplayValue`、`CurrentBytes`、`PreviousBytes` 和 `PreviousValueText` 继续表示捕获的扫描结果。新增可观察的 `LiveValue`、错误和提示属性用于 UI“当前值”列；刷新不改变候选、原始字节、类型元数据或复扫比较基线。旧 API 的捕获语义保留。

`MemoryScanLiveReader` 按结果自身的字段定义读取目标：

- 标准数值保留具体类型，当前浮点可显示 NaN/Infinity，不把扫描谓词中的过滤规则套到显示。
- 字符串使用捕获的代码页和字段宽度；AOB 显示完整字节字段；Binary 使用捕获的起始位、长度与十进制/位串格式。
- 分组使用已捕获的元素偏移，不重新匹配表达式、不改变 picked 转表的位置。保留原命令文本，避免解析器默认把所有元素标为 picked 后额外显示并不存在的 P 修饰符。
- 自定义类型用当前目标地址执行转换，检查 owner、ID、revision 和元数据。类型删除/替换影响对应行，其余正常行仍可读取。
- 数值/字符串/AOB 等字段必须完整读取；失败显示 `???`，Binary 分支按 CE 显示 `??`，并提供原因。后续成功读取清除错误。

`AddressTableRuntime.ReadScanResultsAsync` 捕获一批结果，在所属地址表 gate 下使用已有独立目标句柄。自定义类型在执行前取得定义 lease，逆序释放；取消同时传入批次循环与原生 Lua 回调。部分行解码/转换失败返回行错误，取消和会话失效则丢弃整批，避免发布部分混杂结果。单批 API 限制为一个最多 10000 行的结果页，实际界面仅传可见行。

保存扫描对象和历史数据不持有 live reader 或 VM。原始自定义基线的“尚未转换”状态有显式布尔标记，变色判断不依赖占位文本，避免真实字符串与提示文本相同时被误判。

## 可见行与交互

`MemorySearchView.LiveResults.cs` 从已实现的 DataGrid 行容器获取真正可见的行。隐藏、卸载和切换 DataContext 时取消注册；滚动使旧批次失效并读取新可见区。不会每 500 ms 遍历整个磁盘结果或执行当前页全部 1000 个自定义转换。

`MemorySearchViewModel.LiveResults.cs` 只允许一个待执行/进行中的刷新任务，避免慢转换器积累定时器队列。版本号与目标会话身份保护异步提交：翻页、重扫、重置、隐藏、关闭、目标关闭和新会话都能阻止旧批次覆盖新结果。关闭先取消并等待刷新，再释放所属表。

更新只修改既有行对象的显示属性，保留选择和虚拟化容器。与历史比较值不同的正常值使用既有变色样式；不可读/转换失败的当前值以红色显示并可悬停查看完整原因。结果转表仍传递捕获的类型/长度/位偏移，再由地址表读取当前目标值。

全局“设置 → 扫描设置 → 结果列表”增加独立刷新间隔，默认 500 ms，允许 1–2147483647 的整数毫秒。保存、取消和恢复使用既有设置流程；小数值明确拒绝。间隔改变时取消旧刷新并重新计时，避免旧任务在刚延长间隔后立即发布一次更新。

## 验证范围

核心专项 `LiveScanResultsVerification` 覆盖：

- 当前数值与历史捕获分离、变色恢复、刷新后复扫仍使用旧基线。
- 非有限浮点、AOB、跨字节位域、GBK、零终止和非法 UTF-8。
- 无序分组的固定偏移、表达式已不匹配后的实时值、按原偏移转表。
- 原始自定义结果分页零转换，单行 live 刷新一次转换，历史 raw 不变。
- 自定义字符串、类型版本变化、删除、单行转换错误以及其余行继续工作。
- 无限回调受 Lua 预算约束；确认实际运行的有限长批次可取消，未发布部分数据，lease 可释放。
- 跨页部分不可读、重新可读后恢复、目标关闭、同 PID 重开后的新 session identity、已关闭表拒绝刷新。

WPF 专项 `LiveScanResultsUiVerification` 使用真实已加载窗口验证定时刷新与可见行，覆盖选择保持、当前值单元格绑定、转表、滚动、分页、隐藏/重新显示、全局间隔变更、复扫、撤销、重置、自定义类型失效和关闭。隐藏行不会自动刷新。实际缩窄宿主窗口后检查可见列总宽度，不能把隐藏的类型列计算为显示溢出。

产物目录：`artifacts/ce-live-results/`。日志：`verification/ce-live-results-build.log`、`ce-live-results-full-x64.log`、`ce-live-results-full-x86.log`、`ce-live-results-ui-x64.log`、`ce-live-results-ui-x86.log`。

| 检查 | 结果 |
|---|---|
| Release 构建 | 0 警告、0 错误 |
| 核心全量 x64 | 2584 PASS，ALL CHECKS PASSED |
| 核心全量 x86 | 2591 PASS，ALL CHECKS PASSED |
| 核心合计 | 5175 PASS |
| WPF x64 / x86 | 各 301 PASS，绑定错误日志各 0 字节 |
| 本轮新增专项 | 每种目标核心 54 项、WPF 33 项 |

截图位于 `artifacts/ce-live-results/ui-x64/` 与 `ui-x86/`：`live-results-changed.png`、`live-results-unavailable.png`、`live-results-settings.png`。已检查实时值/历史列、窄窗口错误状态及设置卡片。

以下命令在仓库根目录的 Visual Studio Developer PowerShell 中执行。

```powershell
MSBuild.exe `
  verification/DebuggerSmoke/DebuggerSmoke.csproj /restore /t:Build `
  /p:Configuration=Release "/p:OutDir=$((Join-Path $PWD 'artifacts/ce-live-results') + '/')" /v:normal

dotnet artifacts/ce-live-results/DebuggerSmoke.dll verification/NativeFixture/fixture-x64.exe --live-results
dotnet artifacts/ce-live-results/DebuggerSmoke.dll verification/NativeFixture/fixture-x64.exe
dotnet artifacts/ce-live-results/DebuggerSmoke.dll verification/NativeFixture/fixture-x86.exe
dotnet artifacts/ce-live-results/DebuggerSmoke.dll verification/NativeFixture/fixture-x64.exe --table-ui artifacts/ce-live-results/ui-x64
dotnet artifacts/ce-live-results/DebuggerSmoke.dll verification/NativeFixture/fixture-x86.exe --table-ui artifacts/ce-live-results/ui-x86
```

## 尚未完成的差异

1. 完整 found-list 显示覆盖类型、十六进制/有符号切换、多个历史列、重定位及全部上下文菜单和快捷键尚未对齐。本批保留捕获类型的显示解释，未实现任意显示覆盖。
2. 原始未知值的可见候选展示、原始自定义比较列“未转换”显示、历史转换闭包实时重算等仍与 CE 部分路径不同。本批只补齐当前值读取，不等于完整 FoundList API 或历史显示实现。
3. 字符串使用已实现的严格代码页解码，其全部系统 ANSI 行为未对齐。分组显示为控制 UI 成本保留每元素 80 字符和整体约 2048 字符截断，完整长文本查看仍待补齐。
4. 每表 Lua VM、类型版本拒绝策略、转换预算仍有此前记录的全局环境兼容差异。分组自定义 `C(...)`、完整 Lua MemScan/FoundList、全局注册/持久化继续在目标内。
5. 本批验证包含普通和窄宿主窗口，未完成全部 DPI、主题、极长自定义文本、多窗口并发和长期性能矩阵。刷新期间仍会占用本表 gate，慢回调的更细调度需要继续实测。

网络/GDB/ceserver、Unreal、驱动端暂缓；其余完整 CE 目标保持进行中。测试数量不代表全部功能域完成。
