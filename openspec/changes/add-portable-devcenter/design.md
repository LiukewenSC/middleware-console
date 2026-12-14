# Design

## Context

见 `proposal.md - Why`。设计需要正视的现状约束：

- `db.ps1`（672 行）已经包含所有组件的启动/停止/探活细节：MySQL 初始化与 `mysqladmin` 探活、Redis 的 MSYS2 相对配置路径、RabbitMQ 的三个环境变量与 `rabbitmqctl` 优雅停止、ES 的控制台重定向与 `wait_for_status=yellow`。这些是踩过坑的资产，不是可以随手重写的脚手架。
- `db-panel.ps1`（591 行）是 WinForms 面板：1.5 秒轮询 TCP 表、每次操作拉起一个隐藏 `powershell.exe`、靠进程名判断归属。
- 配置文件均为 UTF-8 无 BOM；`C:\Java\DB` 硬编码在 `mysql\my.ini`（3 行）、`redis\db.conf`（2 行）、`elasticsearch.yml`（2 行）；RabbitMQ 已通过 `%~dp0` 自解析。
- 现有体积：程序约 2.2GB、数据 355MB、`_downloads` 1GB。安装/接管必须避免重复下载。
- 代码与本地运行时已经分离：源码仓库是 `C:\Users\kewen\Projects\middleware-console`（本 change 的新家，旧实现保存在其中的 `legacy\`）；`C:\Java\DB` 只是当前在用的本地运行时目录，其程序、数据、日志、下载包不入仓。新工程在此仓库内全新实现，不在运行时目录里原地改代码。
- 目标机器为 Windows 10 21H2，已有 .NET 10 SDK 与 WindowsDesktop 运行时；用户明确选择 C# 原生 WinForms。

## Goals / Non-Goals

**Goals:**

- 一个 exe 同时承担 GUI 与 CLI，替换 `.lnk + .bat + .vbs + .ps1` 的入口链。
- 启停、状态、安装、配置、搬家修复共享同一套组件描述与配置解析，消除端口/账号的三处漂移。
- 无管理员权限、无注册表、无服务；删除目录即卸载。
- 允许在现有 2.6GB 环境上原地升级，不重新下载、不覆盖手工调优。

**Non-Goals:**

- 不做集群、多机、容器编排、高可用。
- 不做跨大版本的组件在线升级（首版只做同大版本修复/重装）。
- 不代替组件自身的配置系统：不提供通用 ini/yml 编辑器，不枚举全部配置项。
- 不提供应用自身自动更新、崩溃上报、遥测。
- 不新增第五个中间件；组件描述结构预留扩展点，但不承诺。

## Decisions

### D1. 技术栈：.NET 10 WinForms，单文件自包含，exe 位于根目录

- 发布参数：`PublishSingleFile=true`、`SelfContained=true`、`RuntimeIdentifier=win-x64`、`IncludeNativeLibrariesForSelfExtract=true`、`PublishReadyToRun=true`（改善冷启动），不使用 trimming（WinForms 对裁剪支持不佳）。
- 产物约 100–150MB；相对它管理的 2.6GB 组件可以接受。备选“依赖框架”体积仅 ~1MB，但要求目标机预装 .NET 10 Desktop Runtime，与“绿化、拷贝即用”冲突，仅作为开发者内部构建选项。
- `OutputType=WinExe` 避免双击出现控制台；CLI 模式下调用 `AttachConsole(ATTACH_PARENT_PROCESS)` 把输出接回调用者控制台。GUI 与 CLI 共用同一引擎，CLI 不初始化 WinForms。
- 否决方案：`ps2exe` 打包现有脚本（冷启动、AV 误报、观感无提升）；C# 前端 + PowerShell 引擎（下载/初始化进度只能解析字符串，长期双运行时）；WebView2/Tauri（依赖额外运行时，且不像原生程序）。

### D2. 引擎与界面同进程，组件进程独立存活

```
+----------------------------- DBDevCenter.exe ------------------------------+
|  UI (WinForms, single STA thread)                                          |
|   组件页 / 资源页 / 设置页 / 托盘 / 原生对话框                              |
|            | 订阅状态事件, 提交操作                                         |
|            v                                                               |
|  Supervisor (async, 1s tick)                                               |
|   - TCP 监听表(P/Invoke) + 进程信息                                         |
|   - 每组件状态机 + 单飞操作锁(SemaphoreSlim)                                |
|   - 跨进程命名信号量(Local\DBDevCenter.Op.<id>)，UI 与多个 CLI 进程互斥     |
|   - 按需健康检查(MySQL ping/Redis PONG/Rabbit API/ES health)                 |
|   - 日志尾部、内存统计                                                      |
|            |                                                               |
|  Provisioner            ConfigStore              RootManager               |
|  下载/校验/解压/落位      解析/校验/行级改写        根快照/搬家修复            |
+---------------------------------+-----------------------------------------+
                                  | Process.Start (hidden, detached)
                                  v
             mysqld / redis-server / erl / java (独立于面板存活)
