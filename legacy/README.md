# C:\Java\DB 本地数据库环境

一套纯绿色（解压即用）的本地开发测试环境：**MySQL + Redis + RabbitMQ + Elasticsearch**。
不写注册表、不安装 Windows 服务、不设开机自启，删除目录即可卸载。

## 1. 版本与组件

| 组件 | 版本 | 目录 | 说明 |
|---|---|---|---|
| MySQL | 8.4.13.1 LTS（server 8.4.13） | `mysql\` | 官方 Windows ZIP |
| Redis | 8.12.1 | `redis\` | redis-windows 社区的 MSYS2 Windows 构建（非官方，仅开发测试用） |
| RabbitMQ | 4.4.1 | `rabbitmq\` | 官方 Windows ZIP（程序文件，不带 Erlang） |
| Erlang/OTP | 28.5.0.10 | `erlang\` | RabbitMQ 的运行时依赖，同为官方 Windows ZIP；两者都不运行安装程序、不注册服务 |
| Elasticsearch | 8.19.2 | `elasticsearch\` | 官方 Windows ZIP，自带 JDK |

选择说明：

- MySQL 用 8.4 LTS，长期维护、客户端兼容性好。
- Redis 用 8.12.1 的 Windows 构建，比停更的 5.0.14 新很多，支持 Redis 8 的命令。
- ES 用 8.19.2 而不是 9.x，是为了兼容 Spring Boot / Spring Data Elasticsearch / 8.x 客户端；需要 9.x 时可替换目录。
- RabbitMQ 用 4.4.1（4.4 系列最新补丁）：它要求 Erlang 27.0～29.x，这里配同系列成熟的 OTP 28.5 最新补丁 28.5.0.10（29.x 虽已支持，但更新、风险更高）。Erlang 也只解压到 `erlang\`，由环境变量文件指过去，不装系统服务。

## 2. 连接信息

| 服务 | 地址 | 账号 | 备注 |
|---|---|---|---|
| MySQL | `127.0.0.1:3306` | `root` / `root` | 已创建 `test` 库，字符集 utf8mb4 |
| Redis | `127.0.0.1:6379` | 无密码 | 16 个 DB，默认 DB 0 |
| RabbitMQ | `127.0.0.1:5672`，管理台 `http://127.0.0.1:15672` | `guest` / `guest` | 只启用管理插件；`guest` 默认仅限本机登录，与只绑 `127.0.0.1` 配套 |
| Elasticsearch | `http://127.0.0.1:9200` | 无认证 | 单节点，安全认证已关闭 |

全部只绑定 `127.0.0.1`，局域网其他机器访问不到。

## 3. 一键启停

### 3.1 图形控制面板（推荐）

双击 `数据库控制面板.lnk`（或 `db-panel.bat`）：

- MySQL / Redis / RabbitMQ / Elasticsearch 各有一组「启动」「停止」按钮，直接点即可
- 底部有「全部启动」「全部停止」「刷新状态」「打开日志」
- 状态每 1.5 秒自动刷新，显示运行状态、内存占用、启动中/停止中
- 关闭面板不会停止数据库；可以把快捷方式复制到桌面或任务栏

面板调用的是同一套 `db.ps1`，和下面的菜单、命令行完全等价。

### 3.2 双击菜单

双击 `db.bat`，按菜单选择：

```
1) 启动 MySQL        2) 停止 MySQL
3) 启动 Redis        4) 停止 Redis
5) 启动 RabbitMQ     6) 停止 RabbitMQ
7) 启动 ES           8) 停止 ES
9) 启动全部          10) 停止全部
11) 查看状态/连接信息 0) 退出
```

也可以直接双击：

- `start-all.bat` 启动全部
- `stop-all.bat` 停止全部
- `status.bat` 查看状态

### 3.3 命令行

```bat
db.bat start mysql
db.bat start redis
db.bat start rabbitmq
db.bat start es
db.bat start all

db.bat stop mysql
db.bat stop redis
db.bat stop rabbitmq
db.bat stop es
db.bat stop all

db.bat restart mysql
db.bat restart rabbitmq
db.bat restart all

db.bat status
```

说明：

