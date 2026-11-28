# 数值扫描磁盘代次、未知原始快照与结果分页

日期：2026-11-28。配置：Visual Studio 2026 / x64 / Release。此批推进 CE-09/CE-10，完整多类型和命名扫描历史仍未完成。

## CE 源码依据与问题

使用用户提供的 `<CE_SOURCE_ROOT>`：`memscan.pas` 的 soUnknownValue 原始内存区域保存、结果地址/内存文件与 NextScan，以及 `savedscanhandler.pas` 的区域/结果读取。

原界面复扫直接取 Results.ToArray，Results 同时承担显示和全部候选；扫描达到 MaximumResults 后停止，未显示的地址也不再存在于基线中。未知首扫尤其容易因此漏掉后部变化。本批将数值扫描的完整候选存储和 UI 当前页分离，而不通过增大内存上限掩盖问题。

## 存储结构

`MemoryScanGeneration` 拥有一个不可变、绑定目标会话的扫描代次：

- UnknownInitialValue 保存原始读取块，包含候选重建需要的 look-ahead 字节；地址范围、块偏移、候选起点数量和类型信息建立内存索引。数据保留 NaN/无穷等原始位模式。
- 其他数值扫描和复扫输出固定 32 字节记录：地址、类型、宽度、前值和当前值，全部显式小端编码。只保留已有标准数值类型与 AllTypes 的六种数值分支。
- 文件头包含格式标识、总记录数、文件长度和原始/结果模式；读取核对头和长度，固定记录核对宽度。
- 总数使用 Int64，分页从磁盘读取；原始快照按块索引定位，结果记录按固定偏移随机读。RandomAccess 读取不共享 FileStream 的当前位置，多个页面读者不会互相改位置。
- 文件在系统临时目录的 `DogeDebuggerCE/scans` 下使用随机名称和 CreateNew 创建，完成 Seal 后才能作为结果发布。默认单代预算为 64 GiB，DiskScanSettings 可指定路径/预算；达到预算或磁盘错误明确失败，不悄悄截断结果。
- 文件拒绝其他写者，使用 DeleteOnClose。代次 Dispose 拒绝新读者，已有读者持有租约直到退出，最后释放底层文件句柄。读写失败和取消释放本次未提交文件，不替换旧代次。

这是项目内部临时格式，不是 CE 临时文件的二进制兼容实现。块索引在内存中，当前不能通过文件路径跨进程/重启重新打开快照；命名保存/恢复和持久索引留待后续实现。

## 扫描执行

`InitialDiskScan` 与 `NextDiskScan` 复用现有数值谓词、连续区域、地址对齐/末位规则和读取边界。未知首扫不逐候选创建对象，按块统计候选并保存原始数据；精确值等扫描流式追加全部命中，MaximumResults 不作为磁盘代次的停止条件。

复扫遍历完整上代存储，使用目标读取缓存减少每个候选的系统调用，并保留前后字节。大缓存因后方页面不可读而失败时，重试完整跨页候选，避免漏掉仍可读的值。范围缩小和类型检查继续生效；不会扩大到旧基线没有的地址。

`DebuggerSession.ScanValuesToDisk/RefineDiskValues` 取得独立 TargetProcess 句柄，并保存原目标 SessionIdentity。目标换进程/重开后，旧基线不能用于新会话；执行期间目标改变时新结果不提交。暂停扫描的 suspend/resume 都针对本次拥有的句柄，不会误恢复后来打开的新目标。

扫描进度按块或批次限频报告，包含阶段、已处理/总量和完整候选数。取消检查覆盖扫描、原始块候选重建、复扫和分页；文件提交完成但尚未交付时的取消同样释放新代次。

原 `ScanValues` / `RefineValues(IReadOnlyList)` 公开接口与 MaximumResults 的列表语义保持，供旧 MCP/调用者使用。新增磁盘 API 有独立所有权，UI 标准数值/AllTypes 默认走这条路径。旧接口没有因此自动获得完整磁盘候选能力。

## 界面

