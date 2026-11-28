# 表 Lua、TableFile 与流对象

日期：2026-11-27。目标为 VS2026 / x64 / Release，调试目标覆盖 x64 与 WOW64/x86。此批继续 CE-13/CE-15，不表示完整 CE Lua API 或全部运行时兼容完成。

## 本地 CE 源码对照

依据用户指定的 `<CE_SOURCE_ROOT>`：`LuaTableFile.pas`、`luafile.pas`、`LuaStream.pas`、`LuaHandler.pas / Lua_ToString`。

- 文件名区分大小写，创建重名文件报错，查找不存在文件返回 nil。
- findTableFile 每次查找将共享流位置重置为零；getData / Stream 返回文件持有的同一流，不重置位置。
- name 与 doNotSave 是运行时属性；doNotSave 使附件不进入 CT 保存结果，但附件在当前文档中仍可读写、导出和用于声音。
- 流的所有者是 TableFile，不能独立 destroy。删除文件或用新内容替换文件后，旧 userdata 必须失效，不能由于名字重用而指向新对象。
- Byte/Word/Dword/Qword、Float/Double 为小端固定宽度值；Lua 整数保持 64 位精度。
- writeString 可附加 NUL；writeAnsiString 使用 UInt32 长度前缀。CE Lua_ToString / lua_pushstring 的 NUL 截断语义被保留；二进制内容用字节表 read/write。
- copyFrom 的 count=0 从源开头复制全部内容，非零从源当前 Position 复制；Size 增长补零，缩小后 Position 收缩。

CE 某些 stream_read / float 读取分支没有验证短读后缓冲区初始化。本项目不返回未初始化内存：字节表 read 返回实际读到的字节，固定宽度与指定长度字符串读取在不足时明确失败。该行为差异记录为定义后的错误语义，不把 CE 的未定义内存内容作为兼容目标。

## 实现

新增 `lua_host.h` 与 `lua_table_files.c`：使用原生 Lua 5.4.8 的 full userdata、受保护元表和固定整数句柄。C 端调用托管文件操作后再触发 Lua 错误，不允许 Lua longjmp 跨越托管回调栈。

`LuaTableFileBridge.cs` 为每个 Lua 环境维护对象身份；字节缓冲只在当前 ABI 调用期间有效。文件内容及共享 Position 由 CT 文档持有，Lua GC 不删除文档资源。托管回调通过弱引用获取解析器，避免 SafeHandle 的回调 GCHandle 反向保活整个拥有者。

`CheatTableDocument.RuntimeFiles.cs` 为脚本维护可变文件内容，原有 `Files`、`FindFile`、`ReadBytes` 继续返回独立快照。流变更按需压缩回原 XML 节点，保留未知属性。排队音频快照不会被后续 Lua 写入改变。

文档 Clone 保留临时附件，Serialize 排除 doNotSave。附件窗口、声音试听和脚本编辑读取文档副本，不再通过 Serialize/Parse 绕一圈导致临时附件消失。保存未修改的附件保留其 userdata 身份和流位置；变更、删除的附件使旧句柄失效。从当前表打开的编辑副本携带文档身份和文件版本，后台脚本修改附件后旧副本保存明确报冲突，防止丢失新内容。

每个文件最大 64 MiB；当前表已解码流合计最大 256 MiB；大小变更与写入在操作前验证。删除释放流存储。Lua VM 延用 16 MiB 分配限制，单次表脚本最多 1,000,000 VM 指令，值/偏移表达式仍为 20,000 指令。输出限制为 64 KiB，字符串输入最多 1 MiB 字符。pcall/xpcall 保留普通成功值与错误处理，但无法吞掉取消/指令预算中止；无限 GC 终结器仍受既有 vendor hook 修复约束。

表脚本、值表达式与动态偏移共用同一表/目标代次的 Lua 状态。不同表隔离；更换文档或目标重建环境。函数可以通过表脚本定义后直接供 `[function(value)]` 或指针偏移使用。导入 CT 只保留源码，用户点击执行才运行；执行失败已发生的普通文件副作用不会自动回滚，这与事务式 Auto Assembler 是不同的执行模型。

