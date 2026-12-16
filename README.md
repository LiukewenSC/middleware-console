# middleware-console ｜ 中间件管理

一个 Windows 本地开发中间件管理器：把 **MySQL / Redis / RabbitMQ / Elasticsearch / Nacos** 的下载安装、绿色启停、端口与内存配置、日志与状态，收敛到单个自包含程序 `MiddlewareConsole.exe` 里。免安装、免预装 .NET、不写注册表、不装系统服务——解压到任意可写目录即可用，关窗默认藏进托盘，组件继续运行。

![首页总览：本地开发环境运行状态](assets/home.png)

*首页总览：MySQL、Redis 运行中，RabbitMQ / Elasticsearch / Nacos 尚未安装，可按需逐个安装、启停。*

## 管理哪些中间件（默认端口与账号）

下表为内置默认清单（`app\catalog.json`）的版本与全新安装生成的默认配置（默认连接地址均为 `127.0.0.1`，仅供本机开发，其中 MySQL / Redis / RabbitMQ / Elasticsearch 还显式只绑回环）；端口和资源配置都可在对应组件页修改，保存后重启组件生效。

| 组件 | 版本（默认清单） | 用途 | 默认端口 | 默认账号 | 连接信息 |
|---|---|---|---|---|---|
| MySQL | 8.4.13 | 关系数据库 | `3306` | `root` / `root` | `jdbc:mysql://127.0.0.1:3306/test`（安装时已建 `test` 库，`utf8mb4`） |
| Redis | 8.12.1（MSYS2 Windows 构建） | 内存缓存 | `6379` | 无密码 | `redis://127.0.0.1:6379/0`，共 16 个 DB（0–15），开启 AOF |
| RabbitMQ | 4.4.1（依赖 Erlang/OTP 28.5.0.10） | 消息队列 | `5672`（AMQP）、`15672`（管理台） | `guest` / `guest`¹ | `amqp://guest:guest@127.0.0.1:5672/`，管理台 `http://127.0.0.1:15672` |
| Elasticsearch | 8.19.2（自带 JDK，单节点） | 搜索引擎 | `9200`（HTTP）、`9300`（transport） | 无认证² | `http://127.0.0.1:9200`，集群名 `local-dev` |
| Nacos | 3.3.1（单机模式） | 注册发现与配置中心 | `8848`（服务）、`8080`（控制台） | 用户名 `nacos`，密码首次打开控制台时在向导中自设³ | 服务 `http://127.0.0.1:8848/nacos`，控制台 `http://127.0.0.1:8080/` |

¹ `guest/guest` 只在新建数据库时生效，且默认仅限本机登录，与只绑回环地址配套。安装 RabbitMQ 时其 Erlang 运行时依赖会一并装好（共 6 个可下载包），Erlang 本身不能单独启停。

² 单节点模式下已关闭 X-Pack 安全认证（`xpack.security.enabled: false`），无账号体系。

³ Nacos 官方包不自带 JDK，需本机已有 JDK 17+（经 `JAVA_HOME` 或 PATH 解析），本程序不会自动下载 JDK；无合格 Java 时仅 Nacos 不可用，其他组件不受影响。默认存储为内置 Derby；也可切换为 MySQL（默认回填本工程的 `127.0.0.1:3306/nacos`、`root/root`，可填远程 MySQL 并自动建库），切换在 Nacos 页完成。

低占用默认基线：MySQL 缓冲池 64M 且 `performance_schema=OFF`、关 X Plugin；Redis `maxmemory 128mb` 是上限、空闲不占满；RabbitMQ 内存水位 256MiB；Elasticsearch 与 Nacos 堆默认均为 512m（`-Xms` 与 `-Xmx` 同值）。首页与底部状态栏实时显示运行中数量、每组件工作集和预计空闲总占用。

## 快速开始

