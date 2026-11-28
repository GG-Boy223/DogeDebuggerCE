# CE 分组扫描重构记录

日期：2026-11-28。范围：本地用户态分组扫描的标准元素、匹配、结果代次、转入地址表和表达式生成器。完整 CE 对标目标继续进行。

## 源码追踪

以用户提供的 `<CE_SOURCE_ROOT>` 为依据。本轮审查的是下列分支，不表示这些大文件已逐行全部审查。

| 文件（相对 `Cheat Engine/`） | 对照位置 | SHA-256 |
|---|---|---|
| `groupscancommandparser.pas` | 104 起 `parseToken`；382 起 `parse`，BA/BS/OOO、范围、picked、通配与指针 | `e56c40c6fe819ce2ca3008cc5befb41f206c93a322a2d9ce23503122de0fa3d3` |
| `memscan.pas` | 911 起 `TGroupData`；1030 有序比较；1586 无序比较；3596 `groupSaveResult`；5455 扫描接线；6323/6392 指针分类 | `dfd96b8d8a63355d3a66275ad1c169051ad696aa20366af08bcd76341965234a` |
| `frmgroupscanalgoritmgeneratorunit.pas` | 字段选择/范围/顺序与 638 起 `getParameters` | `a820b1066e667ad156ffa0e40980f6768de5188e24b18f3256788c218aa7ebb9` |
| `MainUnit.pas` | 2905 起 `vtGrouped`：按 picked 和结果偏移添加具体类型条目 | `a54579b23260efbebd9913d54aab0381dc7a784fb851de054c83547c9c35c489` |
| `foundlisthelper.pas` | 分组地址/偏移读取与 689 起按每个字段类型显示结果 | `0116ed85b5ed2595f62763ad5f917d8422ccae835c6f0eeacbb01d6fe3c6d8df` |
| `parsers.pas` | 248 起 `StrToQWordEx` 的负整数与小数截断 | `ebf2de5fe5e1d59c506abf68b0af9f90dead912dcbb65decebff719ce85fff0b` |

## 已实现语法

| 语法 | 行为 |
|---|---|
| `1:100 2:200 4:300 8:400` | 标准整数元素；支持负数、`$` / `0x` 十六进制和 CE 的整数位截断 |
| `F:1.25 D:2.5` | 按输入小数精度生成 CE 分组浮点容差区间 |
| `4R:10-20`、`2R:-300--1` | 整数范围；负端点使用相应宽度的有符号比较，反向区间规范化 |
| `FR:1e-2-2e-2` | 浮点范围；区分指数中的负号与范围分隔符 |
| `S:'Ab c'`、`SU:'字😀'` | UTF-8 / UTF-16 字符串；S 做 ASCII 大小写折叠，SU 做 Unicode ordinal-ignore-case 比较，不修改输入缓冲区 |
| `4:*`、`F:*`、`W:8` | 有序扫描中的数值通配和固定长度间隔；数值空值也表示通配 |
| `P:*`、`P:S`、`P:D`、`P:E`、`P:$1234` | 按目标位数读取指针；有效、静态、动态、可执行目标及具体常量 |
| `4P:100 4:200` | 只把带 P 修饰符的第一个字段加入地址表；若整个表达式没有 P 修饰符，则选择全部字段 |
| `BA:4` | 组起点对齐，默认 4；覆盖普通扫描的对齐/末位参数 |
| `BS:32 OOO:A` / `OOO:U` | 指定搜索块大小；无序并按类型对齐 / 无序逐字节查找 |

可以直接输入，也可以通过“生成分组表达式…”逐行配置类型、值、范围、加入地址表标记及顺序。生成器显示实时表达式和错误，禁止没有 picked 字段时意外生成“全部 picked”的结果。

## 对齐、匹配和复扫细节

