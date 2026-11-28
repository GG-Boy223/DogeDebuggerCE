# 非驱动功能实现与验证记录

日期：2026-11-27。目标平台：Windows x64 调试器，支持 x64 与 WOW64/x86 目标。

## 当前状态

功能来源与保留边界：新增和重构的 CE 功能按 [CE 重构基线](CE-REFACTOR-PLAN.zh-CN.md) 建立源码映射。用户随后明确“后续调整不要动已经扩展的功能”，因此已有 AI 助手、内置/外部 MCP、Unreal 等扩展的功能、入口、设置、快捷键和启动行为保持原样，不删除/隐藏/禁用，也不计入 CE 对标完成证据。此前清理计划已撤回，仅做了只读检查，没有执行相关代码变更。

后续完整目标与排除项以 [CE 重构基线](CE-REFACTOR-PLAN.zh-CN.md) 为准：暂缓网络/GDB/ceserver、Unreal；驱动范围仍排除。地址表的逐字段证据和未完成项见 [CE-12/CE-13 检查表](CE-MEMORY-RECORD-CHECKLIST.zh-CN.md)。本轮 x87/SIMD/XSTATE 的具体实现、界面与边界见 [CE-05 扩展寄存器](CE-EXTENDED-REGISTERS.zh-CN.md)。全量目标仍在进行中。

2026-11-28 最新批次为 [全局有符号显示与地址记录继承](CE-SIGNED-DISPLAY.zh-CN.md)：产物 `artifacts/ce-signed-display/`，Release 构建 0 警告、0 错误；核心全量 x64 2709 项、x86 2716 项，合计 5425 项通过，WPF 在两种目标下各 390 项通过，绑定错误日志均为 0 字节。全局 signed 的扫描初始化捕获、撤销保留、显示覆盖当前/历史分支与地址记录三态 CT 继承、编辑、Lua、冻结和多页同步已接通。已有扩展保持原样。多历史列、分组 C(...)、完整 Lua 扫描 API、AA/插件转换及全局类型环境仍待完成，不能声明整体验收完成。此前 [结果显示类型覆盖](CE-RESULT-DISPLAY-TYPES.zh-CN.md)、[基数显示](CE-RESULT-RADIX.zh-CN.md) 等日志保留。

本次交付补齐并验证了 Windows 调试事件后端的一组完整工作流，包含运行控制、软硬件与页面断点、访问监听、栈回溯、扫描、符号、脚本和追踪。**这不表示 Cheat Engine 的全部非驱动功能已经一比一移植完成。** 文末明确列出仍未实现或未进行运行验证的范围。

参考基线：

- DogeDebuggerCE：`c8e6f042ad897933a6e753a5c5374d536d29169b`。
- 当前 Cheat Engine：用户提供的 `<CE_SOURCE_ROOT>` 目录快照，1410 个源文件的哈希见 `ce-source-inventory.json`。没有 Git 元数据，具体比较依据见 [源码基线](CE-SOURCE-BASELINE.zh-CN.md)。原 commit `ec45d5f47f92a239ba0bf51ec5d04a7509c3fd37` 作为历史参考保留。
- 对照位置：`debuggertypedefinitions.pas`、`debugeventhandler.pas`、`debughelper.pas`、`FoundCodeUnit.pas`、`memscan.pas`、`pointerscanworker.pas`、`autoassembler.pas`。
- 未改动或新增驱动、DBK、DBVM、VT-x/EPT 后端。

## 本次新增和修复

