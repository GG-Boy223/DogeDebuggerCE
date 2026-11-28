# CE 全部类型扫描：类型集合、对齐和快照一致性

日期：2026-11-28。对照用户提供的本地 CE 源码快照；范围为本地用户态标准数值扫描。

后续进展：[AllTypes 自定义类型集合](CE-ALL-CUSTOM-SCAN.zh-CN.md) 已接入同址多类型结果、历史比较和界面总开关。本文保留标准类型批次的历史证据；全局设置入口和完整 CE 使用行为仍需继续对齐。

最新修正见 [全局 AllTypes 设置与未知值复扫](CE-SCAN-SETTINGS.zh-CN.md)：界面默认类型改为 CE 的 Dword/Single/Double，选项移入全局扫描设置；空集合允许保存，未知值原始基线允许后续改变参与类型。本文此前关于六类型默认全选、空集合拒绝和原始基线完全锁定的描述仅作为历史记录。

## 源码依据与本轮发现

| CE 文件 | 具体依据 | SHA-256 |
|---|---|---|
| `Cheat Engine/memscan.pas` | `TScanner.FirstScanmem`（3859 起）与 `FirstNextScanmem`（4020 起）的 `vtAll` 分支；6077–6083 读取参与类型 | `dfd96b8d8a63355d3a66275ad1c169051ad696aa20366af08bcd76341965234a` |
| `Cheat Engine/formsettingsunit.pas` | 640–655 的 `ScanAllTypes` 选择与设置保存 | `a7bf2b7b775a8b500b0b88476b699b74a012367e979b652e1a236b642bdf63c7` |
| `Cheat Engine/foundlisthelper.pas` | 609 起由 `vtAll` 结果携带的类型替换统一扫描类型，再读取具体值 | `0116ed85b5ed2595f62763ad5f917d8422ccae835c6f0eeacbb01d6fe3c6d8df` |

此前实现固定参与 Byte/Int16/Int32/Int64/Single/Double 六种类型，只应用一个地址步长或末位过滤器。启用步长 1、3、5 等快速扫描时，Word/Dword/Qword/Single/Double 仍在不符合 CE 类型对齐的地址产生候选。原始磁盘快照又独立维护类型数组与计数，若只修改首扫比较循环，分页、复扫和保存基线就会继续产生不同的地址/类型集合。

另一个用户层面的缺口是结果表没有类型列：同址不同类型、且显示值相同时，用户无法判断要添加哪一项。

## 实现与语义

- `MemoryScanNumericTypes` 表示参与的六种标准数值类型。`MemoryScanNumericTypeSelection` 统一类型顺序、输入校验和地址过滤。`MemoryValueScanOptions.IncludedNumericTypes` 默认保留全部六种类型，空集合或未知位会明确失败。
- `AlignAllTypesNaturally` 区分“快速扫描已关闭”和“快速扫描步长为 1”。界面启用快速扫描时设置此标志；已有核心 API 默认仍为 false，保持原有逐字节 AllTypes 调用语义。
- 启用类型对齐时，Byte 使用 1 字节，Int16 使用 2 字节，Int32/Int64/Single/Double 使用 4 字节。Qword/Double **不是 8 字节对齐**。
- 类型对齐与原有地址条件取交集。步长 3 下的 Qword 在 12 的倍数位置检查；末位 `1` 下只有 Byte 能通过自然对齐，单独选择 Double 则得到空结果。16 位十六进制末位仍表示单一地址。
- 过滤器显式表示空交集，使用 `UInt128` 计算中间结果以避免 64 位边界回绕。首扫、原始快照计数/枚举、保存基线查值使用同一规则。
- 固定记录保持“地址、具体类型”的排序；原始快照保留原始字节和每块候选计数，不为每个解释类型复制一份内存。
- 原始快照跳页先按块候选数定位，再对候选前缀计数作二分查找，在块内直接定位结果序号；不再逐条跳过该块此前的候选。页起点允许落在同一地址的第二种类型上。
- 类型集合和对齐规则进入首次扫描范围快照。复扫、撤销、保存基线及异步操作不受后来编辑的选项对象影响。磁盘 API 对改变类型集合/类型对齐的复扫明确要求开始新搜索。
- 列表形式的旧复扫 API 没有完整的代次元数据，继续只对传入的具体候选作筛选；不能把它当成具有代次约束的磁盘 API。

## 用户流程

