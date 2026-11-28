# CE 全局 AllTypes 设置与未知值复扫

日期：2026-11-28。目标仍为完整本地用户态 CE 功能、实现细节和用户行为对齐；用户明确要求布局美观。本批纠正此前 AllTypes 默认六种类型全选、选项只在扫描面板内，以及未知值复扫不允许改变参与类型的问题。

后续进展：[可见结果实时刷新](CE-LIVE-RESULTS.zh-CN.md) 已接入独立结果刷新间隔、可见行当前值与扫描历史隔离；本文的实时 found-list 缺口描述保留为此前检查点，完整显示覆盖/API 等仍未完成。

## 源码依据

基线：用户提供的 `<CE_SOURCE_ROOT>`。

| 文件 | 依据 | SHA-256 |
|---|---|---|
| `Cheat Engine/MainUnit2.pas` | 209–224：AllByte/AllWord/AllDWord/AllQWord/AllFloat/AllDouble/AllCustom 缺省值和全局 ScanAllTypes 恢复 | `564bd5337708c88d747849e44c577b0102394a249cb321fe5c1a0eb878bc95d1` |
| `Cheat Engine/formsettingsunit.pas` | 640–655：七类选项保存；1925 起：Dword、Single、Double 初始勾选 | `a7bf2b7b775a8b500b0b88476b699b74a012367e979b652e1a236b642bdf63c7` |
| `Cheat Engine/memscan.pas` | TScanner.create 读取 ScanAllTypes；FirstNextScanmem 从原始内存按类型选项比较；NextNextScan 从已有地址/类型键构建候选 | `dfd96b8d8a63355d3a66275ad1c169051ad696aa20366af08bcd76341965234a` |

CE 用户界面的默认集合为 **四字节、单精度浮点、双精度浮点**。单字节、双字节、八字节、自定义默认不勾选。低层 `MemoryValueScanOptions` 的已有默认集合仍保留，用户界面从全局设置显式构建请求。

## 设置与界面

- 增加“设置 → 扫描设置 → 全部类型”，七个选项排列在同一设置卡片中。原扫描面板的七个勾选项移至全局入口，面板只显示当前类型摘要和“扫描设置…”快捷入口。
- 新增 `AllTypesScanSettings`，以独立布尔值保存各项。旧 JSON 缺少该节点或节点为 null 时采用 CE 默认值；显式保存的全不选状态保留，不自动替用户选一种类型。
- 设置窗口编辑独立副本，取消、关闭不发布改动。成功保存后更新全局状态并通知搜索页；下次启动恢复。保存失败时保留当前内存设置、不发送 Changed，窗口显示具体错误。
- 多个空闲搜索页同步采用新设置；复制已有搜索时使用目标工作区当前全局偏好，避免复制旧搜索覆盖新偏好。后台线程发布设置后，模型在所属 WPF Dispatcher 更新。
- 已物化结果的摘要标为“当前结果类型”；原始未知值状态显示后续复扫将使用的参与类型。全不选时摘要显示“未选择类型”。
- 检查了 980×560 的设置窗口以及 860×900 的搜索面板实际渲染；新卡片使用主题资源，长类型名仍有完整提示。高 DPI、所有主题与缩放组合尚未完成整体验收。

## 原始未知值与物化结果

未知值首扫保存原始字节，因此后续可以按新的全局数值类型解释同一份历史数据。例如先按四字节保存未知值，再选择单字节进行“未变化”复扫，128 字节范围产生 128 个单字节候选。相反，已物化的标准类型结果继续按其已有地址/类型键筛选，不因全局默认值变化扩展成其他类型。

新增 `MemoryScanGeneration.RawAllTypes.cs` 与 `MemoryValueScanner.RawAllTypes.cs`：