| 功能 | 实现内容 | 验证状态 |
| --- | --- | --- |
| 启动/附加 | 带空格路径正确引用；启动停在入口；WOW64 两类启动断点识别；重新附加 | x64/x86 真实目标通过 |
| 运行控制 | 继续、暂停、步入、步过、步出、分离、终止；重启先终止自己启动的目标 | 核心命令通过；重启界面组合依赖已验证命令 |
| 软件断点 | 恢复 IP 和原字节；单步后重新安装；恢复窗口暂停其他线程；临时步进断点关联线程/栈深度 | 四线程 64 次条件断点全部命中 |
| 硬件断点 | 1/2/4/8 字节长度与对齐；WOW64 限制；实际槽位映射；RF 恢复；同时命中槽位遍历；条件错误可见 | 执行、写入、禁用槽位、恢复通过 |
| 页面内存断点 | PAGE_GUARD；读/写/执行/任意访问；单步后重新保护；删除/分离恢复原保护 | x64/x86 连续写入命中、重装、删除通过 |
| 异常 | 独立 `PassExceptionAsync`；首次机会异常策略；用户 `DebugBreak` 可见 | 目标 SEH 收到异常；自动传递策略通过 |
| 线程上下文 | AMD64 CONTEXT 16 字节对齐；读取整数寄存器；WOW64 异常码；寄存器与标志位编辑 | 寄存器写入/读回通过 |
| 扩展寄存器 | 原生 SDK CONTEXT/XSTATE 桥；x87/XMM/YMM/ZMM/K、Float80 精确转换、控制字与分组编辑；暂停批次校验 | 自建 x64/x86 指令加载/存储、上下文读写/恢复；主页面板和窄侧栏通过 |
| 栈与符号 | StackWalk64 真实展开；步出使用展开结果；DbgHelp 互斥；修复 SYMBOL_INFOW 布局和缓冲区 | 有局部变量的栈帧、PDB 名称/源码行通过 |
| 指令访问监听 | 内部断点直接继续；快照聚合；停止恢复字节；会话结束更新监听状态 | 8 次访问聚合为同一地址；值读取、停止通过 |
| 内存/AOB 扫描 | 统一分块边界；尾部候选；去重和对齐；禁止超出结束地址；半字节通配；Span 搜索固定字节 | 1 MB 边界、范围末尾、实际匹配字节通过 |
| 数值扫描 | 修正增大/减小比较方向；Single 解析按实际精度；UTF-16 编码；有符号十六进制位模式 | Int32 首扫/增大复扫通过；其余修复已构建，未穷举所有类型 |
| 指针扫描 | 修正正/负偏移范围；分块对齐；复扫与界面求值按根到叶顺序 | 单级扫描和复扫、两级链复扫通过 |
| Auto Assembler | 外部符号地址；明确报告不支持的指令；写入和新分配失败回滚；延后 dealloc；跨行注释 | enable/disable、原始字节、错误回滚通过 |
| Lua | VM 指令预算与取消；停止先等待解释器释放；OnEnd 有界清理 | 内存读写、无限循环停止、再次执行通过 |
| 指令追踪 | 会话分离结束追踪；实际寄存器和反汇编记录 | 8 条指令追踪通过 |
| 生命周期 | 退出事件结束循环；排空等待命令；关闭目标状态；程序窗口关闭前等待异步清理 | 自然退出、终止、运行中分离与重新启动通过 |
| MCP | 异常传递、硬件断点增删、页面断点管理、真实调用栈；沿用同一调试会话 | 构建及注册路径通过；本轮未做所有 HTTP 工具端到端验证 |

## 界面

- 新增欢迎页和“启动调试 / 附加调试 / 探索内存”三个实际入口。
- 默认 1360×860，保留最小尺寸、停靠布局与布局保存。
- 统一圆角按钮、强调色、表格虚拟化、工具栏间距和状态徽标。
- 反汇编主区与寄存器侧栏调整比例；寄存器值列跟随可用宽度。
- 断点列表增加监视长度和硬件断点创建对话框；原重复列表改为实际硬件命中记录。
- 调试菜单增加页面内存断点窗口、首次机会异常开关和终止目标命令。
- 启动停在入口时重新同步寄存器和调用栈，防止目标初始化覆盖暂停状态。
- 寄存器页签增加浮点/SIMD 分组、Float80/分元素编辑与跨暂停变化高亮；360 像素侧栏完整换行显示 ZMM；旧暂停的编辑窗口不能覆盖新的上下文。
- 手动添加地址与普通地址编辑改为 CE 风格紧凑单页：地址旁实时值、描述/类型、按需长度/编码、指针原地展开；高级属性通过“高级…”进入并完整保留。见 [手动添加地址记录](CE-MANUAL-ADDRESS.zh-CN.md)。
- 地址表增加“表脚本…”编辑/执行/停止/保存入口，表函数与原生值/偏移表达式共用状态；TableFile 及其共享流已接入文档，附件显示临时保存状态。具体 API、生命周期和兼容边界见 [表 Lua 记录](CE-TABLE-LUA.zh-CN.md)。