## 已接通的入口

- 全局：createTableFile、findTableFile、tablefile_delete、tablefile_getData、tablefile_saveToFile。
- TableFile：Name/name、Stream/stream、doNotSave、getData、delete/destroy、saveToFile。
- Stream：Size、Position、read/write 字节表；六类整数/浮点读取和写入；readString/writeString、readAnsiString/writeAnsiString；copyFrom、clear、loadFromFile/saveToFile 及 NoError 版本；protected destroy 错误。
- Lua 标准库：base/math/string/table/utf8、受控 pcall/xpcall 与 print。通过原生整数运行时执行，print 跨 ABI 保留 NUL 字节。
- 地址表“表脚本…”窗口：源码编辑、F5 执行、停止、输出、Ctrl+S 保存源码到当前 CT。窗口关闭会等待正在执行的脚本取消。
- 附件窗口显示“随 CT 保存”或“仅本次使用”，临时文件仍可导出。

磁盘导出先写同目录临时文件再替换，错误不破坏已有目标文件。Unicode 路径与字节保真有运行验证。读写只能在回调边界观察取消；单次同步磁盘调用本身不支持中途取消。

## 验证

`TableLuaVerification.cs` 使用真实 native Lua 和自建目标，覆盖对象身份、共享位置、dot/colon/legacy 调用、64 位数值、大小/短读/NUL、复制、保护销毁、删除重建、doNotSave/克隆/保存、未知元数据保留所依赖的旧回归、磁盘读写失败、表函数调用真实目标改值和指针解析、不同表隔离、脚本错误/预算/运行中取消、附件版本冲突与总容量限制。

`AddressTableUiVerification.cs` 操作实际脚本编辑器，保存/执行源码、创建临时附件、进入附件窗口并保存、使用表函数修改真实内存，同时继续运行上一批手动地址与寄存器 UI 回归。

```powershell
.\verification\Run-Smoke.ps1 -IncludeX86 -ArtifactsDirectory artifacts/ce-table-lua
dotnet artifacts/ce-table-lua/DebuggerSmoke.dll verification/NativeFixture/fixture-x64.exe --table-lua
dotnet artifacts/ce-table-lua/DebuggerSmoke.dll verification/NativeFixture/fixture-x64.exe --table-ui artifacts/ce-table-lua/ui
dotnet artifacts/ce-table-lua/DebuggerSmoke.dll verification/NativeFixture/fixture-x86.exe --table-ui artifacts/ce-table-lua/ui-x86
```

日志为 `verification/ce-table-lua-build.log`、`ce-table-lua-smoke.log`、`ce-table-lua-ui.log`、`ce-table-lua-ui-x86.log`。界面图为 `table-lua-editor.png`、`table-files-temporary.png`。

本批结果：VS2026 / x64 / Release 构建 0 警告、0 错误；x64/x86 全量回归 1397 项通过（本批表 Lua 各 43 项），两个目标均输出 ALL CHECKS PASSED；WPF 各 45 项通过，两份绑定错误日志均为 0 字节。471 个源文件通过严格 UTF-8 No BOM 检查，git diff --check 通过。

## 尚未完成

2026-11-28 更新：常用 AddressList/MemoryRecord userdata、指针与类型字段、真实读写冻结、层级和激活回调已有实现及运行证据，见 [MemoryRecord Lua 记录](CE-MEMORY-RECORD-LUA.zh-CN.md)。以下为本批 TableFile 完成时的历史缺口，完整对象覆盖仍未完成。

完整 CE Lua API、MemoryRecord/AddressList userdata、自动执行策略、跨表全局环境与合并、内部资源、独立 MemoryStream/StringStream 工厂、Memory 原始指针属性、完整 CE Lua 调试器与事件、原生扩展/package/io/os/coroutine 兼容仍待重构。主 Lua 控制台仍为 MoonSharp；本批只将表脚本接入与值/偏移相同的原生环境。不能将本批 TableFile 路径通过视作整个 Lua 模块完成。