1. 有序扫描按声明顺序紧密布局，`W:N` 为固定跨度。显式 BS 不足以容纳元素时在扫描前报错。
2. 无序扫描遵循 CE 的贪心行为：依次为每个元素寻找第一个尚未使用的起始偏移，不做全排列回溯。不同元素的起始偏移必须不同，但字节范围可以重叠；至少一个元素必须位于偏移 0。
3. `OOO:A` 的 Word 步长为 2，Dword/Qword/Single/Double 为 4；字符串逐字节定位。元素对齐相对组起点，组起点本身由 BA 决定。
4. 有序浮点区间包含两端，无序浮点区间不包含两端。这包括 R 显式区间。浮点通配可保留 NaN 原始字节，其余普通浮点比较不把 NaN 当作有效值。
5. 与 CE 解析器一致，无序组禁止通配、W 间隔及 `P:*` / `P:S` / `P:D` / `P:E` 等通配指针。
6. 指针分类来自独立的已提交内存区域快照，不受当前扫描源地址范围影响。Image/Mapped 属于静态，其余已提交区域属于动态；可执行类别按 CE 的保护值分支判断。零值不属于有效指针，但 `P:0` 可作为常量匹配。
7. 复扫只重新检查上一代的组起点，允许修改元素数量、类型、顺序、块大小和值，并重新计算偏移。BA 不把已经存在的组起点重新过滤一次。
8. 分组比较例程不使用历史字节来决定匹配，所以界面只提供表达式匹配，并隐藏保存值比较控件。核心 API 对分组的增减/变化/未知值/百分比和指定历史值比较明确报错；历史列展示上代已捕获值。

## 结构与所有权

- `GroupScanPattern.cs`：不可变的解析结果与预计算字段值；`GroupScanPattern.Matching.cs`：基于 Span 的有序/无序匹配和指针区域二分查找。
- `MemoryValueScanner.Grouped.cs`：内存列表与磁盘扫描共用匹配器和扫描循环；分块读取、跨连续可读区域、取消和进度；复扫对失去读取权限的页跳过重复失败读取。
- `GroupScanSnapshot.cs`：每个结果保存具体偏移和各字段字节，不为无序组保存整个搜索块的空隙。结果携带 `Group` 与 `PreviousGroup`，更换表达式后两个布局仍分别可解释。
- 磁盘代次沿用可变长记录、稀疏索引、读取租约和预算。生成失败或取消会删除未提交文件；已保留/正在读取的代次不会因原 owner 释放而失效。
- 扫描输入先复制，后续更改输入框或 options 对象不会重新解释现有结果。原始表达式及目标指针宽度随代次保留，跨位数时不使用宿主指针长度。
- 分组转表按结果自身的 picked 元素、实际地址偏移、具体类型及固定长度生成条目，再通过现有批量粘贴事务添加。表条目读取实时值，快照保留在扫描结果中。
- `W:8` 的固定长度即使内含 NUL 也保持 8；不会沿用普通字符串匹配的“到首个 NUL”为止的转表长度。控制字节也不会作为 XML Value 文本写入。

## 用户流程和界面

值类型选择“分组”后，输入框支持多行，显示表达式校验、元素数量、块大小、对齐和 picked 数量。普通十六进制勾选不会给整个分组命令加前缀，普通快速搜索控件及其提示隐藏。

生成器提供类型下拉、值/下限、范围上限、加入地址表复选框、添加/删除/上移/下移和无序模式。载入合法已有表达式会保留其字段与 picked 状态；非法原文不会被示例静默覆盖。

结果区保存并显示“当前结果使用的表达式”。用户修改下一次扫描输入时，会提示尚未应用；双击仍使用当前结果捕获的布局。撤销恢复上一代布局、偏移与值。长字段摘要显示省略，悬停可查看结果摘要全文。

## 验证

最终产物为 `artifacts/ce-group-scan/`，主程序为其中的 `DogeDebugger.exe`。

