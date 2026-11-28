# 数值扫描比较、浮点精度与扫描状态

日期：2026-11-28。配置：Visual Studio 2026 / x64 / Release。此批推进 CE-08/CE-09/CE-10，未完成磁盘快照、超大结果和全部类型矩阵。

## 源码核对

用户提供的 `<CE_SOURCE_ROOT>` 中 `memscan.pas`、`commontypedefs.pas`：

- SingleExact / DoubleExact 区分 rtRounded、rtExtremerounded、rtTruncated。
- 浮点精度取输入的小数位数，尾随零有效；含 E 的科学计数法在该源码分支中精度为 0。
- 比较前按输入精度处理第一、第二值。极端范围是目标值 ± 一个十进制单位；Single 包含两端，Double 排除两端。
- 截断模式是 `[目标值, 目标值+单位)`，负数也按这个数值区间执行。
- IncreasedValueBy/DecreasedValueBy 比较按精度舍入后的新值和“旧值 ± 输入”，同时要求原始位模式变化；输入零转为 Unchanged。
- 当前 CE 源码的 Double 增减量分支也使用 svalue，而百分比 Double 分支使用 dvalue；本批按所提供源码记录并实现此区别。
- 百分比增减是开区间；百分比 Between 排除下限、包含上限。两个输入百分比先排序，再除以 100。
- Between 会交换反向输入边界。
- 普通 SingleSaveResult/DoubleSaveResult 排除 NaN/无穷；首次 Unknown 路径保存原始内存，不经过这些 save-result 过滤。

另核对 Free Pascal 3.2.2 的 `rtl/objpas/math.pp`：RoundTo 使用对应宽度的十进制 scale 和 Round(AValue/scale)*scale。本项目使用最近偶数舍入，不用固定 epsilon 模拟所有浮点比较。

## 数值计划与扫描循环

`MemoryNumericPredicate.cs` 在扫描开始时解析值、精度、范围和类型；Single 保留其实际宽度。扫描热循环接收 ReadOnlySpan<byte>，使用 BinaryPrimitives 解码候选，不为每个候选构造 MemoryValueSample 或 byte[]。

`MemoryValueScanner.Numeric.cs` 将单类型和 AllTypes 的首次/再次扫描统一到已解析计划；仅实际匹配时分配结果字节。原先重复的数值/全部类型循环已移除。字符串与 AOB 继续使用各自路径，现有公开扫描方法签名不变。

新增 MemoryValueScanOptions.FloatMode 与 Percentage。FloatMode 的 API 默认值为 Exact，保持原来有限数值相等的调用行为；CE 界面默认 Rounded。Exact 选项为额外明确的二进制数值比较路径，不称为 CE 第四个原生模式。

整数比较使用 Decimal 保存 Byte 至 UInt64 的完整值，不经 Double 丢失超过 2^53 的位。百分比整数边界按 CE 比率字段计算后截断；对超出 Decimal 范围的边界直接判断顺序，不进行可能溢出的转换。

数值首次扫描拒绝 Changed/Unchanged/Increased/Decreased/By 和百分比等没有基线的条件；过去这些条件会被当作全匹配。首次 Unknown 保留所有原始位模式，包括 NaN/无穷，这些地址变为有限值后仍可通过 Changed 找到。普通浮点结果不输出非有限值，正负零的 Unchanged 按数值相等判断。

复扫验证条目类型和字节宽度，遵守起止地址及结果上限。跨 1 MiB 分块读取只拥有本块候选起点，并读取必要 look-ahead，边界结果不重复且不会读取结束地址之外的值。取消在分块和候选循环中检查。

## 界面与生命周期

