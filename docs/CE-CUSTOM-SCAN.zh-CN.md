# CE Lua 自定义类型扫描

日期：2026-11-28。此检查点在 [Lua 自定义类型与地址表](CE-CUSTOM-TYPES-LUA.zh-CN.md) 的实际转换器上，接入本地首扫、复扫、磁盘结果和界面。完整 CE 目标继续进行。

后续进展：[AllTypes 自定义类型集合](CE-ALL-CUSTOM-SCAN.zh-CN.md) 已接入；本文的验证数字与剩余范围保留为单类型批次的历史检查点。

实时显示后续：[可见结果实时刷新](CE-LIVE-RESULTS.zh-CN.md) 已为可见自定义结果读取当前转换值，捕获的原始/历史数据仍不改变。本文“实时列表未接入”的描述保留为历史状态，完整显示覆盖和历史转换语义仍待齐。

## 源码追踪

基线：用户提供的 `<CE_SOURCE_ROOT>`。下表记录相关分支的审查依据，不代表整份文件或整个功能域已完全审查。

| 文件（相对 `Cheat Engine/`） | 对照内容 | SHA-256 |
|---|---|---|
| `memscan.pas` | 2479 自定义字符串；2837–2949 自定义整数比较；2955–3088 自定义浮点；5369 起 vtCustom 配置；原始未知值与保存扫描调用路径 | `dfd96b8d8a63355d3a66275ad1c169051ad696aa20366af08bcd76341965234a` |
| `CustomTypeHandler.pas` | 按 bytesize 传入字节参数及 currentAddress，Int32/Single/String 转换 | `7c8a7656cd1e08a4c67ff29203be9d59c5261c0e7eed8f528a6b56714839921b` |
| `savedscanhandler.pas` | 按候选地址取历史原始字节供当前扫描比较 | `ada7dccfa3e0dab649ff7cda2806aad429c96d6787a4339eba6106a1d02645a7` |
| `MainUnit.pas` | 类型选择、首扫后锁定范围、命名基线与转入地址表工作流 | `a54579b23260efbebd9913d54aab0381dc7a784fb851de054c83547c9c35c489` |

## 比较行为

1. 新增 `MemoryValueKind.Custom`，追加枚举项，保留已有值的编号。扫描输入通过 `CustomTypeName` 选取当前地址表已注册的 Lua 类型。
2. 整数转换输出为 Int32；精确比较接受 32 位位模式，较大/较小与增减按有符号 Int32 解释。普通 Between 在两个端点均非负时按 UInt32 比较，有负端点时按 Int32 比较；端点按选定解释排序。
3. 整数增减量沿用 CE 中 dword(value) 的 UInt32 delta 与较宽的整数中间值，不把溢出的目标值静默包回 Int32。百分比路径沿用现有 CE 数值比较上下界规则。
4. 浮点转换输出为 Single，复用标准数值模式，同时对 CE custom-specific 差异显式配置：极端舍入区间不包含两端；自定义转换的非有限输出参与源代码定义的比较，Infinity 可大于有限值，NaN 在 Changed 中与自身不等、在 Unchanged 中不相等。没有把普通扫描对非有限值的过滤强加给自定义比较。
5. 当前字节与历史字节分别经过当前绑定的转换器，地址参数均为该候选的目标地址。原始字节改变但转换值相同，Changed 不应命中。浮点增减量中的 backingChanged 判断仍使用原始字段字节。
6. 自定义字符串按完整转换文本精确匹配，支持大小写选项；空字符串、纯空格不被数值输入校验拒绝。CE 源码此分支只配置精确文本匹配，界面隐藏未知值、增减和百分比等无效组合。

## 类型所有权和扫描执行

公开入口：`AddressTableRuntime.ScanCustomValuesToDiskAsync` 和 `ScanCustomValuesAsync`。它们取得地址表 gate，绑定当前原生 Lua 类型，再调用既有 `DebuggerSession` 扫描入口。磁盘路径继续使用独立目标句柄、可选目标暂停、目标 session identity 检查。

这一阶段仍使用每表原生 Lua VM。扫描期间同表脚本、冻结和刷新排队等待；界面明确说明这一行为。原版 Lua 自定义类型也不能任意复制有状态闭包到多个并行扫描器，本轮没有宣称并行 Lua 吞吐已完成。

类型在原生侧增加扫描 lease。扫描期间即使转换函数调用 Lua，也不能重命名、替换、移除或改变正被扫描的定义。复扫校验 VM owner GUID、类型 ID、版本、名称、宽度、值种类与对齐元数据；同名但不同表的转换器不能重新解释既有基线。

