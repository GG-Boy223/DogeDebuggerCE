# CE Lua 自定义类型与地址表重构

日期：2026-11-28。本检查点实现原生 Lua 自定义类型注册、转换对象、地址表读写冻结与界面入口；自定义扫描和其他转换后端继续属于完整目标。

后续进展：单个 Lua 自定义类型扫描已在 [自定义扫描检查点](CE-CUSTOM-SCAN.zh-CN.md) 接入并验证；本文保留本批次的历史范围与证据，AllTypes/分组集成等仍未完成。

## 源码依据

基线为用户提供的 `<CE_SOURCE_ROOT>`。本轮检查下面的相关分支，不把整文件哈希当作全文件审查完成证据。

| 文件（相对 `Cheat Engine/`） | 对照内容 | SHA-256 |
|---|---|---|
| `CustomTypeHandler.pas` | TCustomType、按名字查找、Lua Int32/Single/String 正反转换、918 起 registerCustomTypeLua | `7c8a7656cd1e08a4c67ff29203be9d59c5261c0e7eed8f528a6b56714839921b` |
| `LuaCustomType.pas` | getCustomType、byteTableToValue、valueToByteTable、对象元数据 | `4c0f22d06b0d897d41b75c12b5fc8e9ca56c6eff3112220b03a557c8f29fd53c` |
| `MemoryRecordUnit.pas` | CustomType 字段加载/保存、实际地址传给转换器、显示、写入与冻结 | `21ca5ba1c59b0fa7400c5b76dc9f39da77629f45ab58fb0ad9c458240626535a` |
| `LuaMemoryRecord.pas` | vtCustom 的 Value/NumericalValue 与 Float 分支 | `6a865b71961ecc2b33b35e374f5659cc2b6a9b8a12e5533d55b41caf574f4aac` |

此前项目没有自定义类型注册器。分组解析器遇到 C(...) 明确拒绝，Lua MemoryRecord 的 vtCustom 也拒绝；CT 原始未知字段可以保留，但不能运行转换。因此不能把字段保留视为自定义类型功能完成。

## 已实现接口

```lua
local ct = registerCustomTypeLua('Big Endian 16', 2,
  function(b1, b2, address)
    return (b1 << 8) | b2
  end,
  function(value, address)
    return (value >> 8) & 255, value & 255
  end)

assert(ct.byteTableToValue({0x12, 0x34}, 0) == 4660)
local bytes = getCustomType('big endian 16'):valueToByteTable(258, 0)
assert(bytes[1] == 1 and bytes[2] == 2)
```

- `registerCustomTypeLua(name, byteCount, bytesToValue, valueToBytes[, isFloat])`：回调可为函数或已有全局函数名。第四参数之后不传 isFloat 时，明确使用整数类型。
- 正向转换参数是每个字节作为一个整数参数，最后传入目标地址；反向转换参数为逻辑值和目标地址。反向转换支持一个字节表或多个返回值。
- 整数逻辑值按 CE 的 Int32 归一化；普通地址表无符号显示解释为 UInt32，有符号显示解释为 Int32。浮点逻辑值为 Single，十六进制显示使用转换后 Single 的位模式。
- `getCustomType(name)`：大小写不敏感，Unicode 名称通过 Windows invariant uppercase 归一化，未找到返回 nil。
- 对象支持 `byteTableToValue`、`valueToByteTable`，允许点号绑定调用和冒号调用；支持 `name`、`byteSize`、`scriptUsesFloat`、`scriptUsesString`、`CustomTypeType`、`preferedAlignment`/`preferredAlignment`。byteSize 与来源类型只读。
- `scriptUsesString=true` 选择字符串转换，保留 UTF-8 内容；字符串写入不把空格、括号或加减号误当作数值表达式。
- `destroy()` / `remove()` 解除注册，后续使用旧对象明确失败。同名重注册生成新身份并使旧对象失效。
- Lua 地址表支持 `record.Type=vtCustom` 与 `record.CustomTypeName='...'`，以及 Value、NumericalValue、正常/允许增大/允许减小冻结。自定义字符串不支持数值有序冻结。

反向转换必须返回恰好 byteCount 个 0..255 整数字节。输出在本地完整转换与校验后才写目标。短返回、越界字节、Lua 异常、错误类型或预算耗尽不会把零初始化/半初始化缓冲区写进目标。

## 生命周期与重入

