# CE 本地源码基线

2026-11-27 起，以用户提供的 `<CE_SOURCE_ROOT>` 为对照来源。此目录是源码目录快照，没有 `.git` 元数据，不能为它编造 commit 或版本号。

`verification/Export-CeInventory.ps1` 现在同时支持 Git 工作副本与解压后的源码目录，生成 `docs/ce-source-inventory.json`。索引覆盖 `Cheat Engine/` 和 `lua/` 下的 Pascal、Lazarus 表单、Lua、C/C++、汇编、C# 与资源源文件，共 1410 个文件。逐文件保存原始字节 SHA-256；按 Ordinal 排序的相对路径、NUL、文件哈希和 LF 组成快照摘要输入。

当前快照 SHA-256：`14513f5077137f0db818120dce598815456011a5f9e5c3ef020ccd5899c508fb`。

原参考工作副本的 commit 为 `ec45d5f47f92a239ba0bf51ec5d04a7509c3fd37`。实测比较其原索引中的 693 个 Pascal 单元与表单：614 个原始字节完全一致，79 个仅 CRLF/LF 不同，0 个正文差异，0 个缺失。这说明此前这些单元的分析可以沿用；不代表其他目录已经逐行对照，也不能据此声称新目录就是这个 commit 的完整导出。

## 扩展寄存器本轮使用的源码

| 文件（相对 `Cheat Engine/`） | SHA-256 |
|---|---|
| contexthandler.pas | 3d2fe8ca3f170d4d219b07083f416320d8996e6b38be8f4c3a9d5a9f386bfa50 |
| WindowsDebugger.pas | e544d20de0164677f16283505c59ada1c2657152df64764f5b7f9d6efd623ba6 |
| debuggerinterface.pas | 5ee1d3da62a62bbb819520f23d873b356068184836bff8a91e47efc61616eed7 |
| frmFloatingPointPanelUnit.pas | 3ef1aea5dd7abcc50c4f206baf7df83e4f88c98d19fbce94607900301cc72b26 |
| frmFloatingPointPanelUnit.lfm | 3b8bc079643769ce708f2047619aaae94e386eb965feaee0990d86f0463a372c |

`contexthandler.pas` 的 Windows 定义区分 x86 的 8 个与 x64 的 16 个 XMM 寄存器，并使用 FP 别名。该源码的 YMM 名称查找仍指向 XMM 低位。本项目的 YMM/ZMM 支持读取完整 XSTATE，不能用名称别名代替实际高位数据。

`frmFloatingPointPanelUnit.pas` 的编辑分支提供 Byte/Word/Dword/Qword 十六进制与 Single/Double/Extended 显示。当前重构覆盖对应分组编辑；x87 十进制转换直接保留 80 位精度。

## 索引边界

- 索引表示有可追踪的源文件，不表示功能已实现或源码已经审查。文件默认仍为 `unreviewed`。
- 完全相同的文件保留已有审查状态；内容变更后恢复为 `unreviewed`，已有有效审查记录保留为历史。
- 6 个 Lua 资源脚本无法严格按 UTF-8 解码，已标记为 `requires-review`，保留其字节哈希，不基于乱码提取声明。它们是两份 Lua 源目录中的 `lua.rc`、`lua_dll.rc`、`wlua.rc`。
- 函数声明定位只是词法辅助，不能代替调用链、条件编译与实际运行分析。
- 网络/GDB/ceserver、Unreal 暂缓；驱动/DBK/DBVM/VT-x/EPT 继续排除。索引中存在相关文件不改变实施范围。

`<CE_SOURCE_ROOT>` 表示本机 CE 源码根目录；所有文件引用相对该目录。可使用 `-ReferenceRoot` 显式传入目录，或在本地设置 `CE_SOURCE_ROOT` 环境变量后执行：

```powershell
.\verification\Export-CeInventory.ps1 -ReferenceRoot $env:CE_SOURCE_ROOT
```
