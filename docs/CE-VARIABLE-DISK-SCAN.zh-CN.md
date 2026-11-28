# 字符串与 AOB 的完整磁盘扫描基线

日期：2026-11-28。配置：Visual Studio 2026 / x64 / Release。此批扩展 CE-08/CE-10，保留先前数值磁盘代次的接口、所有权和取消语义。

## 源码与现有行为

对照用户提供的 `<CE_SOURCE_ROOT>/Cheat Engine/memscan.pas` 中字符串比较、ArrayOfBytesExact、半字节通配与地址结果保存分支。CE 的部分字符串/AOB 原生存储只保存地址；本项目此前已经提供实际前后字节的 Changed/Unchanged 比较，本批将这些已定义的行为移到完整磁盘基线，不丢弃历史值或降级为仅地址。

旧数值磁盘格式最多保存 8 字节值，字符串/AOB 此前仍落在有 MaximumResults 上限的内存列表。现在 UI 的这些类型也使用完整磁盘代次，复扫不依赖当前页，不因前 10 万项上限丢失后部地址。

## 可变长存储

`MemoryScanGeneration.Variable.cs` 使用独立的可变长模式：每条包含 24 字节头（地址、前长度、现长度、共享标志和保留字段），后面跟完整数据。首次/未变化结果的相同前后字节只保存一份；变长复扫分别保存两份长度与内容。

每 256 条记录建立一个偏移索引，分页先定位最近的索引点，再跳过最多 255 个记录头。顺序读者使用 64 KiB 缓冲和复用的前后值缓冲，复扫不为每个候选创建持久托管对象。借出的 ReadOnlyMemory 只在迭代器下一次推进前有效，写入新代次同步复制；UI 页面才取得独立 byte[]，调用者不能修改磁盘基线。

完整文件继承创建独占写入、长度/头验证、单代磁盘预算、Seal 发布和 DeleteOnClose。可变长头增加长度/标志/保留字段及剩余 payload 校验，单值范围为 1 字节至 1 MiB。稀疏索引与编码信息在代次对象中持有；这仍是内部临时格式，不是可跨重启恢复的 CE 文件兼容格式。

## 字符串和 AOB 比较

`MemoryByteScanPredicate` 在扫描开始时编码文本或解析 AOB pattern。支持 Exact、NotEqual，复扫还支持 Changed、Unchanged 和更新基线。没有确定宽度的字符串/AOB 首次 Unknown 明确拒绝，不伪造任意长度。

- 字符串代次捕获不可变的具体代码页和终止符模式，分页结果携带同一 MemoryStringFormat；复扫拒绝变更编码/终止符，允许更换查找文本及其长度。
- 精确区分大小写文本通过字节匹配；不区分大小写通过严格解码后的文本比较，保存目标实际大小写。NotEqual/Changed 遇到非法编码不会变成问号或替代字符命中。
- 文本可以包含输入里的 NUL，显示继续遵循当前 MemoryStringFormat 的终止符前内容规则；完整字节不被截断。空的零终止搜索有实际终止符宽度。
- AOB 保留整字节/半字节通配，保存实际命中字节。变长 pattern 复扫保留前值原长度与当前新长度。
- 精确扫描复用 Span.IndexOf / BytePattern 的固定字节锚点，再检查绝对地址对齐/末位，支持重叠匹配。跨块、跨所选可读区域、结束地址、取消和结果类型校验沿用现有基础逻辑。

`MemoryValueScanner.VariableDisk.cs` 的复扫使用目标读取缓存，按当前记录长度或新 pattern 长度读取；后方不可读页导致大缓存失败时，仍尝试读取当前完整候选。只筛选上代已有地址，不扩展新地址。

## 分页与界面

所有当前公开标准扫描类型均可进入磁盘路径，原有列表 API 保持兼容。UI 总数显示全代次 Count，默认最多 1000 条/页；长值页同时受 8 MiB 前后原始 payload 预算约束。格式化文本和 UI 对象额外占用内存，因此 8 MiB 不是整个页面总内存的声明。

