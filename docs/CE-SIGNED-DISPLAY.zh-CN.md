# CE 全局有符号显示与地址记录继承

日期：2026-11-28。本批接入 CE 的全局“按有符号显示数值”设置，区分结果列表捕获的 signed 标志与地址记录继承的默认值。已有扩展保持原样，完整 CE 目标仍未完成。

## 源码依据

基线：用户提供的 `<CE_SOURCE_ROOT>`。

| 文件（相对 Cheat Engine/） | 对照行为 | SHA-256 |
|---|---|---|
| `formsettingsunit.lfm` | General 页 Address list specific 下 `cbShowAsSigned`，未设 Checked，默认关闭 | `08f4d21af89838e64eb1dbad6968cedac475d479c2da75afbb0f996c854081dd` |
| `formsettingsunit.pas` | 保存 `Show values as signed` 全局配置 | `a7bf2b7b775a8b500b0b88476b699b74a012367e979b652e1a236b642bdf63c7` |
| `MainUnit2.pas` | 657–658，配置存在时恢复 signed 设置 | `564bd5337708c88d747849e44c577b0102394a249cb321fe5c1a0eb878bc95d1` |
| `MainUnit.pas` | MemScanDone/scanEpilogue 把全局设置传入 foundlist.Initialize；类型/radix override 当前读取不传 signed，历史列传 foundlist.isSigned；UndoScanClick 使用不改变 signed 的 Initialize 重载 | `a54579b23260efbebd9913d54aab0381dc7a784fb851de054c83547c9c35c489` |
| `foundlisthelper.pas` | 带 signed 参数的 Initialize 捕获显示标志，普通初始化不改变 signed；GetAddress 用其读取默认当前值 | `0116ed85b5ed2595f62763ad5f917d8422ccae835c6f0eeacbb01d6fe3c6d8df` |
| `byteinterpreter.pas` | 默认数值与 found-list AOB 的有符号十进制解释；十六进制保留位模式，自定义整数保留转换器的 Int32 返回语义 | `68f3c90def489ffe5eddb8fab740cdca2a922379b07b4289a3855457d0f3b832` |
| `MemoryRecordUnit.pas` | GetShowAsSigned 的全局继承与显式覆盖；XML 有/无 ShowAsSigned 区别；GetValue/冻结使用有效 signed，地址表 AOB 不应用 signed 字节解释 | `21ca5ba1c59b0fa7400c5b76dc9f39da77629f45ab58fb0ad9c458240626535a` |

## 行为

### 结果列表

- 全局设置默认 false，放在“设置 → 常规 → 地址列表”。保存恢复采用现有 settings JSON 流程，取消不生效。
- 成功扫描完成后，结果列表捕获当前全局 signed 设置。修改全局设置不会立即重解释已初始化的 found-list；翻页也不会刷新该标志。成功复扫采用当时的设置。
- CE 撤销通过无 signed 参数的 Initialize 重开历史文件，因此保留当前 found-list signed 标志，并不恢复旧代次显示符号。已按这一调用分支实现并验证。
- 普通十进制 Byte/Word/Dword/Qword 按捕获标志解释当前和比较值，保留精确 64 位整数边界。十六进制不改变位模式；浮点不套用整数符号规则。
- 选择标准类型覆盖时，当前列由 CE 的无 signed 参数读取路径按无符号解释，历史列继续使用捕获的 signed 标志。十六进制默认搜索反转为十进制时也采用这一差异。
- 自定义整数 found-list 保留转换器的 Int32 语义，不因为全局 unsigned 把 -1 显示为 UInt32。自定义地址记录则按有效符号显示转换后的 32 位位模式。
- found-list AOB 十进制可按 signed Byte 显示，地址表 AOB 仍按 CE MemoryRecord 路径保持无符号逐字节显示。分组默认当前值按 CE 的显式 false 参数采用无符号解释。

### 地址记录与 CT

`CheatTableEntry.SignedOverride` 表示三态 XML：null 为无节点，false 为显式 `0`，true 为显式 `1`。`InheritedSigned` 仅为所属表的运行时上下文，不写入 CT。已有 `IsSigned` 的布尔读写接口保持：读取有效值，设置即建立显式覆盖。

`AddressTableRuntime.SetDefaultSignedAsync` 在表 gate 下切换默认值并读取新快照，不执行冻结写入。已有未覆盖记录和新建记录跟随全局设置，显式记录不变。后续冻结使用原有保存字节与新的有效符号比较，不重新从文本生成另一份边界数据。

记录克隆保留运行时显示上下文便于编辑，但导出/剪贴板仍保持节点缺省。导入其他表后按目标表默认解释，不复制来源表的全局偏好。手动编辑器和高级编辑器只在 signed 控件真正被修改时建立覆盖；只改描述、地址或其他字段不会意外写入 `ShowAsSigned=0`。

