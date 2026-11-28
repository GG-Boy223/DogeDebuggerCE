# CE 结果列表基数显示

日期：2026-11-28。本批在实时结果读取上接入 CE 的“默认 / 十六进制（或十进制）”右键显示选择。完整 CE 重构目标尚未完成。

后续类型覆盖见 [结果显示类型](CE-RESULT-DISPLAY-TYPES.zh-CN.md)：六种标准类型、动态自定义类型菜单及 AllTypes 特殊历史解释已接入；本文关于类型覆盖未实现的描述保留为当时检查点，完整有符号设置和多历史列仍未齐。

## 用户约束与本轮范围

用户补充“后续的调整，不要动已经扩展的功能”。此前关于清理 AI/MCP/Unreal 入口的方向已撤回，只有只读检查，没有执行删除、隐藏或禁用。已有扩展的入口、快捷键、配置及启动行为保持不变。本轮实现仅涉及 CE 扫描结果显示；新增业务行为仍需 CE 源码依据。

## CE 源码依据

基线为用户提供的 `<CE_SOURCE_ROOT>`。

| 文件（相对 Cheat Engine/） | 相关实现 | SHA-256 |
|---|---|---|
| `MainUnit.pas` | `miChangeDisplayTypeClick` 保存显示选项；`foundlistpopupPopup` 根据默认进制设置反向菜单文字；结果列表将 tag=7 解释为默认进制取反；新搜索恢复默认 | `a54579b23260efbebd9913d54aab0381dc7a784fb851de054c83547c9c35c489` |
| `MainUnit.lfm` | `miDisplayHex` 与 `miDisplayDefault` 为同组 RadioItem，前者 tag=7 | `3b8b12033c679d73851d1c1124ca634d0b8248c8264195c815b31c9eb99f1bfc` |
| `byteinterpreter.pas` | `readAndParsePointer` 的 Byte/Word/Dword/Qword/Single/Double/AOB/Custom 进制解释与最小位数 | `68f3c90def489ffe5eddb8fab740cdca2a922379b07b4289a3855457d0f3b832` |
| `savedscanhandler.pas` | `getStringFromAddress` 读取历史原始字节并使用相同 hexadecimal 参数格式化；自定义历史值由转换器解释 | `ada7dccfa3e0dab649ff7cda2806aad429c96d6787a4339eba6106a1d02645a7` |

这组选择改变 found-list 显示，不修改 memscan 的值类型、输入值、扫描谓词或候选地址。它是相对默认进制的单选状态，重复点击同一项不能反复翻转进制。

## 实现细节

- `MemoryResultDisplayFormat` 独立处理显示。Byte/Word/Dword 的十六进制最小宽度为 2/4/8；CE Qword 的最小宽度是 8，值更大时自然扩展；Double 请求 16 位。普通浮点显示原始 IEEE 位模式。
- CE 自定义整数将转换后的 Int32 位模式显示为八位十六进制；自定义 Float 和 String 忽略 hexadecimal 标志，保留转换后的文本/浮点值。没有把原始自定义布局当成普通 Int32。
- AOB 显示逐字节十六进制或无符号十进制，按 CE 添加字节分隔空格。字符串继续按捕获编码显示，不改变文字内容。
- `ResultHexadecimal` 随扫描请求/代次捕获默认显示进制。面板“默认”使用该值，另一个选项取反；十六进制搜索默认显示十六进制，反向项显示“十进制”。AOB 使用默认十六进制显示。
- 当前值与比较值独立读取/格式化。自定义历史原始字节通过绑定转换器再次转换，并传同一候选目标地址；原始未知值比较列因此可以显示逻辑值，但磁盘原始快照和捕获文本不被改写。
- 比较列采用独立 `LiveComparisonValue` / 错误状态；当前读取失败仍可显示正常历史值，历史转换失败不隐藏正常当前值。变色以格式化后的可比较值判断。
- 保留原 `ReadScanResultsAsync` 的签名与只读当前值语义，新增独立的 `ReadScanResultPresentationAsync`，避免同名重载使原调用的 `default` 参数产生歧义。
- 右键菜单使用实际 PlacementTarget 的 DataContext，重复选择后仍同步单选状态。翻页、复扫、撤销保留当前显示选择，新搜索复位；变更显示时取消旧刷新，使旧格式不能覆盖新格式。
- 转表继续使用捕获的具体类型、宽度和扫描输入进制，不把临时显示进制写成另一种地址定义。

