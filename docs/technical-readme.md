# middleware-console / 中间件管理

本地开发环境中间件管理器：把 MySQL / Redis / RabbitMQ / Elasticsearch / Nacos 的绿色启停、组件安装、内存与端口配置、日志与状态，收敛到一个可双击运行的 Windows 原生程序 `MiddlewareConsole.exe` 里。

本仓库是**代码与规格的唯一来源**。它不包含任何中间件程序本体、数据、日志或下载包——那些是每台机器各自的本地运行时文件，见 [本地文件说明](local-files.md)。

## 当前状态

- OpenSpec change 的规划与主体实现已完成（change 名 `add-portable-devcenter` 为历史命名）：单 exe、GUI + CLI、组件安装/接管/修复/移除、托管配置、搬家修复、托盘与单实例。
- 已在隔离运行时 `runtime\test-runtime` 完成四组件安装、启停、配置保存、复制目录后的路径修复等端到端验证；`dotnet test` 132 项通过。
- Nacos 已在独立隔离运行时 `runtime\nacos-test-runtime` 完成安装、启停、登录、修复保留数据与 MySQL 自动建库的端到端验证。
- 旧的 PowerShell 实现保存在 `legacy\` 作参照；当前在用的 `C:\Java\DB` 运行时未被本仓库改动。
- 尚未完成：代码签名、跨大版本升级、应用自更新（见“已知限制”）。

## 仓库结构

```
middleware-console\
  docs\local-files.md          本地文件边界说明（先读这个）
  legacy\                      旧 PowerShell 实现（只读参照，不再演进）
  openspec\                    规格与 change
  scripts\
    publish.ps1                构建并产出分发包（exe + app\catalog.json）
    run-cli.ps1                启停类 CLI 验证（start /wait，只等 exe 本身）
    run-cli-capture.ps1        需要捕获输出的 CLI 验证（status/install/repair 等）
    gui-capture.ps1            只抓 中间件管理 窗口（PrintWindow）
  src\MiddlewareConsole\             C# / .NET 10 WinForms 主程序
  tests\MiddlewareConsole.Tests\     xUnit 单元与集成测试
  runtime\                     本地联调运行时（gitignored）
```

## 构建、测试与发布

```powershell
dotnet build middleware-console.slnx
dotnet test  middleware-console.slnx
```

最省事的发布构建是双击仓库根目录的 `build-all.cmd`（内部转调 `scripts\build-all.ps1`，额外参数原样透传，如 `build-all.cmd -SkipBundledDownloads`，无需再手敲 PowerShell 长命令；版本号默认取最近 git 标签，取不到回退 `1.0.0`）。只需要绿色版单包时，底层 `scripts\publish.ps1` 产出 `artifacts\dist`（exe + app\catalog.json）和 `artifacts\MiddlewareConsole-<version>-win-x64.zip`，同样可传 `-Version` 覆盖。

发布为 .NET 10 单文件自包含 exe（win-x64，非裁剪，约 123MB），目标机不需要预装 .NET 运行时。

### 一键构建 4 个分发版本

双击根目录 `build-all.cmd` 即可（可选参数经它透传给 `scripts\build-all.ps1`）：`-SkipBundledDownloads`（不预下载组件包）、`-SkipInstaller`（不构建安装版）、`-MakensisPath <makensis.exe>`，也可用 `-Version` 覆盖版本号。

产物在 `artifacts\build\<Version>\`，并附 `SHA256SUMS.txt`：

| 产物 | 形态 | 预下载组件包（_downloads） |
|---|---|---|
| `MiddlewareConsole-<Version>-portable.zip` | 绿色版（约 48MB） | 不带，在线按需下载 |
| `MiddlewareConsole-<Version>-portable-bundled.zip` | 绿色版自带镜像（约 1.27GB） | 带全部 6 个组件 zip（按 catalog SHA256 校验，离线可装） |
| `MiddlewareConsole-<Version>-setup.exe` | 安装版（NSIS，每用户安装、可改目录、桌面/开始菜单快捷方式、卸载默认保数据） | 不带 |
| `MiddlewareConsole-<Version>-setup-bundled.exe` | 安装版自带镜像 | 带 |

NSIS 不在 PATH 时脚本会自动下载便携版到 `artifacts\tools`（不入仓）。

### GitHub Releases 自动构建

推送版本标签 `v*`（如 `git tag v1.0.0 && git push origin v1.0.0`），或在 Actions 里手动触发 `Release` 工作流并填写版本号，工作流（`.github/workflows/release.yml`，windows-latest）会调用同一构建脚本产出 4 个版本与 `SHA256SUMS.txt`，并自动创建对应 Release 页。

## 运行

把分发包解压到任意**可写**目录（不要放 `Program Files`），双击 `MiddlewareConsole.exe`：

- 无参数：打开控制面板。
- 带参数：CLI 模式，输出到当前控制台并返回退出码（成功 0，失败 1）。

首次运行会在 exe 所在目录创建运行时布局，并按“未安装”展示五个组件：

```
<运行时>\
  MiddlewareConsole.exe
  app\catalog.json  app\state.json  app\ui-settings.json
  mysql\ redis\ rabbitmq\ erlang\ elasticsearch\ nacos\
  data\ logs\ run\ _downloads\ _staging\