```

- 子进程用 `Process.Start` + `CreateNoWindow` 隐藏启动；面板退出不会终止子进程（不加入带 kill-on-close 的 Job Object）。
- RabbitMQ 与 ES 继续通过生成的 `run\*.cmd` 启动，以保留现有的重定向与环境变量技巧；生成内容迁移到 C#，格式与现在一致。
- 状态每 1 秒刷新一次轻量信息（端口、PID、工作集）；健康检查仅在启动完成、手动刷新、页面激活时执行，避免每秒打 ES/Rabbit API。
- 操作状态机：`NotInstalled -> Stopped -> Starting -> Running -> Stopping -> Stopped`，另有 `Failed`、`PortConflict`、`PathInvalid`。界面只读状态，不自行推断。

### D3. 组件描述在代码里，版本与来源在清单里

- `app\catalog.json` 只放易变数据：组件 id、版本、URL、SHA256、大小、模板版本、依赖 id、解压布局、安装动作 id 列表、可选镜像。
- 代码中每个组件一个 `ComponentDescriptor`：显示名、程序目录、可执行路径、版本探测方式、端口与配置键绑定、启动参数、停止策略、健康探针、日志/数据路径、托管键定义。**清单不携带可执行脚本**，`postInstall` 只能引用代码内白名单动作（`writeConfig`、`initMysql`、`createTestDb`、`smokeTest` 等），避免远程清单变成代码执行入口。
- 理由：安装配方包含强类型逻辑（MySQL 初始化、Rabbit 环境变量），放进 JSON 会变成难以校验的伪脚本；而版本号/哈希每周都会变，放进代码又需要重新编译。

### D4. 配置：文件是真源，行级托管改写

- 加载：按组件解析端口与托管键，得到 `ResolvedConfig`；Supervisor 与 UI 都从它取端口，不再有常量副本。
- 保存：定位托管键所在行，只替换值部分；保留缩进、行内注释、键顺序与其余字节。文件编码（BOM 有无）、换行风格按原文件检测并保持。唯一例外是 JVM options（`heap.options`）：该格式的解析器不接受 UTF-8 BOM（ES 会直接报 `improperly formatted JVM option`），保存时始终去除。托管键缺失时追加到文件末尾：

```
# --- managed by DBDevCenter (auto-generated, safe to edit values) ---
innodb_buffer_pool_size=128M
```

- 原子写入：同目录临时文件 + `File.Replace`，失败不产生半写文件；写入前校验新值在允许范围且不违反组件约束（ES `-Xms == -Xmx`、MySQL 缓冲池为 1MB 整数倍等）。
- 所有托管键统一要求重启后生效（Redis 虽可 `CONFIG SET`，首版不做热更新，避免“界面显示已生效但进程还是旧值”的歧义）。界面明确显示“需重启”，并提供“保存并重启”。
- 解析失败（文件缺失、键值非法）时不要静默用默认值启动：标记 `ConfigInvalid`，展示文件与问题，允许“用默认值修复”。

### D5. 安装：清单 + 暂存目录 + 冒烟验证

```
预检 -> 下载(_downloads) -> SHA256 -> 解压(_staging\<id>) -> 布局校验
     -> 落位(<root>\<id>) -> 写配置 -> 初始化 -> 冒烟(启动/探活/停止)
     -> 登记(app\state.json)
