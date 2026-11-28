# 地址表多选、Lua 选择状态与批量操作

日期：2026-11-28。VS2026 / x64 / Release。此批推进 CE-12/CE-15/CE-21，完整地址表交互仍在进行中。

## 对照语义

根据用户提供的 `<CE_SOURCE_ROOT>` 中 `LuaAddresslist.pas`、`LuaMemoryRecord.pas`、`addresslist.pas`、`MainUnit.pas / Freezealladdresses2Click`：

- SelectedRecord 表示聚焦条目；设置它会替换整个选择集，设为 nil 清空选择。
- getSelectedRecords() 在没有选择时返回 nil；有选择时，Lua 键为条目在整张表中的绝对位置加 1，未选中的行形成空洞，不能重编号为连续数组。
- MemoryRecord.Selected/isSelected 为只读查询。
- Ctrl 切换选择，Shift 选择可见区间；右键已经选中的行保留原选择；Select All 包含折叠子项。
- 点击复选框只切换该行；菜单激活/停用以聚焦项当前状态决定整个选择集的目标状态。
- 批量改值按表顺序逐条执行同一输入，每个条目用自身当前值求值；部分失败不能抹掉其他成功结果。
- 同时选择父项与子项时，批量删除只销毁一次父子树；批量改值仍保留 CE 每个选中项分别执行的语义，递归父项可能使显式选中的子项再次改值。

## 实现

`AddressTableRuntime.Selection.cs` 持有选择集合、聚焦项、选择版本与 UI 请求确认号。新增快照字段，原有 AddressTableSnapshot 构造签名保持不变。UI 输入立即更新本地选择，队列按请求号提交；过期或重复请求不改变新状态。只读刷新只有确认了当前请求才能回写选择，避免高频值刷新吞掉用户输入。

选择快照按文档树顺序返回。条目定义编辑转移选择到新定义；Lua SelectedRecord 会要求展开聚焦项祖先；普通多选和 Ctrl+A 不展开折叠组。折叠产生的控件行移除不会被当成新的用户选择，隐藏条目继续保持其实际选择状态。删除后移除失效引用，并按原位置选择一个剩余条目。

Lua 接入 SelectedRecord、getSelectedRecord/setSelectedRecord、getSelectedRecords、SelCount，以及 legacy 全局函数和 MemoryRecord.Selected/isSelected。选择集一次生成包含绝对索引和 userdata ID 的二进制快照，通过既有有界传输机制交给原生 Lua，避免为每个索引重复遍历整表。

UI 使用 WPF Extended 选择，右键路径抑制默认单选行为，维护独立聚焦项。窗口上下文变化和程序刷新期间的 SelectionChanged 不回写运行时。输入 Ctrl/Shift 由控件处理；Ctrl+A、Enter、Space、Delete、Ctrl+C 和 Ctrl+Z 分别连接全选、改值、激活/停用、删除、复制地址、恢复每项上一次值。

批量 API 在同一个表执行队列内固定目标列表，回调改变选择集不会悄悄改变本次操作对象。成功数和逐项问题以 AddressTableBatchResult 返回，UI 显示具体条目及原因。批量写值/激活/恢复直接复用实际条目的解析、数值编码、冻结与回调逻辑，不为每一项重新刷新整表。

删除按树序选取待删除根，去除重复子树；Lua 编辑标记、停用否决和销毁后的回调错误继续保留既有语义。错误后仍继续处理独立的其他选中项。恢复上一次值使用每个条目自己的历史，不把第一项历史复制到整组。

## 界面行为

- 多选后工具栏显示“已选择 N 项”。
- 右键菜单明确标注“修改所选项的值”“激活/停用所选项”“删除所选项”。
- 多选改值复用一个简洁值输入框，以聚焦条目的下拉列表和初值呈现；提交目标在打开窗口时固定。
- 复选框继续只操作当前行，保持 CE 行为。
- “恢复上一次的值”菜单依据整个选择集是否有历史启用。
- 原简化手动地址窗口与普通添加流程未增加步骤。

## 验证

`SelectionVerification.cs`：空选择 nil、稀疏 Lua 键、焦点、legacy/property 接口、只读 Selected、过期/重复请求、编辑身份转移、真实批量表达式、部分失败、递归父子组合、每项 undo、回调否决、实际冻结、Lua 编辑所有权、操作中改变选择、父子删除去重、销毁错误与删除后焦点。

`SelectionUiVerification.cs`：实际 WPF 多选、Lua 双向同步、值刷新保留选择、右键已选行、菜单与单行复选框区别、折叠与隐藏选择、Ctrl+A 对应操作、脚本选择展开祖先、批量改值/undo/删除、快速选择请求。

```powershell
.\verification\Run-Smoke.ps1 -IncludeX86 -ArtifactsDirectory artifacts/ce-selection
dotnet artifacts/ce-selection/DebuggerSmoke.dll verification/NativeFixture/fixture-x64.exe --selection
dotnet artifacts/ce-selection/DebuggerSmoke.dll verification/NativeFixture/fixture-x64.exe --table-ui artifacts/ce-selection/ui
dotnet artifacts/ce-selection/DebuggerSmoke.dll verification/NativeFixture/fixture-x86.exe --table-ui artifacts/ce-selection/ui-x86
```

2026-11-28 结果：构建 0 警告、0 错误；x64/x86 全量回归 1607 项通过（本批后端各 27 项），两个目标均输出 ALL CHECKS PASSED；WPF 各 61 项通过，绑定错误为 0。主程序与原生 DLL 均为 AMD64。日志 `verification/ce-selection-*.log`，实际界面图 `artifacts/ce-selection/ui/address-multiselect.png`。

## 剩余边界

物理键盘 Ctrl/Shift、焦点切换与系统辅助功能的完整交互矩阵尚未自动验收；本批使用真实 WPF 选择集合/事件/命令和控件渲染。后续条目复制/剪切/粘贴、选择性粘贴与层级移动见 [条目传输记录](CE-ENTRY-TRANSFER.zh-CN.md)。跨表选择/拖放、多选完整属性编辑、文档撤销/重做、主控制台共享仍待齐。

快捷键后续对齐：Ctrl+C 已改为 CE 的“复制条目”，复制地址保留独立菜单；Ctrl+X/V 与 Ctrl+Shift+V 分别进入剪切、普通粘贴和选择性粘贴。

批量操作不是跨进程内存事务。已成功的独立写入不会因其他项失败自动撤销，回调副作用也不会假称回滚。批量取消发生前已执行的项仍保留，后续需继续完善取消时的逐项进度呈现。
