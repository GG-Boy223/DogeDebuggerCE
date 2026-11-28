# CE AllTypes 自定义类型集合

日期：2026-11-28。此批次在标准 AllTypes 和单个 Lua 自定义类型扫描上，接入同次搜索中的标准类型与多个自定义数值类型。完整 CE 重构目标尚未完成。

后续修正：[全局 AllTypes 设置与未知值复扫](CE-SCAN-SETTINGS.zh-CN.md) 已接入全局入口、CE 默认三类型、保存恢复和原始快照的新类型解释。本文中“全局设置未完成”“空数值集合失败”和“所有复扫锁定完整集合”是该历史批次的状态，以后续检查点为准。

后续显示：[可见结果实时刷新](CE-LIVE-RESULTS.zh-CN.md) 已按各行具体类型读取当前值，并保持扫描捕获值独立；完整 FoundList API、显示覆盖与多历史列仍待实现。

用户新增要求已纳入重构基线：用户使用行为必须与 CE 一样，布局要美观。以下证据只覆盖本批实现，不能证明整个界面已达到这一要求。

## CE 源码依据

本地基线：`<CE_SOURCE_ROOT>`。哈希按实际文件字节复核。

| 文件（相对 Cheat Engine/） | 核对内容 | SHA-256 |
|---|---|---|
| `memscan.pas` | `AllExact` 等 All 比较分支；`allSaveResult` 的地址/类型记录；`FirstScanmem`、`FirstNextScanmem` 的自定义类型初始化和地址参数；vtAll 的最大字段宽度 | `dfd96b8d8a63355d3a66275ad1c169051ad696aa20366af08bcd76341965234a` |
| `formsettingsunit.pas` | `cbAllCustom` 加入 `ScanAllTypes`，AllCustom 设置保存 | `a7bf2b7b775a8b500b0b88476b699b74a012367e979b652e1a236b642bdf63c7` |
| `formsettingsunit.lfm` | All Types 的六种标准类型与 All Custom Types 总开关 | `08f4d21af89838e64eb1dbad6968cedac475d479c2da75afbb0f996c854081dd` |

CE 的数值 All 比较分支排除 `scriptUsesString`；自定义整数和浮点调用各自的 Custom 比较函数。同一地址匹配多个类型时分别保存，标准类型排在自定义类型之前。快速扫描对标准 Word/Dword/Qword/Single/Double 施加类型对齐，但自定义类型不套用标准类型对齐，也不使用其 `preferedAlignment` 替换共同地址条件。

## 实现

- `MemoryValueScanOptions.IncludeCustomTypes` 表示自定义总开关，默认 false，保留已有 API 的默认扫描集合。可以只选择自定义类别；没有任何数值解释时明确失败。
- `AddressTableRuntime` 在所属表 gate 下捕获所有注册的数值转换器，按注册 ID 排序，一次取得全部定义 lease 后才开始转换。部分取得失败、取消和异常均按逆序释放，正确恢复嵌套的 Lua 取消作用域。
- `MemoryAllScanFormat` 保存类型解释、字段宽度、过滤条件和自定义 owner/ID/revision 元数据，不持有 Lua 对象或回调。所有提交代次移除临时绑定。
- `MemoryValueScanner.AllTypes.cs` 在一个内存读取循环中执行所选标准谓词和自定义谓词；不按每种自定义类型分别扫描整个进程。逻辑数值缓冲区为可复用的 4 字节 Span，结果负载复用缓冲区。性能上限仍需大型数据集测量。
- 未知值首扫使用共享原始块，原始数据不按解释类型重复保存；首扫和分页均不执行转换。按每种类型的宽度与地址过滤计算候选前缀计数，二分定位任意结果序号，支持页起点位于同一地址的第二种类型。
- 匹配结果用地址/类型键和可变长负载保存原始字段及已转换值。稀疏索引同时记录地址与类型，避免将同址不同类型合并。保存基线的查找按稀疏块定位，块内顺序读取；未知基线直接读取对应原始块。
- 历史比较仍把当前、历史原始字节分别送入当前绑定转换器，均使用候选目标地址。绝对比较保留旧代次已捕获的值，不额外执行历史转换。补齐了内存结果 API 对已捕获逻辑负载的保留，同步修复单类型内存复扫丢失旧显示值的问题。
- 复扫与保存基线检查完整类型身份，注册集合、所属表或定义版本变化不会重新解释旧结果。已有结果可以在定义删除和 Lua VM 关闭后继续分页。
- 自定义浮点沿用 Custom 的 NaN/Infinity 和舍入语义，普通浮点保留其原有过滤规则。字符串转换器不会被 AllTypes 的数值比较调用。

## 用户操作与布局

选择“全部类型”后，在参与类型中勾选“自定义类型”；首扫后该选择随搜索范围锁定。结果列表显示具体类型，同址的多个结果可分别选择和转入地址表，转换后的数值不会被当成普通 4 字节布局。后续编辑使用原类型的反向转换。

