# CE-05 扩展寄存器实现与验证

状态：本批路径有运行证据，CE-05 的完整控制字段、脚本集成与平台矩阵仍在进行中。源码来源见 [本地源码基线](CE-SOURCE-BASELINE.zh-CN.md)。构建配置固定为 Visual Studio 2026 / x64 / Release。

## 上下文与所有权

- `DogeDebugger.Native/register_context.cpp` 使用 Windows SDK 的 CONTEXT、WOW64_CONTEXT 与 XMM_SAVE_AREA32，避免在 C# 中复制易错的可变长上下文布局。原生桥编译为 C++20，包含在现有宿主 DLL `DogeLua.dll`。
- 动态查询启用的 XSTATE，按 InitializeContext 所需空间分配，使用 LocateXStateFeature 定位 AVX 与 AVX-512 组件。未保存的初始扩展组件按架构初始零值显示，未启用的寄存器不伪造可编辑行。
- 固定 C ABI 每行 88 字节，最多 128 行；托管侧通过 LibraryImport 调用并立即复制为不可变字节快照。DLL 搜索限定于程序集目录。
- 所有读取和写入经过现有调试事件线程的暂停命令队列。写入只请求浮点/扩展上下文，不把整数、IP、SP 或调试寄存器混入写回。
- 每次可见暂停生成递增 PauseId。编辑行保留其 ThreadId 与 PauseId，事件线程在实际写入前核对两者。目标继续后，即使再次暂停在相同线程，旧窗口中的数据也不能写入新的上下文。

## WOW64

本机直接请求 WOW64 XSTATE 返回 Win32 50（ERROR_NOT_SUPPORTED）。实现先获取 WOW64 legacy 浮点/SSE 状态，再独立请求 AMD64 **仅 XSTATE** 上下文来访问共享的扩展高位。实际 x86 VMOVUPS 加载、读回、修改与存储证明本机路径生效。

两个上下文分别拥有其数据。只在扩展位实际修改时调用原生 SetThreadContext；若其成功而后续 Wow64SetThreadContext 失败，则从原缓冲区恢复扩展状态。回滚再次失败返回 ERROR_PARTIAL_COPY。该失败恢复分支经过代码检查，尚未通过系统调用故障注入验收；不能把正常读写通过等同于全部回滚分支已运行。

本机启用扩展特性掩码为 `0xE4`。x64 暴露 XMM/YMM/ZMM 0–31 与 K0–K7；WOW64 暴露 0–7 与 K0–K7。其他 CPU/Windows 组合依实际启用特性决定可用项；基础上下文成功、扩展上下文失败时保留 legacy 数据并显示告警。

## 寄存器语义

| 范围 | 实现和实测 |
|---|---|
| ST0–ST7 / FP0 别名 | 十字节原始值；实际 FLD 加载 1.5，修改为 3.5，FSTP 写回目标内存为 3.5 |
| FCW / FSW / FTW / MXCSR | 基础控制状态可读写；FCW/MXCSR rounding 位往返验证；MXCSR 保留位拒绝 |
| FTW | FXSAVE 一位 occupancy 与 FSW.TOP、80 位 payload 联合重建完整两位标签；5 次 FLD 验证非零 TOP 下的空、零、普通值与特殊值 |
| FTW 写入 | 可以清空/恢复 occupancy；非空标签必须与实际对应 ST payload 一致，否则明确失败，不能静默丢弃 valid/zero/special 差异 |
| XMM / YMM | MOVUPS 与 VMOVUPS 实际加载和存储；修改 XMM1 保留 YMM1 的高 128 位 |
| ZMM / K | 本机可用上下文的读写与恢复；修改 XMM16 保留 ZMM16 其余 384 位。尚未执行覆盖全部 AVX-512 指令的目标样本 |
| 错误与生命周期 | 非法宽度、嵌入 NUL 名称、错误线程、旧 PauseId、进程终止后访问均拒绝；普通寄存器保持原值 |

## 数值转换和界面

`X87Float80.cs` 用 BigInteger 有理数进行十进制到 binary80 的最近偶数舍入，输出 21 位有效十进制数字。验证范围包括超过 Double 精度的整数、最小 subnormal、最大 finite、正负零、Infinity、NaN，以及有限值溢出。原始十六进制保留 NaN payload 和非规范编码；没有改值的显示格式切换直接复用原字节。分元素编辑只解析修改过的分量，其他分量的 NaN payload/signaling 位保持不变。

编辑器提供整寄存器原始十六进制、Byte/Word/Dword/Qword 十六进制分组、Float32/Float64、Int32/UInt32/Int64/UInt64，以及 x87 Float80。整体原始值高位在左，分组按低位元素在前，每个分组内部仍高位数字在左；宽度、元素数量与溢出均检查。

主寄存器面板包含“通用寄存器”和“浮点 / SIMD”页签；支持分组、双击/Enter 编辑、右键复制和变化高亮。运行期间清除可编辑行，保留同线程的上一次暂停比较基线；换目标或分离清除基线。长寄存器值在侧栏中换行，行高随内容变化。

## 可复现验证

```powershell
.\verification\Run-Smoke.ps1 -IncludeX86 -ArtifactsDirectory artifacts/ce-registers
dotnet artifacts/ce-registers/DebuggerSmoke.dll verification/NativeFixture/fixture-x64.exe --registers
dotnet artifacts/ce-registers/DebuggerSmoke.dll verification/NativeFixture/fixture-x86.exe --registers
dotnet artifacts/ce-registers/DebuggerSmoke.dll verification/NativeFixture/fixture-x64.exe --table-ui artifacts/ce-registers/ui
```

寄存器专项在独立的自建目标中安装加载/存储指令、设置断点、读取上下文并核对实际目标内存。WPF 验证使用真实 MainViewModel 与暂停事件，包含编辑器 NaN payload 保真、窄侧栏、主页签和退出清理；不以 mock 值截图代替后端验收。

日志位于 `verification/ce-registers-build.log`、`ce-registers-smoke.log`、`ce-registers-ui.log`。界面图位于 `artifacts/ce-registers/ui/extended-registers.png`、`extended-register-editor.png` 与 `register-sidebar.png`。

2026-11-27 验证结果：寄存器专项 x64 75 项、x86 70 项；包含此前功能的全量 x64/x86 回归 1311 项，各输出一次 `ALL CHECKS PASSED`；真实 WPF 工作流 15 组，绑定错误日志为空。VS2026 Release/x64 构建 0 警告、0 错误。

## 后续缺口

完整 FPU/SIMD 控制位说明和位编辑、MMX 别名、FPU 指令/数据指针与 opcode、所有保留字段行为、完整 Lua/API/追踪上下文接入、所有 AVX-512 执行样本、无 AVX CPU、跨 Windows 版本、硬件状态恢复故障注入、多主题与高 DPI 均需继续验收。当前实现不包含 AMX tile、PKRU 或内核上下文编辑。这些边界不能通过菜单存在或构建成功宣称完成。