页面断点的创建/删除要求目标暂停，每个页面支持一个范围，范围不可跨页。它按页面触发保护异常，并对指定范围/访问种类过滤；运行时开销高于硬件断点。监视目标主动改变页保护、系统调用内访问、跨页复杂指令等情况仍需专门回归。

## 构建和可复现验证

在项目根目录执行：

以下命令在仓库根目录的 Visual Studio Developer PowerShell 中执行。

```powershell
MSBuild.exe `
  DogeDebugger.sln /restore /m /t:Rebuild /p:Configuration=Release /p:Platform=x64 /v:minimal

./verification/Run-Smoke.ps1 -IncludeX86
```

验证入口为 `verification/DebuggerSmoke/Program.cs` 和 `FeatureVerification.cs`，目标程序为本项目自行编译的 `verification/NativeFixture/fixture.c`。脚本优先使用 `-VisualStudioRoot` 或 `VSINSTALLDIR`，否则通过 `vswhere` 发现 VS 安装，再定位 MSVC 和 Windows SDK，调试器始终为 x64，分别生成 x64/x86 验证目标。

默认构建产物：`DogeDebugger/bin/Release/net10.0-windows/DogeDebugger.exe`。本轮独立产物：`artifacts/ce-registers/DogeDebugger.exe`，原生依赖 `DogeLua.dll` 与主程序同目录，均验证为 AMD64。需要 .NET 10 Windows Desktop Runtime。

早期日志为 `verification/release-x64-build.log`、`verification/latest-smoke.log`；最新寄存器批次日志为 `verification/ce-registers-build.log`、`ce-registers-smoke.log` 和 `ce-registers-ui.log`。日志和验证程序的二进制产物已被 Git 忽略。VS2026 Release/x64 构建为 **0 警告、0 错误**；寄存器专项 x64 75 项、x86 70 项通过；全量 x64/x86 回归 1311 项通过，两个目标均输出 `ALL CHECKS PASSED`；WPF 15 组工作流通过，绑定错误日志为空。

## 尚未完成的全量兼容范围

这些是后续独立工程项，不能用现有菜单或构建成功代替功能完成证明：

1. CE VEH 调试后端及其目标内辅助模块；当前使用 Windows 调试事件后端。
2. CE 完整 Lua API、事件回调和原生扩展兼容；控制台仍为 MoonSharp，表脚本与值/动态偏移共用原生 Lua 5.4.8，TableFile 和常用 AddressList/MemoryRecord 已接通；选择集合/热键对象/完整事件、跨表全局环境与扩展仍待重构，不能宣称原样执行所有 CE Lua 脚本。
3. 完整 Auto Assembler/FASM 指令覆盖、全部 CE 指令与扩展语法；当前不支持的指令会明确失败。回滚覆盖内存写入与本次分配，不覆盖脚本显式发起的所有外部副作用。
4. 扩展寄存器的完整控制位/辅助字段、MMX/脚本 API、全部 AVX-512 执行与 CPU/Windows 矩阵；源码级复杂步进和所有优化编译场景。x87/XMM/YMM/ZMM/K 的当前编辑路径已有独立运行证据。
5. 分组自定义元素、完整脚本扫描接口、全局扫描设置与注册环境、数据跨重启持久化、多代历史与数十 GiB 压力验证，以及完整 `.CT` 层级/指针/脚本语义。标准数值/AllTypes（含数值自定义集合）/字符串/AOB/分组/Binary/单个 Lua 自定义类型的磁盘代次已有运行证据；数值自定义类型支持会话内 First/命名基线比较，Binary 与分组按其表达式语义复扫。不能将这些路径通过等同于全量扫描完成。地址表路径以逐字段检查表为准。
6. 速度控制与全部 CE 用户态辅助组件；网络/GDB/ceserver 和联网指针扫描继续暂缓。
7. 现有 Mono、RTTI、DLL 操作、插件加载等模块的完整目标覆盖；缺少对应运行时样本的部分不能标为通过。Unreal 扩展继续暂缓。
8. 长时间压力、目标自修改代码、复杂多线程异常嵌套、第三方调试器共存、所有 Windows 版本与高 DPI/主题组合的回归。

后续继续开发应以此表为检查点，针对每个未完成模块建立可执行目标与验收场景，不重复以“全部完成”概括部分验证。