失败: 清理 _staging, 保留可诊断日志; 已落位但初始化失败 -> "需修复"
```

- 下载使用 `HttpClient`，支持 Range 续传、超时与取消；保存为 `<name>.part`，完成后校验再改名。
- 解压必须防 zip-slip（规范化后仍须位于目标目录内）；校验压缩包内是否存在描述符声明的可执行文件。
- 冒烟失败不回滚已下载的包，也不删除已落位程序；状态标为“已安装但未通过验证”，提供重试与日志，避免把 1GB 内容反复下载。
- 移除默认只删程序目录；删除 `data\` 需要二次确认并输入组件名（防止误点）。

### D6. 接管：以“可执行体 + 版本探测”为准，不以目录存在为准

- 启动时对每个组件检查描述符中的可执行路径与版本探测；成功则登记为已安装，并记录探测到的版本与来源 `adopted`。
- 已登记但程序缺失 → `Missing`；目录在但探测失败 → `VersionUnknown`，允许手动标记或修复。
- 接管不改写任何配置。若发现配置中的绝对路径与当前根不一致，走搬家修复流程。

### D7. 根路径快照与搬家修复

- `app\state.json` 保存 `rootPath`、组件登记、上次使用的端口快照与 schema 版本（取代 proposal 中的独立 `.dbroot` 文件，避免两处状态漂移）。原子写入；损坏时可仅凭目录扫描重建。
- 启动比对 `state.rootPath` 与当前根：
  - 相同：正常。
  - 不同：进入 `PathMoved` 状态，列出每个受影响文件的“行号 + 旧值 -> 新值”，确认后重写。
- 搬家修复前置条件：所有组件必须已停止（组件运行中改 `datadir`/`path.data` 有数据风险），检测到运行中则要求先停止。
- 修复同时清理 `run\*.pid`、`run\*-launch.cmd` 与过期的日志句柄；更新 `state.rootPath`。
- 用户拒绝时进入只读模式：允许查看状态与日志，禁止启动、安装、保存配置，并在组件卡片上标注“路径待修复”。
- 路径类字段由描述符声明（MySQL `basedir/datadir/log_error`、Redis `dir/logfile`、ES `path.data/path.logs`），因此修复不依赖硬编码列表。

### D8. 界面结构：列表 + 详情，原生控件，系统主题

```
+------------------------------------------------------------------+
| DB Dev Center                                     _  []  X       |
+------------------------------------------------------------------+
| [组件] [资源] [设置]                                              |
|                                                                  |
|  * MySQL 8.4.13   运行中   150 MB   3306      [停止] [日志] [...] |
|  * Redis 8.12.1   已停止     -      6379      [启动] [日志] [...] |
|  * RabbitMQ 4.4.1 未安装  (需 Erlang 466MB)    [安装]      [...] |
|  * ES 8.19.2      启动中 38%  ...    9200      [取消]      [...] |
|                                                                  |
|  合计 1.1 GB / 24 GB                     [全部启动] [全部停止]     |
+------------------------------------------------------------------+
```

- 组件用“列表 + 右侧详情”而不是四张固定卡片，为将来增加组件留出空间，也更容易放下安装进度与连接串复制。
- 每个组件行限高，安装/启动进度以行内细进度条 + 阶段文字呈现（下载、校验、解压、初始化、验证），失败时展开诊断。
- 原生控件 + `Application.SetColorMode(SystemColorMode.System)`（.NET 9+ 提供 WinForms 系统深色模式）；字体统一 Segoe UI 9pt 或 Microsoft YaHei UI；使用原生 `TaskDialog` 做确认与错误，不使用自绘弹窗。
- 关闭按钮默认隐藏到托盘并首次气泡提示；设置里可改为直接退出。托盘菜单：显示面板 / 启动全部 / 停止全部 / 退出。
- 界面只显示“可操作”的按钮：未安装只给安装，冲突只给诊断，路径失效只给修复；避免点了才报错。

### D9. 绿色边界

- 通过 `RABBITMQ_ERLANG_COOKIE` 尝试把 cookie 收敛到根目录；实现阶段必须用 `rabbitmqctl status` 验证节点与 CLI 仍能通信。若 Erlang 仍强制读 `%USERPROFILE%\.erlang.cookie`，则在设置/关于页明确列为“根目录外状态”，并说明删除根目录后它仍存在。
- 不写注册表、不装服务、不设自启；快捷方式仅作为可选的用户行为，不是程序依赖。
- 程序自身日志写 `logs\devcenter\`，按大小轮转，避免污染组件日志目录。

### D10. 迁移与兼容

- 新旧入口并存一个周期：exe 只做只读扫描时不改任何文件；只有用户确认接管、安装、保存配置、搬家修复时才写入。
- CLI 参数兼容 `db.bat`：`start|stop|restart|status` + `mysql|redis|rabbitmq|rabbit|mq|es|elasticsearch|all`，退出码与现有脚本一致（成功 0，失败 1）。
- `db.ps1` / `db-panel.ps1` 在功能对齐、回归矩阵通过前原样保留；确认后再移除，并同步更新 README。
- 同大版本升级 = 停组件 → 替换程序目录（保留 `data\`、配置托管块）→ 冒烟；跨大版本拒绝并提示手动迁移/重置。

### D11. 代码仓库与本地运行时分离

- 源码仓库（`middleware-console`）只版本化代码、OpenSpec、清单 schema、配置模板与文档；运行时根目录是每台机器本地的、可整目录搬家/删除的目录（当前示例为 `C:\Java\DB`），其中组件程序、`data\`、`logs\`、`run\`、`_downloads\`、`_staging\`、`app\state.json` 与发布产物均为本地文件。
- 仓库通过 `.gitignore` 排除上述本地路径（另支持仓库内的 `runtime\` 联调目录）；判断标准是“删除后能否由仓库重新生成”，数据除外——数据只能靠用户备份恢复，代码不得覆盖或清理它。
- 发布流程是“从仓库构建 exe + `app\` 资源 → 放到任意本地运行时根目录运行”，源代码不进入运行时目录，运行时目录不被 git 跟踪。详细清单见仓库的 `docs\local-files.md`。

## Risks / Trade-offs

- [重写引擎引入回归] → 建立逐项对照表（启动顺序、超时、探活条件、停止策略、环境变量、日志重定向），先用 exe 与 `db.ps1` 对同一组件反复交叉启停；旧脚本保留到回归通过。
- [配置行级改写破坏手工内容] → 每种文件格式一个 patcher，覆盖“键在行首/带缩进/带行内注释/键重复/键缺失/CRLF/无 BOM”用例；保存前做 diff 预览，写入用原子替换。
- [接管误判] → 归属判断以“可执行体位于当前根 + 版本探测成功”为准，而不是进程名；端口被外部进程占用一律显示冲突，绝不停止。
- [搬家时组件仍在运行] → 修复前强制检查并阻止，列出运行中的组件。
- [未签名 exe 触发 SmartScreen/AV] → 单文件自包含、带版本信息与图标；README 说明“更多信息 -> 仍要运行”；后续可选代码签名。
- [国内网络下载失败] → HTTPS 镜像列表 + 断点续传 + “本地 zip 安装”；校验始终以清单 SHA256 为准。
- [模板随版本漂移] → catalog 按版本绑定模板与动作；安装后强制冒烟，不把“解压成功”当“安装成功”。
- [自包含体积大] → 接受；提供 framework-dependent 构建配置供开发期快速迭代。
- [ES/MySQL 跨大版本数据不兼容] → 首版只允许同大版本替换；跨大版本明确拒绝，避免静默损坏数据。
- [长路径/中文/空格路径] → 安装前检查根路径长度与字符集，超限给出警告；所有子进程参数使用完整引号，避免 `%~dp0` 之外的手工拼接。
- [state.json 损坏] → 原子写 + 目录扫描重建；重建只恢复“已安装”事实，不猜测用户配置。

## Migration Plan

1. 在现有根目录旁构建并在同目录运行 exe；首次启动只扫描、不写入，确认四个组件版本识别正确。
2. 用 exe 接管，逐一交叉验证：启动、探活、内存读数、停止、端口冲突识别、日志入口，与当前面板结果一致。
3. 验证配置托管：读取当前值 → 修改一个内存键 → 手工确认仅目标行变化、注释保留 → 重启生效 → 改回原值。
4. 验证搬家：停止全部 → 复制整个目录到新路径 → 启动 exe → 确认修复清单 → 应用 → 四个组件可正常启动（复制而非移动，失败可切回）。
5. 验证安装：删除 `erlang\` 或某个组件目录（先备份）→ 用本地 zip 安装 → 冒烟通过。
6. 切换快捷方式指向 exe，更新 README；旧面板保留一个周期后删除。
7. 回滚：旧脚本与旧配置未被 exe 修改前可直接切回；配置已改写时，用 `_downloads` 旁的备份或 git（若纳入版本管理）恢复。

## Open Questions

- 是否在首版提供 `status --json` 供脚本消费（不影响既有规格，可后续补）。
- 应用自身是否需要更新检查（当前明确不做）。
- 未来增加组件时，是否需要把 `ComponentDescriptor` 外置为插件（当前保留代码内结构，不承诺插件机制）。
