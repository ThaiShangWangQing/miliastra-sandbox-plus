# 离线 WPF 节点图编辑器 MCP

适配器 1.7.0，宿主 NativeSession r3.17，已与 CN 7.2.0.49085326 的 BeyondEditor 联调。MCP 通过当前 Windows 用户的命名管道接入正在使用的关卡。Agent 可以独立断开和重新附着。WPF 和 MCP 使用同一套 GIL 提交、备份及整包导入代码。

## 写入前必须备份原件（强制）

任何 AI 在通过 MCP 修改关卡、节点图、资源、脚本、信号、目录或挂载之前，必须先完成对当前关卡的备份，再执行写操作。这是使用本 MCP 的硬性前置条件，不因事务自带备份而省略。

1. 先调用 `editor_sessions` / `editor_attach` 取得当前 `levelPath`、`session` 和 `revision`，只读确认目标关卡。
2. 在写事务之前，把当前 `<关卡编号>.gil` 复制到同目录的 `TCP平台备份` 中，文件名包含时间戳与用途，例如 `AI-20261210-153000-调整信号.gil`。宿主自动生成的备份可以保留，但不能替代这一步显式副本。
3. 关联资源（`external_lua_file`、`.comments.json`、导入用的 GIA 等）如会被本次操作改写，也要一并复制到同一备份目录。
4. 写入使用 `editor_invoke` / `editor_transaction`，并携带刚读取的 `expectedRevision` 与唯一 `requestId`。失败或冲突时先重新读取修订，不得用旧副本盲目覆盖。
5. 导出、预览、日志和知识库查询属于只读操作，不需要备份，也不得修改原件。

未按要求备份的写入请求视为违规操作。涉及批量或跨资源修改时，建议先在副本关卡上预演（`preview:true`）并核对返回的变更清单。

## 在本机使用

便携发行版从根目录的“启动编辑器.cmd”开始。使用“生成MCP配置.ps1”按实际位置生成客户端配置。开发工作区已安装运行环境并构建宿主。项目的 Codex 配置将服务注册为 `beyond-offline-editor`，使用 stdio。便携版可给 Codex、Claude 和 VS Code 生成配置。

1. 用更新后的[编辑器启动脚本](../原生路径还原-CSharp/启动离线编辑器.ps1)打开关卡。在 Agent 中调用 `editor_sessions`，选择目标实例，用 `editor_attach` 获取 `session` 和 `revision`。
2. 也可以直接调用 `editor_open`，传入 `levelPath`、`openWpf` 和新的 `requestId`。设 `openWpf=false` 可无界面运行。r3.12 或更早的运行实例需用新启动脚本重开一次。
3. `editor_operations` 枚举操作，`editor_describe` 给出参数模式。用 `editor_resources` 查询资源，用 `editor_graph_get` 读取图。写入时使用刚读到的修订号。返回的 `uiSync=sent` 表示宿主已把通知写入 WPF 连接，`no_peer` 表示当前为无界面会话。

需要重新安装或构建时运行：

```powershell
& '<PROJECT_ROOT>\TCP平台\MCP\安装MCP.ps1'
```

桌面客户端可直接启动 `%LOCALAPPDATA%\BeyondEditorMCP\python-v1\Scripts\python.exe`，参数数组为 `-X`、`utf8`、`-B`、`server.py 的绝对路径`。客户端负责读写标准输入输出。需要独立 HTTP 端点时运行：

```powershell
& '<PROJECT_ROOT>\TCP平台\MCP\启动MCP.ps1' -Transport http -Port 8765
```

连接地址为 `http://127.0.0.1:8765/mcp`。该地址提供 MCP Streamable HTTP。WPF 的 TCP 端口通常为 14893。两种服务可以同时使用。

## 实际操作

| 目的 | 入口 |
| --- | --- |
| 会话发现、启动和退出 | `editor_sessions`、`editor_open`、`editor_attach`、`editor_close`。关闭带界面的会话时请求 WPF 正常退出 |
| 资源、目录与节点图 | `editor_resources`、`editor_resource_get`、`editor_references`、`editor_graph_get`、`editor_graph_edit`。返回原始 protobuf、节点坐标、端口及连接信息 |
| 编辑与事务 | `editor_invoke` 执行单项操作，`editor_transaction` 原子执行多项操作。可编辑图、节点、连线、引脚、变量、目录、脚本、挂载、信号和已还原的资源属性 |
| 导入与导出 | 先调用 `editor_invoke(asset.catalog)` 取得目录修订和包 URI，再调用 `editor_asset_import`。结果包含文档数、已知编号映射及其内容哈希。脚本通过 `editor_script_export` 导出。分块传输使用 `editor_blob_write/read` |
| 日志与性能 | `editor_logs`、`editor_reports` 返回实际文件和原始记录。日志设置用 `log.settings.get/set`。传入 graph.family 和 graph.id 可按当前目录中的图筛选账户归档里的记录 |
| 知识库与版本更新 | `knowledge_sources/search/read/update`。本地 Markdown 快照的版本标识是 `local`。更新工具的 `preview` 对比已保存页面，`apply` 实际运行用户指定的对比项目，将报告和新版本的正文快照发布到本地索引 |

