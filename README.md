# DBX MySQL 存储过程调试器（v1.0.0）

[![Version](https://img.shields.io/badge/version-1.0.0-blue.svg)](./manifest.json)
[![Engine](https://img.shields.io/badge/engine-0.2.4-teal.svg)](./backend/engine/engine.sql)
[![License: MIT](https://img.shields.io/badge/license-MIT-green.svg)](./LICENSE)

[DBX](https://github.com/t8y2/dbx) 的跨平台专业 MySQL / MariaDB 调试插件：在 DBX 内一站式提供**存储过程、存储函数、触发器、定时事件（Event）与双模式独立 SQL 脚本**的真实单步调试、外部业务调用监听、可视化执行计划分析与 AI 诊断联动。

## 核心特性一览

| 功能 | 状态 |
| --- | --- |
| **存储过程 & 外部调用监听（Attach）**：断点、单步进入 / 跳过 / 跳出、运行到光标、**运行中暂停（Pause）**、**END 退出前停靠**、重启、停止；**外部调用监听模式（`debug/startAttach`）**，通过原子 `.claim` 锁拦截真实业务应用发起的存过/函数/触发器调用并在结束后温和解绑（不 `KILL` 外部业务连接）与自动还原 | 完成 |
| **存储函数 & 触发器（无表锁通道进阶）**：**多层深度栈（区分 `Step Into / Over / Out` + 外层无表锁帧变量缓存）**、**运行时修改局部变量与 `BEFORE INSERT/UPDATE` 触发器 `NEW.*` 行列值**（`OLD.*` / `AFTER` 触发器只读保护）、内部断点与报错停靠、支持从存过/脚本按 `F11` 直接步入并合并调用栈 | 完成 |
| **定时事件（MySQL Event）**：对象树浏览、源码查看、就地热编辑保存、断点与单步调试（临时包装过程隔离调度器，结束自动清理） | 完成 |
| **双模式独立 SQL 脚本 & 选中片段调试**：① **轻量直跑模式（Direct）**：零 DDL、无需 `CREATE ROUTINE` 权限、支持 `USE`/DDL/临时表直查 Watch/`@var` 直改、**设为下一条执行语句（Set Next Statement）**、`F11` 步入 `CALL`；② **存过包装模式（Procedure）**：支持 `BEGIN/DECLARE/IF/WHILE/HANDLER` 复合块；支持**选中 SQL 片段调试（自动保留原始行号偏移）**、草稿持久化与 `.sql` 导入/导出 | 完成 |
| **嵌套存过与按需插桩**：默认 Lazy JIT（秒开、按 `F11` 或中途加断点时动态加载子存过/函数/触发器，含 `ON DUPLICATE KEY UPDATE` 与多表 `UPDATE JOIN` 触发器探测，带锁超时保护），可选 `lazy / all / breakpoints / entry` 4 档策略 | 完成 |
| **控制流与方言覆盖**：`IF / ELSEIF / ELSIF / WHILE / REPEAT UNTIL / CASE / FOR` 条件行停靠、单句复合控制流 `HANDLER`、适配 **MySQL 5.7 / 8.0 / 8.4 / 9.x（含 `VECTOR`）与 MariaDB（`CREATE OR REPLACE`、`IF NOT EXISTS`、`FOR ... IN ... DO`、`TYPE OF`、`SQL_MODE=ORACLE`）** | 完成 |
| **断点高阶能力（Logpoint & Watchpoint）**：单断点启停、全部启停/清空、SQL 条件断点、命中次数（`hit ≥ N`）、**Logpoint 日志断点（`{expr}` 插值输出到跟踪日志而不暂停）**、**Watchpoint 数据变更断点（`⚡` 监听变量值变化自动中断并提示前后值）**、按连接持久化、多行语句高亮 | 完成 |
| **目标连接求值桥、无限变量、监视与临时表预览**：解除 24 变量上限、捕获 `@用户变量`、调用栈父帧快照、悬停看值、**双击运行时修改变量 / 设 NULL**、变更高亮；只读表达式与 `SELECT` 监视（`READ UNCOMMITTED` 可见未提交沙箱数据、精确 `ROW_COUNT()` / `FOUND_ROWS()` / `LAST_INSERT_ID()`）；**引擎 `mode=9` 目标连接零结果集求值桥**，停住时直接对会话私有 `TEMPORARY TABLE` 与真实 `@@SESSION.*` 变量求值并支持**临时表行数据预览** | 完成 |
| **中间结果集流式回显、数据查看器（含图片预览）与导出**：存过/脚本执行途中每产出一段结果集即实时流式推送（`LIVE` 徽标），无需等到会话结束；**独立数据查看器（Text / JSON / XML / Hex 转储 / 图片预览）**；结果表格支持**列排序、关键字过滤、TSV/CSV/JSON/SQL `INSERT` 导出**、跟踪日志与可配置最大行数（500–5000） | 完成 |
| **可视化 Query Profiler（`EXPLAIN` 计划树 + `SHOW STATUS` 多轮对比）**：一键运行 `EXPLAIN` / `EXPLAIN ANALYZE`（事务回滚保护），提供**表格、可视化计划树（解析 `FORMAT=JSON` 成本与扫描类型）、原始 JSON、ANALYZE 树与 `SHOW SESSION STATUS` 多轮采样对比**，高亮 `ALL`/`Using temporary`/`Using filesort` 并一键转交 DBX AI 优化；精确扣除暂停时间的语句耗时徽章与排行 | 完成 |
| **统一 CodeMirror 6 编辑器、调用层次与重构**：查看/调试态与编辑态统一使用 CM6（多行断点、日志断点菱形标、执行指针、耗时胶囊、代码折叠、悬停看值/定义、`F12` 跳定义、**调用层次与引用查找（Callers/Callees）**、**多子句 SQL 格式化（`Shift+Alt+F`）**、**语法与语义诊断（含重复 `DECLARE`、缺失 `CALL` 目标、未声明 `SET` 变量）**、**局部变量 `F2` 一键重命名**、表别名列补全（`alias.`）、存过代码片段、对象树新建模板向导与删除确认） | 完成 |
| **跨平台、SSL/SSH 跳板机 & GTID / InnoDB 兼容**：支持 **Windows / macOS / Linux** 密钥存储与多平台打包；快捷直连支持 **SSL CA / 客户端证书 / 私钥与原生 SSH 隧道（含 `ProxyJump` 跳板机）**；自动检测 `enforce_gtid_consistency=ON` 或禁用 MyISAM 并切换单写者分表 InnoDB 运行时；支持一键卸载辅助库 | 完成 |
| **安全与效率**：自动备份还原（`dbg_journal`）与崩溃恢复、60s 租约、事务回滚沙箱（`rollbackOnFinish`）、入参记忆/历史/预设/粘贴 `CALL`/前置 SQL、停止时保留已产生的中间结果集、快捷直连、原生 MySQL 连接一键绑定、DBX 原生 AI 诊断联动 | 完成 |

## 快捷键

| 快捷键 | 作用 |
| --- | --- |
| `Ctrl+F5` | 开始调试（和 dbForge 一样；`F5` 也可以） |
| `F5` | 从停住处继续 |
| `F6` | 运行中暂停（在下一条语句处中断） |
| `F11` | 单步进入（没有会话时：开始并停在第一条语句） |
| `F10` | 单步跳过 |
| `Shift+F11` | 单步跳出 |
| `Ctrl+F10` | 运行到光标所在的行（支持当前会话内的任意例程） |
| `F9` | 在光标所在行设置 / 取消断点 |
| `F12` | 转到光标所在名称的定义（存过 / 函数 / 表 / 视图） |
| `Ctrl+Shift+F5` | 用上次的参数重新开始 |
| `Shift+F5` | 停止调试（服务端 `KILL CONNECTION`，并保留已产生的中间结果集） |
| `Ctrl+F` / `Ctrl+H` / `Ctrl+G` | 页内查找 / 编辑态查找替换 / 跳转到行 |
| `Ctrl+S` / `Ctrl+Shift+S` | 编辑态编译保存 / 保存并调试 |
| `Shift+Alt+F` / `F2` | 编辑态 SQL 格式化 / 局部变量重命名 |

> **快捷键只在调试工作台有焦点时有效。** 焦点切到 DBX 宿主其他区域后，状态栏会提示「调试快捷键需要先点击一下调试工作台」；点一下工作台即可。

## 它是怎么工作的

MySQL 没有公开的服务端调试接口，本插件采用服务端真实执行 + 双通道插桩架构（引擎 `0.2.4`）：

1. **存储过程 & 独立 SQL 脚本（表 + 锁双通道 + 目标连接求值桥）**：在辅助库（默认 `dbx_mysql_debug`，可自定义）中部署单写者分表引擎（`_control`/`_admin` 只写 `dbg_session`/`dbg_breakpoint`/`dbg_override`/`dbg_eval_req`，`_target` 只写 `dbg_target_state`/`dbg_frame`/`dbg_variable`/`dbg_touch`/`dbg_eval_res`），通过两把命名锁交接控制权。停住时支持通过 `mode = 9` 在原堆栈帧内无缝执行零结果集只读查询（覆盖会话私有 `TEMPORARY TABLE` 与真实 `@@SESSION.*` 系统变量），并支持外部客户端调用监听（`.claim` 原子抢占锁）。在开启 `enforce_gtid_consistency=ON` 或禁用 MyISAM 的云 RDS 上自动切换为 InnoDB 运行时表（`_control` 用 `READ UNCOMMITTED`，`_target` 用 `READ COMMITTED`），无 Error 1785 / 3161 冲突。
2. **存储函数 & 触发器（无表锁通道）**：针对 MySQL 函数与触发器的表预锁定与禁止动态 SQL（Error 1336）限制，生成**零表访问、零 CALL** 的纯命名锁 + 用户变量钩子；控制连接通过 `performance_schema.user_variables_by_thread` 无锁读取停靠位置与变量（含触发器 `NEW.*`/`OLD.*`），彻底规避 `Waiting for table level lock`。
3. **自动还原与防污染**：所有被替换对象在修改前批量记入 `dbg_journal`（独立 SQL 脚本的临时包装过程记为 `TEMP_PROCEDURE`），会话结束、异常、停靠超时、60 秒无轮询租约或 sidecar 退出时自动还原/清理，崩溃遗留由下次启动自动恢复。

## 前置条件

- **构建**：Windows x64 / arm64、macOS arm64 / x64、Linux x64，.NET SDK 11，Node.js 22+
- **运行**：DBX 0.6.31+
- **服务器**：MySQL 5.7 / 8.0 / 8.4 / 9.x 或 MariaDB 10.x / 11.x（独立 SQL 脚本轻量直跑模式无需 `CREATE ROUTINE` 权限；存储过程/事件/触发器调试需目标库相应 DDL 与辅助库读写权限；函数/触发器单步需读取 `performance_schema.user_variables_by_thread` 与 `performance_schema.threads`）

## 构建与测试

```bash
npm install
npm run build:plugin            # 校验版本号 → svelte-check → vite build → dotnet publish → dbx-plugin package
node scripts/build.mjs --target=all --skip-package  # 跨平台编译全部 5 端 sidecar（windows-x64 / windows-arm64 / darwin-arm64 / darwin-x64 / linux-x64）；在对应目标 OS 上执行 npm run build:plugin 生成 .dbxp
```

产物位于 `dist/dbx-mysql-debugger-1.0.0-<platform>.dbxp`。

开发与测试命令：

```bash
npm run dev                     # 启动 DBX 浏览器开发宿主 (http://127.0.0.1:5190)
npm run check                   # 前端 Svelte + TypeScript 类型检查
npm run build                   # 构建前端到 ui/
dotnet test backend/tests/DbxMySqlDebugger.Tests/DbxMySqlDebugger.Tests.csproj
                                # 设置 DBX_TEST_MYSQL 环境变量后运行全量沙箱集成测试
```

## 目录结构

```
manifest.json                   插件清单（连接类型、工作台、动态右键菜单、命令、AI 权限）
dbx-plugin.toml                 DBX 插件 CLI 项目配置
src/                            工作台前端（Svelte 5 + TypeScript + Vite + CodeMirror 6）
  lib/api.ts                    sidecar RPC 接口与类型定义
  lib/debug.svelte.ts           调试会话控制器（存过/函数/触发器/独立脚本、暂停、断点、监视）
  lib/workbench.svelte.ts       连接、标签页、对象树、原生绑定、快捷直连、AI 联动
  lib/sql.ts                    MySQL 词法着色、折叠区间、定义跳转与变量识别
  lib/storage.ts                持久化存储（断点、入参历史/预设、监视、布局、选项、快捷配置）
  components/                   SourcePane、SqlCodeEditor (CM6)、Toolbar、ObjectTree、
                                VariablesPanel、WatchesPanel、CallStackPanel、BreakpointsPanel、
                                ResultsPanel (含语句耗时、跟踪日志与排序/过滤/导出)、DataViewerDialog (含图片预览)、
                                ExplainDialog (可视化计划树与 Profiler 指标对比)、ReferencesDialog (调用层次)、
                                ParameterDialog、QuickConnectDialog (含 SSL/SSH ProxyJump) 等
backend/src/Core/               sidecar 核心（C# / .NET 11，AOT/裁剪单文件发布）
  Connections/                  DbxConnectionEndpoint、MySqlFactory、SshTunnelManager (原生 SSH/ProxyJump 隧道)
  Sql/                          词法、解析、作用域分析、引用分析、双通道插桩器（表通道 + 无表锁通道 + Attach 钩子）
  Engine/                       DebugSession (含 Logpoint/Watchpoint)、EngineInstaller (MyISAM/InnoDB 自动适配)、
                                RoutineReplacer (并发 DDL + 崩溃恢复)、ExpressionEvaluator (目标求值桥)、UnitFactory
  Plugin*.cs                    JSON-RPC 路由（连接、对象、引擎、会话、Attach、EXPLAIN、References、Drop）
backend/engine/engine.sql       辅助库脚本（引擎 0.2.4，单写者分表 + mode=9 目标求值桥 + 常驻 InnoDB 无表锁改值表）
backend/tests/                  单元测试与 MySQL 沙箱集成测试（172 用例）
```
