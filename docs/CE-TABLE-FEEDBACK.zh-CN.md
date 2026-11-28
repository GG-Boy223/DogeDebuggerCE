# 表内文件与热键声音实现记录

日期：2026-11-27。构建：Visual Studio 2026，x64，Release。

## 对照与实现

依据固定 CE 源码中的 `luafile.pas`、`custombase85.pas`、`LuaTableFile.pas`、`MemoryRecordUnit.pas`、`winsapi.pas`、`LuaHandler.pas`。

表内附件的新格式为自定义 Base85，解码后是 zlib 数据；解压内容前四字节为 little-endian 文件长度。旧格式为十六进制表示的 zlib 数据，没有长度前缀。文件名优先取 Name 属性，否则取节点名，查找区分大小写。当前实现验证编码字符、尾组、zlib 头、声明长度和 Adler32。单文件限制 64 MiB，超过限额明确失败。

CheatTableDocument 保留原始 XML。新建/替换附件使用 CE 新格式；替换数据保留其他未知属性。管理窗口使用文档副本，保存时仅替换 Files 部分，地址条目和活动冻结保持运行。导出通过同目录临时文件再替换目标路径。

ActivateSound/DeactivateSound 没有 TTS 属性时按表内文件名查找。TTS 属性存在时朗读；EN 选择英语语音，其他值使用默认语音。替换顺序按 CE 的 MRDescription、Description、MRValue、Value，大小写不敏感。表内同名附件优先于内置 Activate/Deactivate；本项目内置提示音为生成的短音调，不复制 CE 的音频资产。

HotkeyFeedbackPlayer 使用最多 32 个待处理命令的队列和专用 MTA 线程。压缩数据解码与播放不会阻塞地址表写入锁。输出由同一线程创建/释放，停止时使旧代待播请求失效。文件缺失、无效 WAVE、SAPI/XAudio2 HRESULT 返回到界面状态。实际 WAV 使用 XAudio2 source voice，数据由原生上下文持有到停止或下一次播放；朗读使用 SAPI 的异步与 purge-before-speak 行为。

## 验证

- `ce-feedback-smoke.log`：808 条 PASS；x64/x86 各一个 ALL CHECKS PASSED。包括 Base85 独立向量、各尾组长度、旧/新 zlib 格式、长度与校验损坏、中文文件名、大小写、保真、真实目标热键声音事件、工作线程路由和停止队列。
- `ce-feedback-audio.log`：4 条 PASS。真实 XAudio2 静音 PCM 播放与停止；真实 SAPI 默认/英语语音在内存中产生非零 PCM，不播放测试语句。
- `ce-feedback-ui.log`：10 组工作流通过，包括新增附件与声音编辑。绑定错误日志为空。布局图片在 `artifacts/ce-feedback/ui/`。

## 仍未完成

完整 TableFile/stream Lua API、doNotSave、跨表同名文件合并策略、全部激活失败声音分支、全局跨标签仲裁、所有音频编码/设备热切换组合。当前 WAV 已验证 PCM，其他 XAudio2 可接受格式尚未逐一验收。未用此次测试代替原生 CE GUI 互操作，也未将这批工作视为完整 CE 功能完成。