选择“全部类型”后，值类型下方出现“参与类型（n/6）”折叠区，包含六个复选框及对齐说明。正常单一类型扫描不增加这些控件。空集合显示就地错误并禁用首次搜索；首扫之后锁定类型集合，开始新搜索或撤销首扫后恢复编辑。复制搜索页设置保留参与类型。

全部类型的结果显示“地址 / 类型 / 当前值 / 比较值”；列宽随结果区域调整，在 860 像素测试窗口中全部可见。同一地址可以分别显示八字节和双精度浮点。添加到地址表使用该条结果的具体类型。

参与类型当前保存在各搜索页状态中，并支持复制到新页；CE 的全局偏好保存与跨应用重启恢复尚未接通。这一差异没有以“六种类型选择完成”代替持久化完成。

## 验证证据

产物目录：`artifacts/ce-all-types/`。验证目标为本项目构建的 `verification/NativeFixture/fixture-x64.exe` 和 `fixture-x86.exe`。

- 构建：0 警告、0 错误，见 `verification/ce-all-types-build.log`。
- 核心全量：x64 2108 项、x86 2115 项，合计 4223 项 PASS；均输出 `ALL CHECKS PASSED`。日志为 `ce-all-types-full-x64.log`、`ce-all-types-full-x86.log`。
- 新增核心检查覆盖全部 63 个非空类型集合，以及步长 1/2/3/4/5/7/16/Int32.MaxValue、关闭类型对齐、奇偶末位、前导零和完整地址末位，共 115 个候选集合场景。分别与独立的逐地址预期集合比较内存扫描、固定磁盘记录、原始磁盘快照和保存基线复扫。
- 原始快照还覆盖块内不同类型起点、末尾不足宽度、空页、跨 1 MiB 读取窗口、深页定位、目标值变化、保留句柄、选项修改、错误配置和缓存释放。
- 最终 WPF：x64/x86 各 157 项 PASS，两个 `binding-errors.log` 均为 0 字节。包含类型选择真实绑定、锁定/解锁、默认上一代与命名基线比较、具体类型转地址表、空集合、空结果、撤销、设置复制和窄结果表。
- 本机全量运行中的一次测量：349530 个 Qword/Double 候选，原始快照约 2 MiB；8 次深页读取合计 x64 4.17 ms、x86 3.15 ms。这是本机该数据集的实测记录，不能代表所有目标或磁盘的性能。

界面截图：`artifacts/ce-all-types/ui-x64/all-types-options.png`、`all-types-results.png`、`all-types-options-narrow.png`；x86 在相邻 `ui-x86/`。

以下命令在仓库根目录的 Visual Studio Developer PowerShell 中执行。

```powershell
MSBuild.exe `
  verification/DebuggerSmoke/DebuggerSmoke.csproj /restore /t:Build `
  /p:Configuration=Release "/p:OutDir=$((Join-Path $PWD 'artifacts/ce-all-types') + '/')" /v:normal

dotnet artifacts/ce-all-types/DebuggerSmoke.dll verification/NativeFixture/fixture-x64.exe --all-types
dotnet artifacts/ce-all-types/DebuggerSmoke.dll verification/NativeFixture/fixture-x64.exe
dotnet artifacts/ce-all-types/DebuggerSmoke.dll verification/NativeFixture/fixture-x86.exe
dotnet artifacts/ce-all-types/DebuggerSmoke.dll verification/NativeFixture/fixture-x64.exe --table-ui artifacts/ce-all-types/ui-x64
dotnet artifacts/ce-all-types/DebuggerSmoke.dll verification/NativeFixture/fixture-x86.exe --table-ui artifacts/ce-all-types/ui-x86
```

## 保留的兼容边界

1. 自定义类型与 `ScanAllTypes` 的 Custom 项、位扫描、分组扫描仍待实现，未以标准六种类型代替。
2. 源码的 `vtAll` 统一使用至少 8 字节的扫描宽度，并在缓冲区指针上检查对齐。本项目按绝对目标地址对齐，且保留选定范围尾部仍能完整读取的较短类型；不会仿制缓冲区位置相关的结果或丢弃合法的尾部 Byte/Word。这一差异已通过独立候选集合验收。
3. 扫描文件仍为会话临时缓存，命名基线仍为会话内引用；跨应用重启恢复、磁盘格式持久化版本和完整多代历史尚未完成。
4. 本轮没有实现并行扫描吞吐优化，也不把定位算法优化等同于全扫描速度提升。

完整目标仍以 `CE-REFACTOR-PLAN.zh-CN.md` 为准，网络/GDB/ceserver、Unreal 和驱动继续排除在本轮范围外。