| 验证项 | 结果 |
|---|---|
| VS2026 / .NET 10 / Release 构建 | 0 警告、0 错误 |
| 核心全量 x64 | 2185 PASS，`ALL CHECKS PASSED` |
| 核心全量 x86 | 2192 PASS，`ALL CHECKS PASSED` |
| 最终 WPF x64 / x86 | 各 174 PASS；两个绑定日志均 0 字节 |
| 本轮分组核心检查 | 每种目标 77 项，包含解析、匹配、真实目标、缓存与生命周期 |
| 本轮分组 WPF 检查 | 每种目标 17 项，包含真实绑定、生成器、复扫、转表、撤销和草稿提示 |

核心覆盖具体包括：有序混合类型、位截断、带符号的 1/2 字节范围、64 位反向区间、浮点端点、指数负号、重复与重叠元素、无序起点锚定、贪心行为、4 字节对齐的 Qword、指针位数/分类、非法命令、跨内存区域/1 MiB 窗口/范围末尾、8193 个完整结果及稀疏分页、改变表达式形状、不可读页恢复、1 MiB 块附加偏移元数据、取消、磁盘预算、读取租约和选项不可变性。

日志：`verification/ce-group-scan-build.log`、`ce-group-scan-full-x64.log`、`ce-group-scan-full-x86.log`、`ce-group-scan-ui-x64.log`、`ce-group-scan-ui-x86.log`。截图位于 `artifacts/ce-group-scan/ui-x64/` 与 `ui-x86/`，包括 `group-builder-ordered.png`、`group-builder-unordered.png`、`group-scan-results.png`。已检查渲染后的控件、选中状态和实际结果内容。

以下命令在仓库根目录的 Visual Studio Developer PowerShell 中执行。

```powershell
MSBuild.exe `
  verification/DebuggerSmoke/DebuggerSmoke.csproj /restore /t:Build `
  /p:Configuration=Release "/p:OutDir=$((Join-Path $PWD 'artifacts/ce-group-scan') + '/')" /v:normal

dotnet artifacts/ce-group-scan/DebuggerSmoke.dll verification/NativeFixture/fixture-x64.exe --group-scan
dotnet artifacts/ce-group-scan/DebuggerSmoke.dll verification/NativeFixture/fixture-x64.exe
dotnet artifacts/ce-group-scan/DebuggerSmoke.dll verification/NativeFixture/fixture-x86.exe
dotnet artifacts/ce-group-scan/DebuggerSmoke.dll verification/NativeFixture/fixture-x64.exe --table-ui artifacts/ce-group-scan/ui-x64
dotnet artifacts/ce-group-scan/DebuggerSmoke.dll verification/NativeFixture/fixture-x86.exe --table-ui artifacts/ce-group-scan/ui-x86
```

## 明确差异与未完成范围

- 源码有序 Byte/Word 带符号范围使用了互换的读取宽度；无序相应分支也有错误的符号转换。本实现按实际元素宽度解释，避免跨字段读取和符号错误，并有负范围用例。
- 源码交换反向整数范围时使用 Dword 临时变量，可能截断 Qword 高位。本实现交换完整 64 位值。
- 源码字符串比较会修改扫描缓冲区的大小写；本实现只读比较，避免污染相邻候选和捕获数据。SU 使用正确 UTF-16 长度和大小写比较；不仿制 UTF-8 字节长度误当 Unicode 字符数的分支。
- 对未知 token、非法修饰符、不完整引号、零长度字符串等明确报错。支持跨行空白和科学计数范围；不复制静默忽略坏 token 或读越界行为。
- `C(...)` 自定义类型注册、Lua/原生自定义转换、CE 全局“浮点数无指数”选项、内嵌单引号的跨实现字符串转义仍未完成。它们继续属于完整目标，不因本轮标准分组路径通过而移出范围。
- 当前块大小和字段总长度上限均为 1 MiB，最多 1024 个元素；更大块的流式匹配与完整性能矩阵尚未实现。没有宣称无序扫描已经具备最优吞吐或完成长期压力验证。
- 扫描数据仍是会话缓存；跨重启持久化、完整多代历史、CE Lua 分组扫描接口与自定义类型集成仍待继续。

网络/GDB/ceserver、Unreal 和驱动保持用户指定的暂缓范围。
