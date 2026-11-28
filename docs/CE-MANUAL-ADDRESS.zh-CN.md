# 手动添加地址：按 CE 的常用操作流程重构

2026-11-27。用户指出原入口比 CE 更复杂：普通添加地址直接进入含父子行为、下拉、热键、脚本和指针链的完整编辑器；添加指针需要切换页签，数字类型也显示无关长度字段。此次调整以简化真实操作为验收条件。

## CE 源码依据

使用用户提供的 `<CE_SOURCE_ROOT>`：

- `MainUnit.pas / btnAddAddressManuallyClick`：记住最后使用的地址和类型。
- `addresslist.pas / addAddressManually`：默认描述、取消不保留新增条目、确认后加入地址表。
- `formAddressChangeUnit.lfm`：地址及其当前值、描述、类型、按类型显示的附加字段、指针复选框、确定/取消。
- `formAddressChangeUnit.pas / cbPointerClick`：指针模式将顶部地址设为解析结果，展开基址与偏移。
- `TPointerInfo.AddOffsetClick / RemoveOffsetClick`：默认在上方增删偏移，Ctrl 改为下方；最后一个偏移移除后恢复普通地址。
- `TOffsetInfo`：显示每级解析结果、偏移增减以及 Shift/Ctrl 步长选择。

## 当前入口

`MemorySearchView` 的“手动添加地址”、普通地址条目的编辑、添加子条目都进入 `ManualAddressDialog`。分组和脚本仍使用相应完整编辑器。

普通四字节条目默认只显示地址、当前值、描述、类型、十六进制/有符号和“指针”。打开窗口时地址获得焦点并全选；描述默认“无描述”；Enter 确认、Esc 取消。用户只输入地址即可确认。长度、字符串编码和位域设置仅在对应类型下出现。

勾选“指针”后在同一个窗口展开偏移与基址，无需换页。顶部地址显示最终地址，每个偏移显示本次真实解析步骤；从底部基址向上计算，最上方是最终偏移。偏移与 CT 的 leaf-to-root 顺序一致。增删按钮和偏移加减按钮直接可用，最多 128 级；偏移表达式可直接输入，高级参数通过“高级…”编辑。

高级编辑在独立草稿上工作。简化窗口保存时仍保留原条目的热键、下拉、父子选项、未知 XML 属性、动态偏移间隔/完整刷新设置和额外编码信息，不因隐藏选项而重置已有行为。

## 预览与生命周期

`AddressTableRuntime.PreviewAsync` 在现有地址表串行队列中使用目标代次绑定的句柄、符号解析器和数值解码器。新增的解析步骤接口复用原指针解析逻辑，原有 `TryResolve` 签名与结果语义不变。

预览不添加条目、不激活冻结、不写入目标内存。失败显示 `???` 与原因；模块尚未加载或地址暂不可读时仍可以保存表达式。空地址和非法类型长度在确认前明确报错。

窗口按 350 ms 定时刷新，同一时间最多一个请求。输入变化使旧结果失效；关闭取消排队请求并丢弃迟到结果。预览用的临时条目从偏移缓存中移除，避免每次输入积累缓存对象。目标切换后的读取结果不能以旧值显示。父相对地址只解析其祖先链，不刷新或重新写入其他活动条目。

## 验证

`verification/DebuggerSmoke/ManualAddressUiVerification.cs` 使用实际 WPF 控件和自建 x64/x86 目标验证：

- 默认四字节、按地址直接添加、当前值、紧凑布局、记住地址与选择新增行。
- 两级真实指针、逐级预览、CT 偏移顺序、保存后的地址和值一致、移除最后一级返回普通模式。
- 文本长度/Unicode/系统代码页、字节数组长度、跨字节位域。
- 高级字段/未知属性保留，取消和编辑不改原对象。
- 不可读地址、未加载模块、空地址、空指针、父相对地址。
- 输入变更和关闭期间的异步旧结果丢弃。

```powershell
.\verification\Run-Smoke.ps1 -IncludeX86 -ArtifactsDirectory artifacts/ce-manual-address
dotnet artifacts/ce-manual-address/DebuggerSmoke.dll verification/NativeFixture/fixture-x64.exe --table-ui artifacts/ce-manual-address/ui
dotnet artifacts/ce-manual-address/DebuggerSmoke.dll verification/NativeFixture/fixture-x86.exe --table-ui artifacts/ce-manual-address/ui-x86
```

实际渲染图：`artifacts/ce-manual-address/ui/manual-address.png`、`manual-pointer.png`。构建与回归日志为 `verification/ce-manual-address-build.log`、`ce-manual-address-smoke.log`、`ce-manual-address-ui.log`、`ce-manual-address-ui-x86.log`。

验证结果：Visual Studio 2026 / x64 / Release 构建 0 警告、0 错误；全量 x64/x86 回归 1311 项通过，各输出 `ALL CHECKS PASSED`；WPF 对 x64/x86 目标各 44 项检查通过（含原有工作流和手动地址细项），两份绑定错误日志均为 0 字节。主程序与原生 DLL 的 PE Machine 都为 AMD64。新增文件 UTF-8 No BOM 与 `git diff --check` 通过。

本批仍不表示完整 CE 地址窗口逐分支完成：自定义类型编辑、完整位选择交互、偏移右键菜单/按住连续增减、所有显示缩放/主题组合和 CE 原版 GUI 互操作仍需继续。Lua/TableFile 的原生整合前期源码分析已进行，尚未改动其运行实现，后续继续处理。
