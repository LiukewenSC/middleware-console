# Tasks

## 1. 包实测与清单回填

- [x] 1.1 下载 Nacos 3.3.1 官方 zip 到临时目录，实测并记录 SHA256、包大小与解压后大小，核对顶层目录名、`bin/startup.cmd`、`conf/mysql-schema.sql`、`target/nacos-server.jar` 存在；验证方式：对下载文件计算哈希并列目录清单，与 GitHub Release 资产信息一致
- [x] 1.2 在 `Catalog.DefaultCatalog` 新增 nacos 条目（3.3.1、主备下载源、实测哈希与大小、`StripTopFolder`、期望启动文件、安装后动作、≥17 Java 仅文档约束），并实现 `LoadOrSeed` 对既有 catalog 的增量合并（仅补缺失 id、保留用户已有条目）；验证方式：Catalog 校验单测通过，既有 catalog 文件新增条目后原条目不被覆盖

## 2. 描述符与探测基础设施

- [x] 2.1 在描述符层新增枚举（JarManifest 版本探测、Nacos 启动方式、Nacos 健康检查）与 nacos 描述符（目录/依赖标记/数据与日志路径/保留修复目录、托管键清单、启停顺序、别名）及 `PreserveDirsOnRepair` 字段，值按 design D1；验证方式：编译通过且描述符不变量检查（端口键、ConfigFiles 覆盖托管文件）单测通过
- [x] 2.2 实现 JarManifest 版本探测（读 `target/nacos-server.jar` 的 MANIFEST Implementation-Version）与共享 Java 解析器（JAVA_HOME 优先、PATH 兜底、版本解析与 ≥17 判定、错误信息含路径与版本）；验证方式：临时 zip manifest 探测单测、版本字串解析单测（1.8/17/21/非法 HOME）通过

## 3. 文本型托管键与页面编辑器

- [x] 3.1 给托管键增加 Text 类型（含 Pattern/AllowEmpty/IsPassword 的最小语义）与 ConfigStore 解码校验分支，并实现页面保存数据库名后 JDBC URL 库名段同步；验证方式：保真改写单测通过（注释/顺序保留、非法库名拒绝且不写文件、URL 仅库名段变化）
- [x] 3.2 在 GUI 配置卡新增 TextBox 编辑器分支（加载/收集/密码掩码），枚举与数值路径不变；验证方式：项目构建通过，新增托管键加载回显与收集的单测或手动记录通过

## 4. 模板、启动链路与监督器

- [x] 4.1 实现 `Templates.WriteNacos`：在 stock `application.properties` 上保真改托管键（端口、存储、MySQL 回填连接）、生成一次 auth identity/token secret 写 sidecar（堆/库名/自动建库）与 `logs\nacos` 目录，repair 时仅补缺失/空项不轮换密钥；验证方式：模板单测断言全新安装端口/存储/回填值与密钥非空、repair 后密钥不变
- [x] 4.2 实现 Nacos 启动脚本（继承 JAVA_HOME 并含 PATH 兜底推导、`CUSTOM_NACOS_MEMORY` 注入堆、`-m standalone` 调用、控制台重定向）并让监督器按堆配置传参；验证方式：脚本纯 ASCII 与关键行单测通过，PATH-only 兜底写法在隔离运行时实测可用后定稿
- [x] 4.3 实现 Nacos 健康探活（先在隔离手动运行中确认 actuator 健康路径与旧 readiness 路径何者对 3.3.1 有效再定版）、启动前 Java 复检、外部 Java 归属判定（pid 文件+命令行含 jar 路径、ES 进程不误认）、TaskKillTree 停止；验证方式：归属判定纯函数单测通过（Nacos 命令行命中、Elasticsearch 命令行不命中、pid 文件兜底）
- [x] 4.4 实现 MySQL 自动建库启动钩子（解析连接、定位 mysql 客户端、建库、查核心表、仅缺表时导入官方 schema、失败快速报错），纯解析/拼 SQL 部分可单测；验证方式：JDBC 解析与 SQL 守卫单测通过，端到端在 6.4 验证

## 5. 安装链路、引擎与 CLI 接入

- [x] 5.1 在安装预检加入 Java 解析校验（注入点可测），repair 时保留 `nacos\data\` 目录；验证方式：预检问题收集单测（伪造解析失败）与保留目录拷贝单测通过
- [x] 5.2 接入连接信息与端口文案（服务/控制台地址、账号、MySQL 模式下外部库不删提示）、CLI 别名与用法、移除确认文案按存储区分；验证方式：连接信息按 storage 分支的单测通过，CLI `status` 用法文本含 nacos
- [x] 5.3 更新 `README.md` 的 Nacos 章节（安装、JAVA_HOME 要求、存储选择、自动建库、端口与已知限制）；验证方式：文中命令与 CLI 实际用法逐项对照一致

## 6. 隔离端到端验证

- [x] 6.1 运行 `dotnet test` 全量回归；验证方式：现有 117 项与新增用例全部通过、无跳过新增失败
- [x] 6.2 新建隔离运行时 `runtime\nacos-test-runtime`（仅拷新 exe 自举），在线安装 Nacos 并完成启动→状态/探活→控制台登录→停止→重启闭环，记录本机 JDK 21 实测结果、健康路径与稳态内存并校准空闲估算基线；验证方式：CLI 输出与 HTTP 探活/登录成功，进程内存读数留档；全程不进 `test-runtime` 与 `C:\Java\DB` 运行新 exe
- [x] 6.3 配置变更与保留验证：改堆/库名并保存重启生效，Derby 模式发布一条测试配置后执行 repair 再验证仍可读、移除不勾选删数据时 `nacos\data\` 保留；验证方式：API/控制台读取断言与目录存在性检查通过
- [x] 6.4 MySQL 自动建库端到端：在隔离运行时内全新安装本工程 MySQL（仅该隔离副本），Nacos 切到 MySQL 存储（自定义库名、自动建库开）并启动，断言库与 `config_info` 表自动建立，重启后不重复导入、数据不丢；验证方式：用 mysql 客户端查库查表输出留档
- [x] 6.5 用现有 GUI 截图脚本核对 Nacos 页（托管键齐全无截断、启停/安装按钮可用视觉走查）；验证方式：截图人工确认版式正常

## 7. 分发与收尾回归

- [x] 7.1 运行发布脚本产出分发包，确认内置 `catalog.json` 含 nacos 3.3.1 条目且哈希与 1.1 实测一致，并在空目录解压自举确认 Nacos 显示「未安装」；验证方式：分发目录文件核对与无参启动冒烟（仅查看页面，不安装其他组件）
- [x] 7.2 收尾回归确认：隔离运行时 `status` 显示仅本次测试的组件变更，现有 `runtime\test-runtime` 与在用运行时未被新 exe 打开或改写；验证方式：目录文件时间与状态输出对照留档

## Workflow follow-up

- 实施完成后经复核将本变更连同 `nacos-component` 能力规格一并归档（archive），并确认主 specs 中出现该能力。
- 归档前若 6.2/6.4 实测推翻健康路径、估算基线或 PATH 兜底假设，回写 design.md 对应决策再继续。
