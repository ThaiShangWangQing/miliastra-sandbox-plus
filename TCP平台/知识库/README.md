# 知识库

本目录保存离线参考资料与文档工具，分为两个部分。

## 1. `Miliastra-toolbox-main/`

“千星奇域工具箱（Miliastra Toolbox）”的源码快照，面向千星沙箱的 AI 工具集合，包含：

- `backend/`：知识问答、RAG 检索、模型接入、BBS/文档抓取等后端；
- `frontend/`：Web 前端；
- `knowledge/`：知识库数据、爬虫、RAG 实验与技能定义；
- `mcp/`、`skills/`：MCP/Agent 技能接入；
- `docker/`：容器化部署。

它主要用于离线参考与二次检索，不是本仓库原创代码的一部分。上游仓库为 [1475505/Miliastra-toolbox](https://github.com/1475505/Miliastra-toolbox)，作者“神奇嘟嘟可”。该快照中未找到独立的 LICENSE 文件；其版权归原项目作者所有。若你需要再分发，请先向原作者确认授权。

按上游 `.gitignore`，`backend/static/`（前端构建产物）和 `knowledge/bbs_spider/` 的抓取缓存未纳入仓库；需要时按工具箱自己的构建/抓取流程重新生成。

## 2. `更新日志内容对比/`

[千星奇域更新日志对比工具](https://github.com/ThaiShangWangQing/-)，用于抓取、整理和对比千星奇域官方更新日志的 Python 工具与归档：

- `页面内容/`：按节点、指南、附录等栏目保存的 HTML 正文；
- `综合指南/`：综合指南的离线镜像、下载的 JS/CSS 资源与运行日志；
- `版本更新内容对比实现说明.md`：抓取、解析、对比流程说明；
- `LICENSE`：MIT License（仅覆盖该子项目的代码）；
- `requirements.txt`：运行依赖。

归档 HTML/JS 中可能包含官方或社区文档的原始内容，其版权归原作者所有，仅作为离线检索资料保留。

## 体积与文件

- 约 75 MB，3165 个文件；
- 主要为 `.txt`、`.html`、`.md`、`.svg`、`.py`、`.json`、`.tsx`、`.js`。

## 隐私处理

发布前已把本机账号 ID、`C:\Users\...` 路径和项目绝对路径替换为占位符。若你在本地继续使用，可按需恢复为实际路径。

## 与 `数据/` 的区别

- `TCP平台/知识库/`：给人阅读、检索和对比的资料与工具源码；
- `数据/`：MCP 运行时实际读取的内容索引（`active.json`、`pages`、`blobs`），供 `editor://blobs/<sha256>` 等接口使用。
