**Miliastra Sandbox Plus** · 《原神》千星奇域 WPF 节点图编辑器的功能优化版

> 非官方项目，与 miHoYo / HoYoverse 无关。本项目不包含游戏客户端、编辑器程序或游戏资源；部署脚本会从你自己的合法安装中复制编辑器，并用游戏自带的 `beyond_pkg_version` 清单校验它。

## 项目设计用途

1. **离线开发**：脱离原神程序，在离线环境下进行节点图开发。
2. **在线增强**：在游戏中在线编辑节点图时，提供更舒适的编辑功能。
3. **Agent 接入**：把 Agent 接入千星沙箱节点图开发。

## 一键部署到新设备

前提：该设备已安装《原神》与千星奇域编辑器（`<游戏目录>\BeyondAssets\BeyondAssistEditor`），并装好 .NET 10 SDK；Python 3.10+ 可选（关卡列表与 MCP 需要）。

```powershell
git clone <本仓库>
cd miliastra-sandbox-plus
.\部署.ps1
```

部署脚本按顺序完成：

1. **定位游戏**：`-GameRoot` → 启动器登记（`HKCU\Software\miHoYo\HYP\hk4e_cn\GameInstallPath`）→ 常见安装路径，并要求目录内有 `beyond_pkg_version`。
2. **读取游戏清单**：`beyond_pkg_version` 逐行记录 `BeyondAssets/BeyondAssistEditor` 下每个文件的 `md5`/`fileSize`，因此它既是“编辑器到底该有哪些文件”，也是“这份编辑器是否是官方版本”的判据。
3. **校验版本指纹**：清单里 `BeyondEditor.dll` 的 md5 与 `TCP平台/WpfCanvas/editor-profile.json` 的 `editorDllMd5` 比对，不一致直接终止（说明客户端版本与符号绑定不匹配）。
4. **复制并还原**：按清单复制编辑器；安装目录里若残留旧实验的 `OfflineCanvas.dll`、`CanvasHookRouter.dll` 等清单外文件会被移除（否则编辑器会优先加载它们，跑的是旧扩展）；被替换过的官方文件（如 `hostfxr.dll`，原件被改名成 `hostfxr_real.dll`）会按 md5 自动还原。
5. **节点定义索引**：从仓库自带的 `数据\编辑器补充\node_defs.json` 自动补入（游戏安装目录里没有这个文件），也可用 `-NodeDefs <文件>` 覆盖。
6. **准备 Python**：随包 `运行环境\Python` → `%LOCALAPPDATA%\BeyondEditorMCP\python-v1` → 系统 `python`；都没有则提示安装（只影响关卡列表与 MCP）。
7. **构建**：`dotnet build` 产出 `TCP平台/WpfCanvas/bin/r1.11.0/OfflineCanvas.dll` 与 `TCP平台/原生路径还原-CSharp/bin/r3.21/NativeSession.exe`。
8. **符号自检**：用构建产物执行 `OfflineCanvas.dll --check-editor`，确认该编辑器能被离线扩展加载。
9. **生成整包清单**：写出 `文件清单.json`（UTF-8 无 BOM），可随时用 `verify_files.py` 复核。

常用参数：

| 参数 | 作用 |
| --- | --- |
| `-GameRoot <目录>` / `-EditorSource <目录>` | 手工指定游戏根或编辑器目录 |
| `-NodeDefs <文件>` | 补入节点定义索引 |
| `-Catalogs <目录>` | 补入内容校验用的目录数据（见下） |
| `-SkipEditor` / `-SkipBuild` | 跳过编辑器复制 / 跳过构建（已有产物时） |
| `-Verify` | 按清单逐个 md5 校验复制结果（较慢） |
| `-Force` | 强制重建编辑器副本（旧副本备份到 `TCP平台\版本备份`） |
| `-InstallMcp -Client VSCode` | 另装 MCP 依赖并生成客户端配置 |

部署完成后：

```powershell
.\start.ps1 -ListLevels
.\start.ps1 -LevelId 1073741888
```

