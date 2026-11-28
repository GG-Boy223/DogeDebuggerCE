# CE 非驱动功能逐项重构基线

目标：对照官方 CE 的全部本地非驱动功能及实现细节重构；界面同步完善。暂不实施网络/GDB/ceserver 后端与 Unreal 扩展。沿用用户先前要求，不实施驱动/DBK/DBVM/VT-x/EPT。

本清单用于持续执行，**不是缩小验收范围，也不是完成声明**。当前基线为用户提供的 `<CE_SOURCE_ROOT>` 目录快照，来源与哈希见 [源码基线](CE-SOURCE-BASELINE.zh-CN.md)；旧参考 commit 只作为历史比较依据。每项必须补齐输入语义、状态机、错误分支、资源所有权、并发、持久化、UI、脚本/API 和运行验收证据。纯保留文件字段不等于实现该字段的运行行为。

2026-11-28 用户明确功能来源，随后补充：**后续调整不要动已经扩展的功能。** 两项要求合并执行：新增和重构的 CE 功能必须建立“CE 文件/类型/函数/表单事件 → 重构实现 → 用户入口 → 验证证据”的映射；不得自行增加缺少 CE 来源的业务功能，也不得把现有扩展算作 CE 对标完成。现代技术可改变 CE 重构内部实现，布局美化服从 CE 行为一致性。**已有扩展保持原样，包括功能、入口、快捷键、设置和启动行为；不得因其没有 CE 来源而删除、隐藏、禁用或改造。**

已有 AI 助手、内置/外部 MCP、Unreal 等扩展按用户最新要求保留，其存在不算 CE 对标证据。此前拟清理入口的方向已撤回，相关检查仅为只读，未执行移除或禁用。网络/GDB/ceserver、Unreal、驱动端的“暂缓”表示本轮不新增或重构这些部分，不要求移除已有实现。此边界优先于旧检查点中“待清理”的表述。

