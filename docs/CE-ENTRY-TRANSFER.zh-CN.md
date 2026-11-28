# 地址条目复制、剪切、粘贴与层级移动

日期：2026-11-28。构建配置：Visual Studio 2026 / x64 / Release。此批推进 CE-12/CE-13/CE-21，完整地址表历史和全部拖放场景仍需继续。

## CE 源码依据

使用用户提供的 `<CE_SOURCE_ROOT>`：

- `MainUnit.pas / CopySelectedRecords、Cut1Click、paste`：使用文本剪贴板中的 CheatTable XML；剪切是复制成功后删除所选记录。
- `addresslist.pas / GetTableXMLAsText、saveTableXMLToNode` 与 `MemoryRecordUnit.pas / getXMLNode`：只输出所选且没有已选祖先的根条目，每个根携带完整子树。
- `addresslist.pas / AddTableXMLAsText`：默认插在当前聚焦条目之后，多个根保持顺序；只导入 CheatEntries，不执行表级脚本。
- `MemoryRecordUnit.pas / setID`、`addresslist.pas / GetUniqueMemrecId`：冲突 ID 分配为当前最大 ID 加 1；未冲突的原 ID 保留。
- `TVDragOver/TVDragDrop`：行上方三分之一前插，中间成为子项，下方三分之一后插；所选子树只移动其最上层已选根。
- `PasteTableentryFRM`、`replaceDescription`、`adjustAddressby`：描述替换、地址增减、指针最终偏移增减，以及是否调整子项/相对地址。

## 实现与交互

地址表加入 Ctrl+C 复制条目、Ctrl+X 剪切条目、Ctrl+V 普通粘贴、Ctrl+Shift+V 选择性粘贴。原“复制地址”继续作为独立菜单，不再占用 CE 的复制条目快捷键。菜单还提供“粘贴为子项”和“移到最外层末尾”。

普通粘贴直接完成，只有选择性粘贴才打开描述替换和偏移调整窗口。该窗口使用十六进制、有符号增减、默认包含子项，是否调整相对地址明确可选；非法输入保持窗口并报告原因。常用手动地址入口未增加操作步骤。

拖放进入同一地址表的结构移动接口。拖动多选中的一行时保留整组，只有未达到拖动阈值的单击才恢复单选。悬停显示插入线或目标框，并在状态栏说明前插/后插/成为子项/移到表末尾。拖到自身或自己的子树拒绝；目的地与层级在真正落下时再次检查。

## 条目 XML 与 ID

`AddressEntryTransfer` 保存与来源文档身份绑定的复制快照：公开 XML、根数和条目数，内部保留源对象及原始定义用于剪切检查。复制在表串行队列保护下的后台工作中生成，不执行目标读写或 Lua 表达式。

片段仅含 `CheatTable/CheatEntries`。保留子树、脚本正文、动态偏移元数据、热键、下拉选项、颜色、未知条目属性与扩展节点。表级 Lua、附件、结构、全局符号不随条目复制，这与 CE 的选中条目复制入口一致。单独复制相对子项保留相对表达式，不强行转换为某次目标解析出的绝对地址。

`AddressEntryTransferCodec` 使用禁用 DTD/外部实体、限定文本长度的 XML 读取器，保留 128 层深度约束。粘贴专用解析允许重复源 ID；不改变原 CT 文档解析器对重复 ID 的严格检查。

所有导入定义先脱离活树解析、调整和分配 ID，验证成功后一次插入。ID 冲突、负数或缺失依序分配；Int32 耗尽在插入前明确失败。粘贴新建记录始终未激活，不执行 Auto Assembler ENABLE 或根 Lua。脚本中手写 ID、描述引用和其他不透明文本不自动重写，与 CE 的 ID 重分配行为分开记录。

## 剪切失败与生命周期

默认剪贴板实现为 Windows UnicodeText，测试通过注入适配器覆盖成功/忙碌失败，避免覆盖用户当前剪贴板。

执行顺序为：捕获源快照 → 写入剪贴板 → 重新取得表队列 → 检查来源文档和完整定义 → 检查全部待剪切子树 → 停用 → 再次核对定义 → 销毁/删除。

