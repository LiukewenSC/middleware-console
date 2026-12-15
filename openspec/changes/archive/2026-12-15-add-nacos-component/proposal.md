# Proposal

## Why

本地开发已开始需要注册发现与配置中心（Nacos），但它目前在管理器之外：Java 环境、安装目录、端口、单机/集群模式和存储方式都要手工维护，与现有四个组件的绿色启停、托管配置和一键安装体验不一致。`add-portable-devcenter` 当时明确预留了清单结构但不新增第五个中间件；本次在其通用框架（组件描述符、清单驱动安装、进程监督、托管配置）上增量接入 Nacos，让它成为与现有组件同一套使用方式的第五个服务组件，同时不改动已在使用中的四个组件的行为与安装。

## What Changes

- **新增 Nacos 组件（目标版本 3.3.1，提案时点的最新稳定版）**：清单条目声明版本、HTTPS 下载源（含镜像）、SHA256、解压布局与期望可执行文件 `nacos/bin/startup.cmd`；支持在线安装与本地 zip 安装、修复、移除和既有目录接管，流程与现有组件一致（预检、校验、暂存解压、布局校验、落位、写配置、冒烟验证）。
- **Java 运行时从环境变量解析**：官方包不自带 JDK。本程序 SHALL 按 `JAVA_HOME`（兜底 PATH 上的 `java.exe`）解析 Java，探测主版本 ≥17 才允许安装与启动，不满足时在预检/启动前明确报错并指引设置 `JAVA_HOME`；本变更**不**自动下载 JDK（已知限制，见 Impact）。
- **只支持单机模式**：启动强制 `-m standalone`（堆默认 512m，而非集群模式的 2g），永不进入集群模式；提供启动/停止/重启/状态与健康探活，接管后 GUI 与 CLI 均可操作。
- **页面托管配置**：JVM 堆（MB）、服务端口（默认 8848）、控制台端口（默认 8080）、存储类型枚举（Derby 默认 / MySQL）、数据库名（默认 `nacos`）、MySQL 用户名/密码文本、自动创建数据库枚举（默认开）。配置文件仍是唯一真源，界面只改写托管键。
- **存储可选 Derby 或 MySQL**：Derby 为单机内置存储，默认启用且数据位于 `nacos\data\`；选 MySQL 时，模板默认回填本工程 MySQL 的连接信息（端口读 `mysql\my.ini`，缺失时 3306；账号 `root/root`；库名为页面所选数据库名），JDBC URL 由页面键拼装/同步。修复（repair）时 SHALL 保留 `nacos\data\`，不得清空 Derby 数据。
- **自动建库（仅 MySQL 模式，开关可关）**：Nacos 启动前若开关开启，程序 SHALL 连接页面配置的 MySQL，执行建库（不存在时，字符集与本工程 MySQL 基线一致），并在核心表缺失时导入官方 `conf\mysql-schema.sql`（官方脚本不保证幂等，故先查后导，不覆盖既有表与数据）；连接失败快速报错，不耗到启动超时。开关关闭时跳过，退回手工建库导表。自动建库不自动拉起本工程 MySQL，也不在安装阶段执行（安装冒烟走默认 Derby）。
- **官方配置保真接入**：不整文件覆盖官方 `conf\application.properties`，仅通过现有保真改写改托管键；安装时为本实例生成非空的 auth identity 与 token secret（为空会让 `startup.cmd` 卡在交互输入）。进程归属判定对外部 `java.exe` 改用 pid 文件（启动时间戳）与命令行含 `nacos-server.jar` 路径的组合判定，隔离在 Nacos 分支，不改变其他组件判定。
- **生命周期顺序**：Nacos 纳入“全部启停”——启动顺序置于现有组件之后、停止顺序置于现有组件之前（MySQL 存储模式下先停 Nacos 再停 MySQL）。
- **验证隔离**：仅在新建隔离运行时（`runtime\nacos-test-runtime` 副本）安装并验证 Nacos（安装、启停、探活、登录、改配置重启、存储切换的配置生成与自动建库路径）；现有四个组件不重装、不改配置、不改行为，在用运行时（`C:\Java\DB`、`runtime\test-runtime`）不触碰。
- **不包含**：集群/高可用、多节点、Nacos 集群端口规划、自动下载 JDK、自动创建 MySQL 用户、内置 MySQL 之外的数据迁移、自启/服务注册。

## Capabilities

### New Capabilities

- `nacos-component`: Nacos 作为受管服务组件的完整行为——清单驱动安装与接管、外部 Java 运行时解析与兼容性校验、单机模式启停与健康探活、Derby/MySQL 存储选择与页面回填、MySQL 自动建库与导表、托管配置（堆/端口/存储/库名/账号/自动建库开关）与 auth 密钥生成、Derby 数据在修复时保留。

### Modified Capabilities

- 无。主 specs 尚未随 `add-portable-devcenter` 同步（`openspec list --specs` 为空），通用能力（component-provisioning、service-control、runtime-config 等）要求仍由该在途变更承载且本次不改变其要求；本变更仅新增 `nacos-component` 能力并复用其框架。

## Impact

- **新增代码面**：`Core/Descriptors.cs`（组件描述符、托管键、新枚举）、`Core/Catalog.cs`（3.3.1 条目，版本/哈希/大小在下载实测后回填）、`Core/Templates.cs`（Nacos 配置生成与密钥）、`Core/LaunchScripts.cs`（JAVA_HOME 与堆注入、standalone 启动）、`Core/Supervisor.cs`（健康探活、归属判定、启动前 Java/自动建库校验）、`Core/ProcessNative.cs`（jar 清单版本探测、Java 版本探测）、`Core/Provisioner.cs`（安装预检、repair 保留数据目录）、`Core/AppEngine.cs` 与 `Cli/CliRunner.cs`（连接信息、别名 `nacos`）、页面文本型托管键编辑器（通用小增量）、`README.md` 与测试。
- **运行时布局**：根目录新增 `nacos\`（程序与 Derby 数据 `nacos\data\`、日志默认走 `nacos\logs\`）、`logs\nacos\`（控制台重定向）、`run\nacos.pid`；MySQL 模式数据存入页面所选数据库（默认本工程 MySQL 的 `nacos` 库）。
- **端口**：服务 8848、控制台 8080（3.3.1 默认），派生 gRPC/raft 端口 9848/9849/7848 由 Nacos 按主端口推导；仍受现有保留端口与跨组件冲突检查约束。
- **依赖与边界**：运行机需 JDK 17+（经 `JAVA_HOME` 或 PATH 提供），无 JDK 时 Nacos 安装/启动被阻断并提示；不写注册表、不装服务、不改系统环境变量（仅在 Nacos 启动脚本子进程内设置）；不依赖本工程 MySQL 是否安装（Derby 默认独立可用），MySQL 模式下自动建库才需要所配 MySQL 可达。
- **兼容性**：对现有四组件无行为变更（描述符与清单均为新增；文本键编辑器为新分支）；“全部启停”序列新增 Nacos 一项。已知限制：不自动下载 JDK，Java 主版本超过 21 未经官方明确承诺、仅记录告警以待实测；MySQL 模式首次启用需所配 MySQL 在运行，关闭自动建库时需手工建库导表。
