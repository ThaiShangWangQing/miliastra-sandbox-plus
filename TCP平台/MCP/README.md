# 离线 WPF 节点图编辑器 MCP

千星沙箱 Plus v1.16.0-beta.2 完整包内置离线 MCP 适配器 1.11.0 和 NativeSession r3.25，适配国服 WPF 7.3.0.49816948。MCP 通过当前 Windows 用户的命名管道接入正在使用的关卡。Agent 可以独立断开和重新附着。离线 WPF 和离线 MCP 使用同一套 GIL 提交、备份及整包导入代码。

本文以离线模式为主。[在线 MCP 1.3.0 的参数、数据来源与使用示例](../../在线使用说明.md#在线查询与操作) 单独列出。在线提供 19 个工具、5 个资源模板和 119 项操作，其中 51 项接受 `online_query` 查询。

[7.3 适配说明](../../7.3适配说明.md) · [7.3 新节点保存验证](https://github.com/ThaiShangWangQing/miliastra-sandbox-plus/blob/v1.16.0-beta.2/TCP平台/MCP/验证7.3节点.py)

## 在线 WPF 连接

使用 `.\生成MCP配置.cmd -Online -Client Codex` 生成 `beyond-online-editor` 配置。连接后用 `online_sessions` 获取当前会话标识。参阅[在线使用说明](../../在线使用说明.md)。

## 图族、目录与孤立资源

`graph.families` 直接返回下表。图的身份取自图头的 family 和 id，节点定义的 family 可以被多个图族共用。图族、资源分类、页面和 GIA 类别是不同的编号。调用 MCP 时 family、id、category、page、folderId 和 nodeId 均传十进制字符串。

| 图族 | 名称 | 分类 / 页面 | GIA 类别 | 节点定义基族 |
|---|---|---|---|---|
| 20000 | 实体节点图 | 4 / 800 | 9 | 20000 |
| 20001 | 布尔过滤器节点图 | 13 / 2100 | 10 | 20001 |
| 20002 | 角色技能节点图 | 14 / 2200 | 11 | 20002 |
| 20003 | 状态节点图 | 15 / 2300 | 22 | 20000 |
| 20004 | 职业节点图 | 16 / 2400 | 23 | 20000 |
| 20005 | 道具节点图 | 20 / 4300 | 46 | 20000 |
| 20006 | 整数过滤器节点图 | 57 / 6300 | 47 | 20001 |
| 20007 | 造物状态决策节点图 | 58 / 6600 | 51 | 20007 |
| 20008 | 造物技能节点图 | 59 / 6700 | 52 | 20002 |
| 20009 | 造物状态节点图 | 60 / 6800 | 53 | 20007 |
| 20010 | 角色操控技能节点图 | 67 / 7400 | 64 | 20002 |

国服 7.3 的完整注册表含 11 族。编辑器的模式 1 注册集合不含 20002、20004、20010。某个模式下界面隐藏该分类时，先核对存档和图头，再判断是否需要修复。画布查询只读当前可见的图。

以下为 `editor_invoke` 的操作与参数示例，请补上 session，示例图号需换成本机关卡实际值。

~~~json
{"operation":"folder.contents","arguments":{"category":"67","id":"2"}}
~~~
~~~json
{"operation":"graph.diagnostics","arguments":{"family":"20010","pageSize":50}}
~~~

`folder.contents` 通过分类、页面、图 ID 关联图正文中的名称。`graph.diagnostics` 对照 GIL 普通图正文、1010 目录与 1017 快照，另检查客户端脚本。复合实现图没有独立的普通目录叶子，不计入缺失引用。返回 `counts` 和分页结果，可用 family、category、id 或 issue 过滤。

| 诊断代码 | 含义与处置 |
|---|---|
| MISSING_REFERENCE | 正文存在，缺目录引用。普通图可先预演 `graph.move` 补挂至本族文件夹。 |
| MISSING_DOCUMENT | 目录引用没有对应正文。保留原件，核对备份或原始 GIA。移动目录不能恢复正文。 |
| FAMILY_MISMATCH / CATEGORY_MISMATCH | 同编号在其他图族，或页面与分类不符。核对图头，避免把其他图的名字写入目录。 |
| DUPLICATE_DOCUMENT / DUPLICATE_REFERENCE | 正文或目录引用重复。先核对各份数据，工具不会自动删除。 |
| EMPTY_NAME / UNKNOWN_FAMILY / UNPUBLISHED | 原名为空、图族未注册，或正文未进入快照。先核对 WPF 版本和存档来源。 |

补挂示例为 `editor_transaction` 的请求。先 `backup.create`，确认预演通过再换新 requestId 并将 preview 改为 false。仅当正文唯一、没有其他图族的冲突引用、目标文件夹可用时再执行。执行后重新查询目录与诊断。

~~~json
{"session":"当前会话","expectedRevision":"当前修订","requestId":"唯一标识","preview":true,"changes":[{"operation":"graph.move","arguments":{"family":"20010","id":"1082130436","folderId":"2"}}]}
~~~

## 类型化引脚与节点实例化

`node.instantiate` 检查定义键与目标图族，按 7.3 定义和原生指令映射创建引脚。动态定义需要关卡内实际信号、结构体或复合定义键。用 `pin.list` 查询已保存的 items 与定义中的 declared。每个方向独立编号。

- `items.index`、`slotIndex` 和 `pinKeyBase64` 对应实际槽位。连线的 `from.index` 和 `to.index`、`pin.reset` 的原始键使用此槽位。
- `declaredIndex`、`declaredKeyBase64` 和 `declared[].index` 使用定义编号。`pin.add` 和 `pin.set` 的数字 index 使用这个编号。对已存在的同一声明执行 `pin.add` 不会再创建一份。
- 节点 200289 的数据输入槽位 0–7 对应定义编号 1–8。编号 1 为操控运动器，编号 2–8 为浮点。节点 837 的数据输入定义编号为 0、1。额外的 kind=5 属于配置引脚。
- `canSetValue` 表示该项是否支持类型化常量。`valueType` 为已知标量类型，`valueTypes` 为候选，`value` 为已设置且能解出的标量常量。未赋值和显式赋值为 0、false 或空串需区分。`valueHint` 会说明缺少定义、已有输入连线、定义错配、非输入引脚或暂不支持该类型等原因。

`pin.set` 支持客户端和服务端的 float、string、int、bool。整数为有符号 32 位，浮点为有限 float32。以定义编号或 `pinKeyBase64` 二选一指定引脚。传 value 和可选的 valueType，或沿用完整的 `valueBase64`。二进制接口面向保留原始数据的调用者，协议结构检查不保证任意字节的业务语义。

~~~json
{"operation":"pin.set","arguments":{"family":"20010","id":"1082130436","nodeId":"2","kind":3,"index":2,"valueType":"float","value":1.25}}
~~~
~~~json
{"operation":"pin.set","arguments":{"family":"20000","id":"1073741825","nodeId":"1","index":0,"value":"测试文本"}}
~~~

上例分别假定目标节点为 200289 和具有字符串输入的服务端节点 1。写操作还需带上 session、expectedRevision 和 requestId。泛型节点可在实例化时传 `valueType`，或由常量及已知连线推导。以乘法 204 为例，浮点选择会联动输入输出和底层指令。类型不唯一、与已有常量或连线冲突时，不会强制覆盖。

## 读取实时画布

`editor_operations`、`editor_describe` 会列出 requiresWpf、available 及不可用原因。用项目入口打开匹配的 WPF 并进入目标图。只启动 stdio 服务或仅开无窗口宿主不会创建画布。

| 操作 | 参数与返回 |
|---|---|
| `graph.current` | 读取可见画布的 family、id、compound、canvas、选区和工作图键。复合节点返回定义 ID，workingGraph 标出草稿键。 |
| `graph.capture` | 无路径时返回含未保存编辑的 nativeGraphBase64、bytes 和 sha256。内容为图正文，不能直接当 GIL 或 GIA 文件。指定 destination 为新 PNG 绝对路径时导出整个画布，需要写操作的修订和请求标识。 |
| `graph.introspect` | 返回节点名、位置、定义、实际引脚及连线。支持 nodeIds、offset、limit（默认 100，最大 500），下一页使用 nextOffset。 |

三项默认读取当前画布，可传 `ui.canvas.get` 的 canvas，或传 family 和 id，复合图另加 compound=true。没有匹配的可见图时先调用 `ui.open`。多个窗口无法确定焦点时显式指定画布。切换画布后请重新获取标识。读取画布不会触发保存。

## 人工与 MCP 同时编辑

离线宿主可以直接改写 GIL，WPF 则有自己的未保存画布。需要同时工作时，先用 `editor_sessions` 核对目标，用 `editor_attach` 取得当前修订。打开相同路径时优先复用宿主，包括从命令行连接 MCP 已开的临时端口。两个独立宿主、两个不同关卡副本和游戏会话之间不会自动合并。

- `editor_graph_get` 和 `pin.list` 默认优先取可见画布，返回 `source=live` 或 `source=saved`。`view=live` 要求该图已打开，`view=saved` 强制从存档核对。给 `editor_graph_get` 指定 revision 时默认读取该存档版本。实时图的 graphSha256 可能变化，即使磁盘 revision 不变。
- 普通节点图事务按节点 ID 和引脚槽位合并。人工移动节点与 AI 改另一个引脚、人工添加注释与 AI 移动节点等可以共存。若修改涉及已有人工草稿的同一张普通图，提交时会把这张图的草稿一起保存，并在 `mergedCanvasGraphs` 中列出。其他图不随事务提交。建议先预演并检查变更，再正式写入。
- 宿主仅在内存保留最近 16 次变动，旧图记录合计上限 64 MiB。已知基线的部分节点、引脚、连线、图名事务可以自动合并，返回 `rebasedFrom`。不认识的修订、跨宿主历史和无法证明安全的操作仍会拒绝。还原会清除旧历史。
- 修改同一位置或同一槽位、删除另一方正在修改的节点、删除打开的图等冲突会保留原内容，并向已连接的 WPF 发出提示。收到 `EDIT_CONFLICT` 或 `REVISION_CONFLICT` 时重新读取目标，再用新请求标识提交核对后的操作。不要自动覆盖或盲目重放。
- 直接操作画布时可传 `expectedCanvasSha256`，其值取自 `graph.capture` 的正文摘要。修改或删除注释可用 `graph.comment.list` 里该条注释的 `version` 作为 `expectedCommentVersion`，只检查这条注释。

### 判断是否已同步

| 回执 | 含义 |
|---|---|
| `committed=true` | 离线事务已提交，遇到刷新错误也不要再次执行同一个新增或删除 |
| `uiSync=applied` | 已对照原生模型回读打开的目标普通图，canvasUpdates 返回各图摘要和 historyReset |
| `uiSync=sent` | 已发送资源更新，未进行画布回读，例如当前图未打开 |
| `uiSync=no_peer` | 没有已连接的编辑器 |
| `uiSync=reload_required` | 已保存但未能确认刷新。请保留未保存编辑，先对比 live 和 saved 再决定是否重开 |

坐标移动通过原生属性和撤销历史更新。节点增删、连线、常量等结构变化需要重建受影响图的视图，可能清空该图的原生撤销栈，见 `historyReset`。冲突提示记录在宿主日志和 `editor_attach` 的 lastConflict。复合实现图、脚本与整关配置没有普通节点图的逐项并发合并保证。

## 多宿主协作

`editor_sessions` 的 sameLevelHosts 标示同一路径的宿主数量。hostMode 可为 headless、connected、wpf、recovery。存在多份时检查 otherInstances 和 warning，再通过 `editor_attach` 指定 instance。仅选择一个宿主写入。

`editor_open(openWpf=false)` 可以复用已有 WPF 宿主，会返回 reused 和 warning。关闭复用的宿主会影响原用户。多个实例同时存在时拒绝自动选择。收到 REVISION_CONFLICT 后重新读图、核对修改并提交新请求，避免盲目重放旧事务。

## 备份、预演和还原

先用 `editor_sessions` 和 `editor_attach` 确认目标路径、会话和修订。修改关卡前先显式执行 `backup.create`，用返回的 `data.id` 调用 `backup.get` 核对清单。文件保存在本关目录下的 `TCP平台备份`。示例中的外层字段需要替换为当前值。

```json
{"session":"会话编号","expectedRevision":"当前关卡的SHA256","requestId":"每次新操作的唯一标识","operation":"backup.create","arguments":{"label":"调整信号前"}}
```

- `backup.list` 按时间分页。完整快照包括 GIL、同名的注释 JSON 和日志配置，以及本关的 `external_lua_file`。共享 GIA、外部视频缓存、编辑器里未保存的草稿和撤销栈不在快照内。
- 用 `backup.restore` 传 `{"id":"备份编号","preview":true}` 核对文件、内部关卡编号和候选修订。确认后用新请求标识传 `preview:false`。宿主先生成 `beforeRestore` 快照，再替换文件。恢复中断时下次启动会根据本关恢复记录回滚。旧式自动 .bak 和手工 .gil 副本仅还原主文件。
- 恢复前请先保存需要保留的画布编辑。恢复后重新打开关卡以重新加载已开页签和历史记录。磁盘修订只覆盖 GIL，旁文件另按清单哈希核对。
- 宿主也会在实际写事务、导入、设置变更和画布编辑前留存快照。显式快照独立于每三分钟检查的自动 .bak。只读查询和事务预演无需先备份。
- 打开 WPF 后编辑器可能在两次请求之间自动保存。若返回 `REVISION_CONFLICT`，先用 `editor_attach` 和相应读取接口复核目标及最新状态。确认操作仍适用后再用新修订提交。

## 7.3 专项报告与通知模板

`editor_reports` 保留原始载荷，并在 `server` 中标示是否包含服务器专项。`windows` 表示采样窗口数，`graphIds` 为去重图号，`graphRows` 和 `nodeRows` 是各窗口累计记录数。`screenshots` 是含有截图的窗口数。`beginMs` 和 `endMs` 取报告内的采样时间范围。旧报告的 `present` 为 false。请勿把采样次数解读为异常次数。

查询 `editor_reports` 时，分页结果中的 `loadLimits` 表示当前关卡的参考值。grade 为 0、1、2 时依次对应高、中、低。clientCompute、clientMemory 分别来自 1025 的 f7、f8。clientComputeWarning、clientMemoryWarning 表示当前档位的首档告警值，分别为参考值的 60%。clientComputeOver、clientMemoryOver 是两者的 1.5 倍。source 区分显式保存、枚举缺省、原生重置及新会话初值。异常档位返回空值。报告中的异常标记和采样时的档位可能与当前关卡不同。

通知模板资源键使用 domain 0、kind 1、subtype 36。资源查询返回模板名称与原始记录，`notification.structure` 给出关联的自定义结构体。当前支持读取和引用追踪。

## 在本机使用

首次安装请先按[下载与部署说明](../../使用说明.md#下载与部署)运行根目录的 `首次部署.cmd`。MCP 在后台启动 WPF 时无法替用户确认脚本来源。遇到下载标记提示，可在项目根目录运行 `.\check-scripts.cmd --check` 只读检查，再按[脚本排查说明](../../使用说明.md#脚本没有数字签名或无法运行)处理。

在根目录执行 `.\生成MCP配置.cmd -Client Codex` 输出离线 stdio 配置，可将客户端改为 `Claude` 或 `VSCode`。每次移动项目或从旧目录升级后，请重新生成配置并在客户端更新路径。

1. 用[离线入口](../../启动编辑器.cmd)打开关卡。在 Agent 中调用 `editor_sessions`，选择目标实例，用 `editor_attach` 获取 `session` 和 `revision`。
2. 也可以直接调用 `editor_open`，传入 `levelPath`、`openWpf` 和新的 `requestId`。设 `openWpf=false` 可无界面运行。r3.21 或更早的运行实例需用新启动脚本重开一次。
3. `editor_operations` 枚举操作，`editor_describe` 给出参数模式。用 `editor_resources` 查询资源，用 `editor_graph_get` 读取图。写入时使用刚读到的修订号。返回的 `uiSync=sent` 表示宿主已把通知写入 WPF 连接，`no_peer` 表示当前为无界面会话。

下列命令均在项目根目录执行。完整包自带 Python 和 MCP 依赖，运行 `安装MCP.cmd` 可检查运行环境。从源码安装时，此命令会准备本地虚拟环境并构建离线组件。

```powershell
.\TCP平台\MCP\安装MCP.cmd
```

使用生成的 stdio 配置时，客户端会直接启动 Python。需要独立 HTTP 端点时，运行以下命令。

```powershell
.\TCP平台\MCP\启动MCP.cmd -Transport http -Port 8765
```

连接地址为 `http://127.0.0.1:8765/mcp`。该地址提供 MCP Streamable HTTP。WPF 的本地 TCP 端口由系统分配，可在启动时通过 `-Port` 指定。两种服务可以同时使用。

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

## 图、信号和文件夹操作

用 `editor_operations` 枚举当前会话，`editor_describe` 查询单项模式。下表各项均可经 `editor_invoke` 调用。只有 `transactional:true` 的操作可以放进 `editor_transaction`。以下对象仅展示单次调用里的 operation 和 arguments。

| 范围 | 入口和条件 |
| --- | --- |
| 资源管理器 | `folder.list/tree/get/path/contents/search` 支持分类、路径和资源检索。contents 和 search 支持分页。用 `folder.create/rename/move/duplicate/delete` 管理目录。删除目录时保留资源，复制目录支持普通图和内联脚本，遇到未支持的资源会拒绝整个事务。 |
| 移动和复制 | `graph.duplicate` 按普通图的 family 和 id 复制到 folderId，`graph.move`、`script.move` 和 `resource.move` 移动资源。链接脚本的源文件仍由原编辑链维护。 |
| 信号 | `signal.list/get/references/create/edit/rename/place/delete/apply`。创建时生成发送、监听、客户端、脚本四类定义。edit 传完整参数表，已有调用方时只允许兼容变更。先解除引用再删除。 |
| 复合节点 | `compound.list/get/references/create/extract/edit/bind/delete` 面向服务端。按 nodeIds 封装选区，跨边界连接转为虚拟引脚。重排时保留 get 给出的 version。换绑检查端口兼容和循环引用。 |
| 图内属性 | `graph.properties.get/set` 支持普通图名和客户端过滤器执行间隔。`pin.list/add` 列出现有引脚并按定义补建，index 使用定义编号。`variable.add/replace/remove` 使用图变量记录，保留依赖表。 |
| 导出 | `graph.export` 的 destination 须为尚不存在的绝对文件路径，按后缀选择 JSON、GIA 或 PNG。前两项读取已保存图，PNG 由 WPF 渲染当前画布。 |

```json
[
  {"operation":"folder.search","arguments":{"category":"4","query":"碰撞","pageSize":20}},
  {"operation":"signal.create","arguments":{"name":"大门开启","parameters":[{"name":"玩家","type":"entity"}]}},
  {"operation":"graph.duplicate","arguments":{"family":"20000","id":"1073741825","folderId":"1","name":"测试副本"}},
  {"operation":"compound.extract","arguments":{"family":"20000","id":"1073741825","nodeIds":["1","2"],"name":"处理大门"}}
]
```

## WPF 画布和内容校验

启动 r3.25 宿主和 r1.16.0 画布扩展。已启动的旧实例需要重新打开。以下界面动作独立执行，检查 `available` 后再调用。没有连接窗口时，仍能执行存档操作和 `validation.run`。

- `ui.open` 接受 family 和 id，也可传 resource 打开信号管理器、资源管理器、日志或负载等窗口。`ui.locate` 另外传 nodeId。操作复合画布时传 `compound:true` 和定义 ID。
- `graph.layout` 整理全图，可用非空 nodeIds 限定范围。`graph.undo` 和 `graph.redo` 使用编辑器历史。
- `graph.comment.list/create/update/delete` 支持节点注释和自由注释。创建传 nodeId 或 x、y，后续使用返回的 commentId。text 和 runs 任选一种。富文本、媒体和尺寸随注释旁文件保存。读取注释会打开目标图并收起校验面板。
- 画布修改默认留在编辑器内。传 `save:true` 或单独调用 `graph.save` 触发原生保存。检查 `saved`、`verifiedLevelSha256` 以及返回的新修订。若 saved 为 false，请按 detail 复核，避免用旧内容覆盖已经修改的画布。
- `validation.open/refresh/get/close` 操作内容校验页。get 需要先打开面板。支持 category 为 playtest 或 risk，分页参数为 offset、limit。把结果中有效的 jump 参数交给 `validation.jump` 跳至图或具体节点。

```json
{"operation":"graph.comment.create","arguments":{"family":"20000","id":"1073741825","x":320,"y":80,"runs":[{"text":"执行入口","bold":true,"color":"#83BDFF"}],"width":260,"height":100,"save":true}}
```

结构体类型设计、控件布局重挂、整关模式及其他本体专属编辑、真实试玩和服务器判定不在本版范围内。离线校验保留缺失输入的状态。现有日志可读取和筛选。

## 验证与数据位置

下列回归脚本位于 [v1.16.0-beta.2 源码](https://github.com/ThaiShangWangQing/miliastra-sandbox-plus/tree/v1.16.0-beta.2/TCP平台/MCP)中。请先从源码部署并安装 MCP 依赖，将 `<PROJECT_ROOT>` 替换为本机源码根目录。

本版提供 23 个 MCP 工具、5 个资源模板和 114 项可发现操作。`--details` 额外用存档中已有的连线和元件挂载执行拆卸、重连和回读。大包排障可用 `--trace` 记录 WPF 帧编号、长度和心跳时间。

[验证MCP.py](https://github.com/ThaiShangWangQing/miliastra-sandbox-plus/blob/v1.16.0-beta.2/TCP平台/MCP/验证MCP.py) 创建临时关卡副本，使用官方 SDK 从两个独立客户端发起事务并校验最终存档。可用 `--http` 测试双协议的 HTTP 通道，`--wpf` 同时启动界面，`--gia` 指定原始“起源一存档.gia”进行 12,970 条记录的回归。测试结束后退出该测试会话。下面的命令演示如何同时验证界面和 HTTP 服务。

```powershell
$python = "$env:LOCALAPPDATA\BeyondEditorMCP\python-v1\Scripts\python.exe"
$local = "$env:USERPROFILE\AppData\LocalLow\miHoYo\原神\BeyondLocal"
& $python -X utf8 '<PROJECT_ROOT>\TCP平台\MCP\验证MCP.py' --level "$local\123456789\Beyond_Local_Save_Level\1073741843\1073741843.gil" --gia "$local\Beyond_Local_Export\起源一存档.gia" --wpf --http
```

[验证文件夹与备份.py](https://github.com/ThaiShangWangQing/miliastra-sandbox-plus/blob/v1.16.0-beta.2/TCP平台/MCP/验证文件夹与备份.py)、[验证信号编辑.py](https://github.com/ThaiShangWangQing/miliastra-sandbox-plus/blob/v1.16.0-beta.2/TCP平台/MCP/验证信号编辑.py) 和 [验证复合节点.py](https://github.com/ThaiShangWangQing/miliastra-sandbox-plus/blob/v1.16.0-beta.2/TCP平台/MCP/验证复合节点.py) 接受一个 GIL 文件路径。它们仅写临时副本。[验证WPF画布.py](https://github.com/ThaiShangWangQing/miliastra-sandbox-plus/blob/v1.16.0-beta.2/TCP平台/MCP/验证WPF画布.py) 还需给出目标图和节点编号，使用 --help 查看用法。

### 1.11.0 的回归范围

[源码测试目录](https://github.com/ThaiShangWangQing/miliastra-sandbox-plus/tree/v1.16.0-beta.2/测试) 中的 GraphRegistry 使用本机 WPF 程序集核对图族。test_graph_families.py、verify_graph_diagnostics.py、verify_native_pins.py 和 验证实时画布.py 分别覆盖协议收发、目录异常与多宿主、类型化常量、WPF 实际画布与重启回读。

| 验收脚本 | 核验内容 |
| --- | --- |
| `验证文件夹与备份.py` | 目录层级、移动及递归复制、图复制事务与图编辑预演、引脚、变量、JSON/GIA、防覆盖、显式与旧式备份、损坏拒绝、模拟中断后重开回滚 |
| `验证信号编辑.py` | 创建角色定义、放置、连接、改名、参数兼容、删除保护、18 种参数类型的 GIA 跨关导入、编号冲突与重复导入 |
| `验证复合节点.py` | 封装选区、虚拟引脚、引用、换绑、过滤器间隔、撤销及 WPF 全量回传旧定义时保留已提交修改 |
| `验证WPF画布.py` | 真实客户端两次打开同一临时副本，定位、校验、整理、PNG、富文本、撤销与重做、保存重读、还原、打开工具窗口和退出。传 `--compound` 可覆盖复合画布 |
| `验证MCP.py --http --details` | stdio 和 Streamable HTTP、两个协议版本、旧修订与请求重试、挂载、连线、脚本、日志和知识库 |

上述测试验证离线编辑回执、原生界面操作和副本重读。不会启动游戏进行试玩，也不会向服务器提交关卡。可发现的操作数按注册表计数，具体覆盖以各测试脚本的断言为准。

便携版的 blob、导出结果和已发布的知识索引位于沙箱根目录的 `数据`。日志位于 `运行日志`，两个知识工程实体位于 `TCP平台/知识库`。

[机器可读契约](编辑器接口契约.json) · [设计与原生绑定说明](节点图编辑器接口设计.md) · [开发资料](../MCP开发/资料索引.md)

## 本机账号和知识库

`editor_sessions` 的 `includeLevels=true` 返回账号和主存档清单。可向 `editor_open` 传入 `uid`、`levelId` 和 `requestId` 打开对应关卡。两个知识项目均在 `../知识库` 中。WPF 和 TCP 会话的运行日志默认位于沙箱根目录的 `运行日志`。