资源键的四个分量、图族、节点 ID 和资源 ID 均使用十进制字符串。图内操作可以使用原生记录的 base64，也可通过 `node.instantiate` 提供定义键、通过 `edge.link/unlink` 提供两个结构化端点、通过 `mount.set` 提供有序图引用。全量图的 `record` 和资源的 `record` 对应不同层级，替换图使用 `editor_graph_get` 返回的图记录。

以下是一次事务的 `changes` 示例。外层参数另填 `session`、`expectedRevision` 和 `requestId`。若需预演，先用新的请求标识并添加 `preview:true`。

```json
[
  {"operation":"folder.create","arguments":{"category":"4","parentId":"1","name":"逻辑测试"},"bindResultAs":"folder"},
  {"operation":"graph.create","arguments":{"family":"20000","folderId":{"$ref":"folder.id"},"name":"首次进入"},"bindResultAs":"graph"},
  {"operation":"graph.rename","arguments":{"family":"20000","id":{"$ref":"graph.id"},"name":"玩家首次进入"}}
]
```

关卡写入以 SHA-256 修订校验。失败的事务不会提交已执行的前序步骤。已提交请求的幂等回执由宿主保存至会话结束，两个 Agent 可用相同参数和请求标识核对同一结果。进程重启后应重新附着并读取关卡。旧修订返回 `REVISION_CONFLICT`。写盘成功但 WPF 未收到完整通知时，回执保留已提交的修订号并标记 `reload_required`。

完整性依赖相应的原生业务路径。示例包括整包导入使用原生默认页签、信号采用已应用文档和配套定义、挂载按宿主类型与图族解析、链接脚本的源文件由原编辑链维护。引用查询返回本版实际索引的字段范围。操作目录反映本版可执行的能力。WPF 可操作的选区由当前窗口实际公开的控件决定。画布内部节点多选使用应用内的原生选区管理器。

## WPF 选区与调试日志

通过 `editor_invoke` 调用以下操作。`editor_describe` 可查询参数以及当前会话的可用性。无界面实例仍可读写监听设置和查询日志。

| 目的 | 操作和回执 |
| --- | --- |
| 前台主窗口 | `ui.window` 读取窗口状态，`ui.focus` 请求聚焦并回读前台窗口句柄。Windows 拒绝切换时返回错误 |
| 选择目录、列表行或页签 | `ui.selection` 返回每个控件的 `captions`、`selected`、`expansion` 和临时 `id`。向 `ui.expand`、`ui.collapse` 或 `ui.select` 传入 `{"element":"上一步的 id"}`，再读选区可确认结果。窗口重建后重新取 ID |
| 画布任意节点多选 | 用 `ui.canvas.get` 读取可见画布及其所有节点，再用 `ui.canvas.select` 传入 `canvas` 和完整 `nodeIds`。两项均返回当前真实选区。ID 是十进制字符串，空列表清空选区。 |
| 监听节点图 | `debug.watch.get` 读取设置修订号。`debug.watch.set` 用 `graphs` 整体替换监听列表，额外传入 `settingsRevision`，可选 `enabled` 和 `includeClientScripts`。宿主按快照区分服务端、客户端图，遵循 WPF 的 10 和 99 张上限 |
| 按图查日志 | `editor_logs` 的 `graph` 参数接受图族和图 ID。`blob` 只含命中行，`sourceBlob` 保留整份记录，`matchedRows` 给出行数。图键属于账号归档，历史版本或其他关卡复用同号图时，采样来源需要另行核对 |
| 读执行轨迹 | `debug.trace.read` 接受日志 blob 的 `resource`、`offset` 和 `limit`，按记录顺序返回节点路径、进出引脚和原始步骤。纯脚本日志可返回零步 |
| 等新日志 | `debug.logs.follow` 首次传入 `{"cursor":"","waitMs":0}`，之后带返回的游标等待最多 30 秒。返回新文件的记录或已有文件新增的行，半写入文件留到下一次读取。重开会话需建立新游标 |

