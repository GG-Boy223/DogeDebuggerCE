# 并发软件断点恢复状态修复

日期：2026-11-28。此问题在数值扫描批次的完整回归中发现，失败发生在扫描专项之前。

## 观察与原因

原测试的四线程条件软件断点（条件恒假、64 次命中）出现一次 `PAUSED SingleStep code=80000004`，位置在 Leaf 函数内，随后等待目标完成超时。该停顿不应暴露给用户。

代码检查发现 `_postBreakpointAction` 与 `_postBreakpointThreadId` 是单份全局状态。其他线程可能在调试器暂停 peer 线程之前就已触发 INT3；Windows 随后仍可投递这些已排队的异常。第二个线程处理命中时覆盖前一个线程的恢复动作，前者的 TF 事件被当作没有内部恢复动作的普通单步。

## 修复

- `BreakpointContinuation` 以目标 thread ID 保存各自的 Continue/Pause/StepOver/StepOut 动作、目标地址和栈界限。
- 每次只让一个拥有恢复动作的线程执行原指令，其他线程通过带所有权的句柄和 suspend 计数保持暂停；排队 INT3 对应线程保留自己的 TF 完成状态。
- 某个线程完成后选择下一个恢复线程；所有待恢复动作完成后才重新安装软件断点，并归还本调试器增加的 peer suspend 计数。
- 恢复期间创建的新线程也被暂停，避免绕过临时移除的断点字节。
- 单步处理只消耗当前线程的动作；线程退出、正常分离、事件循环释放清理其待恢复和 TF 状态，不把另一线程的动作归零。

此实现保留硬件断点状态先读 DR6 再改上下文的原顺序。原有页面断点、步入/步过/步出、临时断点和分离路径继续参与回归；不声明所有异常嵌套都已穷举。

## 运行证据

新增自建 fixture command 7：8 个工作线程等待同一个事件，释放后各执行 64 次 Leaf。每种目标重复 4 轮，累计 2048 次恒假软件断点命中；验证 HitCount/ConditionMissCount 均恰好对应累计次数，无用户可见的内部单步，无丢失命中，最终暂停和终止成功。

`BreakpointConcurrencyVerification.cs` 同时检查真正出现多个待恢复线程，日志记录 `Queued breakpoint restoration` 碰撞计数。因此测试不只是普通线程循环，而有证据执行了本次修复分支。本轮完整回归记录 x64 172 次、x86 23 次重叠恢复；这些是本次调度结果，不是固定预期次数。

```powershell
dotnet artifacts/ce-numeric-scan/DebuggerSmoke.dll verification/NativeFixture/fixture-x64.exe --breakpoint-stress
dotnet artifacts/ce-numeric-scan/DebuggerSmoke.dll verification/NativeFixture/fixture-x86.exe --breakpoint-stress
```

每种目标 11 项专项断言通过。完整数值扫描批次共 1861 项 PASS，并包含此前的基本步进、硬件断点、页面断点、异常传递、访问监听和终止/分离场景。

## 后续

目标主动 suspend/resume、自修改代码、无法暂停的 peer、多个页面 guard 与软件断点交错、线程在恢复窗口退出、硬件断点与内部 TF 同时触发的全组合、跨 Windows 版本长期压力仍需继续覆盖。本批证明了同步多线程恒假 INT3 路径的恢复准确性，不将其扩大为全部并发调试语义已完成。