- 启动顺序是 MySQL → Redis → RabbitMQ → ES；全启大约 60～70 秒，主要时间花在 ES，RabbitMQ 约 15 秒。
- 停止顺序是 ES → RabbitMQ → MySQL → Redis。
- RabbitMQ 的目标进程名在 Windows 上是 `erl.exe`（不是单独的 beam 进程），状态和面板都按这个识别；停掉节点后 Erlang 的 epmd 守护进程（`epmd.exe`，约 4MB，监听 4369）可能还留着，属正常，再启动时复用。
- 服务通过 `launch-hidden.vbs`（WScript）在**隐藏窗口**启动，已经脱离启动脚本的终端。启动完成后关闭 `db.bat` 的 cmd 窗口**不会**停止数据库；要停止请用 `db.bat stop all` 或 `stop-all.bat`。
- `db.bat status` 会显示每个服务的版本、端口、内存、账号/密码、连接地址、数据/日志路径；`db.bat start all` 启动完成后也会自动显示这个页面。
- MySQL / Redis 是优雅关闭；ES 在 Windows 下没有可靠的优雅关闭信号，脚本会结束进程，Lucene 通过 translog 恢复数据，不要在大批量写入过程中强停。
- 状态里的内存是进程实际工作集（Working Set），不是配置上限。

## 4. 为低内存做的调整

目标：个人开发测试够用，空闲时总占用控制在 1.1GB 左右（其中 ES 是大头，RabbitMQ 空闲约 100MB）。

### 4.1 MySQL：`mysql\my.ini`

| 配置 | 值 | 目的 |
|---|---|---|
| `innodb_buffer_pool_size` | `64M` | 默认会按内存自动放大，这里固定小值 |
| `innodb_buffer_pool_instances` | `1` | 小 buffer pool 不需要多实例 |
| `innodb_log_buffer_size` | `8M` | 减少日志缓冲 |
| `key_buffer_size` | `16M` | MyISAM 键缓存，测试库用不到很大 |
| `performance_schema` | `OFF` | 关闭性能采集，省内存和 CPU |
| `skip-log-bin` | 开启 | 关闭 binlog，省磁盘和少量内存 |
| `innodb_flush_log_at_trx_commit` | `2` | 开发环境降低刷盘频率，**牺牲部分断电安全性** |
| `max_connections` | `50` | 个人测试足够，避免连接数预留 |
| `mysqlx` | `0` | 关闭 X Plugin，少一个 33060 端口和内存 |
| `bind-address` | `127.0.0.1` | 只允许本机访问 |
| `character-set-server` | `utf8mb4` | 中文/emoji 兼容 |

实测空闲内存约 **150MB**。

如果导入较大数据或觉得查询慢，可以把 `innodb_buffer_pool_size` 调到 `128M` 或 `256M`，内存会相应增加，改完重启 MySQL 生效。

注意：Windows 上 MySQL 会出现一个父进程 + 一个真正监听 3306 的子进程，这是正常现象；状态脚本显示的是实际监听端口的那一个。

### 4.2 Redis：`redis\db.conf`

| 配置 | 值 | 目的 |
|---|---|---|
| `bind` | `127.0.0.1` | 只允许本机访问 |
| `protected-mode` | `yes` | 本地保护 |
| `maxmemory` | `128mb` | 数据量硬上限，防止测试塞爆内存 |
| `maxmemory-policy` | `allkeys-lru` | 达到上限后按 LRU 淘汰；如果要“写满报错”，改成 `noeviction` |
| `appendonly` | `yes` | AOF 持久化，重启不丢数据 |
| `save ""` | 关闭 RDB 快照 | 只保留 AOF，减少磁盘抖动 |
| `appendfsync` | `everysec` | 每秒刷盘，开发环境够用 |
| `daemonize` | `no` | 由脚本在后台拉起，不装服务 |

实测空闲内存约 **13MB**，数据量受 128MB 上限约束。需要更多缓存时改 `maxmemory`，但注意这是数据量上限，不是进程基础内存。

这个 Redis 是 MSYS2 构建，`redis-server.exe` 对命令行里的**配置文件路径**要求 Cygwin 格式；`db.ps1` 已经用相对路径 `db.conf` + 工作目录处理好了，请通过 `db.bat` 启停，不要直接双击 `redis-server.exe`。