界面操作和监听设置写入沿用 `editor_invoke` 外层的 `session`、`expectedRevision` 和 `requestId`。查询轨迹和等待归档可用于观察已有运行产生的数据。离线宿主未承载游戏执行节点图的虚拟机。

[原生代码与字段依据](../本体原生代码-7.2/MCP选区与调试日志.md) · [本版验收](../读写验证-r3/r3.11-MCP选区与调试.json)

## 当前未提供的能力（差距清单）

以下项目在 WPF 编辑器中存在对应界面或原生业务，但本版 MCP 的 `editor_operations` 没有可执行操作。Agent 不应把这些能力当作已支持；需要时用 WPF 界面或整包导入完成。

| 能力 | 现状 | 依据与说明 |
| --- | --- | --- |
| 新建、编辑、删除信号 | 只有 `signal.list` 和 `signal.apply`。没有 `signal.create/get/edit/delete/references` | `signal.apply` 要求先在 WPF 会话中应用信号草稿，再提交已应用文档与配套定义。WPF 信号管理器可以新建信号并填写参数；监听端不是固定 300001，而是每个信号生成的自定义事件节点（1610612xxx），信号名位于 kind=5 引脚。宿主侧还需生成发送、接收、客户端（及可选脚本）角色节点和 1014 定义，属于尚未还原的写入路径 |
| 图属性、布局和注释写入 | 没有 `graph.properties`、`graph.comment`、`graph.layout` 操作 | 设计文档把注释、布局、图属性列为图内编辑目标；当前 `editor_graph_edit` 仅接受 node/pin/edge/variable/graph 五类操作 |
| 结构体与复合节点 | 没有定义查询、字段增删改、定义与实现图绑定的操作 | `293474`、`302981`、`322365` 与 GIL 10.2/10.4/10.6 只用于整包导入时的注册，未开放为 MCP 事务步骤 |
| 控件树编辑 | 没有控件读取、属性编辑、重挂父节点或树查询操作 | `resource.replace` 只允许 `(kind,subtype)` 为 `(25,0)`、`(1,23)`、`(1,8)` 的记录，且 `(1,8)` 禁止单独改父子关系；完整控件操作仍依赖整包导入 |
| 关卡设置 | 没有关卡配置读写或对照操作 | 设计文档列出“整关配置读写及对照”，当前只有目录、资源和图操作 |
| WPF 打开资源或定位节点 | 没有 `ui.open`、`ui.locate` 或内容校验跳转操作 | 现有 `ui.*` 仅覆盖窗口、选区、画布多选和目录展开；本次画布扩展新增的“内容校验跳转”按钮不经过 MCP |
| 显式备份与还原 | 没有 `backup.list`、`backup.create`、`backup.restore` 操作 | 宿主在提交时自动写 `TCP平台备份` 并每 3 分钟检查存档，但 Agent 无法通过 MCP 主动列出或还原备份，因此文档强制要求在事务前自行复制原件 |
| `graph.duplicate` | `McpEdits.cs` 已实现，但未注册到 `editor_tools.py` 的 OPS | 能力目录不可见、`editor_describe` 无法查询；原生 WPF 右键菜单的“另存为其他节点图”仍可使用 |
| 其他资源替换 | `resource.replace` 对无专用后端的资源直接拒绝 | 代码返回“该资源有专用编辑器或属于运行时投影”，只能走 WPF 或整包导入 |

### 逐项说明与具体案例

