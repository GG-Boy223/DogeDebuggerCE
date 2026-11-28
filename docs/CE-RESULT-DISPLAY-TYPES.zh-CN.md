# CE 结果列表显示类型覆盖

日期：2026-11-28。本批补齐结果右键的 Byte、Word、Dword、Qword、Float、Double 与已注册自定义类型显示。它是 CE 的显示行为，不改变扫描类型和地址表定义。已有扩展功能、入口、快捷键、配置与启动行为保持原样；完整 CE 目标继续进行。

后续 [全局有符号显示](CE-SIGNED-DISPLAY.zh-CN.md) 已接入 found-list 捕获标志、类型/radix 覆盖历史 signed 分支、地址记录三态继承及设置保存；本文关于 signed 未接入的描述保留为当时检查点。

## 源码依据

基线：用户提供的 `<CE_SOURCE_ROOT>`。审查依据按文件字节哈希固定。

| 文件（相对 Cheat Engine/） | 调用和行为 | SHA-256 |
|---|---|---|
| `MainUnit.pas` | `foundlistpopupPopup` 按 Getbinarysize/8 过滤类型，动态加入自定义类型；`miChangeDisplayTypeClick` 设置显示覆盖；结果渲染在 AllTypes 分支重置历史解释为原行类型 | `a54579b23260efbebd9913d54aab0381dc7a784fb851de054c83547c9c35c489` |
| `MainUnit.lfm` | 六种标准类型 tag=1..6，与 default、radix 处于同一个 RadioItem 组 | `3b8b12033c679d73851d1c1124ca634d0b8248c8264195c815b31c9eb99f1bfc` |
| `memscan.pas` | `TMemScan.Getbinarysize`：标准类型固定宽度、AllTypes 至少 8 字节、字符串实际内容、Binary 位长度向下折算；Grouped fallback 为 1 字节 | `dfd96b8d8a63355d3a66275ad1c169051ad696aa20366af08bcd76341965234a` |
| `byteinterpreter.pas` | 当前字段按覆盖类型从目标地址读取；类型覆盖强制十进制；普通数值覆盖默认无符号解释 | `68f3c90def489ffe5eddb8fab740cdca2a922379b07b4289a3855457d0f3b832` |
| `savedscanhandler.pas` | `getStringFromAddress` 根据 MainUnit 传入的类型解释已保存历史字节，不读取当前目标补历史数据 | `ada7dccfa3e0dab649ff7cda2806aad429c96d6787a4339eba6106a1d02645a7` |

## 关键语义

1. **普通单类型数值或自定义扫描**：当前值按覆盖类型读取目标字节，比较列按覆盖类型解释保存的原始字节前缀。覆盖宽度不能超过扫描字段宽度，保存字节不足时明确报告比较列错误。
2. **AllTypes**：当前列按覆盖类型读取，但原版 MainUnit 在后续分支将历史解释恢复为该行原扫描类型。因此 Byte 结果显示为 Float 时，可出现“类型=单字节、当前值=2.5、比较值=0”。这是对照当前源码的行为，不把历史 Byte 补零变成 Float。
3. **显示宽度**：AllTypes 至少为 8 字节，启用自定义集合时还包含已注册字符串类型的宽度，即使字符串不参与数值扫描；标准/内存 API 与磁盘/保留/分页结果都有捕获的 scan kind 与 display width。
4. **Binary**：覆盖从结果的字节地址读取，不应用 BitStart 右移。BitStart 继续属于原位结果与转表定义。少于 8 位时不提供字节类型覆盖；数字覆盖读失败使用数值的 `???` 标记。
5. **Grouped**：Getbinarysize 的 fallback 允许 Byte 覆盖；原组偏移和 picked 元素不重新匹配。字符串、AOB、Binary、Grouped 的既有比较列保留原捕获显示；原版对这些类型通常不显示历史列，此差异仍记录在未完成项。
6. **自定义类型**：使用当前注册定义，传候选真实地址；显示选择捕获元数据版本，修改/删除后给出错误，重新打开菜单选择新定义可恢复。转换前 pin，当前/历史都受取消与同一表 gate 约束。显示为普通数值时不依赖原自定义转换器成功，原类型已被删除也能查看保存的原始字节。

## 实现与界面