### 4.3 Elasticsearch：`elasticsearch\config\`

`jvm.options.d\heap.options`：

```
-Xms512m
-Xmx512m
```

`elasticsearch.yml` 里额外调整：

| 配置 | 值 | 目的 |
|---|---|---|
| `discovery.type` | `single-node` | 单节点，不做集群发现 |
| `xpack.security.enabled` | `false` | 本地测试免证书、免密码 |
| `xpack.security.enrollment.enabled` | `false` | 关闭自动安全配置 |
| `xpack.security.http.ssl.enabled` | `false` | 关闭 HTTPS |
| `xpack.security.transport.ssl.enabled` | `false` | 关闭节点间 TLS |
| `xpack.ml.enabled` | `false` | 关闭机器学习相关后台 |
| `ingest.geoip.downloader.enabled` | `false` | 不下载 GeoIP 库 |
| `cluster.routing.allocation.disk.threshold_enabled` | `false` | 避免磁盘水位把索引变只读 |
| `network.host` | `127.0.0.1` | 只允许本机访问 |
| `path.data` | `C:/Java/DB/data/elasticsearch` | 数据与程序分离，方便重置 |
| `path.logs` | `C:/Java/DB/logs/elasticsearch` | 日志集中到 logs 目录 |

实测：堆固定 **512MB**，进程实际占用约 **830MB**（还包括 JVM 元空间、Lucene 堆外内存等）。如果测试数据或聚合查询较重，可以把 `heap.options` 改成 `-Xms1g -Xmx1g`，进程占用会到 1.3GB 左右。

ES 启动时如果控制台出现 `warning: ignoring JAVA_HOME=...; using bundled JDK`，是正常的：它坚持用自带的 JDK，避免和本机 JDK 版本冲突。

### 4.4 RabbitMQ：`rabbitmq\rabbitmq.conf` + `rabbitmq\rabbitmq-env-conf.bat`