| ID | 功能域 | CE 源码入口 | 当前证据与下一缺口 |
|---|---|---|---|
| CE-01 | 进程、模块、内存区域、句柄、线程、权限、跨位数 | processhandlerunit, symbolhandler, WindowsDebugger | 有基本运行证据；逐分支复核 |
| CE-02 | Win32 调试事件、异常、运行控制、线程选择 | debughelper, debugeventhandler, WindowsDebugger | 基本真实目标通过；并发/嵌套/失效场景继续补全 |
| CE-03 | 软断点、硬断点、页面断点、条件、计数、回调、线程筛选 | breakpointtypedef, debuggertypedefinitions, debugeventhandler | 基础与按线程恢复的并发 INT3 已验证；8 线程各目标累计 2048 命中，无内部单步误停；完整动作组合未完成 |
| CE-04 | VEH 调试后端和本地目标辅助模块 | VEHDebugger, VEHDebug/* | 待重构与跨位数验证 |
| CE-05 | 整数/标志/x87/SIMD/扩展上下文 | contexthandler, debuggerinterface, frmFloatingPointPanelUnit | x87/XMM/YMM/ZMM/K、WOW64 XSTATE、精确 Float80、分组编辑、暂停批次与窄侧栏已验证；完整控制字段/脚本 API/平台与故障矩阵仍未齐，见扩展寄存器记录 |
| CE-06 | 调用栈、源码、符号、调试信息、导入导出 | symbolhandler, debuginfo, stacktrace | 基础 PDB/展开通过；类型/内联/优化代码未齐 |
| CE-07 | 指令访问、地址访问、覆盖/代码筛选、断点追踪 | FoundCodeUnit, formChangedAddresses, codefilterunit, frmTracerUnit | 基础访问/追踪通过；完整筛选和动作未齐 |
| CE-08 | 数值/浮点/字符串/字节/位/自定义/全部类型扫描 | memscan, foundlisthelper, vartypestrings, byteinterpreter | 标准/编码/AOB/AllTypes/Binary、自定义类型已有证据；可见当前值、基数及六种标准/自定义显示覆盖、宽度过滤、AllTypes 原类型历史解释已贯通；全局 signed 的初始化捕获、撤销保留及覆盖当前/历史差异已验证；分组 C(...)、多历史列/API 与全部操作一致性未齐 |
| CE-09 | 首扫/复扫/历史/未知值/分组/对齐/末位/区域过滤 | memscan（含 TGroupData）, groupscancommandparser | 首扫范围、对齐/末位、数值未知基线、单代撤销、First/命名基线与 AllTypes 类型对齐已验证；标准分组有序/无序、范围/字符串/指针、picked 转表、变更表达式复扫和生成器已贯通；自定义分组元素、Lua 接口与完整组合仍待齐 |
| CE-10 | 超大结果、磁盘快照、并行扫描、取消、进度 | memscan, savedscanhandler, bigmemallochandler | 标准/自定义/AllTypes 集合的磁盘代次、原始块/稀疏分页、历史类型键、取消/预算/租约已通过；未知值新类型按真实连续字节重解释，更宽字段跨块拼接且不跨历史空洞；跨重启持久化、多代历史、密集位压缩、数十 GiB 压力和并行吞吐仍待齐 |
| CE-11 | 指针扫描/指针图/正负偏移/复扫/循环/静态/历史 | pointerscancontroller, pointerscanworker, pointervaluelist | 基础和两级链有证据；本地完整扫描选项待齐 |
| CE-12 | 地址表、分组/层级/相对地址/指针/类型/读写/冻结 | MemoryRecordUnit, addresslist, addressparser | 多选/批量/转移/层级移动及 Lua 自定义 Int32/Single/String 读写、撤销、有序冻结、地址依赖编码与编辑预览已接通；完整热键/历史/事件/API、自定义热键增减和边界仍待齐 |
| CE-13 | CT 文档、ID、脚本、热键、下拉、选项、符号/结构/附加资源 | MemoryRecordUnit, addresslist, MainUnit | 附件/声音、TableFile、doNotSave、表脚本与文件冲突已验证；CustomType 字段和注册脚本导出已接通；跨表合并、全局类型持久化、内部资源与完整对象 API 未齐 |
| CE-14 | Auto Assembler 全语法、编码、重定位、事务、模板 | autoassembler, assemblerunit, assembler, autoassemblercode | 小子集和回滚通过；完整语法/指令必须继续重构 |
| CE-15 | Lua 运行时/API/类绑定/调试事件/异步/扩展 | LuaHandler, Lua*, luaclass | 表脚本/值/偏移共享原生 Lua 5.4；MemoryRecord 回调/输出/关闭与 registerCustomTypeLua/getCustomType/转换对象、类型替换及重入约束已有证据；主控制台 MoonSharp、完整全局环境/API/5.3 扩展兼容未完成 |
| CE-16 | 内存浏览、反汇编、编辑/撤销、书签、注释、导航 | MemoryBrowserFormUnit, disassemblerview*, hexviewunit | 部分已有；逐操作与快捷键核对 |
| CE-17 | RTTI/结构剖析/结构比较/结构蜘蛛/类型 | structuresfrm2, dissectcodeunit, frmstructure* | 基础已有；运行验证与缺口待齐 |
| CE-18 | Mono/Unity 与 .NET 运行时枚举、类型、实例、调用 | mono*, dotnet* | 待适配对应运行时样本；Unreal 暂缓 |
| CE-19 | 本地函数调用、DLL、用户态辅助模块 | injectdll, remoteexecutor, CEFuncProc | 现有路径需验证，明确超时和目标生命周期 |
| CE-20 | 速度控制、计时、本地辅助功能 | speedhack2, speedhack/*, unrandomizer | 待重构，驱动路径除外 |
| CE-21 | 热键、插件、配置、窗口停靠、主题、DPI、可访问性 | hotkeyhandler, plugin, settings, DPIHelper, *.lfm | AllTypes 全局入口、CE 默认值、保存恢复、多页同步及独立 500 ms found-list 刷新设置已有证据；实际可见窗口验证滚动/分页/隐藏/关闭与错误提示；全控件工作流与 DPI/主题组合仍待核对 |
| CE-22 | CE 教程与回归样本、性能、长期压力 | Tutorial/*, debuggertest/* | 当前自建 x64/x86 样本通过；扩充完整场景 |

实施原则：C#/.NET 10 为主，Win32 原生 ABI 使用明确结构和所有权；模型与 UI 分离；异步可取消、快照驱动、受控并发；对适用的扫描使用 Span/SIMD，性能必须通过相同数据集测量；需要目标内原生组件的后端明确组件边界。新技术不能更改 CE 的可观察语义或掩盖失败。

2026-11-28 最新检查点见 [全局有符号显示与地址记录继承](CE-SIGNED-DISPLAY.zh-CN.md)：Release 构建 0 警告、0 错误，x64/x86 核心全量 5425 项通过（2709/2716），WPF 在两种目标下各 390 项通过，绑定错误日志均为空。全局 signed 的扫描捕获、撤销保留、类型/进制覆盖差异与地址记录三态 CT 继承、编辑保留、Lua、冻结和多页同步已验证。已有扩展按用户要求保留。多历史列、分组 C(...)、完整 Lua API 与完整 CE 使用行为仍待齐。此前 [结果显示类型覆盖](CE-RESULT-DISPLAY-TYPES.zh-CN.md)、[基数显示](CE-RESULT-RADIX.zh-CN.md)、[实时刷新](CE-LIVE-RESULTS.zh-CN.md)、[全局扫描设置](CE-SCAN-SETTINGS.zh-CN.md)等证据保留，不能将部分路径通过扩大为全部 CE 功能完成。

交互验收：常用操作的步骤和输入负担不得因重构而增加。普通手动添加地址采用 CE 的单页地址/值/描述/类型/指针流程，附加字段按类型显示，指针原地展开；热键、下拉和复杂元数据放入明确的高级入口。具体实现与剩余交互差异见 [手动添加地址记录](CE-MANUAL-ADDRESS.zh-CN.md)。高级字段已保留不等于默认入口必须全部展示。

2026-11-28 用户补充的强制要求：**用户使用行为必须与 CE 一样，布局要美观。** 操作顺序、默认选项、键盘快捷键、选择/编辑、扫描状态锁定、结果转表和错误恢复均需逐项核对。布局改善包括间距、层次、对齐、窗口缩放和高 DPI；不得以美化为由改变 CE 的操作行为。已有界面也需重新审查，不能仅以“不增加步骤”替代行为一致验收。

源码追踪：`verification/Export-CeInventory.ps1` 支持源码目录与 Git 工作副本，为 Pascal、表单、Lua、C/C++、汇编和资源等生成 `docs/ce-source-inventory.json`。当前索引 1410 个源文件；6 个资源脚本的编码需要复核，未基于乱码提取声明。文件默认 `unreviewed`，相同字节保留审查证据；词法统计只协助定位，不能证明实现完成。
