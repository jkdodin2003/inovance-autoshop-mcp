using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using static InovanceAutoshop.Worker.NativeInterop;

namespace InovanceAutoshop.Worker;

// Headless, read-only export of a variable folder from an H530 (.gvt) project into
// AutoShop's native "导出为HMI变量" CSV format (protocol header selected from the project series:
// H5uTcpMonitor for H5U / EasyMonitor for Easy/H6U).
//
// Format reference: AutoShop V4.12 "导出为HMI变量" native export (structure validated, anonymized comparison only):
//   - GBK (no BOM), CRLF, 13 comma-separated columns, header block + one blank line + column row.
//   - Every variable leaf (array elements and struct members expanded recursively) is one row.
//   - Address column is "<UB|UW> <7-digit uppercase hex>" where the numeric value is the variable's
//     live PLC bit address as returned by IH530SysResMgr::GetVarAddrByName in the loaded session
//     (same value the native GUI export uses). VarNameAndAddr.csv is only a cross-check for
//     unallocated variables, never the primary address source, because it can be stale on disk.
//   - Array element stride is the native element bit length (GetDataTypeBitLen of the element type):
//     BOOL 1 bit, INT 16 bits, DINT/REAL 32 bits, struct bit length for struct arrays.
//   - Struct layout (validated against the reference export): BOOL scalar members are packed at the
//     current bit offset; every non-BOOL member (and every array) starts on a 16-bit boundary.
//   - Element comments for top-level primitive arrays come from the variable's init-value text
//     ("value\x07comment" entries; "N()" denotes N empty entries); scalar struct member leaves use
//     the member's own comment, while array-typed struct member leaves have an empty comment
//     (matching the native export). Plain scalar variables use the variable comment.
//   - Connection is empty (internal connection); 采集周期=100ms, 采集模式=1, 变量组Id=1, and
//     上限/下限/初始值 are empty for every row, matching the native export.
public sealed unsafe partial class AutoshopEngine
{
    private sealed record HmiStructMember(string Name, string Type, string Comment, int? ExplicitOffsetBits = null);
    private sealed class HmiStructDef
    {
        public string Name = "";
        public int BitLen;
        public bool FromXmlFallback;
        public bool IsUnion;
        public List<HmiStructMember> Members = new();
    }

    private sealed class HmiExportState
    {
        public required string ProjectDir;
        public required string AutoShopDir;
        public required ProjectWorkspaceContext Workspace;
        public Dictionary<string, HmiStructDef?> StructCache = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, bool> EnumTypeCache = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string>? EnumTypeNames;
        public Dictionary<string, int> BitLenCache = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, uint>? AddrMapFallback;
        public Dictionary<string, XElement>? SysDataTypeMap;
        public bool SysDataTypeLoaded;
        public List<string> Warnings = new();
        public IntPtr FnLoadStru;
        public IntPtr FnGetAddrByName;
        public IntPtr FnGetTypeBitLen;
        public HashSet<string> WarnedOnce = new(StringComparer.OrdinalIgnoreCase);
        // Address provenance / validation bookkeeping
        public HashSet<string> CsvVarNames = new(StringComparer.OrdinalIgnoreCase);
        public bool CsvLoaded;
        public string LastAddrSource = "none";
        public HashSet<string> NativeOnlyVars = new(StringComparer.OrdinalIgnoreCase);
        public List<(string Table, string Name, uint Addr, int Bits)> AllocRanges = new();
        public List<(string Table, string Name, uint Addr, int Bits)> LeafAllocRanges = new();
        public List<(string Code, string Message)> FatalIssues = new();
        // Test-only injection hooks (INOVANCE_MCP_HMI_TEST_*); must stay unset in production
        // and are ignored unless INOVANCE_MCP_ENABLE_TEST_HOOKS=1 is explicitly set.
        public Dictionary<string, uint>? TestAddrOverride;
        public Dictionary<string, string>? TestTypeOverride;
        public Dictionary<string, int>? TestBitLenOverride;
    }

    private static bool HmiTestHooksEnabled() =>
        string.Equals(Environment.GetEnvironmentVariable("INOVANCE_MCP_ENABLE_TEST_HOOKS")?.Trim(), "1", StringComparison.Ordinal);

    private object HandleExportHmiVariables(JsonElement args)
    {
        string projectPath = RequireStr(args, "projectPath");
        string outputPath = RequireStr(args, "outputPath");
        bool overwrite = GetBool(args, "overwrite", defaultValue: false);
        string addressSync = (GetStr(args, "addressSync") ?? "auto").Trim().ToLowerInvariant();
        if (addressSync is not ("auto" or "always" or "never"))
            throw new ArgumentException($"Invalid 'addressSync' value '{addressSync}'. Allowed: auto (default), always, never.");
        string? folderName = GetStr(args, "folderName");
        string? tablePrefix = GetStr(args, "tablePrefix");
        bool allTables = GetBool(args, "allTables", defaultValue: false);
        var requestedTables = new List<string>();
        if (args.TryGetProperty("tables", out JsonElement tablesEl))
        {
            if (tablesEl.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement t in tablesEl.EnumerateArray())
                {
                    string? s = t.GetString();
                    if (!string.IsNullOrWhiteSpace(s)) requestedTables.Add(s.Trim());
                }
            }
            else if (tablesEl.ValueKind == JsonValueKind.String)
            {
                foreach (string s in (tablesEl.GetString() ?? "").Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    if (!string.IsNullOrWhiteSpace(s)) requestedTables.Add(s.Trim());
                }
            }
        }

        if (allTables && (!string.IsNullOrWhiteSpace(folderName) || requestedTables.Count > 0))
            throw new ArgumentException("'allTables' cannot be combined with 'folderName' or 'tables'.");
        if (!string.IsNullOrWhiteSpace(tablePrefix) && string.IsNullOrWhiteSpace(folderName))
            throw new ArgumentException("'tablePrefix' is only valid together with 'folderName'.");
        if (!allTables && string.IsNullOrWhiteSpace(folderName) && requestedTables.Count == 0)
            throw new ArgumentException("Either 'allTables', 'folderName' or 'tables' must be provided.");
        if (!string.IsNullOrWhiteSpace(folderName) && requestedTables.Count > 0)
        {
            // folderName takes precedence per tool contract; keep behaviour explicit instead of silently mixing.
            requestedTables.Clear();
        }

        bool allowInsideProject = GetBool(args, "allowInsideProject", defaultValue: false);
        string projectFull = Path.GetFullPath(projectPath.Trim());
        string sourceDir = Directory.Exists(projectFull) ? projectFull : Path.GetDirectoryName(projectFull) ?? "";
        // Output path policy (task book §3.4): outside the project by default -> OUTPUT_INSIDE_SOURCE;
        // inside only with allowInsideProject=true and an allowed artifact glob; existing project files are
        // never overwritten -> SOURCE_FILE_OVERWRITE_FORBIDDEN; existing artifact/target needs overwrite=true -> OUTPUT_EXISTS.
        HmiOutputCheck outputCheck = HmiOutputPolicy.Check(outputPath, sourceDir, overwrite, allowInsideProject);
        if (!outputCheck.Ok)
        {
            return new
            {
                ok = false,
                code = outputCheck.Code,
                error = outputCheck.Error,
                outputPath = outputCheck.FullPath
            };
        }
        string fullOutput = outputCheck.FullPath;