RabbitMQ 本身不带 Erlang 运行时，必须另配 OTP，两个 ZIP 都只解压、不运行安装程序：`erlang\`（解压后约 466MB）、`rabbitmq\`（约 75MB）。路径靠 `rabbitmq\rabbitmq-env-conf.bat` 统一给出（Erlang 目录、数据、配置、插件列表、节点名）。这些路径不是写死的绝对路径、也不是简单的相对路径字符串（服务和 `rabbitmqctl` 的工作目录不同，相对路径会解析错）：`env-conf` 按自身位置用 `%~dp0` 推导出绝对路径，`rabbitmq.conf` 的日志路径则用 `$(RABBITMQ_LOG_BASE)` 插值。实测把 `erlang\`、`rabbitmq\`、`data\` 一起搬到别的路径后不改任何配置即可启动；注意 MySQL/Redis/ES 的配置里仍写着 `C:\Java\DB`，整目录搬家时要同步改那几处，RabbitMQ 这边不用。这里有个 Windows 专属坑：`rabbitmq-env-conf.bat` 默认从数据目录里找，不预置环境变量时 RabbitMQ 会把数据写到 `%APPDATA%\RabbitMQ`。所以 `db.ps1` 启动和调用 `rabbitmqctl.bat` 前，会先在当前进程里预置 `RABBITMQ_BASE=data\rabbitmq` 和 `RABBITMQ_CONF_ENV_FILE=rabbitmq\rabbitmq-env-conf.bat`（只影响 `db.ps1` 这一次进程，不写系统环境变量）。也因此**不要直接双击 `rabbitmq\sbin\rabbitmq-server.bat`**（找不到 Erlang，或者数据落到 AppData）；启停统一走 `db.bat` / 面板。节点名固定为 `rabbit@localhost`，跟机器名无关，整个目录搬到别的机器也能起。

配置文件 `rabbitmq\rabbitmq.conf` 的精简项：

| 配置 | 值 | 目的 |
|---|---|---|
| `listeners.tcp.default` | `127.0.0.1:5672` | AMQP 只允许本机访问 |
| `num_acceptors.tcp` | `2`（默认 10） | 本地测试不需要那么多 accept 进程 |
| `management.tcp.ip` / `management.tcp.port` | `127.0.0.1` / `15672` | 管理台只允许本机访问 |
| `distribution.listener.interface` | `127.0.0.1`（默认 `0.0.0.0`） | Erlang 分发端口 25672 只走本机 |
| `vm_memory_high_watermark.absolute` | `256MiB` | 内存流控水位。默认是本机 RAM 的 60%（约 14GB），太大；超水位后 RabbitMQ 报警并 block 发布者，防止堆积把机器内存吃光。注意它是阈值、不是硬上限 |
| `disk_free_limit.absolute` | `1GB`（默认 50MB） | 数据盘剩余低于 1GB 时触发磁盘报警，不要等盘满才发现 |
| `max_channels_per_connection` | `512`（默认 2047） | 限制单连接 channel 数这个最坏情况内存 |
| `collect_statistics_interval` | `30000`（默认 5000） | 管理统计采样放慢到 30 秒一次，省一点 CPU |
| `deprecated_features.permit.transient_nonexcl_queues` | `true` | 兼容开关，见下方说明 |
| `log.file` + rotation | `logs\rabbitmq\rabbit@localhost.log`，10MiB × 5 个、压缩 | 日志留在本目录并自动轮转；console 只打 warning 以上 |

插件只在 `rabbitmq\enabled_plugins` 写了 `[rabbitmq_management].`，即只启用自带的管理插件（管理台 + HTTP API）。MQTT、STOMP、联邦、Shovel、Prometheus 等默认都不开，不会多监听端口或多跑进程。需要其他插件时改这个文件再重启，或按下方手动环境变量调用 `rabbitmq-plugins.bat`。

实测（8 核 / 24GB 机器，空闲、无连接）：进程 `erl.exe` 工作集约 **103MB**，`epmd.exe` 约 4MB；`rabbitmq-diagnostics status` 报节点总内存 0.069GB，低于 256MiB 水位，无报警。`db.bat start rabbitmq` 全程约 15 秒。积压大量消息做压力测试时如果经常触发 memory alarm（发布被 block），先排队里积压的消息，再把水位那一行改成 `512MiB` 重启；不建议调到 128MiB 以下，空闲基线（约 70MB 自报内存 + 管理统计）会经常报警。

两个 4.x 的兼容性细节本机已预处理：

- 非持久（transient）且非独占的 classic 队列，在 RabbitMQ ≥4.3 默认拒绝声明，报 `541 INTERNAL_ERROR`。pika 的 `queue_declare(durable=False)` 和不少教程示例正是这种队列，所以配置里用 `deprecated_features.permit.transient_nonexcl_queues = true` 放行（本地开发兼容开关，未来大版本会移除；新代码建议用持久队列，需要自动清理时给队列加 TTL）。删掉这一行并重启即恢复新默认，存量队列不受影响、只是不能再新建同类队列。
- classic 镜像队列已在 4.0 移除，`ha-mode` 策略不要再用；需要副本的队列类型用 quorum queue。

Erlang cookie 不在本目录里：Windows 下它固定在 `%USERPROFILE%\.erlang.cookie`（首次启动自动生成，节点进程和 `rabbitmqctl` 共用它组网。删掉本目录不会删它；节点停止时删掉这个文件，下次启动会重新生成一个）。这也是 `rabbitmqctl.bat` 能停节点的原因——`db.bat stop rabbitmq` 走的就是它，优雅关闭而非强杀。

手动调用 `rabbitmqctl.bat` / `rabbitmq-diagnostics.bat`（不经 `db.bat` 时），先在当前 PowerShell 会话设置上面那三个变量：

在 DB 根目录下执行（目录搬家后在新根目录执行同样写法即可）：

```powershell
$env:ERLANG_HOME = Join-Path $PWD 'erlang'
$env:RABBITMQ_BASE = Join-Path $PWD 'data\rabbitmq'
$env:RABBITMQ_CONF_ENV_FILE = Join-Path $PWD 'rabbitmq\rabbitmq-env-conf.bat'
& (Join-Path $PWD 'rabbitmq\sbin\rabbitmqctl.bat') status
```

改完 `rabbitmq.conf` 里端口/水位这类配置需要重启 RabbitMQ 生效；`default_user` / `default_pass` 更是**只在全新数据目录首次启动时生效**，已有数据时改配置不会改现有账号，要么用 `rabbitmqctl.bat set_password` 改密，要么按第 7.4 节重置数据。

### 4.5 单节点 ES 的 yellow 状态

单节点集群里，索引默认 `number_of_replicas=1`，副本没有第二台机器可分配，所以新建索引后集群会是 **yellow**，这不是故障。状态脚本会提示“单节点副本未分配，正常”。

想让索引直接 green，可以在建索引时指定：

```json
{
  "settings": { "number_of_replicas": 0 }
}
```

## 5. 目录结构

```
C:\Java\DB\
├─ mysql\                  MySQL 程序 + my.ini
├─ redis\                  Redis 程序 + db.conf
├─ erlang\                 Erlang/OTP 运行时（RabbitMQ 依赖，约 466MB）
├─ rabbitmq\               RabbitMQ 程序 + rabbitmq.conf + enabled_plugins + rabbitmq-env-conf.bat
├─ elasticsearch\          ES 程序 + config
├─ data\
│  ├─ mysql\               MySQL 数据
│  ├─ redis\               Redis AOF 数据
│  ├─ rabbitmq\            RabbitMQ 数据（RABBITMQ_BASE，含 db\mnesia）
│  └─ elasticsearch\       ES 数据
├─ logs\
│  ├─ mysql-error.log      MySQL 错误日志
│  ├─ redis.log            Redis 日志
│  ├─ rabbitmq\            RabbitMQ 主日志 + console.out/err.log
│  └─ elasticsearch\       ES 控制台日志
├─ run\                    PID 文件 + es-launch.cmd / rabbitmq-launch.cmd（自动生成）
├─ _downloads\             原始安装包，约 1004MB，装好后可删
├─ db.ps1                  启停核心脚本
├─ launch-hidden.vbs       隐藏/脱离终端启动器（服务用，必需）
├─ db-panel.ps1            图形控制面板
├─ db-panel.vbs            无控制台启动面板
├─ db-panel.bat            面板备用入口
├─ 数据库控制面板.lnk      面板快捷方式
├─ db.bat                  菜单 / 命令行入口
├─ start-all.bat
├─ stop-all.bat
├─ status.bat
└─ README.md               本文件
```

## 6. 日志在哪看

| 服务 | 日志 |
|---|---|
| MySQL | `logs\mysql-error.log` |
| Redis | `logs\redis.log` |
| RabbitMQ | `logs\rabbitmq\rabbit@localhost.log`（主日志，10MiB × 5 自动轮转）；启动器控制台捕获在同目录 `console.out.log` / `console.err.log` |
| ES | `logs\elasticsearch\console.out.log`、`console.err.log`；GC 日志在 `elasticsearch\logs\gc.log` |

ES 8.19 默认主要往控制台输出，脚本已经把控制台输出重定向到上面两个文件。启动失败时 `db.ps1` 会自动打印最近日志。

## 7. 重置数据

先停止对应服务。

### 7.1 重置 Redis

```bat
db.bat stop redis
rmdir /s /q C:\Java\DB\data\redis
mkdir C:\Java\DB\data\redis
db.bat start redis
```

### 7.2 重置 Elasticsearch

```bat
db.bat stop es
rmdir /s /q C:\Java\DB\data\elasticsearch
mkdir C:\Java\DB\data\elasticsearch
db.bat start es
```

### 7.3 重置 MySQL（会丢全部数据）

> 如果本机 MariaDB 正在运行并占用 `3306`，先停掉它再执行本段。

```powershell
& 'C:\Java\DB\db.bat' stop mysql
Remove-Item -LiteralPath 'C:\Java\DB\data\mysql' -Recurse -Force
New-Item -ItemType Directory -Force 'C:\Java\DB\data\mysql' | Out-Null

