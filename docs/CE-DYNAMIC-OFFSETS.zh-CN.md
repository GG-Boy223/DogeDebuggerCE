# 动态指针偏移与原生表达式组件

2026-11-27。状态：本批语义有运行证据，完整 CE 功能仍在进行中。

## 对照行为

依据固定 CE commit 的 `MemoryRecordUnit.pas`：`TMemrecOffset.getOffset`、`setOffsetText`、`ReinterpretAddress`、`GetRealAddress`，以及 `LuaHandler.pas` 的读取 API。

- CT 偏移按叶到根保存，求值按根到叶。每一级先解引用，再将该级基址作为 Lua `address` 参数。
- 字面偏移按 CE 十六进制规则解析，也支持 `#` 十进制和 `$`/`0x` 前缀；最终保留 signed Int32 位模式。
- 符号表达式先走地址算术。Lua 路径缓存编译结果，每次在该表的目标上下文中求值。
- Interval 使用注入的 TimeProvider 单调时间。第一次使用立即求值；成功或失败结果在间隔内保持，失败不能成为零偏移。
- UpdateOnFullRefresh 保留成功结果直到显式重新解释。完整刷新强制重新求值此类偏移及所有失败偏移；不提前更新有效的 interval-only 项。
- 修改定义、移除条目、替换文档、切换目标时处理各自的缓存所有权；目标代次切换会释放原生 Lua 状态。

## 原生组件

`DogeDebugger.Native/lua_expression.c` 提供固定 C ABI。C# 使用生成式 LibraryImport、SafeHandle 和 UnmanagedCallersOnly 反向调用。Lua 错误通过 native protected call 转为结果，longjmp 不跨越托管调用帧；反向调用也不向 C 传播托管异常。

Lua 5.4.8 源码固定在仓库中，官方包 SHA-256 为 `4f18ddae154e793e46eeab727c59ef1c0c0c2b744e7b94219710d76f530629ae`。来源、MIT 许可和唯一 vendor 补丁见 `DogeDebugger.Native/vendor/LUA-SOURCE.md`。原生 DLL 为宿主 x64 组件，读取 x86 目标时采用目标指针宽度。

当前表达式环境：Lua 基础运算/函数、math、`readByte`、`readSmallInteger`、`readInteger`、`readQword`、`readPointer`、`readFloat`、`readDouble`、`getAddress`，以及 memrec 的 ID/Description/Address/OffsetCount。字符串地址经同一符号解析器解析。未开放的 API 返回真实 Lua 错误，不伪造成功。

资源边界：每次 20000 VM 指令预算、单状态 16 MiB 分配上限、表达式 65536 字符、指针链 128 级。表达式适配器暂不暴露受保护调用、动态加载和文件 API。完整脚本宿主与原生扩展属于 CE-15 的后续工作。

清理回归发现上游 Lua 会在 `__gc` 中关闭 hooks，使终结器的无限循环绕过预算。vendor 补丁仅在 `LUA_EMBEDDED_FINALIZER_HOOK` 构建下保留宿主 count hook，并在 close 前启用预算。错误仍由 Lua 终结器保护调用处理。修复后无限循环终结器的释放测试在 x64/x86 两套目标流程中均通过。

## 界面与验证

条目编辑器新增指针链页，可逐级编辑表达式、间隔、仅完整刷新，并增删/重排。修改已知字段时保留容器和单项未知字段及节点顺序；原样保存的 XML 深度比较通过。地址表工具栏提供完整刷新。

- `DynamicOffsetVerification.cs`：字面/负数、符号算术、多级基址、精确 64 位 Lua、整数/浮点读取、间隔边界、组合策略、失败重试、无限循环、终结器清理和冻结跟随地址。
- `AddressTableUiVerification.cs`：导入、编辑、非法间隔、未知 XML 属性、普通刷新保持缓存、完整刷新更新实际地址和数值。
- 当前全回归 `ce-offsets-smoke.log` 为 684 PASS，x64/x86 各一个 ALL CHECKS PASSED。界面日志为 9 组通过，绑定错误日志为空。

## 未完成范围

此组件未替换 MoonSharp 控制台；尚无表级 Lua 全局函数共享、完整 MemoryRecord userdata、全部 CE API/符号语言、Lua 5.3 原生扩展 ABI 和异步脚本整合。非整数偏移结果、负 Interval、地址溢出采用明确失败策略，尚未与原版所有极端分支逐个差分。当前证据来自固定源码及自建目标，未进行原生 CE GUI 互操作验证。
