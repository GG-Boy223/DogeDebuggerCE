# CE 位扫描重构记录

日期：2026-11-28。平台：Windows x64 宿主，x64 和 WOW64/x86 目标。完整重构目标继续进行。

## 源码依据

基线为用户提供的 `<CE_SOURCE_ROOT>` 源码快照。本轮审查下表所述分支，不表示这些文件的其他功能已经全部审查。

| 文件（相对 `Cheat Engine/`） | 依据 | SHA-256 |
|---|---|---|
| `memscan.pas` | 881 `getBytecountBinaryString`，2645 `BinaryExact`，3579 `binarySaveResult`，4364 `nextnextscanmembinary`，4925 掩码解析，5280/6202 位扫描接线与长度 | `dfd96b8d8a63355d3a66275ad1c169051ad696aa20366af08bcd76341965234a` |
| `MainUnit.pas` | 2710 精确扫描选项，2862 起始位/位长转表，7169 默认十进制输入，8972/8993 记数法转换，9874 地址 `^` 后缀 | `a54579b23260efbebd9913d54aab0381dc7a784fb851de054c83547c9c35c489` |
| `foundlisthelper.pas` | 627 起逐位取值并反向显示，保留结果位宽；TBitAddress 同址不同起始位 | `0116ed85b5ed2595f62763ad5f917d8422ccae835c6f0eeacbb01d6fe3c6d8df` |
| `MemoryRecordUnit.pas` | 2973 起 `BinaryToString`，不同于扫描结果的未补零地址表显示；位写入/冻结语义 | `21ca5ba1c59b0fa7400c5b76dc9f39da77629f45ab58fb0ad9c458240626535a` |
| `parsers.pas` | `IntToBin` / `BinToInt`，整数最低位与字符串右端的关系 | `ebf2de5fe5e1d59c506abf68b0af9f90dead912dcbb65decebff719ce85fff0b` |

此前项目虽然存在 `BitStart` / `BitLength` 扫描选项字段、Binary 地址表类型及其写入冻结实现，但没有 Binary 扫描类型、候选身份、匹配器和扫描结果元数据。不能将这些字段视为已实现位扫描。

## 位序与扫描语义

- 新增 `MemoryValueKind.Binary`，追加枚举值以保持已有类型的数值不变。
- 输入支持二进制位串或非负十进制整数。位串接受 0、1、?、* 和空白；? / * 各表示任意一位。位串右端对应字段最低位，前导零计入长度，空白不计入长度。
- 每个候选由 `(字节地址, 起始位 0..7)` 唯一确定。同一字节最多出现八个独立候选，结果按地址、起始位排序。快速扫描步长/末位只筛选字节地址，不能丢弃同址其他位。
- 位字段跨字节读取，每个起始位按其真实需求检查范围末尾。64 位字段从第 7 位开始需要九个字节，不能用一次 Qword 读取代替。
- 十进制输入按数值的最小位宽搜索；0 为一位。正数精度使用 BigInteger，已验证超过 Int32、UInt64 的值，不经有符号中间值截断。
- 首扫与复扫均执行精确模式的位串匹配，可在位串中使用通配符。CE 位扫描的界面只提供精确模式；未知值、增减、变化、百分比及保存值比较并不是该扫描路径的语义，调用时明确报错。
- 复扫只检查上一代实际保留的地址/起始位；同字节后来出现的其他匹配不能重新进入结果。允许修改位串长度和输入记数法，当前及上一代格式分别保存，历史值不会被新长度重新解释。
- 此处的搜索起始位由每个结果决定，搜索位宽由表达式决定；旧 `MemoryValueScanOptions.BitStart/BitLength` 字段不会限制 CE 的八个候选起始位。地址表仍使用自身的 BitStart/BitLength。

## 实现结构