& 'C:\Java\DB\mysql\bin\mysqld.exe' --defaults-file='C:\Java\DB\mysql\my.ini' --initialize-insecure --console

# 初始化后 root 是空密码，不能直接 db.bat start mysql（脚本会用 root/root 探活并超时）。
# 先手动启动，设置 root 密码，再关闭，之后就能用 db.bat 启停。
$mysql = 'C:\Java\DB\mysql'
$p = Start-Process -FilePath "$mysql\bin\mysqld.exe" `
  -ArgumentList @("--defaults-file=$mysql\my.ini") `
  -WorkingDirectory $mysql -WindowStyle Hidden -PassThru

$deadline = (Get-Date).AddSeconds(60)
while ((Get-Date) -lt $deadline -and -not (Get-NetTCPConnection -LocalPort 3306 -State Listen -ErrorAction SilentlyContinue)) {
  Start-Sleep -Milliseconds 500
}
if (-not (Get-NetTCPConnection -LocalPort 3306 -State Listen -ErrorAction SilentlyContinue)) {
  throw 'MySQL did not listen on 3306'
}
Start-Sleep -Seconds 2

& "$mysql\bin\mysql.exe" -h 127.0.0.1 -P 3306 -u root --skip-password -e `
  "ALTER USER 'root'@'localhost' IDENTIFIED BY 'root'; CREATE DATABASE IF NOT EXISTS test CHARACTER SET utf8mb4 COLLATE utf8mb4_0900_ai_ci;"
& "$mysql\bin\mysqladmin.exe" -h 127.0.0.1 -P 3306 -u root -proot shutdown

& 'C:\Java\DB\db.bat' start mysql
```

