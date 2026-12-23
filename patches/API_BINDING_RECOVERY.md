# Hermes 重复跨端接续修复

`api-binding-route-recovery.patch` 适用于已启用 `any-source-session-resume-2` 的原生网关。QQ 等入口重新命名会话后，既有 API 收据仍存在，但会话行回到了原入口的路由。以前绑定操作直接返回旧收据，随后恢复操作因路由失配拒绝消息。

修复重新验证收据身份，在整个运行时 lineage 空闲时恢复已有 API 绑定；不删除旧消息、不改变会话 ID/source、不重放输入。已有 API 队列不受影响。切换已有 LiveSession 保留原事件流和订阅。

回归检查使用安装的 Hermes 及其依赖、临时数据库和模拟 QQ 入口，不连接 QQ、不请求模型：

```powershell
rtk proxy <Hermes受管Python> tests/test_hermes_api_binding_recovery.py
```

运行时应保证 Hermes 源码在 `PYTHONPATH`，并把 `HERMES_HOME` 指向隔离测试目录。用补丁前实现运行会复现恢复时的 `admission_conflict`；补丁后应通过全部检查。需要先通过标准 `git apply --check` 核对安装版本，停止接收新任务、等待全部 Profile 空闲，正常停止网关并备份后再应用补丁和重启。