类型对象、名称索引、函数闭包及用户数据由当前地址表的原生 Lua VM 持有。转换方法沿用地址表 gate 串行执行；本轮没有把解释器开放给独立扫描线程。普通预览也通过同一 gate 访问当前定义。

原生入口使用 Lua protected call，所有 Lua longjmp 在原生边界内处理，再将错误文本返回托管层。正反转换的 busy 状态在 pcall 返回后清除；递归转换、正在执行时移除或替换自身都明确报错。托管转换沿用原生 Lua 指令预算；直接从表脚本调用对象方法使用所属脚本的预算。

每个注册对象具有单调 ID 和版本。重注册或修改语义会改变身份/版本；冻结前后检查捕获定义，发生变化时停止写入并显示错误，用户可停用后按新定义重新激活。移除定义后已有表条目显示未注册错误；重新注册可恢复普通读取。替换表文档或切换目标会销毁旧 VM 和旧定义。

转换函数可以调用现有地址表 API。为保持一次值操作的定义一致性，禁止在转换中重新定义、移动、销毁、改偏移、递归写入或切换正在转换条目的激活状态；描述和颜色可以修改。已增加专门回归，覆盖 UI 发起的转换反向进入 Lua 再试图改类型/地址/销毁的路径。

转换中的用户 Lua 若主动对其他条目写入，其副作用仍按现有 Lua API 执行；这里只保证本次自定义转换失败不会提交本次目标缓冲区，不声称撤销脚本发起的所有外部副作用。

## 地址表运行行为

- CT 条目使用原生字段 `<VariableType>Custom</VariableType>` 和 `<CustomType>类型名称</CustomType>`。
- 读取按定义 byteSize 取得完整原始字节，再将实际地址传给转换器。读取失败与转换失败显示具体错误，不转成默认零。
- 写入通过逻辑类型解析值，完成反向转换，再写完整字段；值撤销保存逻辑值，并在撤销时重新编码。
- 普通冻结每次按当前地址反向转换，因而地址依赖的编码和指针移动都使用新的 pointee 地址，不重放旧地址的编码字节。
- 有序冻结按转换后的数值比较上下界，再用反向转换恢复。动态数值表达式与表脚本共用原生环境。
- 字符串自定义值直接保留输入内容；不存在通用的固定编码或自动终止符假设，返回字节完全由自定义函数定义。
- 活动自定义记录的类型名称、显示解释或布局变更要求先停用。普通 UI 编辑路径本来就先停用再应用；Lua 明确报错保留原定义。

主要文件：

- `DogeDebugger.Native/lua_custom_types.c`：类型注册、用户数据、转换和校验；`lua_expression.c` 中增加受保护的导出入口。
- `Core/Scripting/NativeLuaExpression.CustomTypes.cs`：明确布局的 P/Invoke 请求、元数据解码与原生调用。
- `Core/Search/MemoryCustomType.cs`：逻辑值与字节之间的适配。
- `Core/Search/MemoryRecordRuntime.Custom.cs`：读取、写入、冻结、值表达式与定义版本检查。
- `Core/Search/AddressTableRuntime.CustomTypes.cs`：按地址表所有权枚举类型。

## 用户操作

1. 打开“表脚本…”，点击“插入自定义类型示例”。示例附加到现有文本，不覆盖原脚本。
2. 执行脚本后注册一个两字节大端整数；可修改名称和转换逻辑。点击保存会把注册脚本保留到表，导出 CT 时一并写出。
3. 手动添加地址，类型选择“自定义类型”，再选择当前表已注册的名称。可以手动输入尚未注册的名称，实时预览会明确显示错误。
4. 地址表显示“自定义 · 名称”，长名称可悬停查看；普通值编辑、冻结、解除冻结及高级编辑继续使用同一条目。
5. 再次手动添加会记住上次自定义类型名称。导入 CT 仍沿用已有行为：保留表 Lua，用户显式执行，不自动运行注册脚本。

WPF 验证包含生成器示例按钮、真实 Lua 执行、保存、类型列表、异步实时预览、缺失名称恢复、写入/冻结、导出和注册移除后的错误恢复。首次布局启动的旧预览可能在类型切换后结束；测试等待当前修订的预览结果，不用旧读取完成作为成功证据。最终截图确认显示实际值 `4660`。

## 验证证据

产物：`artifacts/ce-custom-types/DogeDebugger.exe`，原生依赖 `DogeLua.dll` 与其他依赖在同目录。

