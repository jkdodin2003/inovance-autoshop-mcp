<div align="center">

# ⚡ 汇川 PLC 无头 MCP 服务 & AI 编程技能 (`inovance-autoshop-mcp` v1.0)

[English](./README.md) | **简体中文**

> **零界面无头（Zero-GUI Headless）Model Context Protocol (MCP) Server + CLI + Agent Skill，专为汇川技术（Inovance）AutoShop PLC 工程（`.hcp` / `.hcpp`）打造！**
> 让 **Claude Code / Codex / Antigravity / Cursor / Windsurf / Hermes** 直接完成 **H5U / Easy500 / Easy300 / H3U / H2U / H1U / ITU7000（50+ 机型）** 的多轴运动控制、硬件配置、ST/梯形图编写、原厂真编译器 0 错编译与威纶通/汇川 HMI 点表导出。

[![License: MIT](https://img.shields.io/badge/License-MIT-blue.svg)](./LICENSE)
[![Inovance AutoShop](https://img.shields.io/badge/Inovance%20AutoShop-V4.10%2B%20(50%2B%20PLCs)-success.svg)](#双架构全系列-plc-覆盖50-机型)
[![Architecture](https://img.shields.io/badge/Zero--GUI-Strict%20BYOI%20Headless-0A66C2.svg)](#架构设计)
[![MCP Tools](https://img.shields.io/badge/MCP-39%20Tools%20%7C%203%20Resources%20%7C%203%20Prompts-orange.svg)](#-mcp-工具全览39-个工具)

</div>

---

## 🎯 为什么选择 `inovance-autoshop-mcp`？

- **100% 零窗口、零弹窗无头运行**：严格采用 **BYOI（自带本机安装）** 合法开源架构，仓库**零捆绑任何厂商闭源二进制文件**。运行时由轻量 `.NET 8 x86` 无头工作进程动态加载你本机正版 AutoShop 编译引擎（`InterfaceMgr.dll`、`STCompiler.dll`、`H530Converter.dll`、`Converter.dll` 与 LLVM `StLang.exe`/`ld.lld.exe`），全程无界面闪烁、无低版本备份弹窗阻塞。
- **39 个 MCP 工具 + 3 个知识资源 + 3 个端到端工作流 Prompt**：AI 不靠“脑补指令”，直接实时反查本机 CPU DLL（`H5U.dll` / `H3U.dll`）里的真实指令签名与软元件范围，写出可原生 0 错编译的工业 PLC 工程；并可用只读工具做差异对比、交付验证与静态审查。
- **完整 H530 运动控制与硬件组态**：
  - 支持脉冲轴 / 虚拟轴 / EtherCAT 伺服轴（`EtherCat.dat` + `MaxMCID`）与实时 `AxisMgrCallBack`，`MC_Power`、`MC_Home`、`MC_MoveAbsolute`、`MC_MoveRelative`、`MC_MoveVelocity`、`MC_Stop`、`MC_Reset` 原生 **0 错误编译**；
  - 支持以太网 IP/子网/网关/Modbus-TCP、COM0/COM1 RS485 Modbus-RTU 及 `GL20-*` 本地扩展模块（自动八进制 `X`/`Y` 编址）。
- **全套 IEC 61131-3 类型与 POU 生命周期**：自定义 `ENUM`、`STRUCT`、1D–3D `ARRAY`、多全局变表 `.gvt`、ST 与 LD 自定义 `FC` / `FB`、定时/输入中断（`INT_*`）、`.flib` 用户库导入及 `PPCH v0x0200/v0x0300` `.hcpp` 打包解包。
- **一键导出 HMI 点表**：自动展开 `STRUCT` 并计算汇川标准 Modbus 映射（`0x`/`1x`/`4x`），直接导出 **威纶通 EasyBuilder Pro CSV (`ebpro_csv`)**、**汇川 InoTouch/AutoShop CSV (`autoshop_csv`)** 或 JSON。

---

## 🧩 双架构全系列 PLC 覆盖（50+ 机型）

| 能力维度 | H530 架构（`H5U` / `H5U-A8/A16` / `Easy521/522/523` / `Easy510/511` / `Easy320/321/301/302` / `ITU7000`） | H123U 架构（`H3U` / `H3U-XA` / `H3S` / `H2U-XP` / `H1U-XP` / `H0U-XP`） |
| :--- | :--- | :--- |
| **编程语言** | 图形梯形图（`.LD`）+ 结构化文本（`.ST`）+ ST/LD `.FB` & `.FC` | 图形梯形图（`.LD`） |
| **变量与类型** | 多 `.gvt` 全局表、`RETAIN`、1D–3D `ARRAY`、`ENUM`、`STRUCT`、`FB` 实例 | 经典软元件符号注释表（`VarList.gdt`，八进制 `X`/`Y`，`M`/`S`/`T`/`C`/`D`/`R`） |
| **中断任务** | 定时中断（`TIMED_1..4`）与输入中断（`X0..X3`） | 定时中断（`TIMED_0..2`）、输入上升/下降沿（`X0..X7`）、高速计数 `HSC_0..5` |
| **运动与总线** | 脉冲/虚拟/EtherCAT 轴、`MC_*`、GL20 扩展 I/O、以太网 Modbus-TCP、串口 RTU | 经典高速脉冲指令（`DDRVI` / `DDRVA` / `ZRN`） |
| **原生编译器** | `CSTCompiler` + LLVM `StLang.exe` + `ld.lld.exe` + `CH530Compiler` → `.prg` | `CH123UCompiler` → 可下载 `.prg` |

*(范围说明：专注离线工程创建、改写、原厂真编译与 HMI 点表导出，刻意不包含实体 PLC 在线下载与仿真控制。)*

---

## 🏗️ 架构设计

```text
+-----------------------------------+       Base64 JSON IPC        +---------------------------------------+
|  inovance-autoshop-mcp (.NET 8)   | <--------------------------> |  InovanceAutoshop.Worker (.NET 8 x86) |
|  - MCP JSON-RPC 2.0 (stdio)       |   @@AUTOSHOP_REQ@@ / RES@@   |  - 无头 MFC90U CWinApp 宿主            |
|  - 39 Tools / 3 Resources /       |                              |  - 实时 AxisMgrCallBack (ops 0..16)   |
|    3 Prompts + 终端 CLI           |                              |  - H530 & H123U 原厂编译器 + LLVM ST   |
+-----------------------------------+                              +---------------------------------------+
```

---

## 🚀 环境要求、编译与快速配置

1. **Windows 10 / 11** + **.NET 8.0 SDK** + 本机已安装 **汇川 AutoShop V4.10+**（已在 `V4.12.0.3` 全量验证，支持自动探测安装目录）。
2. 一键构建与端到端实测：
```bash
dotnet build -c Release InovanceAutoshopMcp.sln
dotnet test -c Release InovanceAutoshopMcp.sln
```
3. 接入 **Claude Desktop / Cursor / Windsurf / Antigravity**（`mcp.json`）：
```json
{
  "mcpServers": {
    "inovance-autoshop": {
      "command": "C:/path/to/inovance-autoshop-mcp/src/InovanceAutoshop.McpServer/bin/Release/net8.0/inovance-autoshop-mcp.exe",
      "args": ["serve"],
      "env": {
        "AUTOSHOP_DIR": "C:/Inovance Control/AutoShop"
      }
    }
  }
}
```
4. 接入 **Claude Code / Codex** 与 **Agent Skill**：
```bash
claude mcp add inovance-autoshop -- "C:/path/to/inovance-autoshop-mcp/src/InovanceAutoshop.McpServer/bin/Release/net8.0/inovance-autoshop-mcp.exe" serve
```
并将 [`skills/inovance-autoshop/SKILL.md`](./skills/inovance-autoshop/SKILL.md) 放入你的 Agent 全局技能目录。

---

## 🏆 内置 4 套 0 错误原生编译旗舰示例（`examples/specs/`）

| 旗舰示例 | 目标机型 | 核心覆盖点 | 蓝图文件 |
| :--- | :--- | :--- | :--- |
| **1. 多轴伺服取放产线** | `H5U` | 脉冲+EtherCAT+虚拟三轴、`MC_*`、`ENUM`/`STRUCT`/二维数组、ST/LD `FC`&`FB`、10ms 中断、GL20 扩展、Modbus-TCP、威纶通 CSV | [`h5u_multiaxis_pick_place.json`](./examples/specs/h5u_multiaxis_pick_place.json) |
| **2. 双泵恒压供水 PID 站** | `H5U-1614MTD` | 自定义结构体、`RETAIN` 保持、ST `FB_PumpDrive` + PID 子程序、`TONR` 轮换 | [`h5u_dual_pump_pid_station.json`](./examples/specs/h5u_dual_pump_pid_station.json) |
| **3. 智能分拣包装线** | `Easy521-0808TN` | 配方 `RETAIN` 结构体、`FB_ConveyorZone`、批次计数、上升沿 `ANDP` 分流 | [`easy521_packaging_line.json`](./examples/specs/easy521_packaging_line.json) |
| **4. 三泵恒压供水（经典梯形图）** | `H3U-3232MT` | 28 个中文软元件符号、环形轮换状态机、多分支 `ORB`/`MPS`/`MRD`/`MPP` | [`h3u_three_pump_water_supply.json`](./examples/specs/h3u_three_pump_water_supply.json) |

---

## 🔧 MCP 工具全览（39 个工具）

- **环境与指令反查**：`autoshop_doctor`、`autoshop_list_models`、`autoshop_search_instructions`
- **工程与归档**：`autoshop_create_project`、`autoshop_inspect_project`、`autoshop_unpack_hcpp`、`autoshop_pack_hcpp`、`autoshop_import_library`
- **硬件与运动轴**：`autoshop_configure_hardware`、`autoshop_configure_motion_axes`
- **总线与梯形图诊断（只读）**：`autoshop_read_modbus_mappings`、`autoshop_review_modbus_mappings`、`autoshop_diagnose_ethercat`、`autoshop_read_ladder_structure`
  - `autoshop_read_modbus_mappings`：只读解析原生 `TcpModbusConfig.cfg` Modbus-TCP 连接/映射表，报告连接、映射、D/M 本地区间、哈希与未解析操作数；不连接 PLC、不在 AutoShop 中打开工程，表可解析不代表通信可用。
  - `autoshop_review_modbus_mappings`：只读审查原生 Modbus-TCP 映射表，并在工程外写出审查 CSV；标记重复端点/连接号、非法功能码或长度、未解析本地区间/触发/使能/轮询周期、本地与远端写重叠、低于阈值的周期；不连接 PLC、不修改工程，审查干净不代表通信可用。
  - `autoshop_diagnose_ethercat`：只读诊断主站/站点标识、运动轴、映射 PDO 条目与可选 ESI 目录匹配，报告文件哈希、HCP 注册状态、发现项与未验证项；不扫描总线、不上报伺服在线状态或 PDO 可运行性、不做编译或通信检查，也不修改工程、ESI、PDO 或轴配置。
  - `autoshop_read_ladder_structure`：只读观察梯形图 POU 结构：元素/连接归属、几何位置、STB/EXECUTE 代码长度/哈希/几何/签名、连接簇与 vtable 计数。网络序号不是原生事实：只报告连接簇与 y 向重叠推断，且始终标记为不确定；不在 AutoShop GUI 中打开工程，不保存、不转换、不重建 IL、不修改任何工程文件；读取结果干净不代表逻辑语义、编译或在线状态已验证。
- **IEC 数据类型与变量**：`autoshop_upsert_enums`、`autoshop_upsert_structs`、`autoshop_upsert_variables`、`autoshop_delete_variables`、`autoshop_read_variable_data_values`、`autoshop_upsert_variable_data_values`
  - `autoshop_upsert_structs`：AutoShop 4.12 的 `.stru` 格式没有结构体成员默认值字段，成员 `initValue` 不落盘。非空 `initValue` 为兼容调用方接收但被忽略，并在顶层 `warnings` 中逐条返回 `STRUCT_MEMBER_INIT_VALUE_IGNORED`（列明结构体、成员与传入值）；请在变量或 FB 实例（`autoshop_upsert_variables`）或运行初值中设置默认值。`autoshop_build_project` 的 `structs` 遵循同一规则，并在构建结果顶层 `warnings` 中返回相同的 `STRUCT_MEMBER_INIT_VALUE_IGNORED` 条目。
  - `autoshop_read_variable_data_values` / `autoshop_upsert_variable_data_values`：读取或修改变量表离线“数据值1~4”（工程内每表 CSV 缓存）；不读取 PLC 在线值、不修改初始值，写入只更新指定列并在回读校验失败时回滚。
- **POU 读写与管理**：`autoshop_write_ladder_il`、`autoshop_convert_ladder_inplace`、`autoshop_upsert_st_pou`、`autoshop_read_pou`、`autoshop_rename_pou`、`autoshop_delete_pou`
  - `autoshop_convert_ladder_inplace`：原地一维/二维互转，用 `direction` 选择方向：`2d_to_1d`（默认）把二维块/比较触点替换为新建的原生一维元素（高度 2 行、保持原块单元格宽度；元素 x/y、网络顺序与 EXECUTE/STB 框位置/尺寸原样保留，不发生元素/连接重排）；`1d_to_2d` 把一维指令/比较触点改为原生二维块（二维块状态取自 AutoShop 自带 IL→LD 转换器，保留原行位置、单元格宽度与元素顺序；IL 保持完全一致，EXECUTE/STB 数据校验一致，原生保存可能重排 STB 的 x 坐标；转换前按指令逐条探测（每条唯一指令一个 IL→LD 临时 donor，保存后回读一次）拿到 AutoShop 真实二维块高度并写入，保证产物可被反复打开/保存不卡死；无二维块形态的指令（LBL/SET/RST/CALL/CJ/ZRST/PLS/PLF/ALT，以及转换器无法产出二维块的指令）保持一维原样并列入 `plan.skipped`，不再中止整个 POU）。批量 `pouNames` 在提交层全有或全无：任一 POU 失败则整批不提交。两种方向都保留 EXECUTE/STB 内容，带原生版本/哈希/vtable fail-closed 校验、回读验证（`convertedGeometry1d` / `convertedGeometry2d`、模板计数、IL 相等）与失败回滚。原生转换在独立的一次性子 worker 进程中执行并受硬超时约束（环境变量 `AUTOSHOP_CONVERT_TIMEOUT_MS`，默认 300000 毫秒；超时/子进程异常返回 `E_CONVERSION_TIMEOUT` / `E_CONVERSION_WORKER_EXITED`）：父事务层仅在子进程成功后提交，donor 探测挂死时强杀子进程且不写源工程，原生梯形图对象随子进程退出由系统回收（返回 `conversionWorker` 含子进程 pid/超时/耗时）。环境诊断字段：`environment.clistImports`（取代原 `clistIatRvas` 字段，列出模块 `InterfaceMgr.dll`、修饰导出名及 `rvas`，其中 `rvas` 现为已解析导出在模块内的 RVA）与 `environment.vtableSource` / `verifiedVtableRvas`（运行时由 `CLDData::CreateCorrespondElem` 工厂模板派生）。错误码 `E_NATIVE_IAT_MISMATCH` 为兼容保留（CList 遍历现已按导出名解析而非读取 IAT）；导出名或工厂模板解析失败会以 `E_NATIVE_IAT_MISMATCH` / `E_NATIVE_TEMPLATE_MISMATCH` 在写任何文件前 fail-closed 中止。可选 `visualVerify=true`（配合 `visualScroll`）在隐藏桌面用真实 AutoShop GUI 渲染转换后的 POU，返回 `visualCaptures[].pngPath` 截图路径（每次最多截图 20 个转换后的 POU，超出部分跳过并在 `visualVerifyLimit` 中说明；截图失败不影响转换结果）。
- **可视化验证**：`autoshop_capture_ladder`、`autoshop_gui_probe`
  - `autoshop_capture_ladder`：把工程先复制到临时目录（跳过 `.hcpp` 归档、`*_备份_*` 与 `Compile`/`Temp`/`STTemp`/`B_AI` 等编译产物目录），在私有隐藏桌面（`CreateDesktop` + `CreateProcess(lpDesktop)`）启动真实 AutoShop GUI 打开副本——用户桌面不会出现窗口、源工程不被打开或锁定；随后展开工程树、按树节点标题（跨进程读取）精确定位并双击打开指定 POU（读不到节点文本时才退回键入定位/全树扫描）、可选滚动、`PrintWindow` 截取并保存 PNG（自带无依赖 PNG 编码）。支持单次启动批量截图：`shots:[{pouName,scroll?,outputPng?}]` 或 `pouNames:[...]`（最多 20 张，一次 AutoShop 启动完成）；`scroll` 支持 `top` / `bottom` / `none` / `page:<n>` / `ratio:<0..1>`，按视图真实滚动条范围（`GetScrollInfo`）逐页/逐行定位并把落点回传 `scrollInfo`；`crop` 支持 `window`（整窗口，默认）或 `ladder`（只截梯形图视图区）。显式传入的 `outputPng` / `shots[].outputPng` 会在启动隐藏 GUI 之前统一校验：必须以 `.png` 结尾、必须位于源工程目录之外（解析符号链接/junction）、拒绝 UNC/设备路径（`INVALID_ARGUMENT` / `UNSUPPORTED_PATH` / `OUTPUT_INSIDE_SOURCE`）；目标已存在时需 `overwrite=true`（否则 `OUTPUT_EXISTS`），覆盖前先备份到 artifact-backups 目录再原子替换，并在结果中返回 `overwritten`/`backupPath`。`PrintWindow` 失败返回 `E_CAPTURE_FAILED`（不返回全黑图）；被关闭的异常对话框会记入 `warning`。滚动定位循环另有整体墙钟截止（环境变量 `AUTOSHOP_CAPTURE_SCROLL_DEADLINE_MS`，默认 120000 毫秒）；到达截止时视图停在最后落点并记入 `warning`。兼容性：worker 与 AutoShop 4.12 保持同一 DPI 上下文（两者都不声明 DPI 感知；实测在 250% 缩放的 3840×2400 屏上让 worker 声明 per-monitor-v2 DPI 感知会使 AutoShop 按 1/2.5 逻辑尺寸排版，截图大面积空白，故不强制感知）；主窗按启动进程 PID 识别（标题仅作打分提示）；`windowWidth`/`windowHeight` 为目标客户区尺寸，外框由 `AdjustWindowRectEx` 反算并按同一 DPI 上下文下的屏幕尺寸钳制（250% 缩放下屏幕度量为 1536×960，1600×1000 会被钳到 1520×921 客户区 / 1536×960 外框，实际尺寸以 `width`/`height` 与 `warnings` 为准）；仅“确认类”对话框（OK/确定/关闭…）会被自动关闭，出现带真实选择的对话框（确定/取消、是/否…）立即返回 `E_BLOCKING_DIALOG` 并附文本与按钮；私有桌面需要交互式用户会话（worker 启动前预检进程会话号与窗口站可见性，服务/会话 0 或非交互窗口站直接返回 `E_DESKTOP_FAILED`）。任何失败都会把主窗截图存到 `%TEMP%\InovanceAutoshopMcp\captures\fail_<工程>_<时间>.png`（`failureScreenshotPath`）；返回顶层 `timing`（copyMs/launchMs/mainWindowMs/treeReadyMs/windowMs/treeExpandMs/shotsMs/totalMs）及每张图 `timings`（openMs/scrollMs/captureMs/totalMs）；滚动定位从较近的一端锚定（`SB_TOP`/`SB_BOTTOM`）再逐页/逐行逼近目标；全树回退扫描受 `AUTOSHOP_CAPTURE_FALLBACK_DEADLINE_MS`（默认 30000 毫秒）限制。返回 `shots[]` 及首张图的 `ok`、`pngPath`、`width`/`height`、`openedPou`、`scrollInfo` 等；结束后关闭进程并删除临时副本。用于转换后“执行块（EXECUTE/STB）是否覆盖下方指令”等只能靠界面确认的版面检查。
  - `autoshop_gui_probe`：只读探测隐藏桌面上的 AutoShop GUI（复用同一隐藏桌面会话，临时副本建在系统临时目录、结束即删；不写源工程、不输出结果文件）。返回 `mainWindow`（类名/标题/pid/rect/clientSize/enabled）、`desktopWindows`、`childWindows`（停靠面板/工具栏/树/表格等子窗的 class/text/ctrlId/rect/visible/enabled）、`menu`（经典 HMENU 菜单树；AutoShop 4.12 无经典菜单，菜单栏是工具栏子窗，见 `menuNote`）、`treeItemCount` / `treeItemCaptions`（跨进程读取的展开后工程树节点标题）、`autoClosedDialogs`、失败时的 `errorCode`/`error` 与 `timing`。用于在扩展新的 GUI 操作前先摸清可用界面入口。
- **真编译与 HMI 点表**：`autoshop_compile_project`、`autoshop_build_project`、`autoshop_export_hmi_tags`、`autoshop_export_hmi_variables`
  - `autoshop_compile_project`：在系统临时目录的影子副本中编译（源工程不重写），返回的 `.prg` 产物路径为相对路径且影子副本随后删除。可选 `keepArtifacts=true`：编译成功（`ok:true`）后把 `Output.prg` / `userprog.prg` / `Compile/**` 复制到 `<工程目录>\<artifactFolder>\`（默认文件夹 `B_AI`，可用 `artifactFolder` 改名，必须是单层安全文件夹名：拒绝路径分隔符、盘符/UNC、`.`/`..`、通配符、结尾点/空格、Windows 保留设备名及 `Compile`/`Temp`/`STTemp`），不往工程根目录散落文件；该文件夹里已有同名文件时先备份到 `artifact-backups` 再原子替换，结果返回 `keepArtifacts`/`artifactFolder`/`artifactDir`/`keptArtifacts`/`artifactManifest`/`artifactLogPath`；编译失败时不保留产物（`keepArtifactsSkipped`）；写入中途失败时已写产物不回滚、不写 commit log（不返回 `artifactLogPath`，`rollbackAvailable:false`），已写清单以返回的 `keptArtifacts`/`artifactManifest` 为准。旧参数 `packHcpp` 仅为兼容调用方保留并被忽略：`compile_project` 不回打包 `.hcpp`（`hcppPath` 恒为 `null`，源工程/归档不被修改）。H530 机型所属系列不在 ST 注册白名单（`Easy500Series`/`Easy300Series`/`H5USeries`/`ITU7000Series`）时返回 `ok:false, code:"ST_SERIES_NOT_SUPPORTED"`，机型不在 `PlcSeriesModel.xml` 时返回 `ST_MODEL_NOT_FOUND`，`compile_project` 此时不写任何文件；`artifactFolder` 非法返回 `INVALID_ARGUMENT`。
  - `autoshop_export_hmi_tags`：默认只读——原生会话在临时副本中运行，不改源工程（`isolated:true`、`sourceModified:false`）；只有显式 `writeBack:true` 才沿用旧行为在工程目录内运行原生初始化并回写 `.gvt`/`.csv`/`varid.vid`/`VarAddrMap.am` 等文件，此时会先做全量备份（`backupRoot`，默认 `%LOCALAPPDATA%\InovanceAutoshopMcp\backups\`）并在返回中给出 `sourceModified`、`modifiedFiles`、`backupPath`。
  - `autoshop_export_hmi_variables`：无头、只读导出 AutoShop 原生“导出为HMI变量”/EasyMonitor CSV（GBK 无 BOM、CRLF、13 列 + 原生头部），支持 `allTables=true` 导出工程全部全局变量表（MainVar + 工程内全部 `.gvt` 表，等价于原生“导出为HMI变量”弹窗中勾选全部全局变量表）、`folderName` 解析 `folder.txt` 目标文件夹内全部 `.gvt` 表（可用可选 `tablePrefix` 按前缀大小写不敏感过滤，缺省/空=不过滤、不假设 `H_` 命名），或显式 `tables` 列表；数组/结构体逐元素/成员展开，地址保持原生 `UB`/`UW` 十六进制位地址与原生注释；支持 BOOL/BIT/BYTE/INT/UINT/WORD/DINT/UDINT/DWORD/REAL/LREAL/STRING/WSTRING、结构体与系统联合体（`_uBOOL8_UNION_DUT`/`_uBOOL16_UNION_DUT`/`_uBOOL32_UNION_DUT`），枚举变量及结构体枚举成员按原生行为跳过并在 `warnings` 记录 `ENUM_SKIPPED`；`addressSync` = `auto`（默认，按内容指纹判断，指纹（`.hcp`/`.hcpp`、`folder.txt`、全部 `*.gvt`/`*.stru`/`*.enum`）未变且上次编译成功时跳过编译，缓存在 `%LOCALAPPDATA%\InovanceAutoshopMcp\hmi-addr-cache`）/`always`/`never`；编译失败返回 `COMPILE_FAILED` 不导出；地址或输入不可信时 fail-closed 拒绝导出且不产生 CSV：`ADDR_MAP_MISSING`（缺少地址表）、`ADDR_UNALLOCATED`（变量不在 `VarNameAndAddr.csv`）、`ADDR_CONFLICT`（位地址重叠）、`ADDR_OUT_OF_RANGE`/`ADDR_LAYOUT_OUT_OF_RANGE`、`TABLE_ENTRY_INVALID`、`CSV_ENCODING_LOSS`（含非 GBK 字符，不再降级为 `?`）。同目录临时文件原子替换；输出路径规则：默认必须位于源工程目录之外（否则 `OUTPUT_INSIDE_SOURCE`），`allowInsideProject=true` 时仅允许源工程内声明的产物路径（`exports/*.csv`、`exports/**/*.csv`、`hmi_exports/**`、`reports/**/*.csv`），且永不可覆盖已有工程文件（`SOURCE_FILE_OVERWRITE_FORBIDDEN`），UNC/设备路径返回 `UNSUPPORTED_PATH`；目标已存在且 `overwrite=false` 返回 `OUTPUT_EXISTS`，`overwrite=true` 时先备份旧文件到 `%LOCALAPPDATA%\InovanceAutoshopMcp\artifact-backups` 再覆盖并返回 `overwritten`/`targetBackupPath`/`sha256Before`（备份失败返回 `OVERWRITE_BACKUP_FAILED`）；`warnings` 始终包含一条 `FIXED_DEFAULTS:` 说明导出器固定常量（GUID 每次随机、变量组Id=1、采集周期=100ms、采集模式=1）。测试专用环境变量 `INOVANCE_MCP_HMI_TEST_TYPE_OVERRIDE` / `INOVANCE_MCP_HMI_TEST_ADDR_OVERRIDE` / `INOVANCE_MCP_HMI_TEST_BITLEN_OVERRIDE` 默认忽略，仅当显式设置 `INOVANCE_MCP_ENABLE_TEST_HOOKS=1` 时生效，生产环境不得设置。
- **事务化写入（v1.4.0 新增）**：
  - 所有改动源工程的写入工具（`upsert_*`、`delete_*`、`write_ladder_il`、`convert_ladder_inplace`、`rename_pou`、`import_library`、`configure_hardware`、`configure_motion_axes`）统一走事务层：预检 + 外部 IDE 文件占用探测（`PROJECT_IN_USE_BY_AUTOSHOP`）+ 按工程加写锁（`PROJECT_LOCKED`）+ 全量范围备份 + 私有暂存副本执行 + 回读验证 + 文件级提交与失败回滚；可选参数 `dryRun`、`confirm`、`backupRoot`、`verify`；破坏性工具（`delete_variables`/`delete_pou`/`rename_pou`/`convert_ladder_inplace`）未传 `confirm=true` 返回 `CONFIRM_REQUIRED`。出现未声明文件变化返回 `UNEXPECTED_SOURCE_MUTATION` 且不提交；提交失败自动回滚并如实返回 `APPLY_FAILED_ROLLED_BACK` / `APPLY_FAILED_ROLLBACK_FAILED`。工具 schema 带机器可读元数据 `x-writeMode`、`x-allowedInsideProject`、`x-allowedArtifactGlobs`、`x-requiresConfirm`。多文件提交不宣称原子性（暂存文件 + 逐文件替换日志 + 回滚状态）；产物输出工具（`export_hmi_variables`、`diff_project`、`verify_project`、`review_project`）每次写出生成 `artifactManifest { writeMode:"artifactOutput", artifactsCreated, artifactsOverwritten, artifactLogPath }`：已有产物需 `overwrite=true`（否则 `OUTPUT_EXISTS`），覆盖前先备份旧文件到 `artifact-backups`（失败 `OVERWRITE_BACKUP_FAILED`）并记录前后 SHA-256 与 `backupPath`，每次写出追加到 `commits/artifact-*.json` 台账。计划/备份/锁/提交日志位于 `%LOCALAPPDATA%\InovanceAutoshopMcp\{plans,backups,locks,commits}`（可用 `AUTOSHOP_TX_HOME` 覆盖）。旧调用方兼容：在 worker 环境变量中设置 `AUTOSHOP_LEGACY_COMPAT=1`（也接受 `true`/`yes`/`on`，默认关闭）后，`main` 上已存在的四个工具——`delete_variables`、`delete_pou`、`rename_pou` 以及重建已有目标的 `build_project`——可以在不传 `confirm` 时按旧行为执行；显式传 `confirm=false` 仍拒绝，本 PR 新增的 `convert_ladder_inplace`、`restore_backup` 与破坏性 `apply_edit` 仍要求 `confirm=true`。该开关不影响 `compile_project` 的产物保留（`keepArtifacts`/`B_AI`）与 ST 机型系列报错行为。新建/构建声明约束：`create_project`（`writeMode=newProject`）目标必须不存在或为空，已有工程返回 `OUTPUT_EXISTS` 且不写任何文件；`build_project`（`writeMode=buildOutput`）重建已有工程默认必须 `confirm=true`（否则 `CONFIRM_REQUIRED`；设置 `AUTOSHOP_LEGACY_COMPAT` 时省略可放行），确认后先全量备份再重建，并在 `overwrittenExistingProject` 列出新增/修改/删除的文件；`.hcpp` 目标按事务范围备份归档文件与 `<stem>_project/` 工作目录（`ProjectDir` 记为归档所在目录），可用同一 `.hcpp` 路径 `restore_backup` 还原旧归档，结果附 `hcppArchive { path, beforeSha256, afterSha256, change }`。`build_project` 在已有目标且 `compile=true` 时，若原生编译失败也会回滚到构建前备份（`APPLY_FAILED_ROLLED_BACK` / `APPLY_FAILED_ROLLBACK_FAILED`）；该回滚分支同时在 `underlyingCode` / `underlyingError` 保留原始失败（如 `ST_SERIES_NOT_SUPPORTED` / `ST_MODEL_NOT_FOUND`），`export_hmi_variables` 遇同类编译前置错误也直接返回原错误码而非笼统的 `COMPILE_FAILED`。事务调用示例见 [`examples/transaction/`](./examples/transaction/README.md)。
  - `autoshop_prepare_edit`：在暂存副本上预演白名单写操作，只生成计划不写源工程；返回 `planId`、有效期、基线指纹、全量备份、`writeMode`/`allowedWriteScope`、`expectedChangedFiles`/`expectedArtifacts`、回读验证结果、`semanticChanges`（模型级语义差异：POU/变量/结构体/枚举/硬件/运动轴/文件夹；仅含 `convert_ladder_inplace` 的 convert-only 计划跳过原生语义差异，返回 `available=false` 并在 `reason` 说明）、`destructive`/`requiresConfirm`；`compile=true` 时还会在隔离副本上执行真实无头编译（`compilation` 节点），编译不过返回 `VERIFICATION_FAILED` 且不生成计划；暂存副本写操作重放、原生回读/语义差异与暂存编译均在一次性子 Worker 进程中执行，调用返回即由系统回收原生 AutoShop 会话（常驻 MCP Worker 连续调用保持平稳）。
  - `autoshop_apply_edit`：校验计划有效期（`PLAN_EXPIRED`）、工程锁（`PROJECT_LOCKED`）、基线指纹（`PLAN_STALE`）、破坏性确认（`CONFIRM_REQUIRED`）；在新暂存副本重放并逐文件比对计划（未声明变化 `UNEXPECTED_SOURCE_MUTATION`；原生会话元数据文件如 `.vi/.foid/.vid/.hcp` 每次重生成字节不同记 `PLAN_HASH_DRIFT` 警告）；回读验证（计划带 `compile=true` 时加做真实编译，失败不提交；重放与原生回读/编译分别在一次性子 Worker 中执行）后备份并在文件级提交，失败自动回滚。返回 `changedFiles`、`beforeSha256`/`afterSha256`、`sourceFilesChanged`、`artifactsCreated/Overwritten/Deleted`、`unexpectedChanges`、`verification`、`compilation`（编译时）、`semanticChanges`（来自计划的语义差异；convert-only 计划为 `available=false` 并在 `reason` 说明）、`rollback`、`commitLogPath`。
  - `autoshop_cancel_edit`：废弃未应用计划（保留已有备份；已应用计划返回 `PLAN_ALREADY_APPLIED`）。
  - `autoshop_restore_backup`：先校验备份清单与哈希（篡改返回 `BACKUP_MISMATCH`）、拒绝跨工程恢复、需 `confirm=true`，先把当前工程另存为恢复前备份再恢复（新增/修改/删除全部回到备份状态），返回 `restoredFiles`、`removedFiles`、`beforeSha256`/`afterSha256`、`verifiedRestored`。
- **只读验证（v1.3.0 新增）**：
  - `autoshop_diff_project`：只读对比工程与基线（目录 / `.hcp` / `.hcpp`），同时输出原始文件层（全部文件的大小 / SHA-256 / mtime，含新增/删除/修改）与语义层（POU、变量、结构体、枚举、硬件、运动轴、文件夹映射）；可选 JSON/HTML 报告，报告路径不得位于源工程或基线内（`OUTPUT_EXISTS` / `OUTPUT_INSIDE_SOURCE`）。
  - `autoshop_verify_project`：只读交付验证。在隔离临时副本上分别做回读（模型/文件/POU/变量/结构体/枚举/轴/文件夹）与独立原生编译，并在前后对源目录做指纹校验；必需检查失败或被跳过时绝不通过（`VERIFICATION_FAILED` / `VERIFICATION_INCOMPLETE`）；可选基线差异与 JSON/HTML 报告。
  - `autoshop_review_project`：只读静态审查，13 类可定位规则（多写、未定义变量/FB/成员、调用参数、轴不匹配/越界、地址重复/重叠、文件夹映射、HMI 表命名、结构体展开重复/冲突）；仅给出建议，不自动修复、不修改工程。
  - 三个工具统一返回 `{ ok, code, projectPath, warnings, summary, evidence, reportPath }`，`evidence.toolVersion = "1.3.0"`；原生会话只在本机 `%TEMP%` 私有副本上运行并在结束时清理，源目录（大小、SHA-256、mtime）前后指纹一致，若运行期间被改动则返回 `SOURCE_MODIFIED`。静态审查/差异对比不能替代原生编译与现场验证。

完整参数文档、MCP Resources 与 Prompts 说明见 [英文原版 README](./README.md)。

---

## 🌐 工业自动化 AI 开源生态全家桶（`jkdodin2003`）

| 开源项目 | 领域与核心能力 |
| :--- | :--- |
| **[`inovance-autoshop-mcp`](https://github.com/jkdodin2003/inovance-autoshop-mcp)**（本仓库） | 汇川 PLC（H5U/Easy/H3U）零界面无头 MCP + 原厂编译 + HMI 点表导出 |
| **[`xinje-automation-mcp`](https://github.com/jkdodin2003/xinje-automation-mcp)** | 信捷 PLC（XDPPro 梯形图/C/ST）与 TouchWin 触摸屏（`.txp`）无头双 MCP |
| **[`proface-gpproex-mcp`](https://github.com/jkdodin2003/proface-gpproex-mcp)** | 普洛菲斯 Pro-face GP-Pro EX（`.prx`/`.prxe`）231 机型无头 HMI MCP |
| **[`eplan-electrical-schematic-skill`](https://github.com/jkdodin2003/eplan-electrical-schematic-skill)** | EPLAN Electric P8（2.7–2.9 & 2022–2027）原生 API 电气图纸与老图改造技能 |
| **[`autocad-electrical-schematic-skill`](https://github.com/jkdodin2003/autocad-electrical-schematic-skill)** | AutoCAD / ACADE（2020–2027+）无头电气原理图、改图与柜体布局技能 |
| **[`ai-ics-guide`](https://github.com/jkdodin2003/ai-ics-guide)** | AI 工控实战向导桌面软件：勾选上述工控 MCP/Skill 一键生成部署提示词与 SOP |

**关键词**：`汇川 PLC AI 编程`、`Inovance AutoShop MCP`、`H5U Easy521 H3U 无头编译`、`EtherCAT 运动控制 MC_MoveAbsolute`、`PLC MCP Server`、`Claude Code 工控`、`Codex PLC`、`Antigravity 工控`。

## 📄 开源协议

基于 [MIT License](./LICENSE) 开源。`Inovance` 与 `AutoShop` 为深圳市汇川技术股份有限公司注册商标，本项目为独立开源互操作桥梁，不含任何厂商专有文件。
