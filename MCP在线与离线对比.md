# 在线与离线 MCP 对比

适用千星沙箱 Plus v1.16.0-beta.2，国服 WPF 7.3.0.49816948。在线适配器为 1.3.0，离线适配器为 1.11.0。

**在打开的游戏关卡里协助编辑，选在线 MCP。批量改动多个资源、导入整包或还原备份，选离线 MCP。** 两套服务都支持 stdio 和本机 Streamable HTTP。请勿让离线宿主同时写入游戏正在编辑的同一份关卡。

## 一览

| 比较项 | 离线 MCP | 在线 MCP |
| --- | --- | --- |
| 服务名 | `beyond-offline-editor` | `beyond-online-editor` |
| 本机 HTTP 默认端口 | 8765 | 8766 |
| 工具 / 资源模板 | 23 / 5 | 19 / 5 |
| 登记操作 | 114 | 119 |
| 只读分类 | 41 项标记为 `write=false` | 51 项可经 `online_query` 调用 |
| 批量能力 | `editor_transaction` 可组合 48 种标为 `transactional=true` 的操作 | `online_graph_edit` 可组合 18 种同图操作，每批至多 256 步 |
| 工作对象 | 本地宿主管理的 GIL，可不启动游戏。部分画布操作须打开 WPF | 当前已连接游戏的 WPF。读本机关卡文件时还须匹配当前关卡 |
| 修改与持久化 | 存档事务由本地宿主提交。WPF 草稿可单独请求保存 | 画布编辑先应用到 WPF，目录、信号等操作可能立即同步。最终关卡保存由游戏管理 |

工具是客户端直接调用的入口，操作是具体任务。例如 `online_graph_edit` 和 `online_invoke` 的 `graph.edit` 可完成同一种批量编辑。两个数字不能相加。两端有 **106 个同名操作**，在线另有 13 项，离线另有 8 项。操作名总数不能说明覆盖程度。

离线的 41 项只读分类全部出现在在线只读清单中。在线还将 `script.export` 归入只读，另有 9 项在线独有查询。离线 `graph.capture` 虽归入只读，指定 PNG 目标文件时仍按写操作检查参数。在线 `online_query` 禁止指定导出文件。

## 应该选择哪一端

| 任务 | 建议 |
| --- | --- |
| 查看人工尚未保存的图 | 使用与正在编辑的 WPF 对应的服务，先查 `graph.current`，再查 `graph.capture` 或 `graph.introspect`。有多张可见图时指定目标。 |
| 对照画布和磁盘数据 | 同一图分别调用 `graph.get`，指定 `view=live` 与 `view=saved`。核对具体节点和连线，避免把画布摘要当作 GIL 修订号。 |
| 在游戏里给一张图加节点、改常量、连线 | 在线打开普通图，读取画布摘要，先预演再应用。一个有变化的批次对应一条 WPF 撤销记录。 |
| 建图后引用新编号继续编辑，或跨多张图修改 | 离线先用 `backup.create` 建立快照，再用 `editor_transaction` 预演。可通过 `bindResultAs` 和 `$ref` 传递前序结果。 |
| 修改客户端脚本 | 内联源码使用离线版。已绑定的本关卡外部 Lua 文件使用在线 `script.get` 和 `script.write`。`script.reload` 单独请求同步，游戏内保存后用 `script.read` 核对正文。 |
| 导入 GIA | 离线可提交符合要求的包。在线可预览和打开原生导入窗口，目标目录和提交由用户在窗口中确认。 |
| 恢复旧关卡 | 先退出游戏中的关卡编辑，确认没有其他写入方。离线核对备份内容，先预演还原。 |

## 工具全表

两端有 4 个同名知识库工具。以下列出各端全部工具，同行按用途对应。参数以各端单独的工具说明为准。

