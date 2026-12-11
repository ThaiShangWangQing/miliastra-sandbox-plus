# 千星沙箱plus

**Miliastra Sandbox Plus** · 《原神》千星奇域 UGC 编辑器的离线增强与自动化工具集

> 非官方项目，与 miHoYo / HoYoverse 无关。本项目不包含游戏客户端、编辑器程序或游戏资源，使用者需自行安装并拥有合法授权的游戏与编辑器。请遵守游戏服务条款，仅将本项目用于个人学习、研究与互操作测试。

## 项目内容

千星沙箱plus 由三部分组成：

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
- **WPF 画布扩展**：离线注释、富文本/图片/视频/GIF、历史记录分页、节点图整理、PNG/JSON/GIA 导出、内容校验界面。
- **MCP 服务**：让 Codex、Claude Code、VS Code 等 Agent 通过标准 MCP 工具读取会话、选择节点、导出图、执行校验与受控写入。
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

发布前已移除 9 个包含本机路径或账号信息的 blob，对应引用可能显示不可用；其余索引与文档不受影响。

## 未包含的内容

以下内容因体积、版权或隐私原因不随仓库发布：

- 游戏编辑器程序、语言文件、节点定义、`assets.bin` 等游戏资源；
- 随包 Python/.NET 运行时；
- 示例关卡、真实存档、日志与调试输出；
- 反编译的原生游戏代码；
- 从游戏提取的 `*.pb` 目录数据与 `EntityCatalog.tsv`；
- 完整离线包的 `文件清单.json`。

这些文件需要使用者从自己的合法安装中准备，或按项目内脚本在本地生成。

## 第三方资料

- `TCP平台/MCP开发/` 下的 MCP 规范文档版权归 Model Context Protocol 原作者，按其许可证使用。
- `TCP平台/知识库/Miliastra-toolbox-main/` 为第三方“千星奇域工具箱”快照，未找到独立 LICENSE 文件，版权归原作者所有；再分发前请先确认授权。
- `TCP平台/知识库/更新日志内容对比/` 使用 MIT License；其中归档的官方/社区文档内容版权归原作者所有。
- `数据/` 中的文档文本与 blob 来自公开文档整理，内容版权归原作者所有，仅作为离线检索资料保留。
- `TCP平台/原生路径还原-CSharp/LuaCompiler/LICENSE.txt` 为 Lua 5.3.5 的 MIT 许可证。

## 许可证

本项目原创代码采用 [MIT License](LICENSE)。第三方文档、规范与代码保留其各自许可证。