| 文件 | 职责 |
|---|---|
| `MemoryBitPattern.cs` | 解析输入、预编译八种起始位掩码；64 位以内使用 UInt128 包含第九字节；更长模式使用锚点字节和 `Vector<byte>` 掩码比较 |
| `MemoryBitScanFormat.cs` | 捕获位宽与显示模式，按实际起始位计算字节数；扫描结果显示保留前导零 |
| `MemoryValueScanner.Binary.cs` | 列表/磁盘首扫与复扫，分块读取、地址过滤、取消、进度和缓存窗口 |
| `MemoryScanGeneration.Variable.cs` | 可变长记录中的独立起始位，完整结果分页与字段宽度检查 |
| `MemorySearchViewModel.Binary.cs` | 输入模式转换、校验、位宽提示和当前结果格式说明 |
| `SavedAddressTableCodec.cs` | 将捕获的起始位、长度、显示模式转为 Binary CT 条目 |

匹配循环不创建每候选对象；仅输出到内存列表或分页显示时创建 UI 结果。磁盘记录使用既有临时文件、预算、稀疏索引和租约。原保留字段在 Binary 记录中保存起始位，其他可变长类型仍要求该字段为零。读取会校验起始位 0..7、当前/上代所需字节数和完整负载。

位扫描不通过字节地址索引查历史参考值，避免把同址不同位合并。保留快照会同时保留两个格式对象与文件引用；释放原 owner 不影响在途读者，取消/失败不发布部分代次。

位串显示可将每个字节展开为八个 UTF-16 字符，因此分页预算同时计入显示文本的上界。单个超大结果可以单独成页，随后通过现有下一页机制继续读取。

## 用户工作流

1. 值类型选择“二进制（位扫描）”。默认十进制输入、字节步长 1；可以取消“十进制输入”使用位串与通配符。
2. 输入实时显示位数、最多跨越的字节数及错误。普通十六进制控件隐藏，避免错误地给位串加前缀。
3. 精确值在两种记数法之间转换；有通配符时无法得到唯一十进制值，保留原文并明确提示，不把通配符悄悄变成零。
4. 结果和地址表显示 `地址^起始位`，例如 `0x12345678^4`。结果序号按位候选计数，分页可定位同一字节中的任一位。
5. 更改输入模式只影响下一次扫描；当前结果仍按捕获的格式显示。界面明确显示当前结果的位宽与记数法。
6. 双击结果转入真实 Binary 条目。去重比较地址、起始位和长度；相同字节的不同位或不同长度可以并存。复制搜索页选项保留精确输入，不误触发交互式转换。
7. 普通地址编辑器继续支持起始位、位数和二进制显示，CT 导出保留这些字段。

扫描结果采用固定宽度，例如 `0011011`。CE 地址表的 Binary 显示则省略前导零，因此同一值显示 `11011`；零值按原有 CE IntToBin 兼容语义显示空字符串。这是两种显示路径的区别，不是位宽丢失。

## 长位域读写重构

原地址表的二进制格式化逐位右移 BigInteger，输入编码又逐字符左移 BigInteger。长位串会在循环中重复分配大整数。本轮把二进制显示与输入改为直接处理对应字节位，复杂度随位数线性增长；十进制输入仍使用精确整数解析。

已保持原接口、输出类型与语义：多余高位截断、无效高位字符仍报错、空二进制输入沿用零、负十进制写入保留低位、地址表二进制输出去前导零。掩码按首尾边界构造，写入和冻结继续通过现有写计划与实时字节合并，保留字段外的邻位。

本机全量测试中，8388601 位条目的编码+解码为 x64 193.57 ms、x86 184.92 ms。调试器始终是 x64，上述名称表示验证目标位数；此结果不代表不同机器或全扫描性能，也不是与旧实现的正式基准比较。

## 验证证据

最终产物：`artifacts/ce-bit-scan/DogeDebugger.exe`，同目录保留依赖。