| 用途 | 离线入口 | 在线入口 |
| --- | --- | --- |
| 查找与附着 | `editor_sessions`、`editor_attach` | `online_sessions`、`online_attach` |
| 打开与关闭宿主 | `editor_open`、`editor_close` | 由用户或启动器管理窗口 |
| 查操作清单与参数 | `editor_operations`、`editor_describe` | `online_operations`、`online_describe` |
| 分派操作 | `editor_invoke` | `online_query`、`online_invoke` |
| 节点图 | `editor_graph_get`、`editor_graph_edit` | `online_graph_get`、`online_graph_edit` |
| 跨资源事务 | `editor_transaction` | 无对应工具 |
| 资源与引用 | `editor_resources`、`editor_resource_get`、`editor_references` | `online_resources`、`online_resource_get`、`online_references` |
| 资产导入 | `editor_asset_import` | 经 `online_invoke` 打开导入窗口 |
| 脚本导出 | `editor_script_export` | `online_script_export` |
| 日志与报告 | `editor_logs`、`editor_reports` | `online_logs`、`online_reports` |
| 二进制数据 | `editor_blob_read`、`editor_blob_write` | `online_blob_read` |
| 知识库 | `knowledge_sources`、`knowledge_search`、`knowledge_read`、`knowledge_update` | 同名 4 项。在线 `knowledge_update` 仅预览版本差异，离线另支持 `apply` 发布本地索引。 |

两端的 5 个资源模板分别用于资源正文、图、操作说明、知识文档和二进制块。使用当前服务返回的 URI。在线二进制块保存在当前适配器进程内，按所选 WPF 进程与会话隔离，重启或缓存淘汰后应重新获取。

## 全部独有操作

### 仅离线登记的 8 项

| 操作 | 在线使用时的处理方式 |
| --- | --- |
| `asset.import` | 用 `asset.import.open` 预览并打开窗口，仍需确认导入。 |
| `backup.restore` | 在线可查备份并创建快照。还原需退出在线关卡，再用离线宿主。 |
| `compound.bind` | 在线支持创建、编辑名称和说明、提取及受保护的删除，未开放实现图换绑。 |
| `log.settings.set` | 在线可用 `debug.watch.live` 和 `debug.watch.set` 处理监听范围，不能整体替换原始配置。 |
| `mount.apply`、`mount.set` | 在线未提供原始挂载请求或整组挂载替换。 |
| `resource.replace` | 在线按资源类型调用有专门支持的操作，例如普通图的 `graph.replace`。 |
| `signal.apply` | 在线通过 `signal.create/edit/rename/delete` 管理信号，未开放整表提交。 |

### 仅在线登记的 13 项

| 操作 | 用途 |
| --- | --- |
| `session.check` | 核对当前目标是否仍有效。 |
| `get`、`set`、`ui.windows` | 读取画布和选区、设置选区、查询窗口和选区。两端另有 `ui.canvas.get`、`ui.canvas.select` 等。 |
| `graph.list`、`graph.read` | 浏览 WPF 已登记的普通图，读取实时图正文。 |
| `graph.edit` | 同图批量编辑。离线也能经专用工具 `editor_graph_edit` 完成图编辑。 |
| `script.list`、`script.get`、`script.reload` | 浏览实时脚本，查看绑定内容，发出原生脚本同步请求。 |
| `debug.watch.live` | 读取已打开日志面板的监听设置和修订。 |
| `asset.import.open` | 核对本机资产和 WPF 原生索引，按需打开导入窗口。 |
| `blob.read` | 分块读取当前会话生成的数据。两端均有专用分块读取工具。 |

## 同名操作的关键区别

