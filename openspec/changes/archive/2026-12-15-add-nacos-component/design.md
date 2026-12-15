# Design

## Context

现有框架是声明式的：`Descriptors.Services` 驱动 GUI 页面、状态快照、配置加载与接管扫描；`Catalog` 驱动下载/校验/解压/落位/冒烟；`Templates`、`LaunchScripts`、健康检查与版本探测按组件 id 分发。由此新增组件的主体是增量注册，但 Nacos 与现有四件套有三个本质差异：(1) 官方包不自带 JDK，`java.exe` 在根目录之外，现有“按 exe 路径认领进程”逻辑失效；(2) 官方 `application.properties` 是庞大的 stock 配置，只能保真改托管键、不能整文件覆盖，auth 密钥为空还会让 `startup.cmd` 卡在交互输入；(3) 单机默认 Derby 数据在程序目录 `nacos\data\` 内，与现有“数据在根 `data\`、repair 整目录替换”的假设冲突。动机与范围见 proposal.md，行为契约见 specs/nacos-component/spec.md。

## Goals / Non-Goals

**Goals:**

- 以最小增量接入 Nacos 3.3.1，复用安装、启停、托管配置、搬家修复的通用流程；
- 外部 Java（JAVA_HOME 优先）兼容性在安装预检与每次启动时强制校验；
- Derby 默认独立可跑，MySQL 可选且可自动建库导表；
- 隔离验证：新运行时副本内只装 Nacos 完成端到端，现有组件与在用运行时不被触碰。

**Non-Goals:**

- 不自动下载/捆绑 JDK，不支持集群/高可用，不自动拉起本工程 MySQL；
- 不做外部旧 Nacos 的数据迁移或接管（根目录外安装不在接管扫描范围）；
- 不改动现有四组件的描述符、模板与启停语义（通用代码仅做向后兼容的增量扩展）。

## Decisions

### D1 描述符与清单条目

描述符：`Id=nacos`、`DirName=nacos`、`ExeRel=nacos/bin/startup.cmd`、`ProcessNames=["java"]`、`VersionKind=JarManifest`（新增）、`StartKind=NacosLaunchCmd`（新增）、`StopKind=TaskKillTree`、`HealthKind=NacosHealth`（新增）、`StartupTimeoutSec=120`、`DataRel=nacos/data`、`MainLogRel=logs/nacos/console.out.log`、`LogDirRel=nacos/logs`、`ConfigFiles=[nacos/conf/application.properties, nacos/conf/middlewareconsole.ini]`，别名 `nacos`，初始账号 `nacos/nacos`。远程派生端口 9848/9849/7848 由 Nacos 按主端口推导，不单独托管。
清单条目在实现第一步实测后回填：下载 3.3.1 zip 并核对顶层目录（`StripTopFolder`）、`bin/startup.cmd`、`conf/mysql-schema.sql`、`target/nacos-server.jar`，计算 SizeBytes/UnpackedBytes/Sha256；主源为 GitHub Release，备源为官方下载镜像（两源均在预检时验证可达性）。`Dependencies=[]`，MySQL 不是安装依赖；`PostInstallActions=["writeConfig","smokeTest"]`（冒烟走默认 Derby）。

### D2 Java 解析与启动注入

新增共享解析器（置于 `ProcessNative.cs` 的 `Proc` 附近，如 `JavaRuntime.Resolve()`），供 `Provisioner` 预检、`Supervisor` 启动校验、冒烟共用，返回值含 Java 路径、JAVA_HOME、主版本与错误说明。解析链：`JAVA_HOME` 环境变量（已设但 `bin\java.exe` 不存在 → 直接报错指出该路径，不静默回退 PATH 的可能旧版本）> PATH 中的 `java.exe`。版本探测执行 `java -version` 并解析首个版本号（兼容 `1.8` 写法），≥17 放行，>21 记录告警日志但不阻断，<17 报错含发现的路径与版本。每次启动重新解析（不缓存进程内结果），修改环境变量后下次启动生效，日志记录解析结果。
启动脚本保持纯 ASCII 且不内嵌 JAVA_HOME 绝对路径（绝对路径可能含中文，与现有 launch.cmd 的编码约束冲突）：`JAVA_HOME` 由子进程继承（启动器使用 Unicode 环境块，与进程内探测同源），脚本内兜底用 PATH 推导；脚本设置 `CUSTOM_NACOS_MEMORY=-Xms{H}m -Xmx{H}m -Xmn{H/2}m` 后调用 `startup.cmd -m standalone`，控制台输出重定向到 `logs\nacos\`，且 stdin 重定向到 NUL（官方脚本在 java 退出后有 `pause`，隐藏启动时会永久挂起并泄漏 launcher 进程，隔离实测发现后纳入）。PATH-only 兜底的批处理写法在隔离验证时实测定稿（见 Open Questions），规格行为不受影响。

### D3 外部 Java 的进程归属

`IsOurProcess` 增加可选 `commandLine` 参数的新重载（旧签名/旧单测不变）。描述符新增可选标记（命令行必须包含的相对片段，如 `nacos-server.jar`）：带标记组件的归属依次判定为——exe 路径在组件目录内（兼容）> 命令行包含 `<根>\nacos\<标记>`（规范化分隔符）> pid 文件精确命中（PID+启动时间戳已由调用方校验、进程名匹配）时兜底。命令行读取新增 `Proc.CommandLineOf(pid)`（NtQueryInformationProcess → PEB → ProcessParameters.CommandLine，x64 偏移；失败返回 null 走兜底）。`FindOwnedProcesses` 对带标记组件先用 pid 文件定位、避免每次快照都对全机 `java` 进程（含 IDE）读命令行。健康通过时的端口归属同样走命令行标记判定。收益：ES 的内部 `java` 命令行不含该片段，不会被误认；反之 Nacos 启动也不会误认 ES。

### D4 配置模板、密钥与 URL 同步

`Templates.WriteNacos` 不生成整文件：用现有保真文档（Ini 格式）在解压落位的 stock `conf\application.properties` 上改值。sidecar 文件 `nacos\conf\middlewareconsole.ini` 存放不属于官方配置的页面键（堆、自动建库、数据库名），与官方文件同属 `ConfigFiles`，repair 时一并保留。

| 托管键 | 文件 / 配置键 | 类型 | 默认 |
|---|---|---|---|
| nacos.heap | sidecar `heap.mb` | HeapMB（内存） | 512 |
| nacos.port | application.properties `nacos.server.main.port` | Port | 8848 |
| nacos.console-port | 同上 `nacos.console.port` | Port | 8080 |
| nacos.storage | 同上 `nacos.plugin.datasource-dialect.type` | Enum(derby/mysql) | derby |
| nacos.db.user | 同上 `nacos.plugin.datasource.db.user` | Text | root |
| nacos.db.password | 同上 `nacos.plugin.datasource.db.password` | Text（密码框） | root |
| nacos.db.name | sidecar `db.name` | Text（标识符正则） | nacos |
| nacos.db.auto-create | sidecar `db.auto-create` | Enum(true/false) | true |

全新安装时逐项写默认并生成密钥：identity 键值与 token secret（32 随机字节 Base64）用密码学随机源生成，唯写一次（repair 时仅当现值缺失/为空才补，绝不轮换）。MySQL 默认端口在写模板时读本工程 `mysql\my.ini` 的 `[mysqld] port`（缺失/解析失败回退 3306），组装 JDBC URL（主机回环、参数与官方示例一致）。JDBC URL 本身不作托管键（避免双真源）：页面保存数据库名时，由 `ConfigStore` 的 Nacos 专用同步把 URL 的库名段替换为新名（保留主机/端口/参数）；自动建库时解析 URL 得到实际库名，为最终准绳。备选「URL 整文本托管」被否决：库名需独立可选且易校验，双键同步的复杂度低于双真源风险。堆的空闲估算基线拟 290MB + 堆×1.0（隔离实测：512m 堆稳态工作集约 805MB，据此校准）。

### D5 文本型托管键

`ManagedKeyDef` 新增 `Kind="Text"`：Encode 返回原文（非空默认、允许空由 `AllowEmpty` 控制、禁止换行与控制字符；可选 `Pattern` 正则全匹配，如库名 `^[A-Za-z0-9_]+$`；`IsPassword` 仅影响编辑框掩码），Decode 返回 Text 值；`ConfigStore.TryDecodeValid` 加 Text 分支（数据源仍是官方文件，值含 `=`、`&`、`/` 等均可——Ini 扫描按首个 `=` 切分并保留其余）。UI 在构建/加载/收集分支新增 TextBox 编辑器（密码框可选掩码），枚举与数值路径不变。备选「MySQL 连接只改文件、不上页面」被否决：与本程序「页面托管核心键」的既有承诺不一致，用户明确要求页面可选库名。

### D6 健康探活与启动超时

新增 `HealthKind.NacosHealth`：GET `http://127.0.0.1:<服务端口>/nacos/actuator/health`（该路径在官方 ignore.urls 内、免认证），期望 JSON 状态 UP；实现任务在隔离运行时同时验证旧 readiness 路径作为备选，若官方行为不符则切换（规格只约束“探活通过才登记运行”，不约束路径）。`StartupTimeoutSec=120` 覆盖 Spring Boot 冷启动，与现有启动器秒退快速失败逻辑兼容。