注意：`--initialize-insecure` 只在数据目录为空时执行；重复执行会报错。

### 7.4 重置 RabbitMQ

```bat
db.bat stop rabbitmq
rmdir /s /q C:\Java\DB\data\rabbitmq
mkdir C:\Java\DB\data\rabbitmq
db.bat start rabbitmq
```

重启后会从零建库，`guest` / `guest` 管理员账号自动创建（`rabbitmq.conf` 里的 `default_user` / `default_pass` 只在这种全新数据库时生效，见 4.4）。日志保留在 `logs\rabbitmq\` 不受影响。

## 8. 修改端口 / 密码

- MySQL 端口：`mysql\my.ini` 的 `port`，同时改 `db.ps1` 里的 `$MysqlPort`
- MySQL 密码：改完后同步改 `db.ps1` 里的 `$MysqlPassword`，否则脚本无法优雅停库和判断就绪
- Redis 端口：`redis\db.conf` 的 `port`，同时改 `db.ps1` 里的 `$RedisPort`
- ES 端口：`elasticsearch\config\elasticsearch.yml` 的 `http.port` / `transport.port`，同时改 `db.ps1` 里的 `$EsPort`
- RabbitMQ 端口：`rabbitmq\rabbitmq.conf` 的 `listeners.tcp.default` / `management.tcp.port`，同时改 `db.ps1` 里的 `$RabbitPort` / `$RabbitMgmtPort`。数据目录、节点名、Erlang 目录在 `rabbitmq\rabbitmq-env-conf.bat` 里，不在 `db.ps1`
- RabbitMQ 密码：不要只改 `rabbitmq.conf` 的 `default_pass`（已有数据时不生效，见 7.4）。用 `rabbitmqctl.bat set_password guest <新密码>`（环境变量设置方法见 4.4），并同步改 `db.ps1` 里的 `$RabbitPassword`，否则脚本启动探活会失败

改端口后记得确认新端口没有被别的程序占用。

## 9. 安全提醒

这套环境是按“本机个人测试”配置的：

- MySQL root 密码是 `root`
- Redis 无密码
- RabbitMQ 是 `guest` / `guest`，且 Erlang cookie 在 `%USERPROFILE%\.erlang.cookie`
- ES 关闭了安全认证
- 四个服务都只监听 `127.0.0.1`（RabbitMQ 的分发端口和 epmd 也已限制在本机）

不要把这些配置直接搬到公网或生产环境。如果要在局域网共享，至少先改密码、开启认证，并重新评估绑定地址。

## 10. 常见问题

**Q：ES 状态是 yellow，正常吗？**
A：单节点下正常，说明主分片正常、副本没地方放。建索引时把副本设为 0 就会 green。

**Q：ES 启动很慢？**
A：正常，JVM + 插件加载通常 20～40 秒，脚本最多等 150 秒。

**Q：端口被占用怎么办？**
A：查占用进程：

```bat
netstat -ano | findstr :3306
```

然后结束对应 PID，或改配置换端口。

**Q：MySQL 启动失败？**
A：先看 `logs\mysql-error.log`。常见原因是数据目录不为空、端口被占用、缺少 VC++ 运行库（本机已确认有）。

**Q：Redis 重启后数据还在吗？**
A：在。开了 AOF，`redis-cli SHUTDOWN` 会正常落盘；脚本的停止按钮就是走这个命令。

**Q：为什么 MySQL 有两个 mysqld 进程？**
A：Windows 版 MySQL 的父/子进程结构，真正监听 3306 的是子进程，状态脚本显示的是子进程。

**Q：RabbitMQ 管理台登录失败 / 打不开？**
A：先确认 `db.bat status` 里 RabbitMQ 是“运行中”，再开 `http://127.0.0.1:15672` 用 `guest` / `guest` 登录。`guest` 默认仅限本机回环登录，用别的机器或改绑地址访问会被拒；管理台端口若被改过，记得和 `rabbitmq.conf`、`db.ps1` 的 `$RabbitMgmtPort` 对齐。