因此剪贴板写入失败、来源表替换、Lua 编辑占用、定义在等待期间变化或停用被否决时，都不会删除源条目。停用回调可能改变条目定义，第二次比对会保留尚未进入剪贴板的新内容；已成功停用的副作用不伪称回滚。全部删除根统一预检，避免一半剪切成功后另一半才发生否决。

OnDestroy 出错沿用既有“完成必要清理后报告”语义：剪贴板仍保存复制内容，界面显示完成数量与回调错误。后续粘贴从定义重新创建对象，不复活已销毁的 userdata。

## 活对象移动

移动与复制粘贴分开处理。结构移动不克隆条目、不改 ID、不释放运行对象，不调用 OnDeactivate/OnDestroy。使用同一个 MemoryRecordRuntime、Lua userdata、热键和冻结写入规则；移动后清除相关偏移缓存，在新父项下重新求值。

每个受影响的兄弟列表先构造最终顺序，验证全树深度、循环、编辑标记和回调状态后再一次更新活列表。相对地址条目从一个地址组移到另一个地址组后，原冻结规则按新的父地址运行；真实目标验证已覆盖该路径。

选择性粘贴对可解析绝对地址计算新值，对未加载符号保留原表达式并追加增减；最终偏移是 Offsets[0]，保留该节点的 Interval、UpdateOnFullRefresh 与未知属性。该实现不会恢复 CE 的所有符号显示名称，完整复杂符号和自定义类型仍在后续范围。

## 验证与产物

`EntryTransferVerification.cs` 使用自建 x64/x86 目标，覆盖：

- 父子重复选择、完整子树、未知元数据、仅子项相对表达式、跨表复制。
- 插入位置、重复/缺失 ID、ID 耗尽、脚本不执行、DTD/非法 XML、深度失败不改活树。
- 活动条目移动后的实际冻结、Lua 身份保留、无销毁/停用事件、循环拒绝、多根排序。
- 选择性描述替换、绝对/相对地址、未解析符号、最终指针偏移元数据。
- Lua 编辑所有权、剪切前后定义一致性、停用否决、回调修改定义、旧文档 token 失效。

`EntryTransferUiVerification.cs` 触发实际 WPF 复制菜单，经剪贴板适配器粘贴、剪切、移动和选择性粘贴；检查失败不删源、值与层级、输入验证及实际渲染。图片为 `artifacts/ce-entry-transfer/ui/entry-transfer.png` 和 `paste-special.png`。

```powershell
.\verification\Run-Smoke.ps1 -IncludeX86 -ArtifactsDirectory artifacts/ce-entry-transfer
dotnet artifacts/ce-entry-transfer/DebuggerSmoke.dll verification/NativeFixture/fixture-x64.exe --entry-transfer
dotnet artifacts/ce-entry-transfer/DebuggerSmoke.dll verification/NativeFixture/fixture-x64.exe --table-ui artifacts/ce-entry-transfer/ui
dotnet artifacts/ce-entry-transfer/DebuggerSmoke.dll verification/NativeFixture/fixture-x86.exe --table-ui artifacts/ce-entry-transfer/ui-x86
```

最终验证：VS2026 / x64 / Release 构建 0 警告、0 错误；全量 x64/x86 回归 1691 项通过（本批专项各 42 项），两个目标均输出 ALL CHECKS PASSED。WPF 对两种目标各 72 项检查通过，两份绑定错误日志为 0 字节。日志 `verification/ce-entry-transfer-*.log`；程序 `artifacts/ce-entry-transfer/DogeDebugger.exe`。

## 未完成边界

物理鼠标拖动、系统剪贴板跨原版 CE 应用交换、自动滚动/悬停展开、跨搜索标签拖放、扫描结果拖入指定父项、完整 DontSave 子树语义、原版 CE 所有相对地址提示/符号格式、文档级撤销/重做尚未全面验收。本批验证的是实际 WPF 控件与菜单、剪贴板适配器、结构移动运行时和真实内存结果，不以这些证据替代全部物理输入矩阵或原版 CE GUI 互操作。