| 项目 | 结果 |
|---|---|
| Release 构建 | 0 警告、0 错误 |
| 核心全量 x64 | 2359 PASS，`ALL CHECKS PASSED` |
| 核心全量 x86 | 2366 PASS，`ALL CHECKS PASSED` |
| 核心全量合计 | 4725 PASS |
| 最终 WPF x64 / x86 | 各 212 PASS，绑定日志各 0 字节 |
| 本轮新增自定义类型专项 | 每种目标 44 项核心，16 项 WPF |

核心证据覆盖：四/五参数注册、函数名与闭包、整数/Single/String、Unicode 名称、错误名称/尺寸、重复替换、短字节表、多个返回值、32 字节返回表、Int32 归一化、实际内存读写、撤销、十六进制、NumericValue、有序冻结、指针移动后的地址依赖编码、定义变更停止冻结、错误输出不写目标、递归/自移除、预算失败恢复、回调修改条目防护、CT 字段、独立表隔离和文档替换清理。

日志：`verification/ce-custom-types-build.log`、`ce-custom-types-full-x64.log`、`ce-custom-types-full-x86.log`、`ce-custom-types-ui-x64.log`、`ce-custom-types-ui-x86.log`。截图在 `artifacts/ce-custom-types/ui-x64/` 与 `ui-x86/`：`custom-type-script.png`、`custom-type-address-editor.png`、`custom-type-table.png`。

以下命令在仓库根目录的 Visual Studio Developer PowerShell 中执行。

```powershell
MSBuild.exe `
  verification/DebuggerSmoke/DebuggerSmoke.csproj /restore /t:Build `
  /p:Configuration=Release "/p:OutDir=$((Join-Path $PWD 'artifacts/ce-custom-types') + '/')" /v:normal

dotnet artifacts/ce-custom-types/DebuggerSmoke.dll verification/NativeFixture/fixture-x64.exe --custom-types
dotnet artifacts/ce-custom-types/DebuggerSmoke.dll verification/NativeFixture/fixture-x64.exe
dotnet artifacts/ce-custom-types/DebuggerSmoke.dll verification/NativeFixture/fixture-x86.exe
dotnet artifacts/ce-custom-types/DebuggerSmoke.dll verification/NativeFixture/fixture-x64.exe --table-ui artifacts/ce-custom-types/ui-x64
dotnet artifacts/ce-custom-types/DebuggerSmoke.dll verification/NativeFixture/fixture-x86.exe --table-ui artifacts/ce-custom-types/ui-x86
```

## 明确差异和后续必做项

1. 本轮完成 Lua 自定义类型与地址表运行基础；**尚未接入自定义首扫/复扫、AllTypes 自定义集合和分组 C(...)**。现有分组拒绝分支继续保留，不能把这个检查点写成自定义扫描完成。
2. Auto Assembler/插件原生转换例程、`CreateTypeFromLuaScript` 的返回元数据脚本约定、完整类型管理/脚本更新 API、全局类型持久化和跨表共享尚未完成。
3. 原版 CE 使用全局 Lua VM；本项目当前按表 VM 持有，定义在表/目标生命周期结束后释放。迁移到完整全局环境必须同时处理闭包所有权和进行中的转换。
4. 原源码函数名注册的正向分支写错反向函数引用；重注册也会再次向列表加入同一对象。本实现修正方向并保持一份当前注册，旧 userdata 显式失效。这是有记录的实现差异。
5. 原版反向 Lua 转换取 `min(16,bytesize)` 个返回值；本实现要求完整的 N 个字节或一个完整表。不会复制忽略错误、未初始化输出或超出 byte 范围截断的行为。
6. 当前每 VM 最多 128 个活动类型，字段 1–65536 字节，名称 1–512 UTF-8 字节，字符串结果上限 1 MiB；共享现有 16 MiB Lua 分配预算。尚未完成所有额度/OOM 故障注入、长时间压力和大规模转换吞吐测量。
7. 字符串/浮点标志采用单一逻辑类型，启用一个会替代另一个；ByteSize 只读，需重注册更改。任意原生模块及 Lua 5.3 二进制扩展兼容不在本轮证据中。
8. 自定义类型热键增减值、复杂显示解释的活动编辑、完整回调副作用矩阵仍需继续逐项实现与验证。

网络/GDB/ceserver、Unreal 和驱动继续按用户要求暂缓。完整目标保持 active。