| 项目 | 结果 |
|---|---|
| Release 构建 | 0 警告、0 错误 |
| 核心全量 x64 / x86 | 2315 / 2322 PASS，合计 4637；均输出 `ALL CHECKS PASSED` |
| WPF x64 / x86 | 各 196 PASS，绑定日志各 0 字节 |
| 本轮核心专项 | 每种目标 130 项 PASS，含下面的独立预期集合验证 |
| 本轮 WPF 专项 | 每种目标 22 项 PASS，真实绑定、命令、转表和编辑流程 |

核心矩阵包括：17 种位宽（1–1025），每种 30 组确定性随机数据，所有 8 个起始位，与独立逐位 oracle 比较；40 个首扫候选集合场景核对内存/磁盘结果；64 位从 bit 7 开始的跨区域/1 MiB 边界/末尾场景；65544 个位结果及同址分页；位宽增减、记数法变更、同址新位不得恢复；读取租约、取消、预算失败、CT 转表、邻位写入/冻结，以及最大字段 8388601 位的完整存储和格式化。地址表写入另对 10 种长度、全部起始位核对独立掩码预期值。

日志：`verification/ce-bit-scan-build.log`、`ce-bit-scan-full-x64.log`、`ce-bit-scan-full-x86.log`、`ce-bit-scan-ui-x64.log`、`ce-bit-scan-ui-x86.log`。界面截图位于 `artifacts/ce-bit-scan/ui-x64/` 与 `ui-x86/`，包括 `bit-scan-cross-byte.png`、`bit-scan-results.png`、`bit-record-editor.png`。已检查渲染图中的字段、位后缀和窄窗口布局。

以下命令在仓库根目录的 Visual Studio Developer PowerShell 中执行。

```powershell
MSBuild.exe `
  verification/DebuggerSmoke/DebuggerSmoke.csproj /restore /t:Build `
  /p:Configuration=Release "/p:OutDir=$((Join-Path $PWD 'artifacts/ce-bit-scan') + '/')" /v:normal

dotnet artifacts/ce-bit-scan/DebuggerSmoke.dll verification/NativeFixture/fixture-x64.exe --bit-scan
dotnet artifacts/ce-bit-scan/DebuggerSmoke.dll verification/NativeFixture/fixture-x64.exe
dotnet artifacts/ce-bit-scan/DebuggerSmoke.dll verification/NativeFixture/fixture-x86.exe
dotnet artifacts/ce-bit-scan/DebuggerSmoke.dll verification/NativeFixture/fixture-x64.exe --table-ui artifacts/ce-bit-scan/ui-x64
dotnet artifacts/ce-bit-scan/DebuggerSmoke.dll verification/NativeFixture/fixture-x86.exe --table-ui artifacts/ce-bit-scan/ui-x86
```

## 明确差异与剩余工作

- 提供的 CE 源码在 BinaryExact 中固定读取 Qword，掩码使用 64 位整数；高起始位的 64 位字段、超长位串及读取边界存在限制。本实现按实际字段读取，支持长位串，不复制越界读取或高位截断。
- CE 的十进制扫描分支使用 `StrToInt`，零值 IntToBin 为空，空格计数与最终 binaryLength 又有不同处理。本实现接受非负任意精度整数、将零解释为一位，并用去空白后的模式长度保持一致。
- 当前最大位宽为 `8 * 1 MiB - 7`，确保所有八种起始位的字段都不超过 1 MiB 原始字节。更大字段的流式匹配、数十 GiB 压力、并行吞吐和 CE Lua MemScan 接口仍待继续。
- 扫描持久化与多代历史仍是整个扫描域的剩余工作。当前位扫描代次为会话缓存，不能声称可跨重启恢复。
- 磁盘按每个地址/位候选存储捕获字节；密集短位模式的文件放大仍可进一步压缩。UInt128/SIMD 的使用不等同于已完成整体吞吐优化。
- 自定义类型与其分组集成、完整脚本/API、其他 CE 用户态功能继续以总清单推进。网络/GDB/ceserver、Unreal 和驱动保持用户指定的暂缓范围。
