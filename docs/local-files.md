# 本地文件说明

这个工程刻意分成两部分：**代码仓库**和**本地运行时目录**。混在一起是旧 `C:\Java\DB` 最大的问题之一——2GB 的程序、几百 MB 的数据和 1GB 下载包跟几个脚本躺在同一目录，一旦 `git add` 或整目录搬家就会误伤。所以规则先说清楚：

## 一、仓库里有什么，不该有什么

仓库 `C:\Users\kewen\Projects\middleware-console` 只存可以提交、可以由多个克隆共享的东西：

| 入仓 | 不入仓（本地文件） |
|---|---|
| 源代码（`src\`、待建） | `MiddlewareConsole.exe` 等发布产物 |
| OpenSpec 规格与 change | `mysql\`、`redis\`、`rabbitmq\`、`erlang\`、`elasticsearch\` 程序目录 |
| 组件清单 schema、配置模板（文本） | `data\`（各组件真实数据） |
| 旧实现参照 `legacy\`（脚本与配置样本） | `logs\`、`run\`（PID 与临时启动脚本） |
| 文档 `docs\`、根 `README.md` | `_downloads\`、 `_staging\`（安装包与解压暂存） |
| `.gitignore` 本身 | `app\state.json`（本机登记与根路径快照） |

`.gitignore` 已经按这张表写好。判断标准很简单：**删掉它之后，换一台机器或换一个目录能不能靠仓库重新生成？** 能生成的（构建产物、下载包、日志、PID、state）都是本地文件；不能生成的（代码、规格、模板、已调好的配置样本）才入仓。

## 二、本地运行时目录长什么样

新程序发布到任意可写目录后，那里就是运行时根目录（下图以当前在用的 `C:\Java\DB` 为例，它是“本地运行时”而不是“代码仓库”）：

```
C:\Java\DB\                        <- 本地运行时（不入仓，整目录可搬）
  MiddlewareConsole.exe                  <- 发布产物，双击运行
  app\catalog.json / state.json    <- 清单是随程序分发的文本；state 是本机状态，不入仓
  mysql\ redis\ rabbitmq\ erlang\ elasticsearch\
  data\{mysql,redis,rabbitmq,elasticsearch}\
  logs\  run\  _downloads\  _staging\
```

- 程序、配置、数据、日志、下载都在同一个根目录下：exe 在哪，数据就在哪。
- 换机器或换路径时，搬的是这个运行时目录；代码则从仓库重新构建，config 模板从仓库取。两者不要互相覆盖：仓库不会写入运行时，运行时也不会变成仓库。
- 仓库内联调时，用仓库外的目录或仓库内的 `runtime\`（已 gitignore）放发布物；不要把 `C:\Java\DB` 当成构建输出目录往里写源码。

## 三、当前这次迁移具体做了什么

- `openspec\` 整体迁入本仓库，成为唯一规格来源；旧目录不再维护第二份 OpenSpec。
- 旧脚本 `db.ps1`、`db-panel.ps1`、各 `.bat`/`.vbs`、旧 `README.md` 复制到 `legacy\` 保存（含四个组件当时的真实配置样本在 `legacy\config-examples\`）。样本里写死的 `C:\Java\DB` 只是历史运行时路径，示例而已，不要直接拿去启动。
- 没有迁移：四个组件的程序目录、`data\`、`logs\`、`run\`、`_downloads\` 和快捷方式 `.lnk`。它们仍然只存在于 `C:\Java\DB`，正在使用的本地环境、数据和旧入口脚本全部保留、不动。新程序已在 `runtime\test-runtime` 隔离验证；是否把 `C:\Java\DB` 的入口切到新 exe，等用户确认后再做（任务 7.4 / 7.5）。
- 没有迁移旧目录的 `.git`（它处于“几乎所有文件已暂存”的状态，本身就是本地文件误入仓的例子）。本仓库重新 `git init`，`.gitignore` 已覆盖上表所有本地路径，提交前应先确认 `git status` 里没有程序目录、数据或下载包。

主体实现完成后，仓库内还有几处**仅用于联调**的本地目录（全部 gitignored）：

- `runtime\test-runtime\`：隔离验证运行时，已安装四个组件并完成启停/配置/搬家验证；可直接用来试用新程序。
- `runtime\test-runtime-moved\`：搬家验证副本（可删）。
- `runtime\fresh-test\`：分发包解压自举验证（可删）。
- `artifacts\`：构建、发布与分发包产物（可删，重新运行 `scripts\publish.ps1` 生成）。

## 四、根目录外的残留

有两个本机状态不在运行时目录里，搬家或删目录时要心里有数：

- `%USERPROFILE%\.erlang.cookie`：RabbitMQ/Erlang 在 Windows 上的固定位置。已实测 `RABBITMQ_ERLANG_COOKIE` 能把本程序的节点与 `rabbitmqctl` 收敛到 `app\erlang-cookie\.erlang.cookie`；用户目录下的同名文件可能仍被 Erlang 维护，旧脚本直启时读它，两处应保持一致。删掉运行时目录不会删它，它在节点停止时可删，下次启动重建。
- 桌面/任务栏快捷方式：属于用户外壳，不是程序依赖；指向新 exe 后即可，不入仓。

## 五、备份建议

- 代码备份：靠 git（本仓库）。
- 数据备份：靠复制运行时目录——但要先对目标组件执行“停止”，保证数据落盘；只备份 `data\` 和各组件配置即可，程序目录与 `_downloads\` 可由安装流程重新获得。
- 配置备份：在仓库里保留 `legacy\config-examples\` 这样的样本；运行时里被程序托管改写的键有标记块，改坏了可按那几行恢复。