1. **下载**：到 [Releases](https://github.com/LiukewenSC/middleware-console/releases) 取最新版，按下表「产物区别」选绿色版或安装版、精简版或自带组件包版。
2. **放置**：绿色版解压到任意**可写**目录（建议不要放 `Program Files`），安装版双击安装即可改目录；运行根目录就是 exe 所在目录，程序、数据（`data\<组件>\`）、日志（`logs\`）都在其中，整目录拷走即可迁移。
3. **安装与启动**：双击 `MiddlewareConsole.exe` 打开面板，在首页点「安装」下载组件（SHA256 校验后自动生成配置、初始化并冒烟验证；也可选本地 zip 安装），然后「启动」或「全部启动」。端口/内存等托管配置在对应组件页修改，保存时只改写配置文件中对应键，重启后生效。

此外还提供托盘与单实例（重复双击唤起已有窗口）、搬家路径修复（移动整个运行时后按提示修复配置中的旧路径），以及完整 CLI：`status` / `start` / `stop` / `restart` / `install` / `repair` / `remove` / `repair-paths`，详见[技术文档](docs/technical-readme.md)。

## 源码构建

前置：Windows + .NET 10 SDK（目标 `net10.0-windows` / WinForms，`win-x64` 单文件自包含发布，目标机无需预装运行时）。

**一键构建（推荐）**：直接双击仓库根目录的 **`build-all.cmd`**。它内部转调 `scripts\build-all.ps1` 并把额外参数原样透传，不再需要手敲那串 PowerShell 命令，常用可选参数例如：

```text
build-all.cmd -SkipBundledDownloads
build-all.cmd -SkipInstaller
```

版本号默认取最近的 git 标签（如 `v1.1.0` → `1.1.0`，取不到回退 `1.0.0`），产物输出到 `artifacts\build\<版本号>\` 并附 `SHA256SUMS.txt`；NSIS 不在 PATH 时脚本会自动下载便携版到 `artifacts\tools\`（不入仓）。推送版本标签 `v*` 也会由 GitHub Actions 用同一脚本自动构建并发布 Release。

### 产物有哪些及区别

| 产物 | 形态 | 是否预带组件包 |
|---|---|---|
| `MiddlewareConsole-<版本>-portable.zip` | 绿色版（约 48 MB，只有 exe + 清单） | 不带，首次安装各组件时在线下载 |
| `MiddlewareConsole-<版本>-portable-bundled.zip` | 绿色版自带镜像（约 1.27 GB） | 带全部 6 个组件 zip（按清单 SHA256 校验，离线可装） |
| `MiddlewareConsole-<版本>-setup.exe` | 安装版（NSIS，每用户安装、可改目录、带桌面/开始菜单快捷方式和卸载程序，卸载默认保留数据） | 不带，在线按需下载 |
| `MiddlewareConsole-<版本>-setup-bundled.exe` | 安装版自带镜像 | 带，离线可装 |

选型简记：日常联网机器选绿色精简版最轻；内网/离线或分发给他人一次装齐，选 bundled 版；想要快捷方式与卸载入口才需要安装版。大小为当前构建的近似值，以构建输出为准。

开发时验证：`dotnet test middleware-console.slnx` 跑单元与集成测试（配置保真改写、安装回滚、搬家修复、进程归属、CLI 别名等）；更细的构建参数、清单维护与已知限制见[技术文档](docs/technical-readme.md)，仓库与本地运行时的文件边界见[本地文件说明](docs/local-files.md)。

## 注意事项

- 默认账密与关闭的安全认证只是为了本机开发省事，默认连接都走回环地址；不要在不可信网络上改绑对外地址后沿用默认口令。MySQL 的 `root/root`、RabbitMQ 的 `guest/guest` 都建议首次使用后自行改密。
- exe 未签名，从网络下载后首次运行可能触发 SmartScreen，按提示放行即可。
- 不支持跨大版本升级中间件（数据格式可能不兼容）；同大版本修复/重装会保留 `data\` 与已有配置。
- 本程序不做应用自更新、不写注册表、不装服务、不设自启；介意“自动下载”的话，选 bundled 产物即全程离线。