取消与表关闭的 token 同时传入扫描循环和 Lua 回调预算。扫描完成/异常/取消后释放类型 lease 和 gate。在等待或扫描前独立 retain 上一代与参考代次，调用者释放其 owner 不会截断正在运行的复扫。测试用明确的进度 barrier 验证排队与释放顺序，没有用超时猜测进程状态。

原生数值转换使用固定大小输出和栈上错误缓冲区，扫描循环复用 raw/logical/payload 缓冲区；不再每次 P/Invoke 分配结果与错误数组。字符串比较仍有 UTF-8 解码成本，未声称所有热路径已零分配。

## 原始未知值和结果存储

- 自定义数值的未知值首扫保存紧凑原始内存块，计数与定位遵循起始范围、绝对对齐/末位和字段宽度。首扫与分页均不调用转换函数，原始页显示“原始快照 · 未转换”。不能为展示一页而执行用户闭包。
- 原始页按块累计计数与块内算术前缀计数定位，覆盖非二次幂步长和跨 1 MiB 窗口；不会逐个转换此前候选来翻页。
- 精确/筛选结果使用可变长磁盘记录，分别保存当前与历史原始字段，以及已捕获的转换值。数值为 4 字节逻辑值，字符串为 UTF-8 文本，另有是否已转换标记。
- 若比较需要历史值，重新转换对应历史原始字节以匹配 CE 行为；若精确等绝对比较不需要旧值，则保留上一代已捕获显示，不额外执行旧转换。历史只有原始字节时，明确保留未转换标记。
- `MemoryCustomScanFormat` 仅持有值对象，不含 Lua handle、回调或 VM 引用。磁盘代次会清除 options 中的临时绑定。类型被移除、表被替换后，已提交结果仍可分页读取其捕获值。
- 负载校验覆盖原始字段宽度、转换标记、数值长度、字符串长度和完整记录。分页预算计入 UTF-8 转为显示文本的上界，单个大结果可独占一页。

目前这是内部会话缓存，新的 custom storage kind 不代表跨版本或跨重启持久化格式已完成。

## 首次和命名基线

自定义数值扫描可自动保留 First，保存命名代次，并使用首次或命名代次中的原始字节进行比较。候选地址始终来自当前结果；参考代次只提供比较值。原始 First 和已转换命名结果均有对应读取路径。

命名目录校验捕获的自定义类型身份，防止把不同版本的同名转换混成一个搜索历史。参考基线缺失地址仍使用现有的明确错误，不把缺失值当成零。

自定义字符串匹配仅使用当前转换文本；普通扫描控件仍能保存完整结果代次，但这不扩展 CE 字符串分支的比较种类。

## 用户流程

1. 在“表脚本…”注册 Lua 自定义类型；执行成功后自动刷新可选类型列表。
2. 扫描的值类型选择“自定义类型”，在下方选取具体名称。首次选择可采用该类型声明的 preferred alignment；用户仍可调整快速扫描参数。
3. 数值自定义类型提供数值比较和未知初始值；浮点类型显示浮点舍入选项；字符串类型提供精确文本和大小写选项。
4. 首扫后锁定类型。结果显示捕获的逻辑值，未知原始页明确标出尚未转换。结果序号、翻页、保存基线、复扫和撤销接入现有流程。
5. 转表按结果自身的类型名创建 Custom 条目，再读取目标实时值。不会把转换后的整数当成普通 4 字节内存布局。去重包含自定义类型名，后续值编辑仍通过反向转换。
6. 定义被更新或移除时，保留当前结果的可见名称，并显示需要新搜索的提示；复扫失败不会丢弃旧结果。重置、刷新并开始新搜索后使用新定义。

## 实现文件

- `Core/Search/MemoryValueScanner.Custom.cs`：首扫/复扫公共循环与内存/磁盘输出。
- `Core/Search/MemoryCustomScanPredicate.cs`：自定义整数/浮点/字符串比较规则。
- `Core/Search/MemoryCustomScanFormat.cs`、`MemoryScanGeneration.Custom.cs`：无 VM 引用的捕获格式、紧凑原始代次与分页。
- `Core/Search/AddressTableRuntime.CustomTypes.cs`：地址表 VM 所有权、取消、类型 lease 和 session 扫描接线。
- `Core/Scripting/NativeLuaExpression.CustomTypes.cs`、`DogeDebugger.Native/lua_custom_types.c`：复用缓冲区的转换调用和定义锁定。
- `UI/ViewModels/Panels/MemorySearchViewModel.CustomScan.cs`：类型选择、声明对齐、字符串/浮点模式与版本失效提示。