        ProjectWorkspaceContext ws = HcppContainer.ResolveReadOnly(projectPath);
        // Native project init/address allocation can rewrite table files with identical content (touching mtimes).
        // When ResolveReadOnly resolved the live project directory, isolate a private temp copy so the source stays untouched.
        string? tempRoot = null;
        string originalCwd = Directory.GetCurrentDirectory();
        ProjectWorkspaceContext workWs = ws;
        if (ws.SnapshotPath == null)
            workWs = CloneWorkspaceToTemp(ws, out tempRoot);

        try
        {
        XDocument doc = HcpProjectXml.LoadHcp(workWs.HcpPath);
        bool isH530 = HcpProjectXml.IsH530Document(doc);
        if (!isH530)
            throw new NotSupportedException("export_hmi_variables supports H530 (H5U/Easy/H6U) projects with .gvt variable folders; H123U (H3U/H2U/H1U) symbol tables are not supported.");

        // Resolve target tables from folder.txt (VAR section), all project-variable tables, or explicit tables.
        var folderMap = HmiVariableExportRules.ParseFolderTxtVarFoldersFile(workWs.ProjectDir, out bool folderTxtFound);
        var tablesUsed = new List<string>();
        string resolvedFolder = folderName?.Trim() ?? "";
        if (allTables)
        {
            // Equivalent to AutoShop's native HMI export with all global variable tables selected
            // (MainVar + all .gvt table files recorded in the project), regardless of folder placement
            // or naming prefix. Order follows folder.txt VAR order (native dialog tree order), then any
            // remaining HCP-recorded tables; deduplicated case-insensitively.
            var hcpTables = GetAllH530VarTableNames(doc);
            var ordered = HmiVariableExportRules.ParseFolderTxtOrderedVarTablesFile(workWs.ProjectDir, out _);
            var orderedTables = new List<string>();
            var seenAll = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string name in ordered)
            {
                string? match = hcpTables.FirstOrDefault(t => string.Equals(t, name, StringComparison.OrdinalIgnoreCase));
                if (match != null && seenAll.Add(match)) orderedTables.Add(match);
            }
            foreach (string name in hcpTables)
                if (seenAll.Add(name)) orderedTables.Add(name);
            tablesUsed.AddRange(orderedTables);
            var missing = tablesUsed.Where(t => !File.Exists(Path.Combine(workWs.ProjectDir, t + ".gvt"))).ToList();
            if (missing.Count > 0)
                throw new InvalidOperationException(
                    $"allTables: variable table file(s) missing from project directory: [{string.Join(", ", missing)}].");
            if (tablesUsed.Count == 0)
                throw new InvalidOperationException("allTables: the project contains no global variable tables.");
        }
        else if (!string.IsNullOrWhiteSpace(folderName))
        {
            if (!folderMap.TryGetValue(resolvedFolder, out List<string>? folderTables) || folderTables.Count == 0)
            {
                string available = string.Join(", ", folderMap.Keys.OrderBy(k => k, StringComparer.Ordinal));
                throw new InvalidOperationException(
                    $"Folder '{resolvedFolder}' was not found in folder.txt VAR section (or contains no .gvt tables).{(folderTxtFound ? "" : " folder.txt was not found next to the project.")} Available folders: [{available}]");
            }
            List<string> selectedFolderTables = HmiVariableExportRules.SelectFolderTables(folderTables, tablePrefix);
            if (selectedFolderTables.Count == 0)
            {
                throw new InvalidOperationException(
                    $"Folder '{resolvedFolder}' contains no .gvt table matching tablePrefix '{tablePrefix?.Trim()}' in folder.txt VAR section (found: [{string.Join(", ", folderTables)}]).");
            }
            tablesUsed.AddRange(selectedFolderTables);
        }
        else
        {
            foreach (string t in requestedTables)
            {
                string tn = t.EndsWith(".gvt", StringComparison.OrdinalIgnoreCase) ? t[..^4] : t;
                if (!File.Exists(Path.Combine(workWs.ProjectDir, tn + ".gvt")))
                    throw new InvalidOperationException($"Variable table '{tn}' was not found in the project directory ('{Path.Combine(workWs.ProjectDir, tn + ".gvt")}').");
                tablesUsed.Add(tn);
            }
        }
        tablesUsed = tablesUsed.Distinct(StringComparer.OrdinalIgnoreCase).ToList();

        // ---- address sync: compile in the private clone only when the project content changed ----
        // A headless session keeps saved addresses only after a successful compile; without it newly added
        // variables can receive unallocated first-fit addresses. The compile is cached by a content
        // fingerprint of the clone (hcp + folder.txt + *.gvt + *.stru) in %LOCALAPPDATA%, never in the project.
        string fingerprint = ComputeHmiFingerprint(workWs.ProjectDir, Path.GetFileName(workWs.HcpPath));
        string cacheFile = HmiAddressCacheFile(projectFull);
        HmiCompileCacheEntry? cached = ReadHmiCompileCache(cacheFile);
        bool cacheFresh = cached != null && string.Equals(cached.Fingerprint, fingerprint, StringComparison.Ordinal);
        bool compileSkipped = true;
        string? skipReason = null;
        long compileMs = 0;
        if (addressSync == "never")
        {
            skipReason = "addressSync=never";
        }
        else if (addressSync == "auto" && cacheFresh)
        {
            if (!cached!.Ok)
            {
                return new
                {
                    ok = false,
                    code = "COMPILE_FAILED",
                    error = $"COMPILE_FAILED: the last headless compile of this exact project content failed ({cached.ErrorCount} error(s) at {cached.CompiledUtc:O}); export aborted because addresses cannot be trusted. {cached.Summary}",
                    projectPath = Path.GetFullPath(projectPath),
                    folderName,
                    tablesUsed,
                    compile = new { ok = false, errorCount = cached.ErrorCount, elapsedMs = cached.ElapsedMs, summary = cached.Summary, cached = true },
                    addressSync = new { mode = addressSync, executed = false, skipped = true, skipReason = "cached-compile-failure", fingerprint, compileOk = false, elapsedMs = 0L, cacheFile }
                };
            }
            skipReason = "fingerprint-unchanged";
        }
        else
        {
            compileSkipped = false;
        }

        if (!compileSkipped)
        {
            object compileRaw;
            try
            {
                compileRaw = RunNativeCompileCore(workWs);
            }
            catch (ToolErrorException ex)
            {
                // Keep the specific compile-precondition code (e.g. ST_SERIES_NOT_SUPPORTED /
                // ST_MODEL_NOT_FOUND) instead of collapsing it into a generic COMPILE_FAILED.
                return new
                {
                    ok = false,
                    code = ex.Code,
                    error = ex.Message,
                    projectPath = Path.GetFullPath(projectPath),
                    folderName,
                    tablesUsed,
                    compile = new { ok = false, code = ex.Code, errorCount = -1, elapsedMs = 0L, summary = ex.Message, cached = false },
                    addressSync = new { mode = addressSync, executed = true, skipped = false, skipReason = (string?)null, fingerprint, compileOk = false, elapsedMs = 0L, cacheFile }
                };
            }
            var cnode = JsonSerializer.SerializeToNode(compileRaw, Program.WireJson) as System.Text.Json.Nodes.JsonObject;
            bool cok = cnode?["ok"]?.GetValue<bool>() ?? false;
            int cErr = cnode?["errorCount"]?.GetValue<int>() ?? -1;
            long cMs = cnode?["elapsedMs"]?.GetValue<long>() ?? 0;
            string cSummary = cnode?["summary"]?.GetValue<string>() ?? (cok ? "Compile succeeded." : "Compile failed.");
            compileMs = cMs;
            WriteHmiCompileCache(cacheFile, new HmiCompileCacheEntry(fingerprint, cok, cErr, cSummary, DateTime.UtcNow, cMs));
            if (!cok)
            {
                var diags = new List<string>();
                if (cnode?["diagnostics"] is System.Text.Json.Nodes.JsonArray arr)
                {
                    foreach (var d in arr.Take(8))
                        diags.Add(d?.ToString() ?? "");
                }
                return new
                {
                    ok = false,
                    code = "COMPILE_FAILED",
                    error = $"COMPILE_FAILED: headless compile of the temporary project copy failed ({cErr} error(s)); export aborted because addresses cannot be trusted. {cSummary}",
                    projectPath = Path.GetFullPath(projectPath),
                    folderName,
                    tablesUsed,
                    compile = new { ok = cok, errorCount = cErr, elapsedMs = cMs, summary = cSummary, diagnostics = diags },
                    addressSync = new { mode = addressSync, executed = true, skipped = false, skipReason = (string?)null, fingerprint, compileOk = false, elapsedMs = cMs }
                };
            }
        }
        object addressSyncInfo = new
        {
            mode = addressSync,
            executed = !compileSkipped,
            skipped = compileSkipped,
            skipReason,
            fingerprint,
            compileOk = true,
            elapsedMs = compileMs,
            cacheFile
        };

