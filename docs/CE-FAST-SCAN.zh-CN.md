# 快速扫描对齐、地址末位与连续区域

日期：2026-11-28。构建：Visual Studio 2026 / x64 / Release。此批继续 CE-08/CE-09，完整扫描功能和磁盘基线仍在进行中。

## CE 源码依据与原问题

对照用户提供的 `<CE_SOURCE_ROOT>/Cheat Engine/memscan.pas`：FirstScan 将快速扫描参数按十六进制解析，LastDigits 单独保留原输入位数，以 16^位数为步长；NextScan 不重新接收快速扫描方法和范围，而沿用已有扫描基线。

原项目的“末位”单选框只更新 UI，没有进入扫描 options。Alignment 被限制为 1/2/4/8/16，字符串和 AOB 的起点还使用了仅适用于 2 的幂的位运算；AOB 复扫始终按精确 pattern 执行，忽略比较类型、结果上限和完整范围校验。这些行为已在本批实际改写。

## 地址筛选实现

`MemoryScanAddressFilter` 是不可变的绝对地址筛选器：

- 对齐使用 address % alignment == 0，数值扫描 options 的原 Alignment int 保持兼容，支持全部正 Int32 对齐值。
- 新增 AddressSuffix，可为 1–16 位十六进制数字，大小写等价；`0` 与 `00` 分别要求低 4 位和低 8 位为零。
- 16 位末位表示单个完整 64 位地址，使用单地址路径，不执行移位 64 或计算 16^16 导致溢出。
- 候选向上取整、跨块递增和 UInt64 边界均检查溢出；结果永不回绕到地址零，EndAddress 保持既有排除端点语义。
- 后端数值、AllTypes、严格/不区分大小写字符串、AOB 首扫共用同一候选地址规则。过滤周期较大时直接前进到下一个候选所在块，不逐字节读完中间无候选范围。

AddressSuffix 优先于 Alignment 的筛选方式，Alignment 本身仍须为正数。关闭快速扫描时 UI 发送 Alignment=1 / AddressSuffix=null。上层输入保持字符串，前导零不会被整数绑定吞掉；保留 FastScanAlignmentValue 数字属性供既有调用使用，16 在界面显示为十六进制 `10`。

## 范围和动态内存

首次扫描先根据模块、类型、可读性、可写/执行/写拷贝等条件选择区域，再合并相邻且全部符合条件的范围。VirtualQueryEx 因页保护差异划分的相邻可读区域，不再使跨边界的数值、字符串或 AOB 丢失。被条件排除或不可读的区域形成真实间隙，不跨越该间隙匹配。

大块读取因枚举后的页保护变化失败时，重试当前页范围内的前缀。无法获得完整候选时，按当前绝对地址计算下一页边界，不简单增加一页大小而跳过下一页前面的候选。动态测试包装真实进程，在区域枚举后、第一次读内存前将中间页改为不可读，证明前缀和间隙后的第一个对齐值仍能找到。

这些扫描读取仍不是目标原子快照；目标并发写入、保护频繁改变时，结果按各次成功读取的数据记录。完整暂停/快照与磁盘结果工作仍需继续。

## 复扫与 AOB

复扫只遍历已有候选，不因新传入的末位/对齐再改变候选集合，沿用 CE 先选地址再筛值的语义。底层 API 仍允许缩小 Start/End 范围，并检查每个值的全部字节均处于范围内。

AOB 复扫补齐 Exact、NotEqual、Changed、Unchanged、更新基线；Changed/Unchanged 使用首扫保存的实际字节，不再强制要求另一个 pattern。精确/不等依然支持原有半字节通配，记录真实前后字节，结果上限和取消均生效。数值增大/减小等不适用的 AOB 比较会明确拒绝。pattern 宽度限制为 1 字节至 1 MiB，与既有字符串扫描宽度限制一致；不是任意大 pattern 已实现的声明。

## 界面与状态

- 快速搜索参数改为十六进制文本输入，提示对齐和末位的区别，验证错误显示在控件下方。
- 首次搜索成功后主按钮变为“新的搜索”，点击重置而不是以旧比较条件意外再做首扫；范围与快速扫描参数在当前基线期间锁定。
- UI 捕获首扫范围、对齐和末位；复扫使用捕获的配置，即使某个外部调用改动禁用控件对应的属性，也不会悄悄扩大范围。
- 撤销保留对应 scope；撤销首扫或“新的搜索”重新开放参数编辑。复制标签选项保留完整末位文本。
- 新增 AOB 变化/未变化的复扫选项；没有用到输入值的复扫不因空 pattern 被禁用。

## 验证

`FastScanVerification.cs`：绝对模数、3/17/Int32 最大对齐、独立 UInt64 边界枚举、前导零/混合大小写/16 位末位、非法输入、真实数值/浮点/AOB/UTF-8/UTF-16 跨块和范围末尾、复扫候选沿用、相邻保护区域、区域排除、动态页保护、AOB 变化/不等/上限和错误比较。

`FastScanUiVerification.cs`：实际 WPF 输入十六进制 `10`、`0`/`00`、首复扫 scope、主按钮重置、非法文本和禁用后忽略、标签选项复制、AOB 未变化复扫。实际渲染为 `artifacts/ce-fast-scan/ui/fast-scan-suffix.png`。

```powershell
.\verification\Run-Smoke.ps1 -IncludeX86 -ArtifactsDirectory artifacts/ce-fast-scan
dotnet artifacts/ce-fast-scan/DebuggerSmoke.dll verification/NativeFixture/fixture-x64.exe --fast-scan
dotnet artifacts/ce-fast-scan/DebuggerSmoke.dll verification/NativeFixture/fixture-x64.exe --table-ui artifacts/ce-fast-scan/ui
dotnet artifacts/ce-fast-scan/DebuggerSmoke.dll verification/NativeFixture/fixture-x86.exe --table-ui artifacts/ce-fast-scan/ui-x86
```

2026-11-28 最终结果：VS2026 / x64 / Release 构建 0 警告、0 错误；全量 x64/x86 回归 1993 项通过，本批快速扫描专项各 66 项；两个目标均输出 ALL CHECKS PASSED。WPF 两种目标各 98 项通过，绑定错误日志为 0 字节。日志 `verification/ce-fast-scan-*.log`，程序 `artifacts/ce-fast-scan/DogeDebugger.exe`。

## 尚未覆盖的完整范围

CE AllTypes 的逐类型自然对齐/类型集合与全部组合、零参数自动对齐的特殊分支、位扫描、自定义/分组扫描、保存扫描比较、完整区域过滤重配置、跨全部 Windows 版本、系统真实输入和性能矩阵尚未全量验收。扫描范围仍是当前公开 API 的 end-exclusive；原版 CE GUI 在每个边界场景的互操作需要独立验证。

后续数值磁盘批次已将 UI 数值未知基线与显示页分离，完整复扫、分页/定位和取消资源所有权见 [磁盘扫描记录](CE-DISK-SCAN.zh-CN.md)。可变长类型、并行扫描和命名/多代历史仍未齐。独立 SearchRequest/AOB 搜索服务和指针扫描器尚未统一使用本批的地址过滤和连续区域策略，不能把 MemoryValueScanner 的证据替代所有搜索入口。