**Q：RabbitMQ 发布消息被 block、管理台报 Memory alarm？**
A：节点内存碰到 `vm_memory_high_watermark.absolute = 256MiB` 水位就会触发流控。先去管理台看是哪个队列积压了大量消息并处理掉；压测时确需更高上限就把那一行改成 `512MiB` 并重启。空闲无连接时是不会报警的（实测约 0.069GB），若空闲也常报警，多半是水位被改太低了。

**Q：声明非持久队列报 541 或 `transient_nonexcl_queues`？**
A：RabbitMQ ≥4.3 默认禁止“非持久 + 非独占”的 classic 队列。本机 `rabbitmq.conf` 已用 `deprecated_features.permit.transient_nonexcl_queues = true` 放行兼容（见 4.4）；若删了该行，声明时改用持久队列即可。

**Q：停掉 RabbitMQ 后为什么还有 `epmd.exe` 和 4369 端口？**
A：那是 Erlang 的端口映射守护进程，节点停止后它会常驻（约 4MB），下次启动继续复用，属正常。确认本机没有其他 Erlang 节点在跑时，也可以直接结束它：`taskkill /IM epmd.exe`。

**Q：能直接双击 `rabbitmq\sbin\rabbitmq-server.bat` 启动吗？**
A：不能靠它：没预置环境变量时它找不到 `erlang\`、或把数据写到 `%APPDATA%\RabbitMQ`，和 `db.bat` 那套数据不互通。手动命令行启停方法（要先设三个环境变量）见 4.4；日常用 `db.bat start rabbitmq` / 面板即可。

**Q：`_downloads` 能删吗？**
A：可以，装好后不再需要，能省约 1004MB。删了以后要重装就重新下载。

## 11. 下载来源

| 组件 | 下载地址 |
|---|---|
| MySQL 8.4.13.1 ZIP | https://cdn.mysql.com/Downloads/MySQL-8.4/mysql-8.4.13.1-winx64.zip |
| Redis 8.12.1 Windows MSYS2 | https://github.com/redis-windows/redis-windows/releases/tag/8.12.1 |
| RabbitMQ 4.4.1 Windows ZIP | https://github.com/rabbitmq/rabbitmq-server/releases/download/v4.4.1/rabbitmq-server-windows-4.4.1.zip |
| Erlang/OTP 28.5.0.10 Windows ZIP | https://github.com/erlang/otp/releases/download/OTP-28.5.0.10/otp_win64_28.5.0.10.zip |
| Elasticsearch 8.19.2 | https://artifacts.elastic.co/downloads/elasticsearch/elasticsearch-8.19.2-windows-x86_64.zip |

安装包已校验：

- MySQL：MD5 `d05e97a33b1bb0f49d88f09447bc3f9c`
- Redis：SHA256 `4483fe095a9c72f1f2cded83e219a35e24d54edd2b5e36b25474823b5ba92723`
- RabbitMQ：SHA256 `510769c9e0c82e8a86eeb3979d4fcebc3668f332e5dc0cca955b301a2e84fab4`（GitHub Release digest）
- Erlang/OTP：SHA256 `efbd81d313d6897fcc902e2deef856d61033ff8ab6a5165211249b6a7c36cec2`（GitHub Release digest）
- ES：SHA512 已与官方 `.sha512` 文件比对通过