1. 按请求类型的字段宽度、地址条件和类型对齐重新计算原始候选，保留首次地址过滤与对齐规则。进度总数使用这次实际候选数量。
2. 所选集合为空时，未知值扫描仍保存原始字节；之后启用类型可继续复扫。精确值空集合产生空结果，不选取默认解释。
3. 新的自定义数值类型可解释之前标准类型扫描保存的原始内存。已捕获的同名自定义类型仍检查 owner/定义版本，不能静默更换解释器。
4. 新字段更宽时，将连续保存块的字节按地址拼接，跳过重叠尾部；历史缺口和范围末端不补零，也不读取当前进程填补。分页和参考读取只借用可复用的缓冲区。
5. 修复原始尾部窗口的重复所有权：每个块只拥有实际推进的起点范围。曾由四字节转为单字节时出现 128 字节产生 131 项，已通过专项与界面测试复现并修正。原始捕获不在窗口交界处跳过对齐间隙，以便后续更宽字段读取真实历史字节。
6. 统一标准/混合类型历史读取，支持新类型结果比较原始 First、命名结果、稀疏同址类型键。物化参考缺失具体类型时明确失败；保存目录允许原始 First 之后保存新的类型解释。
7. 保留所有者租约、取消、磁盘预算和提交语义。原始源文件不因本次失败而改变。

AllTypes 自定义总开关在物化历史中途变更、原版自定义注册表索引变化等特殊分支尚未逐项对原版进程进行运行核验。当前物化自定义集合继续保留捕获身份；这项约束不能概括为已经对齐全部 CE 动态注册行为。

## 验证记录

最终构建目录：`artifacts/ce-scan-settings/`，主程序 `DogeDebugger.exe`。

| 项目 | 结果 |
|---|---|
| Release 构建 | 0 警告、0 错误 |
| 核心全量 x64 | 2530 PASS，ALL CHECKS PASSED |
| 核心全量 x86 | 2537 PASS，ALL CHECKS PASSED |
| 核心合计 | 5067 PASS |
| WPF x64 / x86 | 各 268 PASS，绑定错误日志各 0 字节 |

专项覆盖：旧设置迁移、null 节点、CE 三类型默认值、全部取消、草稿取消、重启恢复、保存失败原子性、多页同步、后台设置发布、复制搜索、标准/自定义类型转换、比较首次与命名保存、64 字节新字段跨 1 MiB 边界、历史缺口在之后变为可读、历史范围末尾、取消及既有扫描回归。

本批也纠正旧验证中的错误要求：空参与集合可以保存并产生空结果；原始 AllTypes 基线允许修改参与类型。保留对未知标志位和改变首次地址对齐规则的拒绝检查。旧测试通过不作为保留错误行为的理由。

日志：`verification/ce-scan-settings-build.log`、`ce-scan-settings-full-x64.log`、`ce-scan-settings-full-x86.log`、`ce-scan-settings-ui-x64.log`、`ce-scan-settings-ui-x86.log`。

截图：`artifacts/ce-scan-settings/ui-x64/scan-settings-default.png`、`scan-settings-results-narrow.png`；x86 位于对应 `ui-x86/`。

以下命令在仓库根目录的 Visual Studio Developer PowerShell 中执行。

```powershell
MSBuild.exe `
  verification/DebuggerSmoke/DebuggerSmoke.csproj /restore /t:Build `
  /p:Configuration=Release "/p:OutDir=$((Join-Path $PWD 'artifacts/ce-scan-settings') + '/')" /v:normal

dotnet artifacts/ce-scan-settings/DebuggerSmoke.dll verification/NativeFixture/fixture-x64.exe --all-types
dotnet artifacts/ce-scan-settings/DebuggerSmoke.dll verification/NativeFixture/fixture-x64.exe
dotnet artifacts/ce-scan-settings/DebuggerSmoke.dll verification/NativeFixture/fixture-x86.exe
dotnet artifacts/ce-scan-settings/DebuggerSmoke.dll verification/NativeFixture/fixture-x64.exe --table-ui artifacts/ce-scan-settings/ui-x64
dotnet artifacts/ce-scan-settings/DebuggerSmoke.dll verification/NativeFixture/fixture-x86.exe --table-ui artifacts/ce-scan-settings/ui-x86
```

## 剩余范围

此页只接入 AllTypes 全局偏好，不代表扫描设置的每个 CE 选项都完成。扫描线程优先级/缓冲策略、完整区域偏好、公式、完整 Lua MemScan/FoundList、自定义类型全局 VM/持久化与分组 `C(...)` 仍需推进。原始未知值结果的展示、实时 found-list、全局自定义开关的全部中途变更路径，以及整套快捷键和交互仍需进一步对照实际 CE。

跨重启扫描数据、多代历史、数十 GiB 性能和全部 I/O 故障矩阵仍未完成。网络/GDB/ceserver、Unreal 与驱动端继续暂缓；其余完整目标不缩减。
