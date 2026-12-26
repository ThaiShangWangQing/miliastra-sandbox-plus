# 千星沙箱 Plus

**v1.16.0-beta.2 测试版新增[多人协作](多人协作.md)。** 离线 WPF 顶部菜单可手动发起或加入房间。双方须使用同版 MSP2 客户端，旧版邀请需重新生成。

**Miliastra Sandbox Plus** 为《原神》千星奇域的 WPF 节点图编辑器增加离线存档读写、画布工具、内容校验和 MCP 接口。

[项目功能](#项目功能) · [一键部署](#一键部署到新设备) · [接入 MCP](#接入-mcp) · [使用说明](使用说明.md) · [反馈与贡献](#反馈与贡献)

> 非官方项目，与 miHoYo / HoYoverse 无关。仓库不包含游戏客户端或完整的编辑器程序。部署脚本从本机游戏安装目录复制编辑器，并用游戏提供的 `beyond_pkg_version` 清单校验副本。随仓库提供的辅助数据见[运行数据说明](#随仓库发布的运行数据)。

**[下载千星沙箱 Plus v1.16.0-beta.2 测试版完整包](https://github.com/ThaiShangWangQing/miliastra-sandbox-plus/releases/tag/v1.16.0-beta.2)**　适配**国服千星沙箱（WPF 节点图编辑器）7.3.0.49816948**，对应《原神》国服 7.3.0。适用于 Windows 10/11 x64。

一个 ZIP 包含离线编辑器扩展、本地 TCP 服务、在线入口、MCP、知识库和运行环境。可直接安装，无需旧版、补丁或 SDK。首次部署从本机的匹配版游戏目录复制编辑器。可在游戏根目录的 `config.ini` 中查看 `wpf_version`。使用千星沙箱 7.2.0.49085326 时请下载 [v1.11.0](https://github.com/ThaiShangWangQing/miliastra-sandbox-plus/releases/tag/v1.11.0)。

**这是预发布测试版。** 建议先在关卡副本验证。需要稳定版可下载 [v1.15.0](https://github.com/ThaiShangWangQing/miliastra-sandbox-plus/releases/tag/v1.15.0)。

1. 在 [Releases](https://github.com/ThaiShangWangQing/miliastra-sandbox-plus/releases/tag/v1.16.0-beta.2) 下载以 `win-x64.zip` 结尾的完整包，对照发布页核对 SHA-256，完整解压到本机新目录。GitHub 自动生成的 Source code 需自行构建。
2. 双击 **首次部署.cmd**。如果检测到下载标记，查看列出的脚本，确认来源和摘要后再输入 `Y`。设备要求所有脚本签名时请遵循组织策略。详见[下载与脚本排错](使用说明.md#脚本没有数字签名或无法运行)。
3. 离线使用 **启动编辑器.cmd**。需要在线模式时使用 **启动在线编辑器.cmd**。升级后从新目录重新生成 MCP 配置。

[本版修复与备份恢复](发行说明.md) · [7.3 适配范围和回退](7.3适配说明.md)

### 多人实时协作

- **有限协作** 是默认的共享模式。勾选要共享的节点图、信号、脚本、复合节点和结构体，确认自动带入的依赖后再开房。
- **完全协作** 会发送完整 GIL。仅向可信成员发送邀请，接收者保留独立的本地副本。
- 在可直连的局域网或专用网络中共享编辑结果。可在画布左下角聊天，遇到冲突时逐项核对，退出前等待最终同步。详见[多人协作指南](多人协作.md)。

### 在线 MCP 与协作编辑

支持原生画布批量编辑、目录、信号、脚本、复合节点和在线备份。查看[在线与离线 MCP 对比](MCP在线与离线对比.md)。

[在线 MCP 1.3.0](在线使用说明.md#在线查询与操作) 提供 **19 个工具、5 个资源模板和 119 项操作**。其中 51 项可通过 `online_query` 只读调用。可以读取当前 WPF 的未保存节点图、引脚、目录和选区，也可以核对同账号同关卡已保存的资源、信号、脚本、日志与负载报告。结果会注明数据来源。

离线编辑器可以合并人工和 Agent 对同一图的兼容改动，并刷新已打开的画布。遇到同一字段冲突或删除与编辑冲突时会提示用户。在线编辑支持用节点位置、注释版本或画布摘要核对并发修改。

### 图族和引脚

支持角色操控技能、职业和整数过滤器节点图，覆盖国服 7.3 原生注册的 11 个图族。新增目录诊断、四种类型的常量写入、泛型推导和当前画布读取。请查看[图族对照、引脚索引与用法](TCP平台/MCP/README.md#图族目录与孤立资源)。

### 游戏在线模式

游戏尚未运行时使用 [启动在线编辑器.cmd](启动在线编辑器.cmd)，进入「我的奇域」打开本地关卡。游戏已在编辑关卡时，正常关闭原 WPF 后可用同一入口连接。离线模式继续使用 `启动编辑器.cmd`。操作和配置步骤见[在线使用说明](在线使用说明.md)。

## 项目设计用途

- **离线开发**。在 Windows 上打开本地关卡，编辑节点图时无需启动游戏。
- **编辑器增强**。改善节点图的注释、整理、导出、错误定位和负载报告阅读体验。下文的部署步骤只更新离线副本。
- **Agent 接入**。让支持 MCP 的开发工具查询关卡资源、协助编辑节点图、预演修改并核对保存结果。

## 项目功能

### 注释优化

节点注释和自由注释均支持多行显示。拖动边框可以调整尺寸，编辑时可以改变字体、字号、颜色、高亮和对齐方式，添加粗体、斜体、下划线、删除线、超链接、图片、动图或视频。

![富文本注释编辑器中的字号、文字样式、对齐和媒体工具](docs/screenshots/rich-comments.png)

文字、格式和尺寸修改会进入编辑历史，可分页查看、撤销和重做。关卡保留原生可读的文字，扩展样式、链接和图片数据存放在同目录的 `<关卡编号>.gil.comments.json`。移机关卡时请一并复制该文件，视频还依赖本机媒体文件。

### 节点图整理

点击画布底部的 **整理节点图**，选择 **整理全部节点**，或用 **选择整理范围** 框选局部节点。框选到视图边缘时画布会自动滚动。整理根据连线划分区域，优先安排执行流并保留原有连接，完成后可撤销。

![底部工具栏右侧的整理节点图按钮](docs/screenshots/graph-layout.png)

> 分支密集、跨区连线较多的复杂图仍可能出现绕线或留白不理想的情况。可以分区整理后手动微调，欢迎提交相关可行的优化建议或方案。

### 节点图导出与另存为

在资源管理器中右键点击节点图，选择 **导出为其他文件**，可导出完整画布 PNG、节点图数据 JSON 或原生资产 GIA。PNG 覆盖整张画布。选择 **另存为其他节点图** 可在关卡内创建一份可继续编辑的副本。

| 编辑历史与撤销 | 节点图右键菜单 |
| :---: | :---: |
| <img src="docs/screenshots/edit-history.png" width="330" alt="编辑历史分页显示文字、颜色和字号的修改"> | <img src="docs/screenshots/graph-menu.png" width="250" alt="导出为其他文件、复制节点图 ID 和另存为其他节点图"> |

### 内容校验优化

在顶部菜单打开 **内容校验**，按 **试玩校验** 或 **风险检查** 筛选，逐页查看当前关卡的结果。

![内容校验在编辑器顶部菜单中的位置](docs/screenshots/validation-menu.png)

编辑器会将同类问题分组。涉及连线时，结果会尽可能列出图名、节点 ID、引脚和连接方向。单击 **跳转** 可以打开对应节点图，有节点定位信息时还能直接选中问题节点。

![风险检查按图列出问题连线的两端、引脚说明和跳转按钮](docs/screenshots/validation-results.png)

离线检查使用已保存的关卡和可取得的 WPF 图模型。需要游戏运行状态、实际上传包或服务器回执的项目会标为 **未能核验**。本地结果不能代替正式试玩和在线判定。

### 负载检测

选择已有的负载报告和玩家，再点击异常时刻，可以对照前后五秒的负载变化、现场截图和对象明细。曲线、指标卡片和详情表会随窗口尺寸调整。离线编辑器可查看历史采样，新版保留全局和服务器两种模式。可切换节点图占用与系统占用，并查看时间窗口和时刻截图。旧报告缺少服务器明细时，该页会保持空白。新的运行数据仍需在游戏中采集。

客户端负载列表的分母读取当前关卡「基础配置 → 负载设置」。高、中、低分别显示 4000、2000、1000，采样时达到该值的 60% 开始告警，曲线上两条红线对应 100% 和 150%。列表沿用采样时的异常标记。同一历史报告换关卡查看时，分母可以变化，原始记录保持不变。

![负载检测窗口展示异常时刻、趋势图、现场截图及对象负载占比](docs/screenshots/load-monitor.png)

### MCP 接口

Codex、Claude Code、VS Code 等客户端可用 stdio 或 Streamable HTTP 接入同一关卡。当前版本为 **MCP 1.11.0 / NativeSession r3.25 / WPF 扩展 r1.16.0**，已与国服 `7.3.0.49816948` 编辑器联调。

离线服务提供 **23 个工具、5 个资源模板和 114 项可发现操作**，其中 48 项支持事务。工具是客户端直接调用的入口，例如 `editor_invoke`。操作是通过这些入口执行的具体任务，例如 `folder.search`。按会话查询 `editor_operations` 可查看哪些操作当前可用。

| 任务 | 常用工具或操作 |
| --- | --- |
| 会话和资源 | `editor_sessions`、`editor_open`、`editor_attach`、`editor_close` 管理会话。用 `editor_resources`、`editor_resource_get` 和 `editor_references` 查看文档和引用 |
| 文件夹和节点图 | `folder.tree`、`folder.search`、`folder.contents` 查询目录。可创建、改名、移动、递归复制和删除目录，也可用 `graph.duplicate`、`graph.move`、`script.move` 管理资源 |
| 编辑节点图 | `editor_graph_get` 读取图、节点坐标、引脚和连线。`editor_graph_edit` 编辑节点、变量和连接。`graph.properties.get`、`graph.properties.set` 处理图名与适用的过滤器间隔 |
| 信号和复合节点 | `signal.*` 管理信号、参数、角色节点和引用。`compound.*` 可将选区封装为服务端复合节点，编辑虚拟引脚、换绑实现图和查询调用方 |
| WPF 窗口和画布 | `ui.open`、`ui.locate`、`ui.canvas.select` 打开资源、定位和多选节点。`graph.current`、`graph.capture`、`graph.introspect` 读取当前图、未保存快照和实际引脚。`graph.comment.*`、`graph.layout`、`graph.undo`、`graph.redo` 和 `graph.save` 操作实际画布 |
| 内容校验 | `validation.run` 在无窗口时检查已保存关卡。连接 WPF 后可用 `validation.open`、`validation.refresh`、`validation.get`、`validation.jump` 和 `validation.close` 操作结果页 |
| 备份和还原 | `backup.create` 显式备份关卡、注释、日志设置及外部 Lua 文件。`backup.list` 和 `backup.get` 查看备份。`backup.restore` 支持预演，正式还原前会保留当前版本 |
| 导入与导出 | 用 `editor_asset_import` 导入 GIA，`editor_script_export` 导出脚本。`graph.export` 支持 JSON、GIA 和 PNG，渲染 PNG 需要 WPF 窗口 |
| 日志与知识库 | `editor_logs`、`editor_reports` 读取日志和负载报告。`debug.watch.*` 配置监听，`debug.trace.read` 读取已有轨迹。`knowledge_search`、`knowledge_read` 和 `knowledge_update` 检索和维护本地知识库 |

结构体类型设计、完整控件布局、整关规则编辑和实际运行节点图仍依赖游戏内相应功能。查看[接入示例](#接入-mcp)、[完整操作说明](TCP平台/MCP/README.md)或[机器可读接口契约](TCP平台/MCP/编辑器接口契约.json)。

## 一键部署到新设备

Windows 预编译包已包含 .NET、Python 和 MCP 依赖。双击 `首次部署.cmd` 即可，无需安装 SDK。若未自动识别安装目录，请参阅[首次部署说明](使用说明.md#下载与部署)。

### 从源码构建

适用于 Windows 10/11 x64。请先安装《原神》及千星奇域编辑器（`<游戏目录>\BeyondAssets\BeyondAssistEditor`），并准备 .NET 10 SDK 或更高版本。使用关卡列表或 MCP 时还需要 Python 3.10 或更高版本。

```powershell
git clone https://github.com/ThaiShangWangQing/miliastra-sandbox-plus.git
cd miliastra-sandbox-plus
.\部署.cmd
.\启动编辑器.cmd -ListLevels
```

在列表中找到自己的关卡编号，替换下面示例中的数字。直接运行 `启动编辑器.cmd` 也可以交互选择账号和关卡。

```powershell
.\启动编辑器.cmd -LevelId 1073741888
```

<details>
<summary>查看部署步骤和可选参数</summary>

1. 从手动参数、启动器登记或常见安装路径找到包含 `beyond_pkg_version` 的游戏目录。
2. 读取编辑器文件清单，比对 `BeyondEditor.dll` 的 MD5 和 `TCP平台/WpfCanvas/editor-profile.json` 中的版本指纹。版本不匹配时停止部署。
3. 在临时副本中移除清单外的旧扩展。若安装目录保留了同版原文件备份，则按 MD5 补齐副本内缺失或有变化的文件。游戏安装目录保持原样。
4. 补入节点定义索引和目录数据。按随包环境、本机 MCP 虚拟环境和系统 Python 的顺序查找解释器。
5. 构建 `TCP平台/WpfCanvas/bin/r1.16.0/OfflineCanvas.dll` 和 `TCP平台/原生路径还原-CSharp/bin/r3.25/NativeSession.exe`，运行 `--check-editor` 核对原生符号。
6. 生成 `文件清单.json`。可用 `python verify_files.py` 复查清单中的文件。

| 参数 | 作用 |
| --- | --- |
| `-GameRoot <目录>` 或 `-EditorSource <目录>` | 指定游戏根目录或编辑器目录 |
| `-NodeDefs <文件>` 或 `-Catalogs <目录>` | 指定节点定义或内容校验数据 |
| `-SkipEditor` 或 `-SkipBuild` | 已有副本或构建产物时跳过相应步骤 |
| `-Verify` | 逐个核对复制结果和清单中的 MD5 |
| `-Force` | 强制重建编辑器副本，旧副本备份到 `TCP平台\版本备份` |
| `-InstallMcp -Client VSCode` | 安装 MCP 依赖并输出客户端配置 |

</details>

## 接入 MCP

使用 Windows 预编译包时，在解压目录运行 `.\生成MCP配置.cmd -Client Codex`，也可选择 `Claude` 或 `VSCode`。从源码构建且尚未安装依赖时，先运行 `.\部署.cmd -InstallMcp -Client Codex`。将输出加入对应客户端的 MCP 配置。移动项目目录后请重新生成配置。

```powershell
.\生成MCP配置.cmd -Client Codex
.\生成MCP配置.cmd -Client Claude
.\生成MCP配置.cmd -Client VSCode
```

默认使用 stdio。需要 Streamable HTTP 时，在本机启动下列服务，将客户端连接到 `http://127.0.0.1:8765/mcp`。

```powershell
& '.\TCP平台\MCP\启动MCP.cmd' -Transport http -Port 8765
```

**第一次调用可以先搜索关卡中的碰撞事件。** 用 `editor_sessions` 获取会话列表，将目标的 `instance` 传给 `editor_attach`。把返回的 `session` 填进下列参数，调用 `editor_invoke`。

```json
{
  "session": "<会话编号>",
  "operation": "folder.search",
  "arguments": { "query": "碰撞", "pageSize": 20 }
}
```

**写入前先调用 `backup.create` 并确认快照 ID。** 用 `editor_describe` 查参数，写入时携带最新的 `expectedRevision` 和唯一的 `requestId`。仅将 `transactional: true` 的操作放入 `editor_transaction`，可先用 `preview: true` 预演。发生修订冲突时先重读目标。

离线 WPF 注释和整理操作默认保留在画布中。传入 `save: true` 或单独调用 `graph.save` 后，检查返回的 `saved` 和 `verifiedLevelSha256`，确认已落盘。

## 环境要求

预编译包只需要下表第一项。其余两项用于从源码部署。

| 组件 | 用途 |
| --- | --- |
| Windows 10/11 x64 与已安装的千星奇域编辑器 | 为离线副本提供编辑器程序和界面资源 |
| .NET 10 SDK 或更高版本 | 构建 `net10.0-windows` 的本地宿主及 `net8.0-windows` 的 WPF 扩展 |
| Python 3.10 或更高版本 | 关卡索引和 MCP 服务。使用文件哈希复核脚本建议 Python 3.11 或更高版本 |

## 随仓库发布的运行数据

| 文件 | 用途 |
| --- | --- |
| `TCP平台/原生路径还原-CSharp/` 下的 `BaseCatalog.pb`、`OfficialObjects.pb`、`EntityCatalog.tsv` | 内容校验和官方对象库，构建时内嵌 |
| `TCP平台/原生路径还原-CSharp/LuaCompiler/BeyondLuaSyntax.dll` | 外部 Lua 语法校验 |
| `数据/编辑器补充/node_defs.json` | 节点定义索引，部署时自动补入 `编辑器/Resource/Json/Beyond/` |

这些文件已在 `.gitignore` 中列为例外。目录数据变更时可通过 [BuildCatalog.py](TCP平台/原生路径还原-CSharp/BuildCatalog.py) 使用 `TextMap` 和 `ExcelBinOutput` 导出数据重建。Lua 语法库的构建方法见 [LuaCompiler/build.py](TCP平台/原生路径还原-CSharp/LuaCompiler/build.py)。部署时也可用 `-NodeDefs` 或 `-Catalogs` 指向新版本文件。

## 运行架构

```text
Agent / MCP 客户端
        │ stdio 或 Streamable HTTP
        ▼
TCP平台/MCP（Python 适配器）
        │ 当前 Windows 用户的命名管道
        ▼
NativeSession（本地 TCP 宿主、关卡读写与备份）
        │ 回环 TCP 与画布命名管道
        ▼
千星奇域 WPF 编辑器 + OfflineCanvas（离线扩展）
```

## 目录

| 路径 | 说明 |
| --- | --- |
| [首次部署.cmd](首次部署.cmd) / [部署.ps1](部署.ps1) | 定位、校验、复制和构建 |
| [start.ps1](start.ps1) / [启动编辑器.cmd](启动编辑器.cmd) | 选择账号与关卡 |
| [TCP平台/环境.ps1](TCP平台/环境.ps1) | 查找 Python、.NET 运行时与 SDK |
| [TCP平台/MCP](TCP平台/MCP) | MCP 服务、编辑器会话、关卡索引和验证脚本 |
| [TCP平台/WpfCanvas](TCP平台/WpfCanvas) | 画布扩展源码与版本绑定 |
| [TCP平台/原生路径还原-CSharp](TCP平台/原生路径还原-CSharp) | TCP 宿主、关卡和资源读写 |
| [数据](数据) | 编辑器补充文件、知识索引与 MCP 数据 |
| [使用说明.md](使用说明.md) | 功能与操作说明 |

## 编辑器更新

游戏更新后，先只读核对新版编辑器，再加上 `--apply` 更新离线副本。若新版改变了混淆符号，兼容性检查会列出缺失项。此时需要按新版重新核对 `editor-profile.json`，并通过 `--profile` 指定新配置复验。

```powershell
$editor = 'D:\Genshin Impact Game\BeyondAssets\BeyondAssistEditor'
python -I -B -X utf8 .\update_editor.py $editor
python -I -B -X utf8 .\update_editor.py $editor --apply
```

便携版可将上面的 `python` 换成 `& '.\运行环境\Python\python.exe'`。

## 第三方资料与许可

本项目原创代码采用 [MIT 许可证](LICENSE)。`TCP平台/MCP开发/` 的规范文档版权归 MCP 原作者。`TCP平台/知识库/Miliastra-toolbox-main/` 来自第三方“千星奇域工具箱”。[Lua 5.3.5 许可证](TCP平台/原生路径还原-CSharp/LuaCompiler/LICENSE.txt)及其他说明见 [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md)。

## 反馈与贡献

本项目于 2026 年 10 月正式立项，12 月中旬完成首版开发。使用时如果遇到 bug 或有功能需求，欢迎通过 [GitHub Issues](https://github.com/ThaiShangWangQing/miliastra-sandbox-plus/issues) 或邮箱 [1589253381@qq.com](mailto:1589253381@qq.com) 反馈。

提交问题时，请尽量附上编辑器版本、复现步骤、预期结果和实际表现。欢迎开发者改进现有功能并提交 Pull Request。