- 浮点/全部类型显示浮点模式下拉；数字扫描不再显示无关字符串编码字段。
- 相关再次扫描条件下显示“百分比范围”和第二输入值；百分比不使用精度模式，控件因此禁用。
- 首扫下拉不提供需要历史的比较；字符串首扫只显示已支持的精确值。
- 成功扫描后锁定用户可见的类型切换，重新扫描可解锁。复扫 API 同时检查实际结果类型，不仅依赖 UI。
- 撤销首扫恢复未扫描状态；撤销复扫恢复之前的字节结果和截断标记。
- 扫描操作携带代次及捕获的 CancellationToken；ResetScan 取消并使迟到结果/状态消息失效，不会把刚清空的界面重新填回旧结果。
- 扫描起止地址统一按 CE 十六进制解析，支持裸数字、0x、$；# 显式十进制。修复了全数字 x86 地址被当成十进制、范围意外扩大的问题。
- 达到结果上限时明确说明“仅保留这些项，复扫只筛选已保留项”，不把内存结果上限伪装成单纯显示分页。

## 验证与测量

`NumericScanVerification.cs` 在真实 x64/x86 目标上覆盖 Single/Double 的舍入边界、尾随零、负数、科学计数法、逗号小数点、反向区间、固定增减量、百分比端点、NaN→有限值、正负零、最大 finite、最小 subnormal、UInt64 精度、范围和结果上限、取消、类型变化、跨块及末尾候选。

`NumericScanUiVerification.cs` 使用实际 WPF 控件执行首次扫描、切换精度复扫、百分比筛选、撤销和扫描中重置。图为 `artifacts/ce-numeric-scan/ui/floating-scan.png`。

约 1 MiB、Alignment=1、Double 无命中样本的 GC.GetAllocatedBytesForCurrentThread 测量约 1.02 MiB 托管分配，主要为扫描缓冲和模块/区域枚举；实际时间与两次分配值保存在日志的 `INFO numeric scan` 行。测量包含枚举和读取开销，且只有当前自建数据集，不能据此声称对所有目标固定倍数加速。

```powershell
.\verification\Run-Smoke.ps1 -IncludeX86 -ArtifactsDirectory artifacts/ce-numeric-scan
dotnet artifacts/ce-numeric-scan/DebuggerSmoke.dll verification/NativeFixture/fixture-x64.exe --numeric-scan
dotnet artifacts/ce-numeric-scan/DebuggerSmoke.dll verification/NativeFixture/fixture-x64.exe --table-ui artifacts/ce-numeric-scan/ui
dotnet artifacts/ce-numeric-scan/DebuggerSmoke.dll verification/NativeFixture/fixture-x86.exe --table-ui artifacts/ce-numeric-scan/ui-x86
```

本批数值专项每种目标 74 项通过。完整回归还包含本轮发现并修复的 [并发断点恢复](CE-BREAKPOINT-CONCURRENCY.zh-CN.md)：x64/x86 合计 1861 项通过，两个目标均输出 ALL CHECKS PASSED；WPF 两种目标各 85 项通过，绑定错误为 0。VS2026 / x64 / Release 构建 0 警告、0 错误。

## 剩余边界

后续更新：任意正整数对齐、十六进制末位、连续可读区域和动态保护变化、AOB 复扫与 UI 首扫范围捕获已有独立实现和证据，见 [快速扫描记录](CE-FAST-SCAN.zh-CN.md)。下述 AllTypes 及磁盘/完整组合边界仍保持。

后续磁盘批次已为 UI 数值/AllTypes 接入完整原始块快照、固定结果记录、全基线复扫和分页/定位，见 [磁盘扫描记录](CE-DISK-SCAN.zh-CN.md)。旧列表 API 仍保留 MaximumResults 上限；可变长类型、命名保存基线、多级历史、并行扫描及完整吞吐矩阵仍待齐。

位扫描、自定义类型、分组扫描、AllTypes 全部组合、任意对齐和末位过滤、float without exponents、Lua 扫描公式、十六进制浮点输入、所有文化/非有限输入和所有百分比整数边界仍未全量实现或验收。当前 AllTypes 延用标准六种数值类型，不冒充 CE 完整可配置类型集合。

FPC RoundTo 使用 Int64 中间值，在极大有限输入上可能产生平台相关溢出；本项目明确保留该有限候选值，不模拟未定义溢出。不同 FPC 编译器/x87/SSE 中间精度、所有十进制 tie 情况仍需原版 CE 实机互操作验收。当前小数精度模式最多 37 位，超出时明确提示使用 Exact；不是无限精度兼容声明。