## 环境要求

* Windows 10/11 x64
* 已安装《原神》千星奇域编辑器（`BeyondAssistEditor`）
* **.NET 10 SDK 或更高**（`NativeSession` 目标 `net10.0-windows`，`WpfCanvas` 目标 `net8.0-windows`）
* Python 3.10+（运行 `level_index.py` 与 MCP 服务；只有编辑器可不开）

## 随仓库发布的运行数据

以下文件属游戏导出内容，但为了让另一台“只装游戏”的机器也能零手工部署，已随仓库发布：

| 文件 | 用途 |
| --- | --- |
| `TCP平台/原生路径还原-CSharp/BaseCatalog.pb`、`OfficialObjects.pb`、`EntityCatalog.tsv` | 内容校验、官方对象库（构建时内嵌） |
| `TCP平台/原生路径还原-CSharp/LuaCompiler/BeyondLuaSyntax.dll` | 外部 Lua 语法校验 |
| `数据/编辑器补充/node_defs.json` | 节点定义索引，部署时自动补入 `编辑器/Resource/Json/Beyond/` |

这些文件名在 `.gitignore` 中有显式例外。游戏更新后若节点定义或对象表变化，用 `BuildCatalog.py`（需要 `TextMap`、`ExcelBinOutput` 导出）与 `LuaCompiler/build.py` 重新生成并覆盖；也可用 `-NodeDefs` / `-Catalogs` 指向新版本文件。

## 运行架构

```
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

## 目录

| 目录 | 说明 |
| --- | --- |
| 部署.ps1 | 新设备一键部署（定位、校验、复制、构建、生成清单） |
| start.ps1 / 启动编辑器.cmd | 启动入口：选择账号与关卡 |
| TCP平台/环境.ps1 | Python / .NET 运行时与 SDK 的统一解析 |
| TCP平台/MCP/ | MCP 服务、编辑器会话、关卡索引、校验工具 |
| TCP平台/WpfCanvas/ | WPF 离线画布扩展源码（含 editor-profile.json 绑定） |
| TCP平台/原生路径还原-CSharp/ | 原生宿主、TCP 会话、关卡/资源读写 |
| 数据/ | MCP 内容索引与内容寻址存储 |
| 使用说明.md | 完整功能与操作说明 |

## 编辑器更新

游戏更新后用同一套清单流程切换版本（先只读核对，再 `--apply`）。若新版改变了混淆符号，`--check-editor` 会列出缺失项，需要按新版反编译结果修订 `editor-profile.json` 并用 `--profile` 重验。

```powershell
& '.\运行环境\Python\python.exe' -I -B -X utf8 '.\update_editor.py' 'D:\Genshin Impact Game\BeyondAssets\BeyondAssistEditor'
& '.\运行环境\Python\python.exe' -I -B -X utf8 '.\update_editor.py' 'D:\Genshin Impact Game\BeyondAssets\BeyondAssistEditor' --apply
```

## MCP

适配器 1.8.0、宿主 r3.21 和画布扩展 r1.11.0 提供 23 个工具、5 个资源模板和 109 项操作。通过 `editor_operations` 查当前可用项，再用 `editor_invoke` 执行。修改关卡前先调用 `backup.create`。文件夹管理、信号、复合节点、注释、整理、内容校验和还原示例见 [MCP 使用说明](TCP平台/MCP/README.md)。


```powershell
.\生成MCP配置.ps1 -Client VSCode
& '.\TCP平台\MCP\启动MCP.ps1' -Transport http -Port 8765
```

## 第三方资料与许可

本项目原创代码采用 MIT License。`TCP平台/MCP开发/` 的规范文档版权归 MCP 原作者；`TCP平台/知识库/Miliastra-toolbox-main/` 来自第三方“千星奇域工具箱”；`LuaCompiler/LICENSE.txt` 为 Lua 5.3.5 的 MIT 许可证。详见 `THIRD_PARTY_NOTICES.md`。