## 验证与交付

产物：`artifacts/ce-result-radix/DogeDebugger.exe`。核心专项 `ResultRadixVerification` 覆盖整数边界、Qword/Double 补零差异、普通/自定义浮点区别、AOB、字符串、当前与历史独立失败、原始自定义历史转换、显示不改变复扫或转表定义。

WPF 专项使用实际结果 ContextMenu 和菜单 Click 事件，覆盖默认/反向单选、重复点击、实际当前/比较单元格、扫描输入不变、实时更新、磁盘分页、复扫、撤销、新搜索复位、十六进制搜索默认与自定义历史显示。已检查普通与窄窗口渲染。

| 验证项 | 结果 |
|---|---|
| Release 构建 | 0 警告、0 错误 |
| 核心全量 x64 | 2623 PASS，ALL CHECKS PASSED |
| 核心全量 x86 | 2630 PASS，ALL CHECKS PASSED |
| 核心合计 | 5253 PASS |
| WPF x64 / x86 | 各 328 PASS，绑定日志各 0 字节 |
| 本批新增专项 | 每种目标核心 39 项、WPF 27 项 |

扩展保留核验：`App.xaml.cs`、`MainWindow.xaml`、`MainWindow.xaml.cs`、`MainViewModel.cs`、`SettingsWindow.xaml.cs`、`ViewCommands.cs` 的 SHA-256 与本轮修改前一致。没有执行此前提出的扩展入口清理；这条保留规则已同步到总基线和状态文档。

日志在 `verification/ce-result-radix-build.log`、`ce-result-radix-full-x64.log`、`ce-result-radix-full-x86.log`、`ce-result-radix-ui-x64.log`、`ce-result-radix-ui-x86.log`。截图在 `artifacts/ce-result-radix/ui-x64/`、`ui-x86/`，文件名为 `result-radix-hex.png`、`result-radix-custom.png`。

以下命令在仓库根目录的 Visual Studio Developer PowerShell 中执行。

```powershell
MSBuild.exe `
  verification/DebuggerSmoke/DebuggerSmoke.csproj /restore /t:Build `
  /p:Configuration=Release "/p:OutDir=$((Join-Path $PWD 'artifacts/ce-result-radix') + '/')" /v:normal

dotnet artifacts/ce-result-radix/DebuggerSmoke.dll verification/NativeFixture/fixture-x64.exe --live-results
dotnet artifacts/ce-result-radix/DebuggerSmoke.dll verification/NativeFixture/fixture-x64.exe
dotnet artifacts/ce-result-radix/DebuggerSmoke.dll verification/NativeFixture/fixture-x86.exe
dotnet artifacts/ce-result-radix/DebuggerSmoke.dll verification/NativeFixture/fixture-x64.exe --table-ui artifacts/ce-result-radix/ui-x64
dotnet artifacts/ce-result-radix/DebuggerSmoke.dll verification/NativeFixture/fixture-x86.exe --table-ui artifacts/ce-result-radix/ui-x86
```

## 未完成范围

1. CE 结果显示类型覆盖（Byte/Word/Dword/Qword/Float/Double/其他自定义类型）、多历史列、全局有符号显示设置仍未完整接入。当前十进制保留捕获类型的有符号语义，不能宣称 CE 所有全局显示选项已一致。
2. Binary/Grouped 的基数组合当前保留既有位串/捕获分组解释，需要继续核对原版 `foundlistDisplayOverride` 的特殊分支；本批不据此宣布所有结果类型的显示覆盖完成。
3. 显示成比原类型更宽的字段需要补齐历史记录完整字节覆盖。不能从当前内存补造历史值、不能用零填充缺失字节，也不能只提供菜单而把错误历史解释成成功。
4. 自定义回调的全局 VM、全部注册/替换规则、完整 Lua MemScan/FoundList 及分组 C(...) 等仍在完整目标内。当前显示使用每表串行 VM 与类型身份检查，取消和预算沿用既有约束。

用户已扩展的功能保持原样。网络/GDB/ceserver、Unreal 与驱动端的暂缓表示本轮不新增/重构这些模块，不移除已有实现。