- 新增 `MemoryScanDisplayContext`，在结果创建时携带原扫描种类和 CE 菜单宽度。对内存 API 捕获 options 快照，避免调用者扫描期间修改选项导致结果被错误标注。
- `MemoryResultDisplayFormat` 添加互斥的标准/自定义覆盖定义；标准可选类型只限 CE 的六项。覆盖选择自动关闭进制反转并使用十进制。
- `MemoryScanLiveReader` 分开当前覆盖与历史解释，当前失败和历史失败分别处理。历史字节只来自结果记录。
- `AddressTableRuntime` 解析并保护所选显示转换器，原行自定义类型和覆盖转换器分别管理错误和 lease；复用既有进程所有权、取消及资源释放。
- 结果右键按 CE 的平级顺序增加六种类型，之后排列符合宽度的自定义类型。保留 default/radix/type 的互斥选择，重复点击选中项不取消选择。菜单打开时重新读取类型注册信息，不增加额外子菜单步骤。
- 菜单列表异步更新使用版本号，旧的打开请求不会覆盖新的菜单。类型未变化时复用选择对象，避免计时更新反复替换菜单 DataContext。
- 翻页、复扫、撤销保持显示覆盖；新搜索恢复默认。结果实际扫描种类、候选字节、地址列表导出和读写行为不变。

## 验证

产物目录：`artifacts/ce-display-types/`，主程序 `DogeDebugger.exe`。

| 验证项 | 结果 |
|---|---|
| Release 构建 | 0 警告、0 错误 |
| 核心全量 x64 | 2665 PASS，ALL CHECKS PASSED |
| 核心全量 x86 | 2672 PASS，ALL CHECKS PASSED |
| 核心合计 | 5337 PASS |
| WPF x64 / x86 | 各 358 PASS，绑定错误日志各 0 字节 |
| 本批新增专项 | 每种目标核心 42 项、WPF 30 项 |

核心专项覆盖六种类型、无符号 Dword、当前/历史字节前缀、宽度拒绝、AllTypes Byte 的宽 Float/Double 显示、磁盘/内存/保留结果类型上下文、自定义当前/历史调用次数、注册版本改变、原转换器删除后的普通显示、宽自定义字符串、字段末端不可读、位起点、组 fallback、历史字节不足、取消和转换器自修改 pin 拒绝。

WPF 使用实际 ContextMenu 平级项和 Click 事件，验证标准顺序/宽度过滤、动态注册项、重复单选、当前/比较单元格、转表保留原类型、实时变化、自定义版本错误及重新选择、radix/type 互斥、复扫/撤销/新搜索、AllTypes 的异种当前与历史，以及窄窗口列宽。

日志：`verification/ce-display-types-build.log`、`ce-display-types-full-x64.log`、`ce-display-types-full-x86.log`、`ce-display-types-ui-x64.log`、`ce-display-types-ui-x86.log`。截图在 `artifacts/ce-display-types/ui-x64/` 和 `ui-x86/`：`display-type-menu.png`、`display-type-float.png`、`display-type-alltypes.png`。

以下命令在仓库根目录的 Visual Studio Developer PowerShell 中执行。

```powershell
MSBuild.exe `
  verification/DebuggerSmoke/DebuggerSmoke.csproj /restore /t:Build `
  /p:Configuration=Release "/p:OutDir=$((Join-Path $PWD 'artifacts/ce-display-types') + '/')" /v:normal

dotnet artifacts/ce-display-types/DebuggerSmoke.dll verification/NativeFixture/fixture-x64.exe --live-results
dotnet artifacts/ce-display-types/DebuggerSmoke.dll verification/NativeFixture/fixture-x64.exe
dotnet artifacts/ce-display-types/DebuggerSmoke.dll verification/NativeFixture/fixture-x86.exe
dotnet artifacts/ce-display-types/DebuggerSmoke.dll verification/NativeFixture/fixture-x64.exe --table-ui artifacts/ce-display-types/ui-x64
dotnet artifacts/ce-display-types/DebuggerSmoke.dll verification/NativeFixture/fixture-x86.exe --table-ui artifacts/ce-display-types/ui-x86
```

## 尚未完成的对齐

- 全局有符号显示设置及其历史恢复仍未接入；本批标准“类型覆盖”按 CE 当前列无符号解释，原始默认显示沿用既有捕获类型语义。
- 字符串/AOB/Binary/Grouped 历史列可见性、多历史列、显示覆盖与原版字符串代码页/长度的所有组合仍需继续复核。当前保留这些已有比较列，不把有限场景通过扩大为全 FoundList 完成。
- 当前显示选择按类型元数据版本保护，而原 CE 菜单索引/全局注册表变化有不同生命周期语义；全局自定义 VM、完整注册/替换规则和跨表环境仍未齐。
- AllTypes 显示宽度是扫描代次捕获值，原版 `Getbinarysize` 可依赖当时全局类型集合；扫描后新增更宽注册类型的菜单宽度变化仍需对照运行并补齐。
- 分组 C(...)、Lua MemScan/FoundList 全 API、多代持久化、数十 GiB 压力与完整快捷键继续在目标内。没有更改已有 AI/MCP/Unreal 等扩展，不把它们纳入 CE 完成证据。
