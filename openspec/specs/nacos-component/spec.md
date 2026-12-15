# nacos-component Specification

## Purpose

让 Nacos（注册发现与配置中心）成为与现有四个组件同一套使用方式的受管服务组件：清单驱动安装、外部 Java 运行时校验、单机模式启停、Derby/MySQL 存储可选及页面托管配置。

## Requirements

### Requirement: 清单驱动安装与版本识别

Nacos 的版本、下载源、校验值与布局 SHALL 由分发清单声明（目标 3.3.1）；安装 SHALL 复用通用预检、SHA256 校验、暂存解压、布局校验、落位与冒烟流程，在线与本地 zip 方式行为一致，且只写入 `nacos\` 程序目录与本组件托管配置，不改动其他组件文件。

#### Scenario: 未安装时可安装

- **WHEN** 根目录尚无 Nacos 程序
- **THEN** 界面显示「未安装」与安装入口，预计下载大小来自清单

#### Scenario: 接管已有绿色安装

- **WHEN** 根目录已存在 Nacos 程序（如手工解压的官方包）
- **THEN** 程序以「可执行体存在」登记并从包内版本信息读出版本（如 3.3.1），不下载、不覆盖现有配置

#### Scenario: 本地 zip 安装

- **WHEN** 用户选定本地 Nacos zip 且 SHA256 与清单一致
- **THEN** 跳过下载直接完成解压、初始化与冒烟，校验失败则中止且不落位

### Requirement: Java 运行时解析与兼容性校验

官方包不自带 JDK；程序 SHALL 先读环境变量 `JAVA_HOME`（兜底 PATH 上的 `java.exe`）解析 Java 并探测主版本，主版本 ≥17 方可安装/启动；解析不到或版本不足 SHALL 在安装预检或启动前阻断并说明应将 `JAVA_HOME` 指向 JDK 17+，不自动下载 JDK、不修改系统环境变量。

#### Scenario: JAVA_HOME 指向合格 JDK

- **WHEN** `JAVA_HOME` 指向 JDK 21
- **THEN** 安装与启动放行，日志记录解析到的 Java 路径与版本

#### Scenario: 未配置 Java

- **WHEN** `JAVA_HOME` 未设置且 PATH 无 `java.exe`
- **THEN** 安装被预检阻断，提示设置 `JAVA_HOME` 到 JDK 17+，不开始下载组件包

#### Scenario: Java 版本过低

- **WHEN** 解析到的 Java 主版本为 8
- **THEN** 安装/启动被阻断并提示版本不足需 17+，不以错误版本拉起进程

#### Scenario: 启动时环境已变化

- **WHEN** 安装后用户改了 `JAVA_HOME` 使其不再合格
- **THEN** 每次启动重新校验并拒绝启动，提示修正环境变量，不静默使用旧路径

### Requirement: 单机模式生命周期

Nacos SHALL 始终以 standalone 单机模式运行（永不集群），并在「全部启动/停止」中排最后启动、最先停止。启动 SHALL 以探活通过且端口归属为本次实例为准登记运行中；停止 SHALL 只作用于本根目录的自有实例进程，不得误停同机其他 Java 进程（如 Elasticsearch）。

#### Scenario: 启停闭环

- **WHEN** 用户启动已安装的 Nacos
- **THEN** 组件在超时内通过健康探活进入「运行中」，服务端口与控制台端口可达

#### Scenario: 不误认其他 Java 进程

- **WHEN** Elasticsearch 的 Java 进程在运行而 Nacos 未运行
- **THEN** Nacos 状态为已停止或端口冲突（端口被占时），对其执行停止不会终止 Elasticsearch 进程

#### Scenario: 全部启停顺序

- **WHEN** 用户执行「全部启动」或「全部停止」
- **THEN** Nacos 最后启动、最先停止，其余组件顺序与原有行为不变

### Requirement: 托管配置与密钥生成

页面 SHALL 托管：JVM 堆、服务端口、控制台端口、存储类型、数据库名、MySQL 用户名/密码、自动建库开关；配置文件是唯一真源，保存只改写托管行并保留其余内容。安装 SHALL 为本实例生成非空 auth identity 与 token secret 并写入官方配置，修复保留已有密钥，多实例可共存于同一机器而互不共享密钥。

#### Scenario: 保存配置需重启生效

- **WHEN** 用户修改堆或端口并保存
- **THEN** 仅对应托管行被改写，界面提示需重启，提供「保存并重启」

#### Scenario: 密钥自动生成

- **WHEN** 全新安装完成
- **THEN** `conf\application.properties` 中 auth identity 与 token secret 非空，启动不卡在交互输入

#### Scenario: 修复不轮换密钥

- **WHEN** 用户对已安装的 Nacos 执行修复且原配置非空
- **THEN** 已有 auth identity 与 token secret 保持不变

### Requirement: 存储选择与连接默认回填

存储类型 SHALL 可在页面选择 Derby（默认，单机内置）或 MySQL。选 MySQL 时模板 SHALL 默认回填本工程 MySQL 连接（主机 `127.0.0.1`、端口读 `mysql\my.ini` 缺失时 3306；用户/密码 `root/root`）；主机、端口与数据库名 SHALL 为页面可选编辑项（库名仅字母数字下划线），保存时 JDBC URL SHALL 由主机/端口/库名同步拼装，允许填写远程 MySQL 地址。

#### Scenario: 默认 Derby 独立可用

- **WHEN** 未安装本工程 MySQL 且默认配置不变
- **THEN** Nacos 以内置 Derby 完成安装冒烟与启动，不依赖任何其他组件

#### Scenario: 切换到 MySQL 并回填

- **WHEN** 用户把存储类型改为 MySQL 并保存
- **THEN** 配置中出现所选库名的 JDBC 连接信息，默认主机/端口/账号指向本工程 MySQL，用户可继续在页面修改

#### Scenario: 数据库名非法

- **WHEN** 用户填写含连字符或空格的数据库名并保存
- **THEN** 保存被拒绝并说明命名规则，配置文件不被改写

#### Scenario: 使用远程 MySQL

- **WHEN** 用户在页面把 MySQL 主机改为远程地址并填写端口后保存
- **THEN** JDBC URL 同步为该远程地址，自动建库（开启时）连接该远程实例

### Requirement: 自动建库与导表

仅当存储为 MySQL 且自动建库开关开启时，Nacos 启动前 SHALL 连接页面配置的 MySQL：库不存在时创建（字符集与本工程 MySQL 基线一致），核心表缺失时才导入官方 schema，已有表与数据不被覆盖；任一步失败 SHALL 快速报错且不启动 Nacos。开关关闭时 SHALL 完全跳过本行为。

#### Scenario: 首次 MySQL 启动自动建库

- **WHEN** 存储=MySQL、开关开启，所配库不存在
- **THEN** 启动前完成建库与官方导表，随后 Nacos 正常启动并可连接

#### Scenario: 已有表不重复导入

- **WHEN** 所配库与核心表已存在
- **THEN** 启动前检查通过即直接启动，不重跑导表、不改动已有数据

#### Scenario: MySQL 不可达时快速失败

- **WHEN** 所配 MySQL 未运行或凭据错误
- **THEN** 本次启动快速失败并给出原因（连接/认证/缺少 mysql 客户端），Nacos 进程未被拉起

#### Scenario: 关闭开关退回手动

- **WHEN** 自动建库开关关闭
- **THEN** 启动流程不连接 MySQL 建库，库表由用户自行准备

### Requirement: 数据保留、修复与移除

Derby 数据位于 `nacos\data\`；修复 SHALL 保留该目录与现有托管配置。移除默认只删程序文件，勾选删数据才删数据目录与日志；MySQL 模式下移除 Nacos SHALL NOT 删除外部数据库与表。

#### Scenario: 修复保留 Derby 数据

- **WHEN** 用户对 Derby 模式的 Nacos 执行修复
- **THEN** 程序文件被重新落位，`nacos\data\` 数据与已有配置原样保留

#### Scenario: 移除不连带删数据

- **WHEN** 用户移除 Nacos 且未勾选删除数据
- **THEN** 程序目录删除，`nacos\data\` 保留；勾选后数据与日志才一并删除

#### Scenario: MySQL 模式移除不删库

- **WHEN** 存储=MySQL 且用户移除 Nacos（即使勾选删除数据）
- **THEN** 页面明确提示外部数据库不会被删除，所配库与表保持不变
