# 新版 Codex 共享原生服务（Windows）

Windows 桌面、RemoteTool 手机和 Web 通过不同的连接访问同一个原生 `app-server`。独立连接继续隔离订阅、请求编号和审批；原生进程由独立的用户态服务持有，不随 IIS 或桥接重建而退出。

## 接入和边界

- 桌面使用当前版本支持的 `CODEX_APP_SERVER_WS_URL`，不依赖专用快捷方式或远程调试端口。
- 网关只监听 `127.0.0.1`。RemoteTool 连接必须携带本机私有凭据；桌面入口核对 TCP 客户进程、程序路径和交互会话。
- 网关与桌面必须处于同一 Windows 交互会话；本轮未验证多 RDP 会话。服务不会继承启动它的 Agent 当前轮次的 MCP 父绑定。
- 每个 `CODEX_HOME` 有独立的连接配置、凭据和原生实例。显式启用共享模式后，连接失败不会退回另一个 stdio 进程。
- 桌面专用 MCP 通过仅限当前用户的稳定命名管道接入，按连接到该共享服务的桌面进程选择真实工具管道。帧、请求 ID 和父会话元数据保持原样，不重放断开的调用。多个不同桌面根进程连接同一服务时，应用工具明确拒绝选择，避免操控错误窗口。
- 原生 code-mode host、终端工具和桌面 MCP 启动目录使用安装的桌面资源；不复制或修改 Codex 程序包。
- 第一版自动安装仅支持已验证的 Windows 环境。其他系统不能直接执行自动安装命令。

## 检查、启用和回滚

以下命令应由对应的桌面用户执行，使用本次构建/发布目录内的程序集。先检查计划；正式启用前确认旧桌面及旧桥接任务已完成。安装器本身不强制重启桌面，也不重发任何消息。

```powershell
rtk proxy dotnet <发布目录>/WebApplication.dll --codex-shared-setup plan <桥接连接配置路径>
rtk proxy dotnet <发布目录>/WebApplication.dll --codex-shared-setup enable <桥接连接配置路径>
```

通常桥接配置位于 `C:\ProgramData\RemoteTool\codex-bridge\connection.json`，其中包含凭据，不应打印其内容、提交或分享。计划只输出非敏感信息。

启用会执行以下操作：

1. 在 `CODEX_HOME/remotetool-native` 建立仅当前用户和 SYSTEM 可访问的目录。
2. 在私有目录备份现有配置、登录文件、安装状态、所有顶层 SQLite 数据库和 `sqlite/codex-dev.db`。SQLite 使用在线备份 API，并检查备份完整性；不自动还原旧登录令牌。
3. 将程序集及运行依赖复制到按内容校验的独立版本目录；不复制生产 appsettings、账户凭据或用户数据库。
4. 启动独立共享服务并验证带认证的健康接口。
5. 保存用户原有环境变量和登录启动项，配置用户级 `CODEX_APP_SERVER_WS_URL` 及登录启动项，并广播环境变化。

之后在任务结束后完整退出并正常启动 Codex。已运行的桌面不会自动继承新的环境变量。正式验证应包括正常开始菜单/任务栏启动、模型运行、工具、审批、附件和工作空间切换；隔离实例的启动测试不能替代这一步。

撤销共享接入：

```powershell
rtk proxy dotnet <发布目录>/WebApplication.dll --codex-shared-setup disable <桥接连接配置路径>
```

撤销先核对空闲状态，再关闭路由和共享服务，只在设置仍为本安装器写入的值时恢复原来的环境变量和启动项。保留用户数据、凭据及备份，不自动覆盖原生数据库。`CODEX_APP_SERVER_FORCE_CLI=1` 会绕过共享接入，安装器遇到该设置时拒绝启用。

## 运行和恢复

- 普通桥接关闭只断开自己的 WebSocket，不结束共享原生进程。桥接更新交接不会把共享原生进程当作旧桥接子进程清理。
- 共享服务异常退出后，新的服务实例核对原生 PID、启动时间、程序路径、会话、用户目录及私有连接记录，能验证时接续存活的原生实例，不启动第二个竞争写入者。
- 桥接发现已启用的共享服务失联时，会从私有安装回执定位版本目录并恢复工作进程；不依赖 IIS 的临时程序集路径，也不重新配置用户环境或登录项。
- 已退出的原生进程可以恢复启动；没有确认结果的调用保持未知，不自动重新发送。
- 模型配置、凭据、供应商密钥或工具包变化会等待空闲重载。原生任务、队列、后台终端、审批、变更请求及未知投递状态会阻止结束活着的原生进程。
- 工作空间切换使用带独立过渡标识的暂停流程：核对空闲后结束旧原生进程，更新凭据，再启动目标身份的原生进程。其他连接不能提前解除暂停或启动后端。
- 配置待重载时保留读取、进度和审批通道，新轮次在投递前明确拒绝。桌面自身刷新 `SKY_CUA_NATIVE_PIPE_DIRECTORY` 不触发原生重启循环。
- 审批保留原连接和原请求类型；其他会话不能代答，桌面和手机同时回答不会重复投递。

若未知投递状态阻止维护，先人工核对原会话历史、命令结果和后台进程。确认之后可显式执行 `--codex-shared-setup acknowledge-unknown <桥接连接配置路径>` 解除该维护阻挡。此命令仍检查原生空闲，不重放操作，也不把原有消息回执改成成功或失败。

## 验证

`tests/SharedNative` 的 .NET 测试通过真实 WebSocket 链连接模拟原生服务，覆盖并发回包、中文大帧、连接隔离、审批竞争、维护状态和未知投递。提供实际 CLI 路径时，还检查独立工作进程安装、SQLite 备份、重复安装和回滚，操作系统启动设置使用内存替身，不改测试人员的真实配置。

```powershell
rtk proxy dotnet build tests/SharedNative/SharedNative.csproj --artifacts-path .tmp-mobile-build/shared-tests -v quiet -clp:ErrorsOnly
rtk proxy dotnet .tmp-mobile-build/shared-tests/bin/SharedNative/debug/SharedNative.dll <完整CodexCLI路径>
```

实际二进制集成测试使用独立 `CODEX_HOME` 和仅监听本机的模拟 Responses 服务，验证真实原生进程、桥接、会话、消息、SSE、附件、工具及恢复。

```powershell
rtk proxy python tests/SharedNative/native_integration.py --codex <完整CodexCLI路径> --assembly <本次WebApplication.dll路径> --workdir <独立测试目录> --desktop <已安装桌面ChatGPT.exe路径>
```

`--desktop` 可选；使用隔离浏览器配置和测试目录，不连接真实会话。脚本只停止自己启动的测试进程，保留测试文件便于核对。此验证使用模拟模型响应，不代表真实供应商、真实手机或生产切换已验证。
