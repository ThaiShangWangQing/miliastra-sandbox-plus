# 千星沙箱plus

**Miliastra Sandbox Plus** · 《原神》千星奇域 WPF节点图编辑器的功能优化版

> 非官方项目，与 miHoYo / HoYoverse 无关。本项目不包含游戏客户端、编辑器程序或游戏资源，使用者需根据项目内提供的相关说明文档自行完成项目与游戏编辑器的环境配置。

## 项目设计用途

1. **离线开发**：脱离原神程序，在离线环境下进行节点图开发，减少对开发者设备条件的要求。
2. **在线增强**：在游戏中在线编辑节点图时，提供更舒适的编辑功能和设计。
3. **Agent 接入**：将 Agent 接入千星沙箱节点图开发工作，探索 AI 在千星开发中的使用方式。

## 项目功能

千星沙箱plus 在千星奇域 WPF 节点图编辑器之外提供一层离线扩展与自动化接口，重点实现以下四项能力。

### 注释优化

- 优化了原生编辑器中注释不支持多行显示和调整尺寸/富文本等弊病，并为注释加入了较为全面的富文本工具，支持字号/字体/颜色/高亮/超链接等，并增加了视频/动图和图片的支持。
- 相关注释新内容同步入历史记录和撤回项中。

### 节点图整理

节点图编辑器内新增工具“整理节点图”，支持整理节点图内全部节点和选中部分区域内的节点。

> 局限：当前整理效果对于复杂节点图并不理想，美观性较差，需要有能力的开发者后续继续优化。

### 内容校验优化

将本体编辑器中试玩时的校验机制和风险检查功能移植入 plus 版沙箱，并优化了部分报错描述，使得更加易于理解和定位（如节点图增加了问题节点ID和问题引脚描述，并支持跳转至问题节点图）。

### MCP 接口

MCP 服务让 Codex、Claude Code、VS Code 等 Agent 通过标准 MCP 工具直接读写当前关卡：

- **接入方式**：stdio 或 Streamable HTTP；适配器 1.7.0、宿主 NativeSession r3.17，已与 CN 7.2.0.49085326 联调。当前提供 23 个 MCP 工具、5 个资源模板和 60 项可发现操作。
- **会话与资源**：`editor_sessions`、`editor_open`、`editor_attach`、`editor_close` 管理会话；`editor_resources`、`editor_resource_get`、`editor_references` 查询资源与引用。
- **节点图读写**：`editor_graph_get` 返回原始 protobuf、节点坐标、端口与连线；`editor_graph_edit` 编辑节点、引脚、连线、变量与图。
- **事务写入**：`editor_invoke` 单项执行，`editor_transaction` 原子执行多项；按 SHA-256 修订校验，携带 `expectedRevision` 与 `requestId`，支持 `preview:true` 预演，失败不提交已执行的前序步骤。
- **导入导出**：`editor_asset_import` 整包导入，`editor_script_export` 导出脚本，`editor_blob_read/write` 分块传输。
- **日志与调试**：`editor_logs`、`editor_reports`、`debug.watch.*`、`debug.trace.read`、`debug.logs.follow`。
- **知识库**：`knowledge_sources`、`knowledge_search`、`knowledge_read`、`knowledge_update` 检索与更新本地文档索引。
- **WPF 选区**：`ui.window`、`ui.focus`、`ui.selection`、`ui.expand`/`ui.collapse`/`ui.select`、`ui.canvas.get`/`ui.canvas.select`。

写入前必须先备份：把当前 `<关卡编号>.gil` 及相关资源复制到 `TCP平台备份`，再携带最新修订号提交。

当前局限（以下能力需使用 WPF 界面或整包导入完成）：

- **没有窗口跳转类操作**：不提供 `ui.open`、`ui.locate`，也无法打开“内容校验”结果并跳到对应节点图；`ui.*` 仅覆盖窗口、选区、画布多选和目录展开。
- **不能写注释、布局和图属性**：`editor_graph_edit` 只接受 node / pin / edge / variable / graph 五类操作，没有 `graph.comment`、`graph.layout`、`graph.properties`。因此本项目的注释优化与节点图整理目前只在 WPF 侧生效。
- **信号只能读出和提交已有草稿**：只有 `signal.list` 与 `signal.apply`，不能在 MCP 中新建、编辑或删除信号。
- **没有结构体、复合节点与控件树编辑**，也没有关卡设置读写。
- **没有显式备份/还原接口**：宿主会自动备份，但 Agent 无法通过 MCP 主动列出或还原备份。
- **`graph.duplicate` 尚未注册到可发现操作**，`resource.replace` 仅支持少数记录类型。

> **上述 MCP 功能限制预计在下周完成修复。**

## 运行架构

```text
Agent / MCP 客户端
        │  stdio 或 http
        ▼
TCP平台/MCP（Python MCP 服务）
        │  本地回环 TCP + 命名管道
        ▼
TCP平台/原生路径还原-CSharp（原生宿主 / 关卡读写）
        │
        ▼
千星奇域 WPF 编辑器 + TCP平台/WpfCanvas（离线扩展）
```

- **离线打开与保存**：直接打开本机 `BeyondLocal` 存档或独立 `.gil` 副本，不启动游戏。
- **原生宿主**：建立与 WPF 编辑器的本地连接，处理关卡、资源、脚本、节点图等读写。
- **便携入口**：`start.ps1` / `启动编辑器.cmd` 负责选择账号与关卡，`生成MCP配置.ps1` 生成客户端配置。

## 目录