```

界面按“首页 + 中间件页 + 设置”组织：

- **首页**：只展示总览——每个中间件的名称/版本、连接串、运行状态与内存，以及「启动/停止」「配置」入口和全部启停。不放内存/端口等配置项。
- **MySQL / Redis / RabbitMQ / Elasticsearch / Nacos**：每个中间件一个独立页。头部是该组件的启动/停止/重启、安装/修复/移除、日志/数据/程序目录；下面是连接信息（可复制）、该组件的托管配置（内存、策略、端口，支持保存/保存并重启）和日志与诊断。
- **设置**：根目录、关闭窗口行为（隐藏到托盘/直接退出）、根目录外状态说明（Erlang cookie、快捷方式）和关于信息。

安装/修复时可以选择「在线安装」或「本地 zip 安装」；配置只改当前中间件自己的键，不再有全局“资源配置”页。

关闭窗口默认隐藏到托盘，组件继续运行；再次双击 exe 会唤起已有窗口（单实例）。托盘菜单包含显示面板、启动全部、停止全部、退出。

## CLI

```text
MiddlewareConsole.exe                       打开控制面板
MiddlewareConsole.exe status                查看状态、版本、端口、账号、连接串、内存
MiddlewareConsole.exe start <target>        启动组件
MiddlewareConsole.exe stop <target>         停止组件
MiddlewareConsole.exe restart <target>      重启组件
MiddlewareConsole.exe install <id> [--file <本地zip>]
MiddlewareConsole.exe repair <id> [--file <本地zip>]
MiddlewareConsole.exe remove <id> [--with-data] [--with-logs]
MiddlewareConsole.exe repair-paths          修复搬家后的路径配置
```

目标别名：`mysql`、`redis`、`rabbitmq`（也接受 `rabbit` / `mq`）、`es`（也接受 `elasticsearch`）、`nacos`、`all`。安装/修复/移除同样接受这些别名（`all` 不是可安装 id；`erlang` 不能单独启停，但可单独安装），id 为 `mysql` / `redis` / `rabbitmq` / `es` / `nacos`（RabbitMQ 会自动处理 Erlang 依赖）。

## 安装与接管

- **在线安装**：`install <id>` 从 `app\catalog.json` 的 HTTPS 源下载，按 SHA256 校验后解压到 `_staging`、校验布局、落位、生成配置、执行组件初始化，最后启动→探活→停止做冒烟验证。
- **本地安装**：`install <id> --file <zip>`，跳过下载但同样校验 SHA256、解压、初始化和冒烟；RabbitMQ 的 Erlang 依赖会优先在同一目录查找同名 zip。
- **接管现有安装**：首次运行扫描根目录，以“可执行体存在 + 版本探测成功”为准登记，不下载、不改写现有配置。CLI 的 `status` 会显示识别到的版本。
- **修复**：`repair <id>` 重新落位程序文件，保留 `data\` 和已有配置；配置在替换前从旧目录复制回来（JVM options 的 BOM 会被清理）。
- **移除**：默认只删程序目录；`--with-data` / `--with-logs` 才删数据/日志，GUI 中删数据需要输入组件名二次确认。

组件专属初始化：

| 组件 | 初始化 |
|---|---|
| MySQL | `--initialize-insecure`，起一次实例设置 `root/root`、创建 `test` 库，再优雅关闭 |
| Redis | 生成 `db.conf`（AOF、128MB 上限、只绑本机） |
| RabbitMQ | 生成 `rabbitmq.conf` / `enabled_plugins` / `rabbitmq-env-conf.bat`；Erlang 依赖一并安装 |
| Elasticsearch | 生成 `elasticsearch.yml` 与 `heap.options`（默认 512m），并创建 ES_HOME 下的 `logs\` |
| Nacos | 保真改写官方 `application.properties` 的托管键并生成本实例的 auth identity/token secret，写 sidecar `middlewareconsole.ini`（堆/库名/自动建库）；MySQL 连接默认回填本工程 MySQL 信息 |

## 托管配置

配置文件是唯一真源：界面每次打开都从文件解析，保存时只改写托管键所在行，保留注释、顺序、缩进、编码与换行风格；键缺失时追加到文件末尾的标记块。唯一例外是 `heap.options`——JVM 参数解析器不接受 UTF-8 BOM，保存时始终去除。

| 组件 | 托管键 | 文件 | 默认 |
|---|---|---|---|
| MySQL | `innodb_buffer_pool_size` | `mysql\my.ini` | 64M |
| MySQL | `performance_schema` | 同上 | OFF |
| MySQL | `port`（[mysqld] 与 [client] 同步） | 同上 | 3306 |
| Redis | `maxmemory` / `maxmemory-policy` | `redis\db.conf` | 128mb / allkeys-lru |
| Redis | `port` | 同上 | 6379 |
| RabbitMQ | `vm_memory_high_watermark.absolute` | `rabbitmq\rabbitmq.conf` | 256MiB |
| RabbitMQ | `listeners.tcp.default` / `management.tcp.port` | 同上 | 5672 / 15672 |
| Elasticsearch | `-Xms` / `-Xmx`（强制同值） | `elasticsearch\config\jvm.options.d\heap.options` | 512m |
| Elasticsearch | `http.port` | `elasticsearch\config\elasticsearch.yml` | 9200 |
| Nacos | `heap.mb`（sidecar，非官方键） | `nacos\conf\middlewareconsole.ini` | 512m |
| Nacos | `nacos.server.main.port` / `nacos.console.port` | `nacos\conf\application.properties` | 8848 / 8080 |
| Nacos | 存储类型 `derby`/`mysql`、MySQL 主机/端口、数据库名、MySQL 用户/密码、自动创建数据库 | 同上 + sidecar | derby / 127.0.0.1 / 3306 / nacos / root / root / true |

Nacos 专项说明：

- 只支持 standalone 单机模式。官方包不自带 JDK，程序从 `JAVA_HOME`（兜底 PATH 的 `java.exe`）解析，必须为 JDK 17+，不满足时安装预检与启动都会明确报错；不会自动下载 JDK，Java 主版本超过 21 未验证、仅告警。
- 存储默认 Derby（数据经程序内 `nacos\data\` 联接落到根目录 `data\nacos\`，与其他组件一样整目录拷贝即可迁移，修复不丢数据）；切换到 MySQL 后，连接信息默认回填本工程 MySQL（主机 `127.0.0.1`、端口读 `mysql\my.ini`），主机、端口、数据库名、用户、密码都可在页面改，JDBC URL 由页面键同步拼装，远程 MySQL 直接填远程主机/端口即可。自动建库开启时，首次启动会连上所配 MySQL（本地或远程）建库并在核心表缺失时导入官方 schema，已有表不重复导入；移除 Nacos 不会删除外部数据库。旧安装（数据还在 `nacos\data\`）执行一次修复即迁入 `data\nacos\`。
- 服务端口 8848、控制台端口 8080（派生 9848/9849/7848 由 Nacos 推导）。首次打开控制台需初始化管理员密码（用户名 `nacos`，密码由你在向导中设定）。页面「预计空闲占用」中 Nacos 堆按 ≈290MB 基线 + 堆大小估算（512m 堆实测稳态工作集约 805MB）。
- 进程归属：Nacos 使用系统 JDK 的 `java.exe`（不在根目录内），程序以 pid 文件与命令行包含 `nacos-server.jar` 路径认领实例，不会误停 Elasticsearch 的 Java 进程。

所有托管键统一要求重启对应组件后生效；界面会提示“需重启”，并提供“保存并重启受影响组件”。保存前校验范围与组件约束（ES 堆同值、MySQL 缓冲池为 1MB 整数倍等），并检查目标端口是否被占用。

每个中间件页底部的“预计空闲占用”按实测稳态基线估算：MySQL ≈ 缓冲池 + 86MB 固定开销、Redis ≈ 13MB（`maxmemory` 是上限，空闲时不会占满）、RabbitMQ ≈ 水位 × 0.28 + 33MB、ES ≈ JVM 堆 + 约 365MB（含启动器 JVM、元空间、代码缓存、堆外内存等）、Nacos ≈ JVM 堆 + 约 290MB；只统计已安装组件，超过本机内存 50% 时警告。全局底栏同时显示运行中数量、合计工作集与总估算；合计工作集是各组件自身所有进程（含 ES 启动器、MySQL 父子进程）当前实际占用，刚启动时会从几十 MB 随 JVM/InnoDB/Erlang 预热上升到稳态。

## 根目录与搬家

- 根目录 = exe 所在目录，所有路径由它推导；不依赖当前工作目录、环境变量或注册表。
- `app\state.json` 记录上次解析到的根路径。启动时若与当前路径不一致，进入“目录已移动”状态，列出受影响文件/行/旧值→新值，确认后重写；拒绝则进入只读模式（可查看/停止，禁止启动、安装、保存配置）。
- 修复前必须停止全部组件（运行中改 `datadir` / `path.data` 有数据风险）；修复会清理 `run\*.pid` 与旧的 `*-launch.cmd`。
- 已验证流程：停止全部 → 复制整个运行时到新路径 → `status` 看到“根路径待修复” → `repair-paths` → 组件从新路径正常启动。`status` 只读查看，`stop` 始终允许（避免“要修复必须先停、但停被拒绝”的死锁）。
- 根目录外状态：Erlang cookie 已实测通过 `RABBITMQ_ERLANG_COOKIE` 收敛到 `app\erlang-cookie\.erlang.cookie`，本程序启停时以该值为准；`%USERPROFILE%\.erlang.cookie` 可能仍被 Erlang 维护，旧脚本直启时读它，两处应保持一致。桌面/任务栏快捷方式属于用户外壳，不入仓。
- **同机多个环境**：RabbitMQ 默认节点名是 `rabbit@localhost`，同一台机器上第二个同名节点会因 epmd 冲突直接启动失败。新安装会用根路径哈希生成 `rabbit_dbdev_<hash>@localhost`，因此旧的 `C:\Java\DB` 和新的运行时可以同时跑；旧安装如果仍是 `rabbit@localhost`，启动前会快速检查 epmd 并给出明确提示，不再干等 120 秒。切换节点名不会自动迁移 Mnesia 数据，旧队列仍在旧节点名对应的数据目录里。

## 测试

- `dotnet test`：134 项，覆盖配置保真改写（BOM/CRLF/行内注释/缺键/重复键）、保存校验、ES 堆同步、目录搬家计划、下载续传、zip-slip 防护、安装回滚、磁盘预检、进程归属、日志轮转、CLI 别名、RabbitMQ 独立节点名、状态文件损坏识别、catalog 校验，以及 Nacos 的清单合并、Java 版本解析、jar 清单版本探测、Text/远程端口托管键与 JDBC URL 同步、模板密钥、归属判定与批量保存同文件多键。
- 隔离运行时 `runtime\test-runtime`：四个组件均已安装并完成启停/配置/搬家验证，可直接试用；该目录已 gitignore，可随时删除。
- 端到端已覆盖：本地 zip 安装（Redis/MySQL/Erlang+RabbitMQ/ES）、冒烟验证、修复保留配置、GUI 首页/中间件页启停、单实例与托盘唤起、每组件配置保存、搬家修复、分发包在空目录自举。

## 已知限制

- exe 未签名，首次从网络获取时可能触发 SmartScreen/AV；属于个人绿色工具，按提示放行即可。
- 不支持跨大版本升级（ES/MySQL 数据格式可能不兼容）；同大版本修复/重装保留数据。
- Nacos 依赖外部 JDK 17+（`JAVA_HOME` 或 PATH），官方包不自带且本程序不自动下载；无合格 Java 时 Nacos 不能安装/启动，其他组件不受影响。MySQL 存储模式下自动建库需所配 MySQL 可达且 mysql 客户端可用（本工程 MySQL 自带），关闭自动建库则需手工建库导表。
- 不提供应用自更新、崩溃上报、遥测；不写注册表、不装服务、不设自启。
- 托盘菜单本身未做自动化点击测试；其动作与主界面按钮走同一套引擎方法。

## 本地文件边界

源码与规格只在本仓库；组件程序、`data\`、`logs\`、`run\`、`_downloads\`、`_staging\`、`app\state.json`、`app\ui-settings.json` 与发布产物都是本地运行时文件，已被 `.gitignore` 排除。判断标准：删除后能否由仓库重新生成；数据除外，只能靠备份恢复。详见 [local-files.md](local-files.md)。