### D7 自动建库启动钩子

在 `Supervisor.StartCore` 的 Launch 之前（与 RabbitMQ epmd 预检同位置）增加 `EnsureNacosMysqlReadyAsync`：仅 storage=mysql 且 auto-create≠false 时执行。连接参数从托管键与 URL 解析；MySQL 客户端按 `<根>\mysql\bin\mysql.exe` > PATH 顺序解析，缺失则报错。执行次序：`CREATE DATABASE IF NOT EXISTS \`<库名>\` CHARACTER SET utf8mb4 COLLATE utf8mb4_0900_ai_ci` → 查 `information_schema.tables` 中 `config_info` 是否存在 → 不存在才把官方 schema 经标准输入喂给 `mysql <库>` 导入（参数走参数列表、密码经 MYSQL_PWD 环境变量；实现期实测 cmd 拼接重定向会因引号冲突失败，故改为标准输入）。连接/认证/导入任一失败抛错终止本次启动；全程不拉起本工程 MySQL（未运行时由报错指引先启动 MySQL）。备选「安装阶段建库」被否决：安装时 MySQL 未必存在/运行，且默认 Derby 冒烟更独立。

### D8 数据保留与目录布局

描述符新增 `PreserveDirsOnRepair`（根相对目录列表，默认空）：`Provisioner` repair 时在已有的「备份目录 → 恢复 ConfigFiles」之后，把这些目录整树拷回新落位目录。Nacos 填 `["nacos/data"]`，其余组件不填、行为不变。`RootContext.EnsureLayout` 新增 `logs\nacos`；`data\nacos` 不在根 `data\` 下创建（Derby 数据随程序目录由 Nacos 自建）。移除语义：`nacos\data\` 在程序目录内，默认移除时实现先将保留目录挪到暂存、删除程序后还原（保持「默认保数据」通用语义，与规格 Scenario 一致），删除失败尽力还原；勾选删数据则随程序一并删除。MySQL 模式外部库从不删除，GUI/CLI 文案按 storage 区分提示。

### D9 清单增量合并（已有运行时的升级路径）

`Catalog.LoadOrSeed` 在读到既有 `app\catalog.json` 时，追加内置默认清单中缺失的 id 条目后校验（仅追加、不改用户已有条目），使旧运行时升级 exe 后可直接安装 Nacos 而不必删清单重种子。备选「删 catalog.json 重种子」会丢用户改版，否决。合并失败（文件损坏等）仍走现有错误路径，不阻断其他组件。

### D10 验证隔离方案

实现顺序：先下载实测 3.3.1 包并回填清单 → 单元测试（jar 清单探测、Java 版本解析、Text 键保真、URL 库名同步、模板密钥/默认回填、归属判定纯函数）→ `dotnet test` 全量回归（现有 117 项须全过）→ 隔离运行时端到端：新建 `runtime\nacos-test-runtime`，仅拷贝新 exe 自举后 `install nacos`（不得在 `test-runtime` 或 `C:\Java\DB` 内运行新 exe，避免改写其 state/catalog），验证启停/探活/控制台登录（初始 nacos/nacos，记录首登是否强制改密）、改堆与端口保存并重启、自动建库全链路（在隔离运行时内全新安装本工程 MySQL 后切 MySQL 存储首启，断言库与核心表自动建立，且已存在时不重导）、GUI Nacos 页截图、修复保留数据、移除保留数据语义。不在隔离运行时重装已有四组件的任何现存安装。

## Risks / Trade-offs

- [外部 Java 命令行读取在个别进程上无权限/失败] → pid 文件+时间戳兜底；读取失败仅影响无 pid 文件时的名称扫描，不影响已登记实例的启停。
- [JAVA_HOME 指向 >21 或 PATH 存在多版本 Java] → ≥17 放行、>21 仅告警；探测结果写日志，实际版本以隔离验证的 21 为准，未测版本风险由用户自担（规格只承诺下限）。
- [sidecar 库名与手工改过的 URL 库名漂移] → 页面保存时以 sidecar 同步覆盖 URL 库名段；自动建库以 URL 实际值为准；ConnectionInfo 展示实际连接串供核对。
- [自动建库把库建到用户误填的远程 MySQL] → 仅在用户选 MySQL 且开关开启时执行，默认回环本工程 MySQL；文案提示库名与主机，本地开发工具的既有信任模型。
- [repair 保留 `nacos\data\` 使旧版本遗留文件混入新版目录] → Nacos 数据目录由其自身版本管理，3.3.x 同大版本修复为预期路径；跨大版本升级本不在既有承诺内。
- [密码明文存于 application.properties 且经命令行传给 mysql 客户端] → 与现有 MySQL 初始化（-p 明文）同一本地开发模型；密码框仅页面掩码，文件权限依赖绿色目录本身。
- [8080 控制台端口可能被其他程序占用] → 走现有端口冲突检查与预检，安装冒烟失败即标记待修复，不误报成功。

## Migration Plan

- 代码与清单为增量变更：旧运行时升级新 exe 后，D9 的清单合并补齐 Nacos 条目即可安装 Nacos；现有 catalog 条目、state.json、四个组件配置与数据不迁移、不重写。
- 回滚：退回旧 exe；`nacos\` 程序目录与 `logs\nacos\` 由用户按通用移除流程删除（默认删程序、按勾选删数据），MySQL 模式所建库表需手工 DROP（程序从不自动删库）；清单合并留下的多余条目对旧版无害（未知 id 不被旧版引用）。

## Open Questions

- 3.3.1 健康探活的最终路径（actuator/health vs readiness 旧路径）由隔离实测决定，不影响规格与任务分解。
- PATH-only（未设 JAVA_HOME）场景的批处理推导写法在隔离验证时定稿；主路径 JAVA_HOME 继承已明确。
- 空闲占用估算基线在隔离实测得到稳态工作集后校准为实测值附近。