        using var session = OpenProjectSession(workWs, doc, isH530: true);

        var state = new HmiExportState
        {
            ProjectDir = workWs.ProjectDir,
            AutoShopDir = AutoShopDir,
            Workspace = workWs,
            FnLoadStru = (IntPtr)_fnLoadStru,
            FnGetAddrByName = GetProcAddress(_hIm, "?GetVarAddrByName@IH530SysResMgr@@SAHAAKV?$CStringT@_WV?$StrTraitMFC_DLL@_WV?$ChTraitsCRT@_W@ATL@@@@@ATL@@@Z"),
            FnGetTypeBitLen = GetProcAddress(_hIm, "?GetDataTypeBitLen@IH530SysResMgr@@SAIV?$CStringT@_WV?$StrTraitMFC_DLL@_WV?$ChTraitsCRT@_W@ATL@@@@@ATL@@@Z")
        };
        if (state.FnGetAddrByName == IntPtr.Zero)
            state.FatalIssues.Add(("ADDR_RESOLVER_MISSING", "Native GetVarAddrByName export was not found; live session variable addresses cannot be resolved safely."));
        if (state.FnGetTypeBitLen == IntPtr.Zero)
            state.Warnings.Add("Native GetDataTypeBitLen export not found; using built-in primitive sizes only.");
        string protocolName = HmiVariableExportRules.ResolveProtocolName(doc);
        state.Warnings.Add(
            $"FIXED_DEFAULTS: the {protocolName} header GUID is generated per export; 变量组Id=\"1\", 采集周期=\"100ms\", 采集模式=\"1\", 数组计数=\"1\" and empty 连接/上限/下限/初始值 are fixed constants of this exporter, not values derived from the project.");

        var rows = new List<HmiCsvRow>();
        var tableStats = new List<object>();
        foreach (string table in tablesUsed)
        {
            int before = rows.Count;
            ExpandHmiVarTable(state, table, rows);
            tableStats.Add(new { tableName = table, rowCount = rows.Count - before });
        }

        // ---- post-expansion validation: refuse to emit rows whose addresses cannot be trusted ----
        ValidateHmiState(state);
        object FatalResult() => new
        {
            ok = false,
            code = state.FatalIssues[0].Code,
            error = $"{state.FatalIssues[0].Code}: {state.FatalIssues[0].Message}",
            projectPath = Path.GetFullPath(projectPath),
            folderName,
            tablesUsed,
            issues = state.FatalIssues.Take(20).Select(f => new { code = f.Code, message = f.Message }).ToList(),
            warnings = state.Warnings,
            addressSync = addressSyncInfo
        };
        if (state.FatalIssues.Count > 0)
            return FatalResult();