| 目录 | 说明 |
| --- | --- |
| `TCP平台/MCP/` | MCP 服务、编辑器会话、关卡索引、画布/导出/校验工具、接口契约 |
| `TCP平台/MCP开发/` | MCP 规范与开发资料（第三方规范文档，版权归原作者） |
| `TCP平台/WpfCanvas/` | WPF 离线画布扩展源码：注释、历史、布局、导出、校验 |
| `TCP平台/原生路径还原-CSharp/` | 原生宿主、TCP 会话、关卡/资源/脚本读写与校验 |
| `TCP平台/知识库/` | 离线参考资料：千星奇域工具箱快照、更新日志抓取与对比工具及归档 |
| `数据/` | MCP 内容索引与内容寻址存储：`active.json`、文档 `pages`、`blobs/<sha256>` |
| `使用说明.md` | 完整功能与操作说明 |
| `start.ps1` / `启动编辑器.cmd` | 启动入口 |
| `生成MCP配置.ps1` | 生成 Codex / Claude / VS Code 的 MCP 配置 |

## 环境要求

- Windows 10/11 x64
- 已安装《原神》千星奇域编辑器（`BeyondAssistEditor`）
- .NET 8 SDK（构建 WPF 扩展与原生宿主）
- Python 3.10+（运行 MCP 服务与测试工具）

## 构建

```powershell
dotnet build .\TCP平台\WpfCanvas\WpfCanvas.csproj -c Release
dotnet build .\TCP平台\原生路径还原-CSharp\NativeSession.csproj -c Release
```

MCP 依赖：

```powershell
python -m pip install -r .\TCP平台\MCP\requirements.txt
```

构建后将 `OfflineCanvas.dll` 与 `editor-profile.json` 放到编辑器目录，或使用 `update_editor.py` 按本机安装位置进行核对与切换。具体步骤见 [使用说明.md](使用说明.md)。

## 快速开始

1. 安装并确认千星奇域编辑器可以正常启动。
2. 构建 `WpfCanvas` 与 `NativeSession`，或使用你自己的部署脚本把扩展放到编辑器目录。
3. 在仓库根目录运行：

```powershell
.\start.ps1 -ListLevels
.\start.ps1 -LevelId 1073741888
```

4. 生成 MCP 配置并接入 Agent：

```powershell
.\生成MCP配置.ps1 -Client VSCode
.\生成MCP配置.ps1 -Client Claude
.\生成MCP配置.ps1 -Client Codex
```

MCP 也可单独以 HTTP 方式启动：

```powershell
& '.\TCP平台\MCP\启动MCP.ps1' -Transport http -Port 8765
```

## 知识库与数据

`TCP平台/知识库/` 和 `数据/` 是两套用途不同的离线资料：

- **`TCP平台/知识库/`**：给人阅读、检索和对比的资料与工具源码，约 75 MB。
  - `Miliastra-toolbox-main/`：第三方“千星奇域工具箱”快照，包含后端、前端、知识库、MCP/Skills；
  - `更新日志内容对比/`：官方更新日志抓取、解析、对比工具及归档 HTML/综合指南镜像。
- **`数据/`**：MCP 运行时实际读取的内容索引，约 25 MB。
  - `knowledge/active.json`：当前启用的索引版本（如 7.2）；
  - `knowledge/<index>/pages/`：按栏目整理的官方文档文本；
  - `knowledge/<index>/对比结果_*.txt`：版本更新对比快照；
  - `blobs/<sha256>/`：内容寻址存储，供 `editor://blobs/<sha256>` 读取，文件名即内容哈希。

详细结构见 [TCP平台/知识库/README.md](TCP平台/知识库/README.md) 和 [数据/README.md](数据/README.md)。

发布版本已移除开发环境下使用的账号和本机路径，在新环境下运行请自行结合本机路径和UID等完成配置。

## 未包含的内容

以下内容因体积、版权或隐私原因不随仓库发布：

- 游戏编辑器程序、语言文件、节点定义、`assets.bin` 等游戏资源；
- 随包 Python/.NET 运行时；
- 示例关卡、真实存档、日志与调试输出；
- 完整离线包的 `文件清单.json`。

这些文件需要使用者从自己的合法安装中准备，或按项目内脚本在本地生成。

## 第三方资料

- `TCP平台/MCP开发/` 下的 MCP 规范文档版权归 Model Context Protocol 原作者，按其许可证使用。
- `TCP平台/知识库/Miliastra-toolbox-main/` 为第三方“千星奇域工具箱”快照，来自 [1475505/Miliastra-toolbox](https://github.com/1475505/Miliastra-toolbox)，作者“神奇嘟嘟可”；未找到独立 LICENSE 文件，版权归原作者所有，再分发前请先确认授权。
- `TCP平台/知识库/更新日志内容对比/` 为[千星奇域更新日志对比工具](https://github.com/ThaiShangWangQing/-)，使用 MIT License；其中归档的官方/社区文档内容版权归原作者所有。
- `数据/` 中的文档文本与 blob 来自公开文档整理，内容版权归原作者所有，仅作为离线检索资料保留。
- `TCP平台/原生路径还原-CSharp/LuaCompiler/LICENSE.txt` 为 Lua 5.3.5 的 MIT 许可证。

## 许可证

本项目原创代码采用 [MIT License](LICENSE)。第三方文档、规范与代码保留其各自许可证。

## 反馈与贡献

当前项目于 2026 年 10 月正式立项，12 月中旬完成开发。虽然历时较久，但仍然存在不尽如人意的地方。如果在使用时发现相关 bug 或有需要的功能，请通过 issue 或邮箱 [1589253381@qq.com](mailto:1589253381@qq.com) 等方式提交问题；有能力的开发者也可自行完成功能优化并提交相关 PR。