- **新建/编辑/删除信号**：WPF 信号管理器里点“新建信号”，填写名称（例如“大门开启”）和参数（例如“实体 GUID，类型 string”），编辑器会生成发送、接收、客户端（以及可选脚本）角色节点，监听端是每个信号自己的自定义事件节点（编号形如 1610612xxx），信号名写在 kind=5 引脚上。MCP 现在只能 `signal.list` 读出已有信号、`signal.apply` 提交“已在 WPF 应用好的草稿”，无法从零创建这些节点和 1014 定义。案例：AI 想新增“玩家进入区域”信号并让三个图监听，只能请用户在 WPF 里建好后再调用 `signal.apply`。
- **图属性、布局和注释**：WPF 可设置图的执行属性、拖动节点后保存布局、在画布上新建自由注释或节点注释（本包的富文本注释还带图片和超链接）。`editor_graph_edit` 只接受 `node/pin/edge/variable/graph` 五类操作，没有 `graph.properties`、`graph.comment` 或 `graph.layout`。案例：AI 想把一段说明贴到图右上角，只能导出图或让用户手动新建注释。
- **结构体与复合节点**：WPF 可以查看复合图定义、给结构体加字段、把定义绑定到实现图。MCP 只在整包导入时内部调用 `293474`、`302981`、`322365` 和 GIL 10.2/10.4/10.6，不开放为事务步骤。案例：AI 想给“掉落物结构”增加一个整数字段，`editor_invoke` 会返回 `UNSUPPORTED_OPERATION`。
- **控件树编辑**：WPF 控件编辑器可以读取控件树、改属性、拖拽改父节点。MCP 的 `resource.replace` 只接受 `(25,0)`、`(1,23)`、`(1,8)` 三种记录；其中 `(1,8)` 一旦父子索引变化会被拒绝，必须整包导入。案例：AI 想把“小地图”控件从“默认布局”移到另一个容器，只能改整包或手工操作。
- **关卡设置**：设计文档列出的“整关配置读写及对照”尚未实现。案例：AI 想把玩法模式从自定义角色改为原生角色、或改人数上限，没有对应 MCP 操作。
- **WPF 打开资源/定位节点**：MCP 的 `ui.*` 只有窗口、选区、画布多选和目录展开。没有“打开某张图”“定位某个节点”“打开内容校验结果”这类命令。案例：AI 读到校验结果里的节点图 ID 后，无法自己让编辑器跳到该图；本次画布扩展新增的“跳转”按钮是给用户点击的，不经过 MCP。
- **显式备份与还原**：宿主在每次提交时写 `TCP平台备份`，并每 3 分钟检查一次，但 MCP 没有 `backup.list/create/restore`。案例：AI 想回到 10 分钟前的版本，只能手工在备份目录里找文件，不能通过工具完成。
- **`graph.duplicate`**：`McpEdits.cs` 里有完整的复制图实现，但 `editor_tools.py` 的 `OPS` 没有注册，因此 `editor_operations` 看不到、`editor_describe` 查不到、`editor_invoke` 也不接受。案例：AI 想复制“靶场大门中控”并改名，只能走原生右键“另存为其他节点图”。
- **其他资源替换**：`resource.replace` 对没有专用后端的资源直接拒绝。案例：AI 想改造物元件、道具或特效器的记录，只能使用 WPF 对应编辑器或整包导入。

## 验证与数据位置

本版提供 23 个 MCP 工具、5 个资源模板和 60 项可发现的操作。两个关卡副本的验收及原存档哈希见[联调记录](../读写验证-r3/r3.10-MCP验收.json)。`--details` 额外用存档中已有的连线和元件挂载执行拆卸、重连和回读。大包排障可用 `--trace` 记录 WPF 帧编号、长度和心跳时间。

[验证MCP.py](验证MCP.py) 创建临时关卡副本，使用官方 SDK 从两个独立客户端发起事务并校验最终存档。可用 `--http` 测试双协议的 HTTP 通道，`--wpf` 同时启动界面，`--gia` 指定原始“起源一存档.gia”进行 12,970 条记录的回归。测试结束后退出该测试会话。完整命令示例：

```powershell
$python = "$env:LOCALAPPDATA\BeyondEditorMCP\python-v1\Scripts\python.exe"
$local = "$env:USERPROFILE\AppData\LocalLow\miHoYo\原神\BeyondLocal"
& $python -X utf8 '<PROJECT_ROOT>\TCP平台\MCP\验证MCP.py' --level "$local\123456789\Beyond_Local_Save_Level\1073741843\1073741843.gil" --gia "$local\Beyond_Local_Export\起源一存档.gia" --wpf --http
```

便携版的 blob、导出结果和已发布的知识索引位于沙箱根目录的 `数据`。日志位于 `运行日志`，两个知识工程实体位于 `TCP平台/知识库`。

[机器可读契约](编辑器接口契约.json) · [设计与原生绑定说明](节点图编辑器接口设计.md) · [开发资料](../MCP开发/资料索引.md)

## 本机账号和知识库

`editor_sessions` 的 `includeLevels=true` 返回账号和主存档清单。可向 `editor_open` 传入 `uid`、`levelId` 和 `requestId` 打开对应关卡。两个知识项目均在 `../知识库` 中。WPF 和 TCP 会话的运行日志默认位于沙箱根目录的 `运行日志`。
