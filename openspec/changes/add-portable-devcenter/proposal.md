# Proposal

## Why

当前环境已经把 MySQL / Redis / RabbitMQ / Elasticsearch 做成了纯绿色、只绑本机的开发环境，但它的入口仍是「快捷方式 -> bat -> vbs -> 隐藏 PowerShell」，状态靠 1.5 秒端口轮询，组件靠手工解压和手改配置，内存调优分散在四个文件里，端口和账号在 `db.ps1`、`db-panel.ps1` 与各配置文件三处重复。结果是：它看起来不像一个程序，装第二个组件要照 README 手工做，调内存要直接改 ini，改端口要同步改三处，而 `C:\Java\DB` 又硬编码在 MySQL / Redis / ES 的配置里，整个目录一搬就失效。

这套环境本身是验证过的，值得保留；需要的是把它升级成一个「双击即用的开发者本地中间件管理器」，而不是重做一套新的中间件方案。

## What Changes

- **新增单文件桌面程序** `MiddlewareConsole.exe`：无参数启动图形面板，带参数等价于现有命令行（`start/stop/restart/status`），替代 `.lnk`、`.bat`、`.vbs`、`.ps1` 作为日常入口。**BREAKING**：默认启动方式从快捷方式改为 exe。
- **将启停引擎从 PowerShell 迁移到进程内 C#**：保留现有全部已验证行为（隐藏启动、脱离终端、优雅停止、就绪探活、静态进程识别、ES 控制台重定向、RabbitMQ 环境变量预置），但改为结构化状态与进度，而不是解析子进程输出。
- **新增组件清单与一键安装**：清单声明版本、下载地址、SHA256、解压布局、配置模板与安装后动作；支持下载续传、校验、失败回滚、冒烟测试；缺失组件在界面上显示「安装」而不是只报错。
- **新增既有环境接管**：首次运行扫描根目录，识别已经存在的四个组件与版本并登记，不重新下载、不覆盖现有手工调优的配置文件。
- **新增托管配置项**：界面只负责少量核心键（MySQL 缓冲池、Redis 数据上限、RabbitMQ 内存水位、ES 堆、端口），其余配置仍由各组件自己的配置文件负责；配置文件是唯一真源，界面读取现值、只改写托管行。
- **新增资源视图**：以「预计空闲占用 + 本机内存」的方式展示内存分配，提供省内存/默认/性能预设，并支持应用后重启。
- **新增根路径快照与搬家修复**：以 exe 所在目录为根，记录上次绝对路径；检测到整个目录被移动后，列出并重写受影响的路径配置，使「程序在哪，数据就在哪」在搬家后依然成立。
- **分离代码仓库与本地运行时**：源码与规格迁入新仓库 `C:\Users\kewen\Projects\middleware-console`（旧 PowerShell 实现保存在 `legacy\` 作参照）；当前在用的 `C:\Java\DB` 降为纯本地运行时示例，其程序目录、`data\`、`logs\`、`_downloads\` 与运行状态均为本地文件，不入仓、不随代码分发，详见仓库的 `docs\local-files.md`。
- **保留**：四个组件的版本选择、低内存调优基线、`data/`、`logs/`、`_downloads/` 的目录约定、关闭面板不停止服务的默认行为。
- **本次不包含**：高可用、集群、多机、开机自启、Windows 服务注册、把配置上云；也不新增第五个中间件（清单结构预留，但不在本次承诺范围）。

## Capabilities

### New Capabilities

- `app-shell`: 单 exe 桌面外壳——启动方式、单实例、原生窗口与系统主题、托盘、窗口状态记忆、GUI/CLI 双模式。
- `service-control`: 组件生命周期——启动、停止、重启、状态与健康探测、进程归属判断、端口冲突、日志打开、全部启停。
- `component-provisioning`: 组件清单与供应——版本与依赖声明、下载与校验、解压与落位、组件专属初始化、冒烟测试、既有安装接管、修复与移除。
- `runtime-config`: 托管配置——核心键的定义与范围、配置文件的读写与保真、资源视图与预设、应用与重启、配置变更后的状态一致性。
- `portable-root`: 绿色根目录——根 = exe 目录、目录布局、路径注入、搬家检测与修复、根目录外的残留状态。

### Modified Capabilities

无（项目此前没有 spec）。

## Impact

- **新增**：`MiddlewareConsole.exe` 及其工程（C# / .NET 10 WinForms，单文件自包含）、`app\catalog.json`、`app\templates\<id>\` 配置模板、`.dbroot` 路径快照。
- **修改**：`mysql\my.ini`、`redis\db.conf`、`elasticsearch\config\elasticsearch.yml`、`elasticsearch\config\jvm.options.d\heap.options`、`rabbitmq\rabbitmq.conf` 中的托管键由界面改写；`README.md` 的入口、安装、配置与重置章节需重写。
- **移除/降级**：`db-panel.ps1`、`db-panel.vbs`、`db-panel.bat`、`数据库控制面板.lnk` 由 exe 取代；`db.ps1` 在功能对齐并回归通过前保留作参照，随后移除。**BREAKING**：依赖 `db.bat` / `db.ps1` 的外部脚本需改用 `MiddlewareConsole.exe <action> <target>`。
- **依赖**：无需管理员权限、无注册表写入、不安装 Windows 服务；构建机需 .NET 10 SDK（本机已有），运行机不依赖预装运行时（自包含单文件）。
- **数据**：现有 `data\` 不做迁移或格式转换；安装/接管只读写程序目录与配置的托管行。
- **仓库边界**：本机型目录（运行时根，如 `C:\Java\DB`）与代码仓库是两个概念：前者可以整目录搬家、删除即卸载，后者只版本化代码、规格、清单 schema 与配置模板；本地运行时文件通过 `.gitignore` 排除，误入安装包或仓库的体积不得随源码分发。
