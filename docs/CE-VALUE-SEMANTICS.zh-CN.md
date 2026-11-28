# CE 值语义重构记录

日期：2026-11-27。基线：CE `ec45d5f47f92a239ba0bf51ec5d04a7509c3fd37`。本文件只记录本轮覆盖的值语义，完整范围见 CE-REFACTOR-PLAN 与 CE-MEMORY-RECORD-CHECKLIST。

## 源码与实现对应

| 原版 CE 位置 | 观察到的行为 | 当前实现与证据 |
|---|---|---|
| parsers.pas / StrToQWordEx | 非负数使用 QWord，负数用 Int64；整数失败后尝试浮点截断 | MemoryRecordValueCodec.Parsing；4 种整数宽度、负十六进制、小数输入回归 |
| MemoryRecordUnit.pas / SetValue 整数分支 | 写入 Byte/Word/DWord 低位，不由 ShowAsSigned 限制范围 | IntegerBytes；UInt64 最大值写入各宽度，邻接哨兵不变 |
| parsers.pas / ConvertStringToBytes | 空格/逗号/短横线分词；十六进制每两字符一个字节；未知字节/半字节作通配 | 独立数组解析，未与扫描器的输入预处理混用；十进制、连续字节、奇数半字节、通配回归 |
| MemoryRecordUnit.pas / SetValue vtByteArray | 短写；输入超过原 ByteLength+4 的工作缓冲时才扩展 ByteLength | 写入计划记录实际写入长度与拟提交的元数据长度；分别验证余量内、余量外、冻结重放 |
| MemoryRecordUnit.pas / SetValue vtString | 先用 UTF-8 输入字节数扩展 Length，再转换到 UTF-16/ACP；只写输入和可选终止符 | 写入成功后提交长度；UTF-8、UTF-16、ACP、空值、非终止短写验证 |
| MemoryRecordUnit.pas / ApplyFreeze | 反复调用原写值语义，不应强行恢复未选中的位和尾部 | 不可变 MemoryRecordWritePlan 持有掩码/载荷，基于当前 pointee 合并 |
| MemoryRecordUnit.pas / UndoSetValue | 使用上一次值再次调用 SetValue，因此可交换两次值；冻结不更新 undo | 表运行时和 WPF 菜单连接；活动冻结、失败输入、重复恢复验证 |

## 结构与边界

写入分为解析、必要的掩码读取、合并、目标写入、元数据提交。只有掩码写入依赖原始字节；读取失败不生成默认值。固定写入成功但显示读取失败时，仍保留明确错误而不声称目标未被写入。`Vector<byte>.ConditionalSelect` 使用相同的逐位选择规则处理整字节、半字节和位域；80 字节与 260 位测试验证结果，未进行性能基准，未声称提速。

资源限制仍为每条记录 1 MiB。整数文本域之外、非法编码和失败写入均有明确失败结果。对 CE 在溢出/非有限数、字符串替换回退等分支的全部细节尚未完成差分验证。只保留成功用户写值的上一次显示值，尚非文档级多步撤销栈。

## 本轮验证

- `verification/ce-values-smoke.log`：x64、x86 两套均完成，594 条 PASS。
- `verification/ce-values-ui.log`：8 组 WPF 工作流完成，覆盖下拉写入、冻结、恢复值、长度显示、编码开关、AOB 交接。
- `artifacts/ce-values/ui/binding-errors.log`：空文件。
- CE Bridge 不可达；没有将本地测试视为原版 CE GUI/运行时互操作证据。

## 剩余工作

动态偏移与 Lua 值表达式、描述引用、自定义类型、完整本地化数字显示、扫描结果自定义编码的稳定携带、字节数组 UI 的完整编辑体验、表级音频/TTS 与文件资源继续保留。当前结果只使完整目标更接近完成，不改变目标范围。