“下一页”按实际返回条数前进，不能固定跳过 1000 条；最近 512 个访问边界用于“上一页”返回，撤销扫描同时恢复页面边界历史。更早边界仍可通过结果序号直接定位。每条记录最大 1 MiB，因此至少一条结果可以单独显示，不截断内容来迎合页面预算。

字符串分页显示实际编码；把远页结果加入地址表时使用匹配结果携带的编码、终止符和长度。AOB 同样保留完整长度。页面/代次重置沿用读者租约：旧文件在已有读者退出后才删除，迟到页不覆盖新状态。

## 验证

`VariableDiskScanVerification.cs` 使用真实 x64/x86 目标：

- 150,000 个三字节 AOB 命中全部保留，初始文件为 4,050,032 字节；稀疏索引远页与边界读取、候选不受 MaximumResults=5 限制。
- 当前轮写入测得托管分配 x64 1,153,120 字节、x86 1,164,288 字节，包含区域枚举、缓冲和索引；这是单数据集观测，不声称固定倍数性能提升。
- 未显示地址的 Changed/NotEqual、pattern 增长/缩短、独立返回数组、取消及磁盘预算失败保留旧代次。
- 14 种编码（UTF-8、UTF-16 LE/BE、UTF-32 LE/BE、GBK、GB18030、Big5、Shift-JIS、EUC-KR、Latin-1、Windows-1252、ASCII、CP1251）的磁盘读取、地址表交接、长度变化、历史比较及错误解释校验。
- 大小写、非法字节、空终止字符串、内嵌 NUL、600,000 字节长值、payload 限制分页、跨 1 MiB 和范围结束。
- 多个 AOB pattern 与 1/3/17 对齐和原列表扫描逐项比对，末位过滤、重叠匹配。
- 可变长读者已进入目标读取后 Dispose 旧代次，仍正确完成，随后释放旧文件。

`VariableDiskScanUiVerification.cs` 使用实际 WPF：120,000 条字符串/AOB，远页定位，页内外改值复扫，undo，编码/宽度带入地址表，长值页的下一页和上一页无跳项。实际图 `artifacts/ce-variable-scan/ui/variable-disk-page.png`。

```powershell
.\verification\Run-Smoke.ps1 -IncludeX86 -ArtifactsDirectory artifacts/ce-variable-scan
dotnet artifacts/ce-variable-scan/DebuggerSmoke.dll verification/NativeFixture/fixture-x64.exe --variable-scan
dotnet artifacts/ce-variable-scan/DebuggerSmoke.dll verification/NativeFixture/fixture-x64.exe --table-ui artifacts/ce-variable-scan/ui
dotnet artifacts/ce-variable-scan/DebuggerSmoke.dll verification/NativeFixture/fixture-x86.exe --table-ui artifacts/ce-variable-scan/ui-x86
```

2026-11-28 最终证据：VS2026 / x64 / Release 构建 0 警告、0 错误；全量 x64/x86 回归 2323 项通过，本批可变长专项各 130 项；两个目标均输出 ALL CHECKS PASSED。WPF 两种目标各 122 项通过，绑定错误为 0。测试结束默认缓存目录无遗留文件。日志 `verification/ce-variable-scan-*.log`，程序 `artifacts/ce-variable-scan/DogeDebugger.exe`。

## 剩余范围

命名/保存扫描基线、比较首次或指定代次、跨重启恢复、持久化索引和编码头、多级扫描历史、全部 AllTypes 自然对齐组合、位/自定义/分组扫描、压缩与更多校验、真实设备断连/盘满注入、长时间数十 GiB 压力和并行吞吐仍待齐。

单个长值上限 1 MiB、单代磁盘预算默认 64 GiB；多个代次可并存。当前源码语义与项目扩展编码/历史比较均有明确区分，不能将本批读写和 WPF 往返视作原版 CE GUI 全部互操作已经完成。