        // Build CSV text (GBK, CRLF). Any character not representable in GBK would be written as '?'
        // and silently corrupt names/comments imported by the HMI, so the export is aborted instead.
        string csvText = HmiVariableExportRules.BuildCsvText(rows, DateTime.Now, Guid.NewGuid(), protocolName);
        byte[] bytes;
        try
        {
            Encoding strictGbk = Encoding.GetEncoding(936, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
            bytes = strictGbk.GetBytes(csvText);
        }
        catch (EncoderFallbackException)
        {
            state.FatalIssues.Add(("CSV_ENCODING_LOSS",
                "One or more variable names or comments contain characters not representable in GBK (code page 936); the CSV was not written because '?' substitution would corrupt HMI-imported names or comments."));
            return FatalResult();
        }

        // Overwriting an existing target is only allowed after backing it up (artifact manifest: before/after hashes).
        var artifactStore = new TransactionStore();
        ArtifactWriteResult artWrite = ArtifactOutputs.WriteBytes(artifactStore, fullOutput, bytes, overwrite);
        if (!artWrite.Ok)
        {
            return new
            {
                ok = false,
                code = artWrite.Code,
                error = artWrite.Error,
                outputPath = fullOutput
            };
        }
        ArtifactWriteRecord art = artWrite.Record;
        string artifactLogPath = ArtifactOutputs.WriteLedger(artifactStore, "export_hmi_variables", art, allowInsideProject);
        string sha256 = art.Sha256;
        return new
        {
            ok = true,
            projectPath = Path.GetFullPath(projectPath),
            folderName = folderName,
            tablesUsed,
            tableCount = tablesUsed.Count,
            tableRowCounts = tableStats,
            rowCount = rows.Count,
            outputPath = fullOutput,
            sha256,
            byteLength = bytes.Length,
            format = "easymonitor_csv",
            encoding = "GBK",
            overwritten = art.Overwritten,
            targetBackupPath = art.BackupPath,
            sha256Before = art.Sha256Before,
            allowInsideProject,
            artifactManifest = ArtifactOutputs.BuildManifest(art, allowInsideProject),
            artifactLogPath,
            snapshotPath = ws.SnapshotPath,
            snapshotUtc = ws.SnapshotUtc,
            warning = ws.SnapshotWarning,
            addressSync = addressSyncInfo,
            warnings = state.Warnings
        };
        }
        finally
        {
            try { Directory.SetCurrentDirectory(originalCwd); } catch { }
            if (tempRoot != null)
            {
                try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true); } catch { }
            }
        }
    }

    private static ProjectWorkspaceContext CloneWorkspaceToTemp(ProjectWorkspaceContext src, out string tempRoot)
    {
        tempRoot = Path.Combine(Path.GetTempPath(), "inovance-hmi-export-" + Guid.NewGuid().ToString("N"));
        string dst = Path.Combine(tempRoot, "project");
        string srcDir = Path.GetFullPath(src.ProjectDir);
        Directory.CreateDirectory(dst);
        foreach (string file in Directory.EnumerateFiles(srcDir, "*", SearchOption.AllDirectories))
        {
            string rel = Path.GetRelativePath(srcDir, file);
            string target = Path.Combine(dst, rel);
            string? parent = Path.GetDirectoryName(target);
            if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
            File.Copy(file, target, overwrite: true);
        }
        return new ProjectWorkspaceContext
        {
            HcpPath = Path.Combine(dst, Path.GetFileName(src.HcpPath)),
            ProjectDir = dst,
            ProjectName = src.ProjectName,
            SnapshotPath = null,
            SnapshotUtc = null,
            AutoPackHcpp = false
        };
    }

    private void ExpandHmiVarTable(HmiExportState st, string tableName, List<HmiCsvRow> rows)
    {
        IntPtr pGvt = _fnLoadVarTbl(MakeByValCStringW(tableName));
        if (pGvt == IntPtr.Zero)
        {
            st.FatalIssues.Add(("TABLE_LOAD_FAILED", $"Variable table '{tableName}' could not be loaded."));
            return;
        }
        IntPtr pInfo = pGvt + 0x34;
        int cnt = ((delegate* unmanaged[Thiscall]<IntPtr, int>)GetVSlot(pInfo, 1))(pInfo);
        for (int i = 0; i < cnt; i++)
        {
            IntPtr pVi = ((delegate* unmanaged[Thiscall]<IntPtr, int, IntPtr>)GetVSlot(pInfo, 2))(pInfo, i);
            if (pVi == IntPtr.Zero)
            {
                var nullIssue = HmiVariableExportRules.ValidateTableEntry(tableName, i, pointerPresent: false, name: null);
                if (nullIssue != null && st.FatalIssues.Count < 20) st.FatalIssues.Add(nullIssue.Value);
                continue;
            }
            string name = RawVarInfoStr(pVi, 1);
            string typeStr = RawVarInfoStr(pVi, 19);
            if (st.TestTypeOverride == null)
            {
                st.TestTypeOverride = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                string? rawTypeOverride = HmiTestHooksEnabled()
                    ? Environment.GetEnvironmentVariable("INOVANCE_MCP_HMI_TEST_TYPE_OVERRIDE")
                    : null;
                if (!string.IsNullOrWhiteSpace(rawTypeOverride))
                {
                    try
                    {
                        using JsonDocument td = JsonDocument.Parse(rawTypeOverride);
                        if (td.RootElement.ValueKind == JsonValueKind.Object)
                        {
                            foreach (JsonProperty prop in td.RootElement.EnumerateObject())
                            {
                                string? nt = prop.Value.GetString();
                                if (!string.IsNullOrWhiteSpace(nt)) st.TestTypeOverride[prop.Name] = nt.Trim();
                            }
                        }
                    }
                    catch { /* test-only override: malformed value is ignored */ }
                }
            }
            if (st.TestTypeOverride.TryGetValue(name, out string? forcedType)) typeStr = forcedType;
            string comment = RawVarInfoStr(pVi, 3);
            string initVal = RawVarInfoStr(pVi, 5);
            var nameIssue = HmiVariableExportRules.ValidateTableEntry(tableName, i, pointerPresent: true, name);
            if (nameIssue != null)
            {
                if (st.FatalIssues.Count < 20) st.FatalIssues.Add(nameIssue.Value);
                continue;
            }
            ExpandHmiVariable(st, tableName, name, typeStr, comment, initVal, rows);
        }
    }

    private void ExpandHmiVariable(HmiExportState st, string table, string name, string typeStr, string varComment, string initVal, List<HmiCsvRow> rows)
    {
        HmiTypeSpec spec = HmiVariableExportRules.ParseTypeSpec(typeStr);
        if (!spec.Valid)
        {
            st.FatalIssues.Add(("UNSUPPORTED_TYPE", $"Unsupported or unparseable type '{typeStr}' on {table}.{name}."));
            return;
        }
        if (IsEnumType(st, spec.BaseType))
        {
            // Native "导出为HMI变量" silently omits enum variables (no CSV row). Mirror that behavior
            // while recording a warning so the omission is visible in the tool result.
            WarnOnce(st, "ENUM_SKIPPED:" + spec.BaseType, $"ENUM_SKIPPED: enum variable(s) of type '{spec.BaseType}' were omitted from CSV, matching native export behavior (first: {table}.{name}).");
            return;
        }

        uint baseAddr = GetVariableBitAddress(st, name);
        if (baseAddr == uint.MaxValue)
        {
            st.FatalIssues.Add(("ADDR_MISSING", $"Bit address for {table}.{name} could not be resolved."));
            return;
        }
        if (!HmiVariableExportRules.IsBitAddressInRange(baseAddr))
        {
            st.FatalIssues.Add(("ADDR_OUT_OF_RANGE",
                $"Bit address 0x{baseAddr:X} for {table}.{name} exceeds the 7-hex-digit EasyMonitor limit 0x{HmiVariableExportRules.MaxBitAddress:X}."));
            return;
        }

        if (HmiVariableExportRules.IsEasyMonitorPrimitive(spec.BaseType))
        {
            int elemBits = GetScalarBitLen(st, spec.BaseType);
            var mapped = HmiVariableExportRules.MapPrimitiveToEasyMonitor(spec.BaseType, elemBits);
            if (mapped == null)
            {
                st.FatalIssues.Add(("UNSUPPORTED_TYPE", $"Unsupported primitive type '{typeStr}' on {table}.{name}."));
                return;
            }
            if (!spec.IsArray)
            {
                ulong ownerEnd = (ulong)baseAddr + (ulong)elemBits;
                if (!TryCheckLeafAddress(st, table, name, baseAddr, ownerEnd, out uint addr)) return;
                rows.Add(HmiVariableExportRules.MakeRow(name, mapped.Value.EasyType, mapped.Value.Length, addr, spec.BaseType, varComment));
                RecordAllocRange(st, table, name, baseAddr, elemBits);
                RecordLeafRange(st, table, name, addr, elemBits);
                return;
            }
            List<string> elemComments = HmiVariableExportRules.ParseArrayInitComments(initVal);
            int total = spec.ArrayLen;
            RecordAllocRange(st, table, name, baseAddr, (long)elemBits * total);
            ulong ownerEndArray = (ulong)baseAddr + (ulong)elemBits * (ulong)total;
            for (int i = 0; i < total; i++)
            {
                string nm = name + HmiVariableExportRules.FormatArrayIndex(i, spec.Dimensions);
                ulong rawAddr = (ulong)baseAddr + (ulong)i * (ulong)elemBits;
                if (!TryCheckLeafAddress(st, table, nm, rawAddr, ownerEndArray, out uint elemAddr)) continue;
                string c = i < elemComments.Count ? elemComments[i] : "";
                rows.Add(HmiVariableExportRules.MakeRow(nm, mapped.Value.EasyType, mapped.Value.Length, elemAddr, spec.BaseType, c));
                RecordLeafRange(st, table, nm, elemAddr, elemBits);
            }
            return;
        }

        // Struct (or array of struct)
        HmiStructDef? def = GetStructDef(st, spec.BaseType);
        if (def == null || def.Members.Count == 0)
        {
            st.FatalIssues.Add(("UNKNOWN_STRUCT", $"Struct type '{spec.BaseType}' on {table}.{name} could not be resolved."));
            return;
        }
        int structBits = GetScalarBitLen(st, spec.BaseType);
        if (structBits <= 0)
        {
            st.FatalIssues.Add(("UNKNOWN_STRUCT_SIZE", $"Struct type '{spec.BaseType}' on {table}.{name} has no resolvable size."));
            return;
        }
        int elements = spec.IsArray ? spec.ArrayLen : 1;
        RecordAllocRange(st, table, name, baseAddr, (long)structBits * elements);
        for (int i = 0; i < elements; i++)
        {
            string prefix = spec.IsArray ? name + HmiVariableExportRules.FormatArrayIndex(i, spec.Dimensions) : name;
            ulong rawElemAddr = (ulong)baseAddr + (ulong)i * (ulong)structBits;
            if (rawElemAddr > HmiVariableExportRules.MaxBitAddress)
            {
                st.FatalIssues.Add(("ADDR_OUT_OF_RANGE",
                    $"Bit address 0x{rawElemAddr:X} for {table}.{prefix} exceeds the 7-hex-digit EasyMonitor limit 0x{HmiVariableExportRules.MaxBitAddress:X}."));
                break;
            }
            ulong elemEnd = rawElemAddr + (ulong)structBits;
            FlattenStruct(st, table, def, (uint)rawElemAddr, elemEnd, prefix, 0, rows);
        }
    }

    private static bool TryCheckLeafAddress(HmiExportState st, string table, string name, ulong rawAddr, ulong ownerEndExclusive, out uint addr)
    {
        if (!HmiVariableExportRules.TryValidateLeafAddress(table, name, rawAddr, ownerEndExclusive, out addr, out string code, out string message))
        {
            st.FatalIssues.Add((code, message));
            return false;
        }
        return true;
    }

    private void FlattenStruct(HmiExportState st, string table, HmiStructDef def, uint baseAddr, ulong ownerEndExclusive, string prefix, int depth, List<HmiCsvRow> rows, bool insideUnion = false)
    {
        if (depth > 16)
        {
            st.FatalIssues.Add(("STRUCT_DEPTH", $"Struct nesting too deep at '{prefix}' ({def.Name})."));
            return;
        }
        bool suppressLeafRanges = insideUnion || def.IsUnion;
        int offset = 0;
        foreach (HmiStructMember m in def.Members)
        {
            HmiTypeSpec ms = HmiVariableExportRules.ParseTypeSpec(m.Type);
            if (!ms.Valid)
            {
                // Size of a skipped member is unknown, so every following member offset would be wrong.
                st.FatalIssues.Add(("STRUCT_LAYOUT_UNKNOWN", $"Struct {def.Name} member '{m.Name}' has unsupported type '{m.Type}'; member offsets after it in '{prefix}' cannot be computed."));
                return;
            }
            bool scalarBool = !ms.IsArray && ms.BaseType.Equals("BOOL", StringComparison.OrdinalIgnoreCase);
            int memberOffset;
            if (m.ExplicitOffsetBits.HasValue)
            {
                // System unions / explicit-offset definitions: members may intentionally overlap.
                memberOffset = m.ExplicitOffsetBits.Value;
            }
            else
            {
                if (!scalarBool) offset = AlignUp(offset, 16);
                memberOffset = offset;
            }

            int memberBits = GetTypeBitLen(st, m.Type, ms);
            if (memberBits <= 0)
            {
                st.FatalIssues.Add(("STRUCT_LAYOUT_UNKNOWN", $"Struct {def.Name} member '{m.Name}' type '{m.Type}' has no resolvable size; member offsets after it in '{prefix}' cannot be computed."));
                return;
            }

            if (IsEnumType(st, ms.BaseType))
            {
                // Native export omits enum members but still lays out following members using
                // the enum's full bit width (32 bits in AutoShop 4.12).
                WarnOnce(st, "ENUM_SKIPPED:" + ms.BaseType, $"ENUM_SKIPPED: enum variable(s) of type '{ms.BaseType}' were omitted from CSV, matching native export behavior (first: {prefix}.{m.Name}).");
                offset = m.ExplicitOffsetBits.HasValue ? Math.Max(offset, memberOffset + memberBits) : memberOffset + memberBits;
                continue;
            }

            if (HmiVariableExportRules.IsEasyMonitorPrimitive(ms.BaseType))
            {
                int elemBits = GetScalarBitLen(st, ms.BaseType);
                var mapped = HmiVariableExportRules.MapPrimitiveToEasyMonitor(ms.BaseType, elemBits);
                if (mapped == null)
                {
                    st.FatalIssues.Add(("MEMBER_TYPE", $"Unsupported member type '{m.Type}' ({def.Name}.{m.Name}) at '{prefix}'."));
                    offset = m.ExplicitOffsetBits.HasValue ? Math.Max(offset, memberOffset + memberBits) : memberOffset + memberBits;
                    continue;
                }
                int n = ms.IsArray ? ms.ArrayLen : 1;
                for (int k = 0; k < n; k++)
                {
                    string nm = ms.IsArray ? $"{prefix}.{m.Name}{HmiVariableExportRules.FormatArrayIndex(k, ms.Dimensions)}" : $"{prefix}.{m.Name}";
                    ulong rawAddr = (ulong)baseAddr + (ulong)memberOffset + (ulong)k * (ulong)elemBits;
                    if (!TryCheckLeafAddress(st, table, nm, rawAddr, ownerEndExclusive, out uint addr))
                    {
                        if (st.FatalIssues.Count >= 20) break;
                        continue;
                    }
                    rows.Add(HmiVariableExportRules.MakeRow(nm, mapped.Value.EasyType, mapped.Value.Length, addr, ms.BaseType, HmiVariableExportRules.StructMemberComment(ms.IsArray, m.Comment)));
                    if (!suppressLeafRanges) RecordLeafRange(st, table, nm, addr, elemBits);
                }
            }
            else
            {
                HmiStructDef? sub = GetStructDef(st, ms.BaseType);
                if (sub == null || sub.Members.Count == 0)
                {
                    st.FatalIssues.Add(("UNKNOWN_STRUCT", $"Struct type '{ms.BaseType}' ({def.Name}.{m.Name}) could not be resolved at '{prefix}'."));
                    offset = m.ExplicitOffsetBits.HasValue ? Math.Max(offset, memberOffset + memberBits) : memberOffset + memberBits;
                    continue;
                }
                int n = ms.IsArray ? ms.ArrayLen : 1;
                int subElemBits = GetScalarBitLen(st, ms.BaseType);
                if (subElemBits <= 0)
                {
                    st.FatalIssues.Add(("UNKNOWN_STRUCT_SIZE", $"Struct type '{ms.BaseType}' ({def.Name}.{m.Name}) has no resolvable size at '{prefix}'."));
                    offset = m.ExplicitOffsetBits.HasValue ? Math.Max(offset, memberOffset + memberBits) : memberOffset + memberBits;
                    continue;
                }
                for (int k = 0; k < n; k++)
                {
                    string nm = ms.IsArray ? $"{prefix}.{m.Name}{HmiVariableExportRules.FormatArrayIndex(k, ms.Dimensions)}" : $"{prefix}.{m.Name}";
                    ulong rawSubAddr = (ulong)baseAddr + (ulong)memberOffset + (ulong)k * (ulong)subElemBits;
                    if (rawSubAddr >= ownerEndExclusive)
                    {
                        st.FatalIssues.Add(("ADDR_LAYOUT_OUT_OF_RANGE",
                            $"Computed nested struct address 0x{rawSubAddr:X} for {table}.{nm} lies outside its declared variable bit range end 0x{ownerEndExclusive:X}."));
                        break;
                    }
                    ulong subEnd = Math.Min(ownerEndExclusive, rawSubAddr + (ulong)subElemBits);
                    FlattenStruct(st, table, sub, (uint)rawSubAddr, subEnd, nm, depth + 1, rows, suppressLeafRanges);
                }
            }
            offset = m.ExplicitOffsetBits.HasValue ? Math.Max(offset, memberOffset + memberBits) : memberOffset + memberBits;
        }
        if (def.IsUnion && !insideUnion)
        {
            int unionBits = GetScalarBitLen(st, def.Name);
            if (unionBits <= 0) unionBits = offset;
            if (unionBits > 0) RecordLeafRange(st, table, prefix, baseAddr, unionBits);
        }
    }

    private static int AlignUp(int value, int align) => (value + align - 1) / align * align;

    private static void EnsureAddrMapLoaded(HmiExportState st)
    {
        if (st.AddrMapFallback != null) return;
        st.AddrMapFallback = new Dictionary<string, uint>(StringComparer.OrdinalIgnoreCase);
        try
        {
            string mapPath = Path.Combine(st.ProjectDir, "VarNameAndAddr.csv");
            if (File.Exists(mapPath))
            {
                st.CsvLoaded = true;
                string text = File.ReadAllText(mapPath, Encoding.Unicode);
                foreach (string line in text.Replace("\r\n", "\n").Split('\n'))
                {
                    if (line.Length == 0) continue;
                    string[] p = line.Split('\t');
                    if (p.Length >= 2 && p[1].StartsWith("0X", StringComparison.OrdinalIgnoreCase) &&
                        uint.TryParse(p[1].AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint a))
                    {
                        st.AddrMapFallback[p[0]] = a;
                        st.CsvVarNames.Add(p[0]);
                    }
                }
            }
        }
        catch { /* best-effort fallback */ }
    }

    private uint GetVariableBitAddress(HmiExportState st, string name)
    {
        EnsureAddrMapLoaded(st);
        st.LastAddrSource = "none";
        // Native session lookup is the single source of truth: the live AutoShop IDE allocates addresses
        // in memory on project load, and its native "导出为HMI变量" uses that live map; VarNameAndAddr.csv
        // can be stale (e.g. H_复位/H_手动/H_功能集成 address drift after project open).
        if (st.FnGetAddrByName == IntPtr.Zero) return uint.MaxValue;
        uint addr = 0;
        int rc = ((delegate* unmanaged[Cdecl]<uint*, IntPtr, int>)st.FnGetAddrByName)(&addr, MakeByValCStringW(name));
        if (rc != 0)
        {
            st.LastAddrSource = "native";
            // A variable without an entry in the GUI address map was allocated inside this headless session
            // (first-fit over unregistered system-variable holes), so its address is not trustworthy.
            if (st.CsvLoaded && !st.CsvVarNames.Contains(name)) st.NativeOnlyVars.Add(name);
            if (st.TestAddrOverride == null)
            {
                st.TestAddrOverride = new Dictionary<string, uint>(StringComparer.OrdinalIgnoreCase);
                string? rawOverride = HmiTestHooksEnabled()
                    ? Environment.GetEnvironmentVariable("INOVANCE_MCP_HMI_TEST_ADDR_OVERRIDE")
                    : null;
                if (!string.IsNullOrWhiteSpace(rawOverride))
                {
                    try
                    {
                        using JsonDocument od = JsonDocument.Parse(rawOverride);
                        if (od.RootElement.ValueKind == JsonValueKind.Object)
                        {
                            foreach (JsonProperty prop in od.RootElement.EnumerateObject())
                            {
                                string ov = prop.Value.ValueKind == JsonValueKind.String ? prop.Value.GetString() ?? "" : prop.Value.ToString();
                                ov = ov.Trim();
                                if (ov.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) ov = ov[2..];
                                if (uint.TryParse(ov, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint fakeAddr))
                                    st.TestAddrOverride[prop.Name] = fakeAddr;
                            }
                        }
                    }
                    catch { /* test-only override: malformed value is ignored */ }
                }
            }
            if (st.TestAddrOverride.TryGetValue(name, out uint forcedAddr))
            {
                st.LastAddrSource = "test-override";
                return forcedAddr;
            }
            return addr;
        }
        return uint.MaxValue;
    }

    private int GetScalarBitLen(HmiExportState st, string baseType)
    {
        if (st.BitLenCache.TryGetValue(baseType, out int cached)) return cached;
        int len = 0;
        HmiStructDef? sdef = TryGetStructDefNoRecurse(st, baseType);
        if (sdef != null && sdef.FromXmlFallback && sdef.BitLen > 0)
        {
            len = sdef.BitLen;
        }
        else if (st.FnGetTypeBitLen != IntPtr.Zero)
        {
            len = (int)((delegate* unmanaged[Cdecl]<IntPtr, uint>)st.FnGetTypeBitLen)(MakeByValCStringW(baseType));
        }
        if (len <= 0)
        {
            string u = baseType.ToUpperInvariant();
            len = u switch
            {
                "BOOL" or "BIT" => 1,
                "BYTE" => 8,
                "INT" or "UINT" or "WORD" => 16,
                "DINT" or "UDINT" or "DWORD" or "REAL" => 32,
                "LREAL" => 64,
                _ => 0
            };
            Match sm = Regex.Match(u, @"^W?STRING<(\d+)>$");
            if (len == 0 && sm.Success)
                len = int.Parse(sm.Groups[1].Value, CultureInfo.InvariantCulture) * (u.StartsWith("W", StringComparison.Ordinal) ? 16 : 8);
            if (len == 0 && IsEnumType(st, baseType))
                len = 32;
        }
        if (st.TestBitLenOverride == null)
        {
            st.TestBitLenOverride = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            string? rawLenOverride = HmiTestHooksEnabled()
                ? Environment.GetEnvironmentVariable("INOVANCE_MCP_HMI_TEST_BITLEN_OVERRIDE")
                : null;
            if (!string.IsNullOrWhiteSpace(rawLenOverride))
            {
                try
                {
                    using JsonDocument ld = JsonDocument.Parse(rawLenOverride);
                    if (ld.RootElement.ValueKind == JsonValueKind.Object)
                    {
                        foreach (JsonProperty prop in ld.RootElement.EnumerateObject())
                        {
                            string sv = prop.Value.ValueKind == JsonValueKind.String ? prop.Value.GetString() ?? "" : prop.Value.ToString();
                            if (int.TryParse(sv, NumberStyles.Integer, CultureInfo.InvariantCulture, out int forcedLen) && forcedLen > 0)
                                st.TestBitLenOverride[prop.Name] = forcedLen;
                        }
                    }
                }
                catch { /* test-only override: malformed value is ignored */ }
            }
        }
        if (st.TestBitLenOverride.TryGetValue(baseType, out int forcedBitLen)) len = forcedBitLen;
        st.BitLenCache[baseType] = len;
        return len;
    }

    private int GetTypeBitLen(HmiExportState st, string typeStr, HmiTypeSpec spec)
    {
        if (st.BitLenCache.TryGetValue(typeStr, out int cached)) return cached;
        int elemBits = GetScalarBitLen(st, spec.BaseType);
        if (elemBits <= 0) return 0;
        int len = !spec.IsArray ? elemBits : AlignUp(elemBits * spec.ArrayLen, 16);
        st.BitLenCache[typeStr] = len;
        return len;
    }

    private HmiStructDef? TryGetStructDefNoRecurse(HmiExportState st, string typeName)
    {
        if (st.StructCache.TryGetValue(typeName, out HmiStructDef? cached)) return cached;
        // Native struct lookup (project .stru + system structs registered by InitSysRes)
        if (st.FnLoadStru != IntPtr.Zero)
        {
            IntPtr pStru = ((delegate* unmanaged[Cdecl]<IntPtr, IntPtr>)st.FnLoadStru)(MakeByValCStringW(typeName));
            if (pStru != IntPtr.Zero)
            {
                IntPtr pInfo = pStru + 0x34;
                int mc = ((delegate* unmanaged[Thiscall]<IntPtr, int>)GetVSlot(pInfo, 1))(pInfo);
                if (mc > 0)
                {
                    var def = new HmiStructDef { Name = typeName, FromXmlFallback = false };
                    for (int i = 0; i < mc; i++)
                    {
                        IntPtr pMi = ((delegate* unmanaged[Thiscall]<IntPtr, int, IntPtr>)GetVSlot(pInfo, 2))(pInfo, i);
                        if (pMi == IntPtr.Zero) continue;
                        def.Members.Add(new HmiStructMember(RawVarInfoStr(pMi, 1), RawVarInfoStr(pMi, 19), RawVarInfoStr(pMi, 3)));
                    }
                    st.StructCache[typeName] = def;
                    return def;
                }
            }
        }
        // Fallback: AutoShop SysDataTypeDef.xml (system structs such as _sMC_CAM_NODE)
        XElement? el = FindSysDataTypeElement(st, typeName);
        if (el != null)
        {
            var def = new HmiStructDef { Name = typeName, FromXmlFallback = true };
            if (int.TryParse(el.Element("TypeBit")?.Value.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int tb))
                def.BitLen = tb;
            foreach (XElement mem in el.Element("Struct")?.Elements("Member") ?? Enumerable.Empty<XElement>())
            {
                string mn = mem.Element("Name")?.Value.Trim() ?? "";
                string mt = ResolveXmlMemberType(mem);
                if (mn.Length == 0) continue;
                int? explicitOffset = null;
                string offText = mem.Element("Offset")?.Value.Trim() ?? "";
                if (offText.Length > 0 && int.TryParse(offText, NumberStyles.Integer, CultureInfo.InvariantCulture, out int offVal))
                    explicitOffset = offVal;
                string mc = "";
                XElement? nameEl = mem.Element("Name");
                if (nameEl != null)
                {
                    for (XNode? prev = nameEl.PreviousNode; prev != null; prev = prev.PreviousNode)
                    {
                        if (prev is XComment cm) { mc = cm.Value.Trim(); break; }
                        if (prev is XText tx && !string.IsNullOrWhiteSpace(tx.Value)) break;
                    }
                }
                if (mc.Length == 0)
                {
                    XComment? beforeMember = mem.PreviousNode as XComment;
                    if (beforeMember == null)
                    {
                        for (XNode? prev = mem.PreviousNode; prev != null; prev = prev.PreviousNode)
                        {
                            if (prev is XComment cm2) { mc = cm2.Value.Trim(); break; }
                            if (prev is XText tx2 && !string.IsNullOrWhiteSpace(tx2.Value)) break;
                        }
                    }
                    else mc = beforeMember.Value.Trim();
                }
                def.Members.Add(new HmiStructMember(mn, mt, mc, explicitOffset));
            }
            // Union definitions (e.g. AutoShop _uBOOL8/16/32_UNION_DUT) declare several members at
            // overlapping bit offsets; their leaf rows legitimately share addresses.
            def.IsUnion = def.Members.Where(x => x.ExplicitOffsetBits.HasValue)
                .GroupBy(x => x.ExplicitOffsetBits!.Value)
                .Any(g => g.Count() > 1);
            st.StructCache[typeName] = def;
            return def;
        }
        st.StructCache[typeName] = null;
        return null;
    }

    private static bool IsEnumType(HmiExportState st, string typeName)
    {
        if (st.EnumTypeCache.TryGetValue(typeName, out bool cached)) return cached;
        if (st.EnumTypeNames == null)
        {
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                foreach (string f in Directory.EnumerateFiles(st.ProjectDir, "*.enum", SearchOption.AllDirectories))
                    names.Add(Path.GetFileNameWithoutExtension(f));
            }
            catch { /* best-effort project enum discovery */ }
            try
            {
                XDocument projDoc = HcpProjectXml.LoadHcp(st.Workspace.HcpPath);
                foreach (HcpFileRecord rec in HcpProjectXml.GetFileRecords(projDoc))
                {
                    if (rec.FileType != 89 || !rec.FileName.EndsWith(".enum", StringComparison.OrdinalIgnoreCase)) continue;
                    if (!string.IsNullOrWhiteSpace(rec.Caption)) names.Add(rec.Caption.Trim());
                    names.Add(Path.GetFileNameWithoutExtension(rec.FileName));
                }
            }
            catch { /* fall back to .enum files discovered above */ }
            st.EnumTypeNames = names;
        }
        bool isEnum = st.EnumTypeNames.Contains(typeName);
        st.EnumTypeCache[typeName] = isEnum;
        return isEnum;
    }

    private HmiStructDef? GetStructDef(HmiExportState st, string typeName) => TryGetStructDefNoRecurse(st, typeName);

    private static string ResolveXmlMemberType(XElement mem)
    {
        string mt = mem.Element("DataType")?.Value.Trim() ?? "";
        if (mt.Equals("ARRAY", StringComparison.OrdinalIgnoreCase))
        {
            XElement? arr = mem.Element("Array");
            if (arr != null)
            {
                string elem = arr.Element("DataType")?.Value.Trim() ?? "";
                string len = arr.Element("Length")?.Value.Trim() ?? "";
                if (elem.Length > 0 && len.Length > 0) return $"{elem}[{len}]";
            }
        }
        return mt;
    }

    private static XElement? FindSysDataTypeElement(HmiExportState st, string typeName)
    {
        if (!st.SysDataTypeLoaded)
        {
            st.SysDataTypeLoaded = true;
            try
            {
                string path = Path.Combine(st.AutoShopDir, "xml", "SysDataTypeDef.xml");
                if (File.Exists(path))
                {
                    XDocument xdoc = XDocument.Load(path, LoadOptions.PreserveWhitespace);
                    st.SysDataTypeMap = new Dictionary<string, XElement>(StringComparer.OrdinalIgnoreCase);
                    if (xdoc.Root != null)
                    {
                        // SysDataTypeDef.xml: <DataTypeDef><StdDataType>..</StdDataType><SysDataType><_sXXX>..</_sXXX></SysDataType></DataTypeDef>
                        foreach (XElement e in xdoc.Root.Descendants())
                        {
                            if (e.Element("TypeCode") == null && e.Element("Struct") == null && e.Element("TypeBit") == null)
                                continue;
                            string key = e.Name.LocalName;
                            if (key is "Member" or "Struct") continue;
                            st.SysDataTypeMap[key] = e;
                        }
                    }
                }
            }
            catch { st.SysDataTypeMap = null; }
        }
        if (st.SysDataTypeMap == null) return null;
        return st.SysDataTypeMap.TryGetValue(typeName, out XElement? el) ? el : null;
    }

    private static void WarnOnce(HmiExportState st, string key, string message)
    {
        if (st.WarnedOnce.Add(key)) st.Warnings.Add(message);
    }

    // ---- address-sync helpers (fingerprint + compile cache + validation) ----

    private sealed record HmiCompileCacheEntry(string Fingerprint, bool Ok, int ErrorCount, string Summary, DateTime CompiledUtc, long ElapsedMs);

    private static bool TryAddAllocRange(HmiExportState st, List<(string Table, string Name, uint Addr, int Bits)> target, string table, string name, uint baseAddr, long bits)
    {
        if (bits <= 0 || bits > int.MaxValue)
        {
            st.FatalIssues.Add(("ADDR_RANGE_INVALID", $"Invalid bit range length {bits} for {table}.{name}."));
            return false;
        }
        ulong end = (ulong)baseAddr + (ulong)bits;
        if (!HmiVariableExportRules.IsBitAddressInRange(baseAddr) || end > (ulong)HmiVariableExportRules.MaxBitAddress + 1UL)
        {
            st.FatalIssues.Add(("ADDR_OUT_OF_RANGE",
                $"Bit range [0x{baseAddr:X}..0x{end:X}) for {table}.{name} exceeds the 7-hex-digit EasyMonitor limit 0x{HmiVariableExportRules.MaxBitAddress:X}."));
            return false;
        }
        target.Add((table, name, baseAddr, (int)bits));
        return true;
    }

    private static void RecordAllocRange(HmiExportState st, string table, string name, uint baseAddr, long bits) =>
        TryAddAllocRange(st, st.AllocRanges, table, name, baseAddr, bits);

    private static void RecordLeafRange(HmiExportState st, string table, string name, uint baseAddr, long bits) =>
        TryAddAllocRange(st, st.LeafAllocRanges, table, name, baseAddr, bits);

    private static void ValidateHmiState(HmiExportState st)
    {
        // Load the address map even when the selected tables contain zero variables, so an existing
        // VarNameAndAddr.csv is not misreported as ADDR_MAP_MISSING on an empty table.
        EnsureAddrMapLoaded(st);
        // 1) Variables allocated only inside the headless session (absent from the GUI address map).
        if (st.NativeOnlyVars.Count > 0)
        {
            var names = st.NativeOnlyVars.OrderBy(n => n, StringComparer.Ordinal).Take(10).ToList();
            st.FatalIssues.Add(("ADDR_UNALLOCATED",
                $"{st.NativeOnlyVars.Count} variable(s) are missing from VarNameAndAddr.csv and were allocated inside the headless session (first-fit, can collide with system variables): {string.Join(", ", names)}. Open and compile/save the project in AutoShop so the address map contains them."));
        }
        else if (!st.CsvLoaded)
        {
            st.FatalIssues.Add(("ADDR_MAP_MISSING", "VarNameAndAddr.csv was not found in the project; addresses cannot be cross-checked against the saved address map."));
        }

        // 2) Overlapping bit ranges among top-level exported variables.
        var topOverlap = HmiVariableExportRules.FindFirstBitRangeOverlap(
            st.AllocRanges.Select(r => new HmiVariableExportRules.HmiBitRange($"{r.Table}.{r.Name}", r.Addr, r.Bits)));
        if (topOverlap != null) st.FatalIssues.Add(("ADDR_CONFLICT", topOverlap));

        // 3) Overlapping bit ranges among every emitted leaf row (struct members, nested structs and arrays).
        var leafOverlap = HmiVariableExportRules.FindFirstBitRangeOverlap(
            st.LeafAllocRanges.Select(r => new HmiVariableExportRules.HmiBitRange($"{r.Table}.{r.Name}", r.Addr, r.Bits)));
        if (leafOverlap != null) st.FatalIssues.Add(("ADDR_CONFLICT", leafOverlap));
    }

    // SHA256 over the clone's exported material: project .hcp/.hcpp, folder.txt, every *.gvt and every *.stru.
    // Content-based (not mtime) so copies/restores do not defeat the cache.
    private static string ComputeHmiFingerprint(string projectDir, string hcpFileName)
    {
        var files = new List<string>();
        if (!string.IsNullOrEmpty(hcpFileName))
        {
            string hcp = Path.Combine(projectDir, hcpFileName);
            if (File.Exists(hcp)) files.Add(hcp);
        }
        string folderTxt = Path.Combine(projectDir, "folder.txt");
        if (File.Exists(folderTxt)) files.Add(folderTxt);
        files.AddRange(Directory.EnumerateFiles(projectDir, "*.gvt", SearchOption.TopDirectoryOnly));
        files.AddRange(Directory.EnumerateFiles(projectDir, "*.stru", SearchOption.AllDirectories));
        files.AddRange(Directory.EnumerateFiles(projectDir, "*.enum", SearchOption.AllDirectories));
        var rels = files
            .Select(f => (Full: f, Rel: Path.GetRelativePath(projectDir, f).Replace('\\', '/')))
            .OrderBy(x => x.Rel, StringComparer.Ordinal)
            .ToList();
        using var ih = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<byte> lenBuf = stackalloc byte[8];
        foreach (var (full, rel) in rels)
        {
            ih.AppendData(Encoding.UTF8.GetBytes(rel));
            ih.AppendData(new byte[] { 0 });
            byte[] content = File.ReadAllBytes(full);
            BinaryPrimitives.WriteInt64LittleEndian(lenBuf, content.Length);
            ih.AppendData(lenBuf);
            ih.AppendData(content);
        }
        return Convert.ToHexString(ih.GetHashAndReset()).ToLowerInvariant();
    }

    private static string HmiAddressCacheFile(string projectDir)
    {
        string root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        byte[] keyBytes = SHA1.HashData(Encoding.UTF8.GetBytes(projectDir.TrimEnd('\\', '/').ToLowerInvariant()));
        string key = Convert.ToHexString(keyBytes).ToLowerInvariant();
        return Path.Combine(root, "InovanceAutoshopMcp", "hmi-addr-cache", key + ".json");
    }

    private static HmiCompileCacheEntry? ReadHmiCompileCache(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            using JsonDocument d = JsonDocument.Parse(File.ReadAllText(path, Encoding.UTF8));
            JsonElement r = d.RootElement;
            string? fp = r.TryGetProperty("fingerprint", out JsonElement p1) ? p1.GetString() : null;
            if (string.IsNullOrEmpty(fp)) return null;
            bool ok = r.TryGetProperty("ok", out JsonElement p2) && p2.ValueKind == JsonValueKind.True;
            int ec = r.TryGetProperty("errorCount", out JsonElement p3) && p3.TryGetInt32(out int e) ? e : 0;
            string sum = r.TryGetProperty("summary", out JsonElement p4) ? p4.GetString() ?? "" : "";
            DateTime utc = r.TryGetProperty("compiledUtc", out JsonElement p5) && p5.TryGetDateTime(out DateTime dt) ? dt : DateTime.MinValue;
            long ms = r.TryGetProperty("elapsedMs", out JsonElement p6) && p6.TryGetInt64(out long m) ? m : 0;
            return new HmiCompileCacheEntry(fp!, ok, ec, sum, utc, ms);
        }
        catch { return null; }
    }

    private static void WriteHmiCompileCache(string path, HmiCompileCacheEntry e)
    {
        try
        {
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            string json = JsonSerializer.Serialize(new
            {
                fingerprint = e.Fingerprint,
                ok = e.Ok,
                errorCount = e.ErrorCount,
                summary = e.Summary,
                compiledUtc = e.CompiledUtc.ToString("O", CultureInfo.InvariantCulture),
                elapsedMs = e.ElapsedMs
            }, Program.WireJson);
            string tmp = path + ".tmp-" + Guid.NewGuid().ToString("N");
            File.WriteAllText(tmp, json, Encoding.UTF8);
            File.Move(tmp, path, overwrite: true);
        }
        catch { /* cache is best-effort; never fails the export */ }
    }

    private static string RawVarInfoStr(IntPtr pVi, int slot)
    {
        IntPtr cs = IntPtr.Zero;
        ((delegate* unmanaged[Thiscall]<IntPtr, IntPtr*, IntPtr*>)GetVSlot(pVi, slot))(pVi, &cs);
        string val = ReadCStringW((IntPtr)(&cs));
        CStringDtorW((IntPtr)(&cs));
        return val;
    }
}
