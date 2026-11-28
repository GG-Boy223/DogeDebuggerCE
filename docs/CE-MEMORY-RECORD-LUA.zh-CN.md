# AddressList / MemoryRecord 原生 Lua 对象

日期：2026-11-28。构建配置：Visual Studio 2026 / x64 / Release。此批推进 CE-12/CE-15，完整 CE 对象/API 兼容仍未完成。

## 源码对照

以用户指定的 `<CE_SOURCE_ROOT>` 为基准，对照 `LuaAddresslist.pas`、`LuaMemoryRecord.pas`、`MemoryRecordUnit.pas` 与 `commontypedefs.pas`：

- AddressList / Child / Offset / OffsetText 索引从 0 开始，地址方法返回的 Lua 偏移数组从 1 开始。
- Address 赋值清空旧指针偏移；setAddress(address, offsets) 之后设置新偏移。
- getAddress 返回地址表达式及偏移；旧全局 memoryrecord_getAddress 返回最终地址，以及包含基址和偏移的第二个表。旧 setAddress 接受可变参数偏移。
- CE 类型常量由 vtByte=0 到 vtCodePageString=16 注册；不支持的类型赋值明确失败，不将常量存在视为实现完成。
- beginEdit/endEdit 是可嵌套编辑标记，endEdit 在零处无操作，不应停用冻结。
- 激活顺序为全局 pre、条目 before、实际激活、全局 post、条目 after；before 返回 false 可阻止激活/停用。
- Color 采用 Windows COLORREF 的低字节 R/G/B 顺序。

## 对象与运行结构

`lua_memory_records.c` 使用原生 Lua full userdata 和受保护元表；对象 ID 与持久化的 CheatEntry.ID 分离。改 ID、描述、地址等属性时保持活对象身份；普通 UI 编辑替换定义时也转移同一 Lua 身份和回调。删除条目后旧引用失效，重用 ID 不会复活旧 userdata。Lua GC 不删除地址表条目。

`LuaMemoryRecordBridge.cs` 通过弱引用定位运行表，固定 C ABI 传递操作码、整数与 UTF-8 文本。回调先返回托管错误，再由 C 端转换为 Lua 错误，Lua longjmp 不跨托管栈。文本先生成长度明确的传输结果，再分配相应 Lua 缓冲；Lua GC 持有释放凭证，失败路径也可以清理临时文本。

`AddressTableRuntime.Records.cs` 在现有表串行队列内操作活条目，复用地址解析、数值编码、冻结和 Auto Assembler 实例。属性先在草稿验证，验证失败不改活对象；普通属性修改不替换 userdata。父子移动拒绝自引用、祖先循环与超出深度限制，删除父项同时处理子项的运行状态。

解析器向值/偏移表达式传入实际 memrec 对象；不属于当前表的临时预览仍使用已有基础描述对象。当前条目求值期间，删除、重设偏移或修改自身写入定义会明确失败，避免执行中的记录被移除。普通只读自值访问仍支持。不同条目的嵌套读取可以继续进入原生 Lua。

## 原生重入

此前表达式入口使用 lua_settop(0) 和单份 host 临时字段，只适合顶层调用。新增 MemoryRecord.Value 回调后，可能出现：表脚本 → 托管写条目 → 值表达式 → 托管读另一个指针 → 动态偏移表达式。现在每次调用保存独立栈顶及表达式参数，结束后恢复外层状态；输出缓冲保持在外层脚本。

指令计数在调用树内共享，嵌套表达式收紧当前执行预算，不能每次重入重置预算。取消与预算中止会从内层传播到外层 pcall/xpcall。嵌套深度限制为 32。数值/偏移缓存分别保留，动态偏移的自递归检测独立于值表达式，允许指针条目值表达式读取自身当前值。

## 已有运行证据的 API

| 类别 | 当前实现 |
|---|---|
| 地址表 | getAddressList、Count/getCount、默认数字/描述索引、MemoryRecord 数组、按索引/描述/ID 查找、createMemoryRecord，以及对应 legacy 全局入口 |
| 条目基础 | ID、Description、Address、CurrentAddress、Type、Value、NumericalValue、Script、Active、Count、Parent |
| 类型字段 | ShowAsHex、ShowAsSigned、IsGroupHeader/IsAddressGroupHeader 的当前映射、String.Size/Unicode/Codepage、Binary.Startbit/Size、Aob.Size、Color |
| 指针 | OffsetCount、Offset/OffsetText 数组、getOffset/setOffset、getAddress/setAddress、旧全局地址返回结构、reinterpret |
| 层级 | Child 数组、默认子索引、getChild、appendToEntry、Parent 赋值、delete/destroy |
| 冻结 | Active、AllowIncrease/AllowDecrease、legacy freeze/unfreeze；动态表达式继续由表工作线程计算 |
| 回调 | OnActivate/OnDeactivate 函数或函数名；onMemRecPreExecute/onMemRecPostExecute；属性可取消注册 |
| 编辑标记 | beginEdit/endEdit；标记进入快照，阻止 UI 覆盖脚本正在编辑的条目 |

