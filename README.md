# Inovance AutoShop MCP (`inovance-autoshop-mcp`) v1.0

**English** | [简体中文](./README.zh-CN.md)

[![License: MIT](https://img.shields.io/badge/License-MIT-blue.svg)](./LICENSE)
[![Inovance AutoShop](https://img.shields.io/badge/Inovance%20AutoShop-V4.10%2B%20(50%2B%20PLCs)-success.svg)](#dual-architecture-plc-coverage-50-models)
[![MCP Tools](https://img.shields.io/badge/MCP-39%20Tools%20%7C%203%20Resources%20%7C%203%20Prompts-orange.svg)](#mcp-reference)
[![Strict BYOI](https://img.shields.io/badge/Zero--GUI-Strict%20BYOI%20Headless-0A66C2.svg)](#architecture)

Zero-GUI headless **Model Context Protocol (MCP)** server, CLI, and Agent Skill for **Inovance (汇川技术) AutoShop** PLC engineering (`.hcp` projects and `.hcpp` single-file archives).

Built on a strict **BYOI (Bring Your Own Installation)** architecture: this repository distributes **zero proprietary vendor binaries**. At runtime, a lightweight `.NET 8` 32-bit (`x86`) headless worker dynamically loads the user's locally installed AutoShop native engine (`InterfaceMgr.dll`, `ElementEntity.dll`, `H530SysResMgr.dll`, `STCompiler.dll`, `H530Converter.dll`, `Converter.dll`, plus LLVM `StLang.exe` & `ld.lld.exe`) with **zero visible windows, zero modal popups, and zero lower-version backup warnings**.

---

## What's New in v1.0

- **39 MCP Tools + 3 MCP Resources + 3 MCP Prompts** so any external AI agent can discover live CPU instructions, author full multi-axis PLC projects, natively compile, verify/diff/review projects read-only, and export HMI tags with zero hallucinations.
- **Full Motion Control & Hardware Configuration (H530)**:
  - Pulse / Virtual / EtherCAT servo axes (`EtherCat.dat` + `MaxMCID`) with live `AxisMgrCallBack` so `MC_Power`, `MC_Home`, `MC_MoveAbsolute`, `MC_MoveRelative`, `MC_MoveVelocity`, `MC_Stop`, and `MC_Reset` compile natively with **0 errors**.
  - Ethernet IP / subnet / gateway / Modbus-TCP port (`config.ini`), COM0/COM1 RS485 Modbus-RTU parameters, and `GL20-*` local expansion I/O modules (`GL20ModuleCfg.data`) with automatic octal `X`/`Y` addressing.
- **Full IEC 61131-3 Types & POU Lifecycle**:
  - Custom `ENUM` (`.enum`, `FileType=89`), `STRUCT` (`.stru`), 1D–3D `ARRAY`s (accepts both IEC `ARRAY[0..3] OF REAL` / `ARRAY[0..1, 0..2] OF INT` and native `REAL[4]` / `INT[2,3]`), and multiple named Global Variable Tables (`.gvt`).
  - Both **ST and LD** custom Functions (`.FC` + `FCInstTbl.fci`) and Function Blocks (`.FB` + `功能块实例.fbi`).
  - Timed & Input Interrupt POUs (`INT_*`) with event ID binding and `timerMs` on both H530 and H123U.
  - Complete CRUD: variable deletion, POU rename/delete, `.flib` user library import, and `PPCH v0x0200` + `v0x0300` `.hcpp` archive support.
- **Live Zero-Hallucination Instruction Catalog & HMI Export**:
  - `autoshop_search_instructions` parses the user's local CPU device DLL (`H5U.dll`, `H3U.dll`, etc.), `SysDataTypeDef.xml`, `SysVarDef.xml`, and `localModule.xml` live at runtime.
  - `autoshop_export_hmi_tags` expands STRUCTs, computes standard Inovance Modbus mappings (`0x`/`1x`/`4x`), and exports **Weintek EasyBuilder Pro CSV (`ebpro_csv`)**, **Inovance InoTouch / AutoShop CSV (`autoshop_csv`)**, or JSON. It is read-only by default: the native session runs in a throwaway temp copy and leaves the source project untouched (`isolated:true`, `sourceModified:false`). Only `writeBack:true` runs the native session against the project directory itself (legacy behaviour, rewrites `.gvt`/`.csv`/`varid.vid`/`VarAddrMap.am` etc.); that mode takes a full backup first (`backupRoot`, default `%LOCALAPPDATA%\InovanceAutoshopMcp\backups\`) and reports `sourceModified`, `modifiedFiles`, `backupPath`.
  - `autoshop_export_hmi_variables` is a headless, read-only export of AutoShop's native **"导出为HMI变量" / EasyMonitor CSV** (GBK without BOM, CRLF, 13 columns, native header block) for the requested tables: all project global variable tables (`allTables: true`: MainVar + all `.gvt` tables recorded in the project, equivalent to checking every global variable table in AutoShop's native export dialog), all `.gvt` tables in a variable folder resolved from `folder.txt` (`folderName`, optionally filtered by case-insensitive `tablePrefix`; omit/empty prefix exports every table in the folder without assuming any naming convention), or an explicit `tables` list. Arrays/structs expand leaf-by-leaf with native `UB`/`UW` hex bit addresses and native comments. Supported leaf types include BOOL/BIT/BYTE/INT/UINT/WORD/DINT/UDINT/DWORD/REAL/LREAL/STRING/WSTRING, structs and system unions (`_uBOOL8_UNION_DUT`, `_uBOOL16_UNION_DUT`, `_uBOOL32_UNION_DUT`); enum variables and enum struct members are omitted matching native export behavior (recorded as an `ENUM_SKIPPED` warning). Run it with `addressSync` = `auto` (default), `always` or `never`: in `auto` the native headless compile runs inside the private temporary copy only when the content fingerprint (`.hcp`/`.hcpp`, `folder.txt`, all `*.gvt`, all `*.stru`, all `*.enum`) has no successful cached compile, cached under `%LOCALAPPDATA%\InovanceAutoshopMcp\hmi-addr-cache`; a failed compile aborts with `COMPILE_FAILED`, and rows whose addresses cannot be trusted abort with `ADDR_MAP_MISSING` (address map absent), `ADDR_UNALLOCATED` (variable missing from `VarNameAndAddr.csv`), `ADDR_CONFLICT` (bit-range overlap), `ADDR_OUT_OF_RANGE`/`ADDR_LAYOUT_OUT_OF_RANGE`, `TABLE_ENTRY_INVALID`, or `CSV_ENCODING_LOSS` (non-GBK character; never lossy `?` substitution). Write is atomic (temp file + replace). Output policy: `outputPath` must be outside the project by default (`OUTPUT_INSIDE_SOURCE`); `allowInsideProject=true` permits only declared artifact paths inside the project (`exports/*.csv`, `exports/**/*.csv`, `hmi_exports/**`, `reports/**/*.csv`) and never existing project files (`SOURCE_FILE_OVERWRITE_FORBIDDEN`); UNC/device paths return `UNSUPPORTED_PATH`; `overwrite=false` on an existing target returns `OUTPUT_EXISTS`, while `overwrite=true` backs the old target up under `%LOCALAPPDATA%\InovanceAutoshopMcp\artifact-backups` first and returns `overwritten`/`targetBackupPath`/`sha256Before` (`OVERWRITE_BACKUP_FAILED` if the backup fails). The `warnings` array always carries a `FIXED_DEFAULTS:` note for exporter constants (GUID per export, groupId=1, cycle=100ms, mode=1). Test-only override env vars (`INOVANCE_MCP_HMI_TEST_TYPE_OVERRIDE` / `INOVANCE_MCP_HMI_TEST_ADDR_OVERRIDE` / `INOVANCE_MCP_HMI_TEST_BITLEN_OVERRIDE`) are ignored unless `INOVANCE_MCP_ENABLE_TEST_HOOKS=1` is explicitly set; never set them in production.

---

## Dual-Architecture PLC Coverage (50+ Models)

| Capability | H530 Architecture (`H5U`, `H5U-A8/A16`, `Easy521/522/523`, `Easy510/511`, `Easy320/321/301/302`, `ITU7000`) | H123U Architecture (`H3U`, `H3U-XA`, `H3S`, `H2U-XP`, `H1U-XP`, `H0U-XP`) |
| --- | --- | --- |
| Languages | Graphical Ladder (`.LD`) + Structured Text (`.ST`) + ST/LD `.FB` & `.FC` | Graphical Ladder (`.LD`) |
| Variables & Types | Multi-GVT `.gvt`, `RETAIN`, 1D–3D `ARRAY`, `ENUM` (`.enum`), `STRUCT` (`.stru`), FB instances (`.fbi`) | Classic Device Symbol & Comment Table (`VarList.gdt`, octal `X`/`Y`, `M`/`S`/`T`/`C`/`D`/`R`) |
| Interrupts | Timed (`TIMED_1..4`) & Input (`X0..X3`) in ST or LD | Timed (`TIMED_0..2`), Input (`X0..X7` rise/fall), `HSC_0..5` in LD |
| Motion & Fieldbus | Pulse / Virtual / EtherCAT axes (`EtherCat.dat`), `MC_*`, GL20 local I/O, Ethernet Modbus-TCP, COM RTU | Classic high-speed pulse instructions (`DDRVI`/`DDRVA`/`ZRN`) |
| Native Compiler | `CSTCompiler` + LLVM `StLang.exe` + `ld.lld.exe` + `CH530Compiler` -> `Output.prg` & `userprog.prg` | `CH123UCompiler` -> downloadable `.prg` |

*(Scope note: offline engineering, project authoring, compilation, and HMI export only; online PLC download/monitoring and offline simulator are intentionally excluded.)*

---

## Architecture

```text
+-----------------------------------+       Base64 JSON IPC        +---------------------------------------+
|  inovance-autoshop-mcp (.NET 8)   | <--------------------------> |  InovanceAutoshop.Worker (.NET 8 x86) |
|  - MCP JSON-RPC 2.0 (stdio)       |   @@AUTOSHOP_REQ@@ / RES@@   |  - Headless MFC90U CWinApp host       |
|  - 39 Tools, 3 Resources,         |                              |  - Live AxisMgrCallBack (ops 0..16)   |
|    3 Prompts + Direct CLI         |                              |  - H530 & H123U Compilers + LLVM ST   |
+-----------------------------------+                              +---------------------------------------+
```

---

## Prerequisites

1. **Windows 10 / 11 (x64 or x86)**
2. **.NET 8.0 SDK** (`dotnet --version`)
3. **Inovance AutoShop V4.10+** installed locally (verified on **AutoShop V4.12.0.3**).
   - Auto-discovered via `AUTOSHOP_DIR` / `AUTOSHOP_EXE`, Windows Uninstall Registry, or standard installation paths (`<Drive>:\Inovance Control\AutoShop`, `<Drive>:\Inovance\AutoShop_*`, etc.).

---

## Build & Test

```bash
# Build all projects (MCP Server, x86 Native Worker, and xUnit Test Suite)
dotnet build -c Release InovanceAutoshopMcp.sln

# Run full unit + live MCP protocol + native compiler E2E tests
dotnet test -c Release InovanceAutoshopMcp.sln
```

---

## Cross-Agent MCP Setup

### Claude Desktop / Cursor / Windsurf / Antigravity (`mcp.json`)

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

### Claude Code / Codex CLI

```bash
claude mcp add inovance-autoshop -- "C:/path/to/inovance-autoshop-mcp/src/InovanceAutoshop.McpServer/bin/Release/net8.0/inovance-autoshop-mcp.exe" serve
```

### Hermes Agent / Agent Skills

Copy or link [`skills/inovance-autoshop/SKILL.md`](./skills/inovance-autoshop/SKILL.md) into your agent's skills directory, and register the MCP server in `config.yaml` with `command: C:/path/to/inovance-autoshop-mcp/.../inovance-autoshop-mcp.exe` and `args: ["serve"]`.

*(If AutoShop is installed in a standard directory or registered in Windows Uninstall, `AUTOSHOP_DIR` is optional.)*

---

## CLI Usage & Flagship Examples

Every MCP tool can be invoked directly from the command line (pass JSON arguments via `@file.json` on Windows PowerShell to avoid shell quote stripping):

```bash
# 1. Verify local AutoShop installation & native compiler readiness
inovance-autoshop-mcp cli autoshop_doctor

# 2. Search live CPU instructions & exact MC_* signatures directly from H5U.dll
inovance-autoshop-mcp cli autoshop_search_instructions @query_mc.json

# 3. Build & natively compile any of the 4 included flagship projects
inovance-autoshop-mcp cli autoshop_build_project @examples/specs/h5u_multiaxis_pick_place.json
inovance-autoshop-mcp cli autoshop_build_project @examples/specs/h5u_dual_pump_pid_station.json
inovance-autoshop-mcp cli autoshop_build_project @examples/specs/easy521_packaging_line.json
inovance-autoshop-mcp cli autoshop_build_project @examples/specs/h3u_three_pump_water_supply.json

# 4. Transactional edit flow: prepare (staging only) -> apply -> restore backup
inovance-autoshop-mcp cli autoshop_prepare_edit @examples/transaction/prepare_edit.json
inovance-autoshop-mcp cli autoshop_apply_edit @examples/transaction/apply_edit.json
inovance-autoshop-mcp cli autoshop_restore_backup @examples/transaction/restore_backup.json
```

### Included Flagship Projects (All Natively Compiled with 0 Errors)

| Flagship Project | Target CPU | Highlights | Spec |
| --- | --- | --- | --- |
| **1. Multi-Axis Servo Pick-and-Place** | `H5U` (`H530`) | Pulse (`Axis_X`) + EtherCAT (`Axis_Z`, unbound until physical ESI XML is attached) + Virtual (`Axis_Master`) axes, `MC_Power`/`MC_Home`/`MC_MoveAbsolute`/`MC_Stop`/`MC_Reset`, `ENUM`, `STRUCT` + 1D/2D `ARRAY`s, ST `FC`, LD `FB`, ST `FB`, 10ms `INT_10MS`, Multi-GVT (`HMI_Vars`), `GL20-0808ETN`, Ethernet Modbus-TCP, COM0 RTU, Weintek EBPro HMI CSV | [`h5u_multiaxis_pick_place.json`](./examples/specs/h5u_multiaxis_pick_place.json) |
| **2. Dual-Pump Constant-Pressure PID Station** | `H5U-1614MTD` (`H530`) | Custom `STRUCT`s, `RETAIN` parameters, custom ST `FB_PumpDrive`, ST PID subroutine, `TONR` rotation timer, multi-branch `MAIN.LD` | [`h5u_dual_pump_pid_station.json`](./examples/specs/h5u_dual_pump_pid_station.json) |
| **3. Smart Sorting & Packaging Line** | `Easy521-0808TN` (`H530`) | `ST_PackRecipe` `RETAIN` struct, `FB_ConveyorZone`, `SBR_BATCH_COUNT`, `TONR` diverter delay, rising-edge `ANDP` | [`easy521_packaging_line.json`](./examples/specs/easy521_packaging_line.json) |
| **4. Three-Pump Water Supply System** | `H3U-3232MT` (`H123U`) | 28 Chinese `VarList.gdt` device symbols, ring-rotation state machine, `T0`/`T1`/`T2` timers, multi-branch `ORB`/`MPS`/`MRD`/`MPP`, `CALL SBR_000` | [`h3u_three_pump_water_supply.json`](./examples/specs/h3u_three_pump_water_supply.json) |

---

## MCP Reference

### Tools (39)

| Category | Tool | Description |
| --- | --- | --- |
| **Environment & Discovery** | `autoshop_doctor` | Verify BYOI AutoShop installation, x86 native DLLs, and LLVM ST toolchain |
| | `autoshop_list_models` | Query supported PLC models, `GCMModal`, architecture (`H530` vs `H123U`), and step capacity |
| | `autoshop_search_instructions` | Query live CPU instruction signatures (`MC_*`, `TONR`, etc.), soft-element ranges, interrupts, system XMLs, and GL20 modules |
| **Project & Archive** | `autoshop_create_project` | Create a clean from-scratch `.hcp` / `.hcpp` project aligned to V4.12 version stamps (`writeMode=newProject`: target must be new or empty, an existing project returns `OUTPUT_EXISTS` and writes nothing) |
| | `autoshop_inspect_project` | Inspect CPU, POUs (IL/ST/FB/FC/INT), ENUMs, STRUCTs, multi-GVT variables / H3U symbols, hardware, motion axes, and `.prg` artifacts |
| | `autoshop_unpack_hcpp` | Unpack `.hcpp` (`PPCH v0x0200` & `v0x0300`) with IEEE CRC-32 verification |
| | `autoshop_pack_hcpp` | Pack `.hcp` folder into `.hcpp` (`v0x0300` default, or `v0x0200`) |
| | `autoshop_import_library` | Import a `.flib` user library into an H530 project and register it in `.hcp` |
| **Hardware & Motion** | `autoshop_configure_hardware` | Configure Ethernet IP / Modbus-TCP, COM0/COM1 RTU, `GL20-*` expansion modules, and optional axes |
| | `autoshop_configure_motion_axes` | Configure Pulse / EtherCAT / Virtual motion axes in `EtherCat.dat` + `.hcp` `MaxMCID` |
| **Fieldbus & Ladder Diagnostics** (read-only) | `autoshop_read_modbus_mappings` | Read-only parse of the native `TcpModbusConfig.cfg` Modbus-TCP connection/mapping table: connections, mappings, direct D/M local ranges, hashes and unresolved operands. Does not connect to any PLC, does not open the project in AutoShop, and a parseable table does not prove communication is available |
| | `autoshop_review_modbus_mappings` | Read-only review of the native Modbus-TCP mapping table; writes a review CSV outside the project. Flags duplicate endpoints/connection ids, invalid function codes or lengths, unresolved local ranges/trigger/enable/polling period, local and remote-write overlaps, and cycles below a threshold. Does not connect to any PLC, does not modify the project, and a clean review does not prove communication is available |
| | `autoshop_diagnose_ethercat` | Read-only diagnostic of master/station identities, motion axes, mapped PDO entries and optional ESI catalog match; reports file hashes, HCP registration state, findings and unverified items. Does not scan the bus, report servo online state or PDO runnability, run compilation or communication checks, and does not modify the project, ESI, PDO or axis configuration |
| | `autoshop_read_ladder_structure` | Read-only structural observation of ladder POU(s): element/connector membership, geometry, STB/EXECUTE code length/hash/geometry/signatures, connector clusters and vtable counts. The network ordinal is not a native fact: only connector clusters and y-overlap inference are reported, always marked uncertain. Does not open the project in the AutoShop GUI, does not save, convert, rebuild IL, or modify any project file; a clean read does not prove logic semantics, compilation, or online state |
| **IEC Data Types & Variables** | `autoshop_upsert_enums` | Create or update IEC `ENUM` types (`.enum`, `FileType=89`) |
| | `autoshop_upsert_structs` | Create or update IEC `STRUCT` types (`.stru`, including 1D–3D arrays & ENUMs). Member `initValue` is accepted for compatibility but not persisted by the AutoShop `.stru` format: non-empty values are ignored and each is listed in top-level `warnings` as `STRUCT_MEMBER_INIT_VALUE_IGNORED` (with struct/member name). Set initial values on variables/FB instances via `autoshop_upsert_variables` instead |
| | `autoshop_upsert_variables` | Upsert multi-GVT global variables (`RETAIN`, arrays, FB instances, soft-element aliases) or H123U `VarList.gdt` symbols |
| | `autoshop_delete_variables` | Delete variables / FB instances (H530) or device symbols (H123U) |
| | `autoshop_read_variable_data_values` | Read offline variable-table data values (数据值1~4) from the project's internal per-table CSV cache; never reads online PLC values or changes initial values |
| | `autoshop_upsert_variable_data_values` | Update selected offline data-value columns (数据值1~4) for exact variable/leaf names; validates names and fields, verifies by read-back and rolls back on failure |
| **POU Authoring** | `autoshop_write_ladder_il` | Author multi-branch Ladder `MAIN`, `SBR_*`, `INT_*`, LD `FB`, or LD `FC` with round-trip IL verification |
| | `autoshop_convert_ladder_inplace` | In-place 2D <-> 1D ladder conversion, selected by `direction`: `2d_to_1d` (default) transplants 2D blocks/comparator contacts onto fresh native 1D elements (height 2 rows, block cell width kept, element x/y, network order and EXECUTE/STB box position/size left untouched); `1d_to_2d` turns 1D instruction/comparator-contact elements into native 2D blocks (block state from AutoShop's own IL->LD converter, row/cell width/order preserved; EXECUTE/STB data verified identical, native save may reposition STB x; the real native 2D block height is probed per instruction — one scratch IL->LD donor per unique instruction, saved and reloaded once — and written onto the fresh blocks before the project save, so the saved LD can be reopened and re-saved repeatedly without hanging; instructions with no 2D block form (LBL/SET/RST/CALL/CJ/ZRST/PLS/PLF/ALT, or anything the converter cannot emit) stay 1D and are reported in `plan.skipped` instead of failing the POU). Batch `pouNames` calls are all-or-nothing at commit: one failing POU commits nothing. Both keep EXECUTE/STB content, use fail-closed version/hash checks, read-back verification (`convertedGeometry1d` / `convertedGeometry2d`, template counts, IL equality) and rollback. Native conversion runs in a dedicated one-shot child worker process with a hard timeout (`AUTOSHOP_CONVERT_TIMEOUT_MS`, default 300000 ms; `E_CONVERSION_TIMEOUT` / `E_CONVERSION_WORKER_EXITED`); the parent transaction layer only commits after the child succeeds, so a hung donor probe is killed without touching the source project and native ladder objects are reclaimed when the child exits (`conversionWorker` reports child pid/timeout/elapsedMs). Optional `visualVerify=true` (+ `visualScroll`) renders converted POUs (at most 20 per call; extras skipped and reported in `visualVerifyLimit`) in a hidden AutoShop GUI and returns `visualCaptures[].pngPath`. Environment diagnostics: `environment.clistImports` (which replaced the former `clistIatRvas` field; it reports module `InterfaceMgr.dll`, the decorated export names and `rvas`, which are now module-relative RVAs of the resolved exports) and `environment.vtableSource` / `verifiedVtableRvas` (derived at runtime from `CLDData::CreateCorrespondElem` factory templates). The error code `E_NATIVE_IAT_MISMATCH` is kept for compatibility even though CList traversal is resolved by export name instead of the IAT; a failed export or factory-template resolution aborts fail-closed with `E_NATIVE_IAT_MISMATCH` / `E_NATIVE_TEMPLATE_MISMATCH` before any file is written |
| | `autoshop_capture_ladder` | Render one or more Ladder POUs in a real AutoShop GUI window on a private invisible desktop (project copied to temp first — `.hcpp` archives, `*_备份_*` and compile artifact folders skipped; no window on the user's desktop, source project untouched) and save PNG screenshots; explicit `outputPng` / `shots[].outputPng` targets are validated before any GUI work (must end with `.png`, must stay outside the source project directory, UNC/device paths rejected -> `INVALID_ARGUMENT` / `UNSUPPORTED_PATH` / `OUTPUT_INSIDE_SOURCE`; existing files need `overwrite=true`, else `OUTPUT_EXISTS`; overwriting backs the old file up under the artifact-backups folder and replaces it atomically, reported as `overwritten` / `backupPath`); one AutoShop launch serves a batch via `shots` / `pouNames` (up to 20), `scroll` supports `top` / `bottom` / `none` / `page:<n>` / `ratio:<0..1>` clamped to the view's real scrollbar range (position reported in `scrollInfo`), `crop` supports `window` / `ladder`, and `PrintWindow` failures return `E_CAPTURE_FAILED`; `windowWidth` / `windowHeight` are the target CLIENT area (outer frame via `AdjustWindowRectEx`, clamped to the display metrics of the same DPI context — the worker stays DPI-unaware like AutoShop, reported in `warnings`), the main frame is found by the started PID, acknowledgement-only dialogs are auto-closed while choice dialogs fail fast (`E_BLOCKING_DIALOG`), saves a failure screenshot on any failed call (`failureScreenshotPath`) and returns `timing` plus per-shot `timings`; used for visual layout checks such as EXECUTE/STB overlap (the scroll loop is bounded by `AUTOSHOP_CAPTURE_SCROLL_DEADLINE_MS`, default 120000 ms, the whole-tree fallback scan by `AUTOSHOP_CAPTURE_FALLBACK_DEADLINE_MS`, default 30000 ms) |
| | `autoshop_gui_probe` | Read-only probe of the hidden-desktop AutoShop GUI (same session mechanism, temp copy under `%TEMP%` deleted afterwards; source project untouched and no output files written): main window info, desktop windows, child-window tree (dock panes, toolbars, tree views, grids), classic HMENU menu tree when exposed (empty on AutoShop 4.12, see `menuNote`), expanded project-tree item captions (`treeItemCount` / `treeItemCaptions`), auto-closed/blocking dialogs and timings |
| | `autoshop_upsert_st_pou` | Author ST `SBR_*`, ST `INT_*`, ST `FB`, or ST `FC` with formal parameters |
| | `autoshop_read_pou` | Read decompiled Ladder IL, ST source, parameters, or ENUM/STRUCT members for any POU/type |
| | `autoshop_rename_pou` | Rename a non-MAIN POU, STRUCT, ENUM, or variable table and sync `.hcp` |
| | `autoshop_delete_pou` | Delete a non-MAIN POU or data type from `.hcp` / `.hcpp` |
| **Build & HMI Export** | `autoshop_compile_project` | Run AutoShop's native headless compiler (`CSTCompiler` + `CH530Compiler` / `CH123UCompiler`) in a temp shadow copy (source project untouched; returned `.prg` paths are relative and the shadow copy is cleaned up). `keepArtifacts=true` copies `Output.prg` / `userprog.prg` / `Compile/**` into `<projectDir>\<artifactFolder>\` (default folder `B_AI`, renamable via `artifactFolder`, single safe folder name) after a successful compile, backing up overwritten files to `artifact-backups` and returning `keptArtifacts` / `artifactManifest` (if an artifact write fails mid-way, already written artifacts are not rolled back and no commit log is written — `rollbackAvailable:false` — and the returned `keptArtifacts` / `artifactManifest` list exactly what was written). The legacy `packHcpp` argument is accepted for caller compatibility but ignored: `compile_project` never repacks an `.hcpp` archive (`hcppPath` is always `null` and the source project/archive is untouched). H530 models whose series is outside the ST registration whitelist (`Easy500Series` / `Easy300Series` / `H5USeries` / `ITU7000Series`) fail with `ok:false, code:"ST_SERIES_NOT_SUPPORTED"` (unknown models: `ST_MODEL_NOT_FOUND`) |
| | `autoshop_build_project` | One-shot declarative builder handling full dependency ordering, native compile, HMI export, and `.hcpp` packing (`writeMode=buildOutput`: an existing target needs `confirm=true`, is backed up first and replaced files are listed; with `compile=true`, a native compilation failure on an existing target rolls back to the pre-build backup; non-empty STRUCT member `initValue` values are ignored and returned in top-level `warnings` as `STRUCT_MEMBER_INIT_VALUE_IGNORED`) |
| | `autoshop_export_hmi_tags` | Export expanded HMI tag tables with Modbus mappings to Weintek EBPro CSV, InoTouch/AutoShop CSV, or JSON |
| | `autoshop_export_hmi_variables` | Native AutoShop "导出为HMI变量" / EasyMonitor CSV (GBK, 13 columns, folder-scoped tables, arrays/structs expanded with native addresses/comments; read-only + atomic write) |
| **Read-Only Verification** | `autoshop_diff_project` | Read-only raw (every file: size / SHA-256 / mtime) + semantic (POU, variables, structs, enums, hardware, axes, folders) diff against a baseline directory, `.hcp` or `.hcpp`; optional JSON/HTML report outside the source/baseline (`OUTPUT_EXISTS` / `OUTPUT_INSIDE_SOURCE` guarded) |
| | `autoshop_verify_project` | Read-only verification on isolated temp copies: readback model/files/POUs/variables/structs/enums/axes/folders + independent native compile + source fingerprint before/after; a failed or skipped required check never passes (`VERIFICATION_FAILED` / `VERIFICATION_INCOMPLETE`); optional baseline diff and JSON/HTML report |
| | `autoshop_review_project` | Read-only static review with 13 locatable rule families (multi-write, undefined variable/FB/member, call arguments, axis mismatch/range, address duplicate/overlap, folder mapping, HMI table naming, struct expansion duplicate/conflict); advisory only, never auto-fixed, never modifies the project |
| **Transactional Writes (v1.4.0)** | `autoshop_prepare_edit` | Build an edit plan (whitelisted write tools replayed on a staging clone): `planId`, expiry, baseline fingerprint, full backup, `writeMode`/`allowedWriteScope`, `expectedChangedFiles`/`expectedArtifacts`, readback verification, `semanticChanges` (model-level diff; convert-only plans containing only `convert_ladder_inplace` skip native semantic diff and return `available=false` with a `reason`), `destructive`/`requiresConfirm`; `compile=true` also runs the real headless compiler on the staged copy (`compilation` node) and fails with `VERIFICATION_FAILED` when it does not compile; staging write replay, native readback/semantic diff and staged compile run in one-shot child Worker processes so native AutoShop sessions are reclaimed when each call returns (the long-lived MCP worker stays flat across repeated calls); source project untouched |
| | `autoshop_apply_edit` | Apply a plan: project lock, baseline fingerprint (`PLAN_STALE`), expiry (`PLAN_EXPIRED`), `CONFIRM_REQUIRED` for destructive plans, staging replay compared against the plan (`UNEXPECTED_SOURCE_MUTATION` on undeclared changes), readback verification (+ native compile when the plan used `compile=true`, staged replay and native tasks both run in one-shot child Worker processes), backup first, file-level commit with automatic rollback (`APPLY_FAILED_ROLLED_BACK` / `APPLY_FAILED_ROLLBACK_FAILED`); returns `semanticChanges` from the plan (`available=false` with `reason` for convert-only plans) and `compilation` when compiled |
| | `autoshop_cancel_edit` | Discard an unapplied plan (backups are kept; applied plans return `PLAN_ALREADY_APPLIED`) |
| | `autoshop_restore_backup` | Restore a project from a backup after manifest/hash verification (`BACKUP_MISMATCH`), refusal of cross-project restores, `confirm=true`, and a pre-restore safety backup |

> **Read-only verification tools (v1.3.0):** `autoshop_diff_project`, `autoshop_verify_project` and `autoshop_review_project` share one envelope: `{ ok, code, projectPath, warnings, summary, evidence, reportPath }` with `evidence.toolVersion = "1.3.0"`. They never open a native session on the source directory: the project is resolved via `HcppContainer.ResolveReadOnly` and, for live folders, cloned into a private `%TEMP%` copy that is always deleted; `verify` runs readback and compile on two independent copies. Source files (size, SHA-256, mtime) are fingerprinted before and after, and any mutation fails the run (`SOURCE_MODIFIED`). Codes: `OK`, `INVALID_PROJECT`, `BASELINE_NOT_FOUND`, `OUTPUT_EXISTS`, `OUTPUT_INSIDE_SOURCE`, `UNSUPPORTED_PATH` (UNC/device paths), `INVALID_ARGUMENT`, `VERIFICATION_FAILED`, `VERIFICATION_INCOMPLETE`, `SOURCE_MODIFIED`, `INTERNAL_ERROR`. Static review/diff cannot replace native compilation and on-site PLC verification.

> **Transactional writes (v1.4.0):** all source-mutating tools (`upsert_*`, `delete_*`, `write_ladder_il`, `convert_ladder_inplace`, `rename_pou`, `import_library`, `configure_hardware`, `configure_motion_axes`) now run inside the P0-B transaction layer: preflight + external IDE file-lock probe (`PROJECT_IN_USE_BY_AUTOSHOP`) + per-project write lock (`PROJECT_LOCKED`) + full scoped backup + private staging clone + readback verification + file-level commit with rollback; optional args `dryRun`, `confirm`, `backupRoot`, `verify`. Destructive tools require `confirm=true` (`CONFIRM_REQUIRED`). Undeclared file changes abort with `UNEXPECTED_SOURCE_MUTATION` (nothing committed). Each tool schema carries machine-readable metadata `x-writeMode` (`sourceMutation` | `artifactOutput` | `newProject` | `buildOutput` | `readOnly`), `x-allowedInsideProject`, `x-allowedArtifactGlobs`, `x-requiresConfirm`. Plans/backups/locks/commit logs live under `%LOCALAPPDATA%\InovanceAutoshopMcp\{plans,backups,locks,commits}` (override with `AUTOSHOP_TX_HOME`). Backward compatibility for callers written against the pre-PR #2 server: setting worker env `AUTOSHOP_LEGACY_COMPAT=1` (also accepts `true`/`yes`/`on`; default off) lets the four tools that already existed on main — `delete_variables`, `delete_pou`, `rename_pou`, and `build_project` rebuilding an existing target — run when `confirm` is omitted; an explicit `confirm=false` is still rejected and tools added by PR #2 (`convert_ladder_inplace`, `restore_backup`, destructive `apply_edit`) keep requiring `confirm=true`. `compile_project` artifact retention (`keepArtifacts`/`B_AI`) and ST model-series errors are not affected by this switch. Multi-file commits are explicitly not atomic: they use staged files + a per-file replace log and report rollback status truthfully. Artifact-output tools (`autoshop_export_hmi_variables`, `autoshop_diff_project`, `autoshop_verify_project`, `autoshop_review_project`) record every output in an artifact manifest (`artifactManifest { writeMode:"artifactOutput", artifactsCreated, artifactsOverwritten, artifactLogPath }`): existing outputs need `overwrite=true` (else `OUTPUT_EXISTS`), overwriting first backs the old file up under `%LOCALAPPDATA%\\InovanceAutoshopMcp\\artifact-backups` (`OVERWRITE_BACKUP_FAILED` if that fails) and records before/after SHA-256 + `backupPath`, and every artifact write is appended to the ledger under `commits/artifact-*.json`. `create_project` never overwrites an existing project (`OUTPUT_EXISTS`); `build_project` (`writeMode=buildOutput`) rebuilding an existing target requires `confirm=true` by default (`CONFIRM_REQUIRED` otherwise; see the backward-compatibility note above for the legacy env switch), backs the existing project up first and returns `overwrittenExistingProject` with the created/modified/removed file lists; for a `.hcpp` target the backup covers the archive plus its `<stem>_project/` work dir (so `restore_backup` with the same `.hcpp` path restores the old archive) and the result carries `overwrittenExistingProject.hcppArchive`. `build_project` with `compile=true` on an existing target also rolls back to the pre-build backup when native compilation fails (`APPLY_FAILED_ROLLED_BACK` / `APPLY_FAILED_ROLLBACK_FAILED`); that rollback branch keeps the original failure in `underlyingCode` / `underlyingError` (e.g. `ST_SERIES_NOT_SUPPORTED` / `ST_MODEL_NOT_FOUND`), and `export_hmi_variables` returns those same compile-precondition codes directly instead of a generic `COMPILE_FAILED`. Transactional examples: [`examples/transaction/`](./examples/transaction/README.md).

### MCP Resources (3)

- `inovance://guide/architecture-and-il` — H530 vs H123U dialect, timers, 1D–3D arrays, unscoped ENUMs, `FC` vs `FB`, and interrupts
- `inovance://guide/motion-control-mc` — Pulse/EtherCAT/Virtual axis setup and verified `MC_*` ST calling patterns
- `inovance://guide/declarative-build-schema` — Ready-to-use `autoshop_build_project` JSON template

### MCP Prompts (3)

- `design_h5u_motion_project` — End-to-end workflow for H5U/Easy motion, hardware, IEC logic, compilation, and HMI export
- `design_h3u_ladder_project` — End-to-end workflow for H3U/H2U/H1U classic Ladder projects
- `diagnose_and_fix_compile_errors` — Iterative workflow to inspect, look up live signatures, and fix compiler diagnostics

---

## Industrial Automation AI Ecosystem (`jkdodin2003`)

| Repository | Domain & Capabilities |
| --- | --- |
| **[`inovance-autoshop-mcp`](https://github.com/jkdodin2003/inovance-autoshop-mcp)** *(This Repo)* | Zero-GUI Headless MCP & Skill for Inovance AutoShop PLCs (`H5U`/`Easy`/`H3U`, 50+ models) |
| **[`xinje-automation-mcp`](https://github.com/jkdodin2003/xinje-automation-mcp)** | Zero-GUI Headless MCP & Skill for Xinje PLC (`XDPPro` LD/C/ST) & TouchWin HMI (`.txp`) |
| **[`proface-gpproex-mcp`](https://github.com/jkdodin2003/proface-gpproex-mcp)** | Zero-GUI Headless MCP & Skill for Pro-face GP-Pro EX (`.prx`/`.prxe`, 231 HMIs, 132 PLC drivers) |
| **[`eplan-electrical-schematic-skill`](https://github.com/jkdodin2003/eplan-electrical-schematic-skill)** | EPLAN Electric P8 (2.7–2.9 & 2022–2027) Native API Electrical Schematic Skill |
| **[`autocad-electrical-schematic-skill`](https://github.com/jkdodin2003/autocad-electrical-schematic-skill)** | Headless AutoCAD / ACADE (2020–2027+) TrustedDWG Electrical Schematic & Cabinet Layout Skill |
| **[`ai-ics-guide`](https://github.com/jkdodin2003/ai-ics-guide)** | Desktop AI ICS Playbook & Launcher (Tauri v2) for PLC / HMI / EPLAN / AutoCAD Engineers |

## License & Notice

Released under the [MIT License](./LICENSE).
`Inovance` and `AutoShop` are trademarks of Shenzhen Inovance Technology Co., Ltd. (深圳市汇川技术股份有限公司). This project is an independent open-source interoperability bridge and distributes zero proprietary vendor files.