- 结果总数显示完整 Count，当前页最多 1000 项，不再把显示页数量当作全部候选。
- 增加上一页、下一页和“结果序号 → 转到”，可直接跳到第 20 万项等位置，不需要逐页点击。
- 再次扫描始终基于整个磁盘代次，和用户正在看的页无关。
- 撤销恢复完整上代和此前页面；只保留当前与一次撤销代次，更老代次立即释放。已有字符串/AOB 列表撤销继续保留。
- 新的搜索、关闭搜索表和丢弃迟到扫描结果都会释放对应代次。页读具有独立取消和身份校验，重置后迟到页不会填回 UI。
- 取消或存储失败时旧结果仍可浏览/继续筛选；完整磁盘扫描不显示“候选已截断”的旧提示。

## 验证与测量

`DiskScanVerification.cs` 使用真实 x64/x86 目标：

- 4 MiB 内存形成 1,048,576 个 Int32 候选，MaximumResults=10 仍完整保留；原始文件 4,194,345 字节，含头和块 look-ahead。
- 本轮托管分配 x64 1,135,304 字节、x86 1,154,720 字节，包含进程/区域枚举和文件缓冲；记录为单数据集测量，不声称固定吞吐提升倍数。
- 复扫找到第 200,000 个及最后候选的变化；前代保留原值；后续代次比较上代值。
- 大量精确值结果、AllTypes 地址/类型顺序、末位过滤索引、跨 1 MiB 值、NaN 过滤与 UInt64 显示。
- 磁盘预算不足、存储路径创建失败、取消、目标会话不符、类型不符、越界页和已释放代次。
- 并行随机页读、外部写入拒绝；读者已取得租约后 Dispose，复扫仍能完成，退出后旧文件删除。
- 后方页面不可读时，仍成功复扫前面跨页的完整候选。

`DiskScanUiVerification.cs` 使用实际 WPF：250,000 个结果只显示 1000 项；跳转到第 200,001 项；改变当前页内外两个地址后复扫全部找到；撤销、最后页、上一页、非法定位、重置与迟到页面清理。实际图为 `artifacts/ce-disk-scan/ui/disk-scan-page.png`。

```powershell
.\verification\Run-Smoke.ps1 -IncludeX86 -ArtifactsDirectory artifacts/ce-disk-scan
dotnet artifacts/ce-disk-scan/DebuggerSmoke.dll verification/NativeFixture/fixture-x64.exe --disk-scan
dotnet artifacts/ce-disk-scan/DebuggerSmoke.dll verification/NativeFixture/fixture-x64.exe --table-ui artifacts/ce-disk-scan/ui
dotnet artifacts/ce-disk-scan/DebuggerSmoke.dll verification/NativeFixture/fixture-x86.exe --table-ui artifacts/ce-disk-scan/ui-x86
```

最终结果：VS2026 / x64 / Release 构建 0 警告、0 错误；全量 x64/x86 回归 2063 项通过（本批磁盘专项各 35 项），两个目标均输出 ALL CHECKS PASSED；WPF 两种目标各 109 项通过，绑定错误为 0。测试结束默认扫描临时目录无遗留文件。日志为 `verification/ce-disk-scan-*.log`，程序为 `artifacts/ce-disk-scan/DogeDebugger.exe`。

## 剩余范围

2026-11-28 后续更新：字符串/AOB 可变长记录、独立前后长度、编码捕获、稀疏索引与长值分页已接通，见 [可变长磁盘扫描](CE-VARIABLE-DISK-SCAN.zh-CN.md)。下述命名/持久化/多代历史等边界仍有效。

位/自定义/分组扫描存储、完整命名基线与比较首次/保存扫描、跨重启恢复、持久索引、多级撤销/重做、用户缓存路径/预算配置、更多盘满/设备故障注入、数十 GiB 压力和并行扫描吞吐仍待实现或验收。当前文件头/长度检查与排他写入不等同于完整端到端内容校验。

目标读取不是原子内存快照；除非调用者选择暂停目标，扫描期间的并发写入仍可能跨块呈现不同时间的数据。默认预算按单代计算，当前和撤销代次可同时占用磁盘。保存失败不发布新代次，不宣称其他外部进程副作用能够回滚。