一般数字/字符串/字节数组/位域通过既有 MemoryRecordValueCodec 读写。NumericalValue 支持精确 64 位整数和 IEEE 浮点；不能把全部自定义类型、非有限数和十六进制的 CE 历史异常分支都视为已兼容。

激活回调既可从表脚本触发，也可由 UI/表运行时激活触发。拒绝停用时普通开关保持原状态；删除、替换或清理需要成功停用，如果被拒绝会保留条目并报告原因，避免孤立活动脚本。成功删除/替换会清理对应回调注册。不同执行种类之间切换前执行原脚本停用，普通活动数值条目修改类型保留原冻结文本，不重新捕获瞬时目标值。

## 界面

脚本创建/移动/删除条目后，界面继续使用现有地址表快照。描述、颜色、类型、值、激活状态和编辑标记都触发属性更新。Color 的自定义 RGB 显示在描述上，默认与系统颜色仍跟随主题。

沿用此前简化后的手动地址窗口；此次没有增加普通添加地址所需的步骤。表脚本功能仍由“表脚本…”入口使用。

## 验证

`MemoryRecordLuaVerification.cs` 覆盖真实 x64/x86 目标：创建/索引/重命名、64 位数值、三层 Lua 重入、指针自值读取、legacy 地址结构、类型字段、原子失败、层级循环、ID 冲突、父子删除、beginEdit 所有权、真实冻结/类型切换保持规则、激活回调顺序及否决、外层预算恢复、长文本和 CT 持久化。

`AddressTableUiVerification.cs` 新增真实 WPF 场景：脚本创建分组与子项、设 COLORREF、写表达式、界面激活调用 Lua、显示改名/编辑状态、删除父子行。图为 `artifacts/ce-lua-records/ui/lua-record-hierarchy.png`。

2026-11-28 验证：VS2026 / x64 / Release 构建 0 警告、0 错误；x64/x86 全量回归 1475 项通过，本批 MemoryRecord Lua 各 39 项，两个目标均输出 ALL CHECKS PASSED；真实 WPF 对两种目标各 46 项通过，两份绑定错误日志均为 0 字节。476 个源文件通过 UTF-8 No BOM 检查，git diff --check 通过；主程序和原生 DLL 的 PE Machine 均为 AMD64。

```powershell
.\verification\Run-Smoke.ps1 -IncludeX86 -ArtifactsDirectory artifacts/ce-lua-records
dotnet artifacts/ce-lua-records/DebuggerSmoke.dll verification/NativeFixture/fixture-x64.exe --record-lua
dotnet artifacts/ce-lua-records/DebuggerSmoke.dll verification/NativeFixture/fixture-x64.exe --table-ui artifacts/ce-lua-records/ui
dotnet artifacts/ce-lua-records/DebuggerSmoke.dll verification/NativeFixture/fixture-x86.exe --table-ui artifacts/ce-lua-records/ui-x86
```

## 明确剩余项

SelectedRecord/稀疏 getSelectedRecords 与 UI 多选已有后续实现和运行证据，见 [选择集记录](CE-ADDRESS-SELECTION.zh-CN.md)。MemoryRecordHotkey userdata 与全部热键 API、其余对象事件、DropDown 字符串列表对象、完整 Options 集合、行折叠/可见性、独立地址组标志的全部切换、异步 Auto Assembler 激活、disableWithoutExecute、完整自定义类型以及主控制台共享环境仍未完成。

2026-11-28 后续更新：独立 UI/热键/表达式回调 print、OnDestroy、普通编辑的 userdata 身份保留与失败关闭重试均已补齐，见 [事件生命周期记录](CE-LUA-EVENT-LIFECYCLE.zh-CN.md)。原生表输出进入可重开的有界日志；主 Lua 控制台整合仍未完成。

表关闭时拒绝停用的回调会阻止清理并报告错误，同时保留冻结与界面刷新能力，可修正回调后重试。嵌套多线程目标退出、所有回调失败后的状态组合、跨表原版 CE GUI 互操作与长时间压力仍需继续验收。