扫描结果转表按 CE addaddress 路径建立继承记录，保留原扫描类型、宽度、位偏移和进制定义，不从扫描类型名字推断 IsSigned，也不把临时显示覆盖写成地址表格式。分组转表的每个 picked 条目同样继承全局设置。

Lua `MemoryRecord.ShowAsSigned`、Value、NumericalValue 读取有效值，显式写入 ShowAsSigned 创建覆盖。新 Lua 记录、预览和定义编辑都使用表的同一默认规则。

## 实现文件

- `Core/Settings/AppSettings.cs`：全局偏好，默认关闭。
- `Core/Search/MemoryResultDisplayFormat.cs`、`MemoryScanLiveReader.cs`：数字符号、类型/radix override 当前/历史分支。
- `Core/Search/CheatTableDocument.cs`：三态 XML 与非持久化继承上下文。
- `Core/Search/AddressTableRuntime.SignedDisplay.cs`：串行默认值更新和不写目标的刷新。
- `UI/ViewModels/Panels/MemorySearchViewModel*`：扫描初始化捕获、多页地址表更新与转表继承。
- `UI/Views/Dialogs/SettingsWindow*`、`ManualAddressDialog.xaml.cs`、`AddressRecordEditor.xaml.cs`：设置入口和编辑状态保留。

## 验证与交付

产物：`artifacts/ce-signed-display/DogeDebugger.exe`。

最终验证结果（2026-11-28）：Release 构建 **0 警告、0 错误**；核心全量 x64 **2709** 项、x86 **2716** 项，合计 **5425** 项通过，两种目标均输出 `ALL CHECKS PASSED`；WPF 在 x64 与 x86 目标下各 **390** 项通过，两份 `binding-errors.log` 均为 **0 字节**。相对上一批每种目标新增核心 44 项、WPF 32 项检查。

核心专项覆盖 8/16/32/64 位 -1 与最小值、十六进制位模式、默认/类型覆盖/进制覆盖的当前与历史分支、浮点、自定义整数、AOB 差异、CT 三态 roundtrip、跨表导入、剪贴板、编辑克隆、Lua、新记录、预览、全局变更不写冻结目标、有符号/无符号有序冻结、负值写入和值撤销、取消及配置恢复。

WPF 用实际设置控件和加载窗口验证默认关闭、取消、保存、实时地址表继承、显式覆盖、已初始化 found-list 不变、分页、复扫、覆盖菜单、撤销、手动/高级编辑器、导出、新搜索页与多页同步。已检查设置卡片和实际数值显示截图。

日志：`verification/ce-signed-display-build.log`、`ce-signed-display-full-x64.log`、`ce-signed-display-full-x86.log`、`ce-signed-display-ui-x64.log`、`ce-signed-display-ui-x86.log`。截图在 `artifacts/ce-signed-display/ui-x64/` 和 `ui-x86/`，关键文件为 `signed-results.png`、`signed-settings.png`。

以下命令在仓库根目录的 Visual Studio Developer PowerShell 中执行。

```powershell
MSBuild.exe `
  verification/DebuggerSmoke/DebuggerSmoke.csproj /restore /t:Build `
  /p:Configuration=Release "/p:OutDir=$((Join-Path $PWD 'artifacts/ce-signed-display') + '/')" /v:normal

dotnet artifacts/ce-signed-display/DebuggerSmoke.dll verification/NativeFixture/fixture-x64.exe --live-results
dotnet artifacts/ce-signed-display/DebuggerSmoke.dll verification/NativeFixture/fixture-x64.exe
dotnet artifacts/ce-signed-display/DebuggerSmoke.dll verification/NativeFixture/fixture-x86.exe
dotnet artifacts/ce-signed-display/DebuggerSmoke.dll verification/NativeFixture/fixture-x64.exe --table-ui artifacts/ce-signed-display/ui-x64
dotnet artifacts/ce-signed-display/DebuggerSmoke.dll verification/NativeFixture/fixture-x86.exe --table-ui artifacts/ce-signed-display/ui-x86
```

## 剩余范围

本批没有补齐多历史列、完整 FoundList API、原始未知值结果可见性、分组 C(...)、所有文本/进制覆盖组合、全局 Lua 环境与类型生命周期。当前核心捕获值 API 保留已有 signed 类型语义，CE UI 通过显式显示偏好解释，不将 API 值类型偷偷改为 UInt32。

全部设置/热键组合、跨目标和超大数据长期压力、所有 DPI/主题仍未完成。其他已有扩展功能保持原样；网络/GDB/ceserver、Unreal、驱动端不在本轮新增/重构范围，完整其余目标不缩减。