首次/命名基线、复扫、撤销、新搜索与既有搜索流程接通。复制扫描选项保留总开关，不复制其他地址表的 VM。锁定控件显示已捕获的范围，避免程序修改偏好后界面与实际搜索不一致。

新增控件放入现有两列参与类型区域。窄窗口的类型列使用省略显示和完整文本提示，防止长名称与数值列挤在一起。已检查 1060×900 和 860×900 的实际 WPF 渲染，展开动画结束后再截图。

**仍需完成的使用行为差异：** CE 的 All Types 选项位于全局扫描设置；当前项目保留此前的扫描面板入口与每搜索选项，完整全局偏好保存/恢复尚未对齐。每表 VM 与原始快照的“未转换”显示也仍是已记录差异，不能宣称所有 CE 使用行为已一致。后续必须按用户补充要求继续调整入口、默认值、全局作用域、实时 found-list 显示及完整快捷键。

## 验证

产物：`artifacts/ce-all-custom/DogeDebugger.exe`。

| 项目 | 最终结果 |
|---|---|
| Release 构建 | 0 警告、0 错误 |
| 核心全量 x64 | 2514 PASS，ALL CHECKS PASSED |
| 核心全量 x86 | 2521 PASS，ALL CHECKS PASSED |
| 核心合计 | 5035 PASS |
| 本轮新增核心检查 | 每种目标 74 项 |
| WPF x64 / x86 | 各 244 PASS，绑定错误日志各 0 字节 |

覆盖同址标准/多个自定义类型、注册顺序、只选自定义、字符串排除、地址依赖、NaN 差异、原始/物化分页、稀疏索引边界、1 MiB 和内存页边界、末尾完整字段、非二次幂步长 3、首次与命名基线、缺失历史键、跨表身份与定义版本、进行中的 gate 排队、请求快照、双重保留原始基线、活动取消、跨转换器修改定义的拒绝、存储预算失败和 VM 关闭后读取。

WPF 新增 15 项检查，覆盖注册计数、总开关绑定、具体类型、首扫锁定、转表与反向写入、捕获范围显示、比较首次、撤销、定义变更、新搜索、自定义类别单选、复制选项和窄窗口。

日志在 `verification/ce-all-custom-build.log`、`ce-all-custom-full-x64.log`、`ce-all-custom-full-x86.log`、`ce-all-custom-ui-x64.log`、`ce-all-custom-ui-x86.log`。截图在 `artifacts/ce-all-custom/ui-x64/` 和 `ui-x86/`，关键文件为 `all-custom-options.png`、`all-custom-results.png`、`all-custom-results-narrow.png`。

以下命令在仓库根目录的 Visual Studio Developer PowerShell 中执行。

```powershell
MSBuild.exe `
  verification/DebuggerSmoke/DebuggerSmoke.csproj /restore /t:Build `
  /p:Configuration=Release "/p:OutDir=$((Join-Path $PWD 'artifacts/ce-all-custom') + '/')" /v:normal

dotnet artifacts/ce-all-custom/DebuggerSmoke.dll verification/NativeFixture/fixture-x64.exe --custom-scan
dotnet artifacts/ce-all-custom/DebuggerSmoke.dll verification/NativeFixture/fixture-x64.exe
dotnet artifacts/ce-all-custom/DebuggerSmoke.dll verification/NativeFixture/fixture-x86.exe
dotnet artifacts/ce-all-custom/DebuggerSmoke.dll verification/NativeFixture/fixture-x64.exe --table-ui artifacts/ce-all-custom/ui-x64
dotnet artifacts/ce-all-custom/DebuggerSmoke.dll verification/NativeFixture/fixture-x86.exe --table-ui artifacts/ce-all-custom/ui-x86
```

## 未完成范围与下一步依据

1. 分组 `C(...)` 未接入。已核对 `groupscancommandparser.pas`（SHA-256 `e56c40c6fe819ce2ca3008cc5befb41f206c93a322a2d9ce23503122de0fa3d3`）与 `TGroupData`：解析器把 vtCustom 放入整数输入分支；有序自定义整数比较未使用 range 分支，自定义浮点使用开区间，回调地址和字符串无序调用又有特殊路径。必须继续核对实际运行，不能直接套用单类型谓词后宣称一致。
2. 完整 Lua MemScan/FoundList、Lua 公式、AA/插件原生转换、全局注册环境、跨表共享、类型持久化仍未完成。
3. 原始快照、转换捕获结果仍为会话缓存。跨重启持久化、多代历史、密集结果压缩、数十 GiB 数据、并行 Lua 吞吐、全部 I/O 故障和长期压力尚未完成。
4. 全界面行为一致、美观、高 DPI/多主题/系统缩放矩阵没有完成整体验收。本批截图只证明上述两种窗口尺寸下的具体布局。

网络/GDB/ceserver、Unreal 和驱动端按用户要求暂缓，其余完整 CE 目标保持进行中。