## 验证记录

最终产物为 `artifacts/ce-custom-scan/`，主程序是其中的 `DogeDebugger.exe`。

| 项目 | 结果 |
|---|---|
| Release 构建 | 0 警告、0 错误 |
| 核心全量 x64 | 2440 PASS，ALL CHECKS PASSED |
| 核心全量 x86 | 2447 PASS，ALL CHECKS PASSED |
| 合计核心回归 | 4887 PASS |
| 最终 WPF x64 / x86 | 各 229 PASS，绑定日志各 0 字节 |
| 本轮自定义扫描新增检查 | 每种目标核心 81 项、WPF 17 项 |

证据包括：Int32 位模式和带符号/无符号范围、增减量/百分比、Single 精确/极端舍入与 NaN/Infinity、空文本和大小写、8193 个原始候选、零次转换的未知首扫/分页、保存首次与命名结果比较、跨 1 MiB/内存页/范围末尾、步长 3 的原始算术分页、1 MiB 字符串输出、地址依赖与有损转换、类型版本和跨表身份、取消/预算/转换错误、进行中的 gate 与源文件租约，以及定义移除后继续查看结果。

WPF 覆盖注册后类型自动出现、preferred alignment、真实类型选择绑定、未知值分页、复扫、比较首次、撤销、转表和反向写入、同址去重、类型替换提示、重置后重新扫描、纯空格/空字符串输入。已检查 `custom-scan-ready.png` 与 `custom-scan-results.png`，确认定义失效后的名称没有从下拉框消失。

日志：`verification/ce-custom-scan-build.log`、`ce-custom-scan-full-x64.log`、`ce-custom-scan-full-x86.log`、`ce-custom-scan-ui-x64.log`、`ce-custom-scan-ui-x86.log`。截图在 `artifacts/ce-custom-scan/ui-x64/` 和 `ui-x86/`。

以下命令在仓库根目录的 Visual Studio Developer PowerShell 中执行。

```powershell
MSBuild.exe `
  verification/DebuggerSmoke/DebuggerSmoke.csproj /restore /t:Build `
  /p:Configuration=Release "/p:OutDir=$((Join-Path $PWD 'artifacts/ce-custom-scan') + '/')" /v:normal

dotnet artifacts/ce-custom-scan/DebuggerSmoke.dll verification/NativeFixture/fixture-x64.exe --custom-scan
dotnet artifacts/ce-custom-scan/DebuggerSmoke.dll verification/NativeFixture/fixture-x64.exe
dotnet artifacts/ce-custom-scan/DebuggerSmoke.dll verification/NativeFixture/fixture-x86.exe
dotnet artifacts/ce-custom-scan/DebuggerSmoke.dll verification/NativeFixture/fixture-x64.exe --table-ui artifacts/ce-custom-scan/ui-x64
dotnet artifacts/ce-custom-scan/DebuggerSmoke.dll verification/NativeFixture/fixture-x86.exe --table-ui artifacts/ce-custom-scan/ui-x86
```

## 剩余范围与差异

- **AllTypes 自定义类型集合、分组 C(...)、完整 Lua MemScan/FoundList API 和 Lua 扫描公式仍未接入。** 本轮是单个注册类型的扫描链路，不代表自定义类型整个功能域完成。
- AA/插件原生转换、全局自定义类型环境、跨表共享与持久化仍按前一检查点推进。当前扫描会阻塞本表刷新/冻结，完整全局运行时需要更细致的执行协调。
- 未知值原始页明确不执行转换；原版 found-list 的实时转换显示尚未做成独立可取消的刷新动作。此处以捕获值稳定显示，不能声称与 CE 实时列表逐分支一致。
- 字符串大小写比较使用 Unicode OrdinalIgnoreCase；原 CE 的 ANSI uppercase 行为依赖其文本编码，全部代码页差异未验证。
- 类型 ID/版本可检查注册对象变化，但无法检测闭包外部状态的任意改变。转换函数有状态时，后续复扫按照当时环境运行，这一点必须在扩展全局运行时和脚本 API 时继续审查。
- 尚未穷举全部浮点舍入与百分比边界、FPC 各编译模式的整数混合提升、数十 GiB 长期压力、所有 I/O 故障和吞吐矩阵。现有测试通过不能替代这些范围。
- 原生 Lua 字段仍为 1–65536 字节，逻辑字符串上限 1 MiB；扫描文件使用原有预算与会话生命周期。跨重启保存、多代历史和格式校验扩展仍待实现。

网络/GDB/ceserver、Unreal 和驱动继续按用户要求暂缓；完整目标保持进行中。
