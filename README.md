# middleware-console

本地开发环境中间件管理器：把 MySQL / Redis / RabbitMQ / Elasticsearch 的绿色启停、组件安装、内存与端口配置、日志与状态，收敛到一个可双击运行的 Windows 原生程序 `DBDevCenter.exe` 里。

本仓库是**代码与规格的唯一来源**。它不包含任何中间件程序本体、数据、日志或下载包——那些是每台机器各自的本地运行时文件，见 [本地文件说明](docs/local-files.md)。

## 当前状态

- OpenSpec change `add-portable-devcenter` 已完成规划（proposal / design / tasks / 五个 capability spec），尚未开始写 C# 代码。
- 旧的 PowerShell 实现已迁入 `legacy/` 作为参照和回归基线，正文见 `legacy/README.md`。
- 现在正在用的本地环境仍是 `C:\Java\DB`（脚本、程序、数据都在那里，未改动）；新程序完成后会接管该目录，而不是把代码放回该目录里开发。

## 仓库结构

```
middleware-console\
  docs\local-files.md          本地文件边界说明（先读这个）
  legacy\                      旧 PowerShell 实现（只读参照，不再演进）
    db.ps1 / db-panel.ps1 ...  启停引擎与旧面板
    config-examples\           当时四个组件的真实配置样本（路径为旧运行时示例）
    README.md                  旧环境说明（路径指向 C:\Java\DB，仅作历史记录）
  openspec\                    规格与 change
    config.yaml
    changes\add-portable-devcenter\
  src\                         （待实现）C# 工程，见 tasks.md 1.1
  tests\                       （待实现）
```

## 本地运行时（不入仓）

程序发布后放到一个本地目录（例如当前在用的 `C:\Java\DB`，也可以是任意可写目录），运行时布局为：

```
<runtime>\
  DBDevCenter.exe
  app\catalog.json, app\state.json, app\templates\
  mysql\ redis\ rabbitmq\ erlang\ elasticsearch\
  data\ logs\ run\ _downloads\ _staging\
```

要点：

- **exe 在哪，程序、数据、日志就在哪**；整个目录可搬家，程序会提示并修复配置里的绝对路径。
- `data\`、`logs\`、`_downloads\`、各组件目录、以及 `app\state.json` 都是本地状态，**不要提交进 git**，也不要从仓库恢复它们。
- 仓库内联调时，把运行时放在仓库外的目录，或放在已在 `.gitignore` 中的 `runtime\` 下。

详细规则见 [docs/local-files.md](docs/local-files.md)，产品行为要求见 `openspec\changes\add-portable-devcenter\specs\portable-root\spec.md`。

## 后续步骤

按 `openspec\changes\add-portable-devcenter\tasks.md` 顺序实现：工程骨架 → 组件描述与配置层 → 监督器与启停 → 界面 → 安装供应 → 根目录与搬家 → 集成回归。代码完成并通过回归前，日常启停继续使用 `C:\Java\DB` 里的旧脚本。