| 操作 | 离线 | 在线 |
| --- | --- | --- |
| `graph.get`、`pin.list` | 可查可见画布或已保存内容。 | 普通图实时读取优先查可见画布，再查已加载的图。已保存数据需匹配 GIL。 |
| `folder.tree` 等目录查询 | 从本地关卡快照读取。 | 目录树、检索、路径、详情和内容默认优先匹配存档，`folder.list` 默认优先实时目录。改完目录请明确指定 `view=live`。 |
| `node.move`、`pin.set` 等 | 可经宿主提交存档事务，兼容的普通图编辑可以合并。 | 需要可见的目标图。单独移动节点可带 `expectedPosition`，同图批次可带 `expectedCanvasSha256`。 |
| `graph.save` | 核对 `saved`、`verifiedLevelSha256` 和目标内容。 | `saveRequested=true` 仅表示已请求保存。请在游戏内保存关卡，再查 `view=saved` 核对目标字段。 |
| `folder.delete`、`folder.duplicate` | 可删除子目录并保留资源，支持复制图目录或内联脚本目录。 | 只删空的自建目录。复制限节点图目录，逐项提交。若 `partial=true`，先核对 `items` 和 `failed`。 |
| `graph.delete`、`folder.delete`、`script.delete`、`compound.delete` | 按存档修订、请求标识和资源约束处理。 | 还要求 `expectedName`。删除普通图前须关闭该图的编辑页。 |
| `compound.edit`、`signal.edit` | 支持复合引脚表编辑及符合约束的信号定义变更。 | 复合定义只改名称和说明。已被图引用的信号受保护。 |
| `script.write` | 编辑 GIL 内联源码，已绑定外部文件的脚本不能直接写内联正文。 | 只更新已绑定且现存的关卡外部 Lua 文件。先查 `script.get`，将 `sourceSha256` 作为 `expectedSourceSha256`。保留备份，写入不会自动重载。 |
| `script.export` | 支持指定新导出文件，按写操作管理。 | 只在内存生成 GIA，可用 `online_blob_read` 读取。 |
| `debug.watch.set` | 读取本地监听配置修订后提交。 | 先打开日志面板，用 `debug.watch.live` 的 `settingsRevision`。`observed` 仅确认面板，重连后需重查。 |
| `backup.create` | 使用离线宿主的写入参数。 | 在 `arguments` 内传入已保存关卡的 `expectedRevision`。两端备份都不包含仅存在于画布里的未保存编辑。 |

## 同一任务的两种预演

以下是工具参数示例。将示例中的进程、会话、图和节点编号以及摘要替换为本次读取的值。两例均设置 `preview=true`，只演示将节点移到指定坐标。

**离线**　先调用 `editor_sessions` 和 `editor_attach` 取得会话与存档修订，再调用 `editor_graph_edit`。正式提交前先备份，使用新的唯一请求标识并复核修订。

~~~json
{
  "session": "替换为离线会话标识",
  "expectedRevision": "替换为当前GIL摘要",
  "requestId": "替换为本次预演的唯一标识",
  "graph": {"family": "20000", "id": "123"},
  "preview": true,
  "edits": [
    {"operation": "node.move", "arguments": {"nodeId": "7", "position": {"x": 600, "y": 240}}}
  ]
}
~~~

**在线**　先用 `online_sessions` 选择窗口，用 `ui.open` 打开普通图，再通过 `graph.capture` 取当前画布的 `sha256`。调用 `online_graph_edit` 时，图编号和提交选项在批次外层。

~~~json
{
  "pid": 12345,
  "session": "替换为在线会话标识",
  "family": "20000",
  "id": "123",
  "expectedCanvasSha256": "替换为当前画布摘要",
  "preview": true,
  "changes": [
    {"operation": "node.move", "arguments": {"nodeId": "7", "position": {"x": 600, "y": 240}}}
  ]
}
~~~

在线预演后核对 `wouldChange` 与 `projectedSha256`。正式应用时关闭预演，保留原先校验过的画布摘要。若画布变动导致冲突，重新读取后再决定如何合并。单独执行的目录、脚本或信号管理不受此批次的预演与撤销保护。

## 核对方式和依据

本表统计当前版本的注册能力。具体能否调用还取决于窗口、关卡、资源、草稿状态及版本。**未逐项证明所有操作在真实游戏中完成了持久化。** 需要核对在线结果时，先看 `observed` 或 `verifiedInWpf`，再按任务检查存档或外部文件。脚本重载与日志监听请求到达宿主后，仍须确认游戏侧状态。写入超时时先回读，避免重复创建。

- 离线工具来自 [服务入口](TCP平台/MCP/server.py) 和 [工具契约](TCP平台/MCP/编辑器接口契约.json)，操作来自 [操作注册与事务处理](TCP平台/MCP/editor_tools.py)。附着后用 `editor_operations` 查询当前的 `available`、`transactional` 及不可用原因。
- 在线工具和操作来自 [服务入口](TCP平台/MCP/online_mcp.py)、[读取分派](TCP平台/MCP/online_read.py) 和 [编辑分派](TCP平台/MCP/online_edit.py)。用 `online_operations` 核对 `readOnlyOperations`、`requiresSave` 和 `canvasOperations`，用 `online_describe` 查询单项说明。
- 进一步参阅[离线 MCP 使用说明](TCP平台/MCP/README.md)、[在线使用说明](在线使用说明.md)、[在线查询测试](测试/verify_online_read.py)和[隔离副本编辑测试](测试/verify_online_write.py)。
