using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using static InovanceAutoshop.Worker.NativeInterop;

namespace InovanceAutoshop.Worker;

// ============================================================================
// P0-A: read-only diff / verify / review tools.
//
// Read-only guarantees:
//  - The source project directory is NEVER opened with the native engine.
//    Every tool resolves a read-only workspace (HcppContainer.ResolveReadOnly)
//    and then clones it into its own temp directory; the native session only
//    ever runs on that private copy.
//  - Temp directories are always removed in finally blocks.
//  - Reports are written outside the source/baseline project directories and
//    are protected by overwrite=false (OUTPUT_EXISTS).
// ============================================================================

public sealed unsafe partial class AutoshopEngine
{
    private static readonly JsonSerializerOptions ReportJsonOptions = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        // JsonNode.ToJsonString(options) requires a resolver when custom options are supplied (.NET 8+).
        TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver()
    };

    // ------------------------------------------------------------------
    // Shared helpers
    // ------------------------------------------------------------------

    private static List<string> ReadStringListArg(JsonElement args, string prop)
    {
        var list = new List<string>();
        if (args.ValueKind != JsonValueKind.Object || !args.TryGetProperty(prop, out JsonElement el)) return list;
        if (el.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement item in el.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString()))
                    list.Add(item.GetString()!.Trim());
            }
        }
        else if (el.ValueKind == JsonValueKind.String)
        {
            foreach (string part in (el.GetString() ?? "").Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries))
                if (!string.IsNullOrWhiteSpace(part)) list.Add(part.Trim());
        }
        return list;
    }

    private static string CloneProjectToTempDir(ProjectWorkspaceContext src, string tempRoot)
    {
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
        return dst;
    }

    private static void TryDeleteDirectory(string? dir)
    {
        if (string.IsNullOrEmpty(dir)) return;
        try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); } catch { }
    }

    // Artifact-output report writer: existing report requires overwrite=true; overwriting backs the old
    // report up first and records before/after hashes in the artifact manifest + ledger.
    private static bool TryWriteReportFile(string tool, string fullPath, string format, string title, JsonObject result, bool overwrite, out ArtifactWriteRecord? record, out ArtifactWriteResult? failure)
    {
        string text = format == "html"
            ? ProjectReportHtml.Render(title, result)
            : result.ToJsonString(ReportJsonOptions);
        byte[] bytes = new UTF8Encoding(false).GetBytes(text);
        ArtifactWriteResult w = ArtifactOutputs.WriteBytes(new TransactionStore(), fullPath, bytes, overwrite);
        if (!w.Ok)
        {
            record = null;
            failure = w;
            return false;
        }
        record = w.Record;
        failure = null;
        return true;
    }

    private static void AttachArtifactManifest(JsonObject result, string tool, ArtifactWriteRecord rec, bool allowInsideProject)
    {
        result["artifactManifest"] = ArtifactOutputs.BuildManifest(rec, allowInsideProject);
        result["artifactLogPath"] = ArtifactOutputs.WriteLedger(new TransactionStore(), tool, rec, allowInsideProject);
    }

    // Opens the native engine on a private temp copy of a validated project path
    // and extracts the full semantic model. Never touches the source directory.
    private ProjectModel LoadProjectModelIsolated(string validatedPath, string projectKind, List<string> warnings)
    {
        ProjectWorkspaceContext ws0 = HcppContainer.ResolveReadOnly(validatedPath);
        if (ws0.SnapshotPath != null)
            warnings.Add($"Live project is locked; read-only archive snapshot '{Path.GetFileName(ws0.SnapshotPath)}' was used for reading (it may be stale and excludes unsaved edits).");
        string tempRoot = Path.Combine(Path.GetTempPath(), "inovance-p0a-" + Guid.NewGuid().ToString("N"));
        try
        {
            string dst = CloneProjectToTempDir(ws0, tempRoot);
            var ws = new ProjectWorkspaceContext
            {
                HcpPath = Path.Combine(dst, Path.GetFileName(ws0.HcpPath)),
                ProjectDir = dst,
                ProjectName = ws0.ProjectName,
                SourceHcppPath = null,
                SnapshotPath = null,
                AutoPackHcpp = false
            };
            string oldCwd = Directory.GetCurrentDirectory();
            try
            {
                return ReadProjectModel(ws, warnings);
            }
            finally
            {
                try { Directory.SetCurrentDirectory(oldCwd); } catch { }
            }
        }
        finally
        {
            TryDeleteDirectory(tempRoot);
        }
    }

    private ProjectModel ReadProjectModel(ProjectWorkspaceContext ws, List<string> warnings)
    {
        XDocument doc = HcpProjectXml.LoadHcp(ws.HcpPath);
        bool isH530 = HcpProjectXml.IsH530Document(doc);
        var model = new ProjectModel
        {
            ProjectName = ws.ProjectName,
            Architecture = isH530 ? "H530" : "H123U",
            GcmModal = doc.Root?.Element("GCMModal")?.Value?.Trim() ?? "",
            HardwareFile = doc.Root?.Element("HardwareFile")?.Value?.Trim() ?? "",
            Description = doc.Root?.Element("ProjectDesc")?.Value ?? "",
            CapabilitySteps = int.TryParse(doc.Root?.Element("Capbility")?.Value, out int cap) ? cap : 0,
            MaxMcid = int.TryParse(doc.Root?.Element("MaxMCID")?.Value, out int mcid) ? mcid : 0
        };

        model.FilesOnDisk = Directory.EnumerateFiles(ws.ProjectDir, "*", SearchOption.AllDirectories)
            .Select(f => Path.GetRelativePath(ws.ProjectDir, f).Replace('\\', '/'))
            .OrderBy(f => f, StringComparer.OrdinalIgnoreCase).ToList();
        var onDiskSet = new HashSet<string>(model.FilesOnDisk, StringComparer.OrdinalIgnoreCase);

        var fileRecords = HcpProjectXml.GetFileRecords(doc);
        model.HcpFileRecords = fileRecords;
        string[] requiredExts = { ".LD", ".ST", ".FB", ".FC", ".stru", ".enum", ".gvt", ".fbi", ".fci" };
        foreach (HcpFileRecord rec in fileRecords)
        {
            string ext = Path.GetExtension(rec.FileName);
            if (requiredExts.Contains(ext, StringComparer.OrdinalIgnoreCase) && !onDiskSet.Contains(rec.FileName))
                model.MissingRequiredFiles.Add(rec.FileName);
        }

        using var session = OpenProjectSession(ws, doc, isH530);

        // ---- POUs, structs, enums, var tables from .hcp records ----
        foreach (HcpFileRecord rec in fileRecords)
        {
            string fullFile = Path.Combine(ws.ProjectDir, rec.FileName);
            bool exists = File.Exists(fullFile);
            if (rec.FileType == 1 && rec.FileName.EndsWith(".LD", StringComparison.OrdinalIgnoreCase))
            {
                string il = "";
                if (exists)
                {
                    try { il = DecompileLdToIl(session, fullFile) ?? ""; }
                    catch (Exception ex) { warnings.Add($"POU '{rec.Caption}' could not be decompiled: {ex.Message}"); }
                }
                model.Pous.Add(new PouModel
                {
                    Name = rec.Caption,
                    FileName = rec.FileName,
                    Language = "LD",
                    Kind = rec.ProgType == 0 ? "MAIN" : (rec.ProgType == 1 ? "SBR" : (rec.ProgType == 2 ? "INT" : $"TYPE_{rec.ProgType}")),
                    Body = il,
                    TimerMs = rec.ProgType == 2 ? rec.TimerMs : 0,
                    Exists = exists
                });
            }
            else if (rec.FileType == 80 && rec.FileName.EndsWith(".ST", StringComparison.OrdinalIgnoreCase))
            {
                string code = "";
                if (exists)
                {
                    try { code = ReadStFileText(fullFile) ?? ""; }
                    catch (Exception ex) { warnings.Add($"POU '{rec.Caption}' could not be read: {ex.Message}"); }
                }
                model.Pous.Add(new PouModel
                {
                    Name = rec.Caption,
                    FileName = rec.FileName,
                    Language = "ST",
                    Kind = rec.ProgType == 2 ? "INT" : "SBR",
                    Body = code,
                    TimerMs = rec.ProgType == 2 ? rec.TimerMs : 0,
                    Exists = exists
                });
            }
            else if (rec.FileType is 81 or 45 && rec.FileName.EndsWith(".FB", StringComparison.OrdinalIgnoreCase))
            {
                model.Pous.Add(ReadUdPou(session, rec, isFc: false, exists, warnings));
            }
            else if (rec.FileType is 82 or 46 && rec.FileName.EndsWith(".FC", StringComparison.OrdinalIgnoreCase))
            {
                model.Pous.Add(ReadUdPou(session, rec, isFc: true, exists, warnings));
            }
            else if (rec.FileType == 31 && rec.FileName.EndsWith(".stru", StringComparison.OrdinalIgnoreCase))
            {
                StructModel st = new() { Name = rec.Caption };
                if (exists)
                {
                    try
                    {
                        JsonObject? node = JsonSerializer.SerializeToNode(ReadH530StructDetails(rec.Caption), Program.WireJson) as JsonObject;
                        if (node?["members"] is JsonArray members)
                        {
                            foreach (JsonNode? m in members)
                            {
                                if (m is not JsonObject mo) continue;
                                st.Members.Add(new StructMemberModel
                                {
                                    Name = mo["name"]?.ToString() ?? "",
                                    DataType = mo["dataType"]?.ToString() ?? "",
                                    InitValue = mo["initValue"]?.ToString() ?? "",
                                    Comment = mo["comment"]?.ToString() ?? ""
                                });
                            }
                        }
                    }
                    catch (Exception ex) { warnings.Add($"Struct '{rec.Caption}' could not be read: {ex.Message}"); }
                }
                else
                {
                    model.ReadFailures.Add($"struct '{rec.Caption}' ({rec.FileName}) is missing");
                }
                model.Structs.Add(st);
            }
            else if (rec.FileType == 89 && rec.FileName.EndsWith(".enum", StringComparison.OrdinalIgnoreCase))
            {
                EnumModel en = new() { Name = rec.Caption };
                if (exists)
                {
                    try
                    {
                        JsonObject? node = JsonSerializer.SerializeToNode(ReadH530EnumDetails(rec.Caption), Program.WireJson) as JsonObject;
                        if (node?["members"] is JsonArray members)
                        {
                            foreach (JsonNode? m in members)
                            {
                                if (m is not JsonObject mo) continue;
                                en.Members.Add(new EnumeratorModel
                                {
                                    Name = mo["name"]?.ToString() ?? "",
                                    Value = mo["value"]?.ToString() ?? "",
                                    Comment = mo["comment"]?.ToString() ?? ""
                                });
                            }
                        }
                    }
                    catch (Exception ex) { warnings.Add($"Enum '{rec.Caption}' could not be read: {ex.Message}"); }
                }
                else
                {
                    model.ReadFailures.Add($"enum '{rec.Caption}' ({rec.FileName}) is missing");
                }
                model.Enums.Add(en);
            }
            else if (rec.FileType == 30 && rec.FileName.EndsWith(".gvt", StringComparison.OrdinalIgnoreCase))
            {
                model.HcpGvtTables.Add(Path.GetFileNameWithoutExtension(rec.FileName));
            }
        }

        // ---- Global variables ----
        if (isH530)
        {
            IntPtr fnGetAddrByName = GetProcAddress(_hIm,
                "?GetVarAddrByName@IH530SysResMgr@@SAHAAKV?$CStringT@_WV?$StrTraitMFC_DLL@_WV?$ChTraitsCRT@_W@ATL@@@@@ATL@@@Z");
            foreach (string tblName in GetAllH530VarTableNames(doc))
            {
                IntPtr pGvt = _fnLoadVarTbl(MakeByValCStringW(tblName));
                if (pGvt == IntPtr.Zero)
                {
                    model.ReadFailures.Add($"variable table '{tblName}' could not be loaded");
                    continue;
                }
                IntPtr pInfo = pGvt + 0x34;
                int cnt = ((delegate* unmanaged[Thiscall]<IntPtr, int>)GetVSlot(pInfo, 1))(pInfo);
                for (int i = 0; i < cnt; i++)
                {
                    IntPtr pVi = ((delegate* unmanaged[Thiscall]<IntPtr, int, IntPtr>)GetVSlot(pInfo, 2))(pInfo, i);
                    if (pVi == IntPtr.Zero) continue;
                    int attr = ((delegate* unmanaged[Thiscall]<IntPtr, int>)GetVSlot(pVi, 9))(pVi);
                    string vName = CallVarInfoStrGetter(pVi, 1);
                    if (string.IsNullOrEmpty(vName)) continue;
                    string? bitAddr = null;
                    if (fnGetAddrByName != IntPtr.Zero)
                    {
                        uint addr = 0;
                        int rc = ((delegate* unmanaged[Cdecl]<uint*, IntPtr, int>)fnGetAddrByName)(&addr, MakeByValCStringW(vName));
                        if (rc != 0) bitAddr = "0x" + addr.ToString("X8", CultureInfo.InvariantCulture);
                    }
                    model.Variables.Add(new VariableModel
                    {
                        Table = tblName,
                        Name = vName,
                        DataType = CallVarInfoStrGetter(pVi, 19),
                        SoftElem = CallVarInfoStrGetter(pVi, 13),
                        InitValue = CallVarInfoStrGetter(pVi, 5),
                        Comment = CallVarInfoStrGetter(pVi, 3),
                        Retain = attr == 2,
                        BitAddress = bitAddr
                    });
                }
            }

            IntPtr pFbi = _fnGetFbInstTbl != null ? _fnGetFbInstTbl() : IntPtr.Zero;
            if (pFbi != IntPtr.Zero)
            {
                IntPtr pInfo = pFbi + 0x34;
                int cnt = ((delegate* unmanaged[Thiscall]<IntPtr, int>)GetVSlot(pInfo, 1))(pInfo);
                for (int i = 0; i < cnt; i++)
                {
                    IntPtr pVi = ((delegate* unmanaged[Thiscall]<IntPtr, int, IntPtr>)GetVSlot(pInfo, 2))(pInfo, i);
                    if (pVi == IntPtr.Zero) continue;
                    string fbName = CallVarInfoStrGetter(pVi, 1);
                    if (string.IsNullOrEmpty(fbName)) continue;
                    model.Variables.Add(new VariableModel
                    {
                        Table = "FBI",
                        Name = fbName,
                        DataType = CallVarInfoStrGetter(pVi, 19),
                        Comment = CallVarInfoStrGetter(pVi, 3),
                        IsFbInstance = true
                    });
                }
            }
        }
        else
        {
            try
            {
                JsonObject? symNode = JsonSerializer.SerializeToNode(ReadH123USymbols(session.Dmc), Program.WireJson) as JsonObject;
                if (symNode?["symbols"] is JsonArray symbols)
                {
                    foreach (JsonNode? s in symbols)
                    {
                        if (s is not JsonObject so) continue;
                        string nm = so["name"]?.ToString() ?? "";
                        if (nm.Length == 0) continue;
                        model.Variables.Add(new VariableModel
                        {
                            Table = "VarList",
                            Name = nm,
                            DataType = "",
                            SoftElem = so["softElem"]?.ToString() ?? "",
                            Comment = so["comment"]?.ToString() ?? ""
                        });
                    }
                }
            }
            catch (Exception ex) { warnings.Add("H123U symbols could not be read: " + ex.Message); }
        }

        // ---- Hardware / motion axes / config.ini (pure managed readers on the temp copy) ----
        try
        {
            var axes = HardwareAndMotionConfig.ReadAxesFromProject(ws.ProjectDir);
            model.Axes = axes;
        }
        catch (Exception ex) { warnings.Add("EtherCat.dat could not be parsed: " + ex.Message); }
        model.EtherCatCycleUs = ReadEtherCatCycleUs(ws.ProjectDir);
        model.ConfigIni = ReadConfigIni(ws.ProjectDir);
        try
        {
            JsonObject? hw = JsonSerializer.SerializeToNode(HardwareAndMotionConfig.ReadHardwareSummary(ws.ProjectDir, doc), Program.WireJson) as JsonObject;
            model.Gl20ModuleCount = hw?["localExpansionModuleCount"]?.GetValue<int>() ?? 0;
        }
        catch { }

        // ---- folder.txt mapping + actual .gvt files ----
        model.FolderTxtFound = File.Exists(Path.Combine(ws.ProjectDir, "folder.txt"));
        var folderMap = HmiVariableExportRules.ParseFolderTxtVarFoldersFile(ws.ProjectDir, out bool hasVarSection);
        model.FolderTxtHasVarSection = hasVarSection;
        model.FolderMap = folderMap;
        model.GvtTablesOnDisk = Directory.EnumerateFiles(ws.ProjectDir, "*.gvt", SearchOption.TopDirectoryOnly)
            .Select(f => Path.GetFileNameWithoutExtension(f))
            .OrderBy(f => f, StringComparer.OrdinalIgnoreCase).ToList();

        return model;
    }

    private PouModel ReadUdPou(NativeProjectSession session, HcpFileRecord rec, bool isFc, bool exists, List<string> warnings)
    {
        var pou = new PouModel
        {
            Name = rec.Caption,
            FileName = rec.FileName,
            Kind = isFc ? "FC" : "FB",
            Exists = exists
        };
        if (!exists)
        {
            pou.Language = rec.FileType == 81 || rec.FileType == 82 ? "ST" : "LD";
            return pou;
        }
        try
        {
            JsonObject? node = JsonSerializer.SerializeToNode(ReadH530UdDetails(session, rec.Caption, isFc, includeCode: true), Program.WireJson) as JsonObject;
            if (node != null)
            {
                string lang = node["language"]?.ToString() ?? "";
                if (lang.Length == 0) lang = rec.FileType == 81 || rec.FileType == 82 ? "ST" : "LD";
                pou.Language = lang;
                pou.Body = lang == "LD" ? (node["il"]?.ToString() ?? "") : (node["code"]?.ToString() ?? "");
                if (node["parameters"] is JsonArray pars)
                {
                    foreach (JsonNode? p in pars)
                    {
                        if (p is not JsonObject po) continue;
                        pou.Parameters.Add(new ParamModel
                        {
                            Name = po["name"]?.ToString() ?? "",
                            Direction = po["direction"]?.ToString() ?? "VAR",
                            DataType = po["dataType"]?.ToString() ?? "",
                            InitValue = po["initValue"]?.ToString() ?? "",
                            Comment = po["comment"]?.ToString() ?? ""
                        });
                    }
                }
            }
        }
        catch (Exception ex)
        {
            warnings.Add($"{(isFc ? "FC" : "FB")} '{rec.Caption}' could not be read: {ex.Message}");
        }
        return pou;
    }

    private static int ReadEtherCatCycleUs(string projectDir)
    {
        try
        {
            string path = Path.Combine(projectDir, "EtherCat.dat");
            if (!File.Exists(path)) return 0;
            byte[] buf = File.ReadAllBytes(path);
            int pos = 0;
            while (pos + 8 <= buf.Length)
            {
                uint tag = BitConverter.ToUInt32(buf, pos);
                uint len = BitConverter.ToUInt32(buf, pos + 4);
                if (tag == 0x10000002 && len == 4 && pos + 12 <= buf.Length)
                    return BitConverter.ToInt32(buf, pos + 8);
                if (tag == 0 && (len == 0 || len == 4) && pos + 9 <= buf.Length && buf[pos + 8] <= 1)
                {
                    pos += 9;
                    continue;
                }
                if (len > (uint)(buf.Length - pos - 8)) break;
                pos += 8 + (int)len;
            }
        }
        catch { }
        return 0;
    }

    private static Dictionary<string, string> ReadConfigIni(string projectDir)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            string path = Path.Combine(projectDir, "config.ini");
            if (!File.Exists(path)) return result;
            string section = "";
            foreach (string raw in File.ReadAllLines(path, HcppContainer.GbkEncoding))
            {
                string line = raw.Trim();
                if (line.Length == 0) continue;
                if (line.StartsWith('[') && line.EndsWith(']')) { section = line[1..^1].Trim(); continue; }
                int eq = line.IndexOf('=');
                if (eq <= 0) continue;
                string key = line[..eq].Trim();
                string val = line[(eq + 1)..].Trim();
                result[string.IsNullOrEmpty(section) ? key : section + "/" + key] = val;
            }
        }
        catch { }
        return result;
    }

    // ------------------------------------------------------------------
    // autoshop_diff_project
    // ------------------------------------------------------------------

    private object HandleDiffProject(JsonElement args)
    {
        string? rawProject = GetStr(args, "projectPath");
        string? rawBaseline = GetStr(args, "baselinePath");
        string? rawOutput = GetStr(args, "outputPath");
        string format = (GetStr(args, "format") ?? "json").Trim().ToLowerInvariant();
        bool overwrite = GetBool(args, "overwrite", defaultValue: false);
        List<string> requestedScopes = ReadStringListArg(args, "scopes");

        PathCheckResult pv = ProjectPaths.ValidateProjectPath(rawProject, isBaseline: false);
        if (!pv.Ok) return ProjectDiffRules.ErrorResult(pv.Code, pv.FullPath, pv.Error!);

        PathCheckResult bv = ProjectPaths.ValidateProjectPath(rawBaseline, isBaseline: true);
        if (!bv.Ok) return ProjectDiffRules.ErrorResult(bv.Code, pv.FullPath, bv.Error!);

        if (format is not ("json" or "html"))
            return ProjectDiffRules.ErrorResult(ProjectToolCodes.InvalidArgument, pv.FullPath,
                $"INVALID_ARGUMENT: 'format' must be 'json' or 'html' (got '{format}').");

        var outCheck = ProjectPaths.CheckOutputPath(rawOutput, pv.ProjectDir, bv.ProjectDir, overwrite);
        if (!outCheck.Ok)
            return ProjectDiffRules.ErrorResult(outCheck.Code, pv.FullPath, outCheck.Error!);

        var warnings = new List<string>();
        List<string> scopes = ProjectScopes.NormalizeScopes(requestedScopes, out List<string> unknownScopes);
        if (unknownScopes.Count > 0)
            warnings.Add($"Unknown scope(s) ignored: {string.Join(", ", unknownScopes)}. Valid scopes: {string.Join(", ", ProjectScopes.All)}.");

        var outcome = new DiffOutcome
        {
            ProjectPath = pv.FullPath,
            BaselinePath = bv.FullPath,
            ProjectKind = pv.Kind,
            BaselineKind = bv.Kind,
            Scopes = scopes,
            ReportPath = outCheck.FullPath.Length > 0 ? outCheck.FullPath : null,
            GeneratedAtUtc = DateTime.UtcNow
        };

        // Raw file layer: every file, any extension, with size + sha256.
        outcome.ProjectSnapshot = pv.Kind == "hcpp"
            ? ProjectSnapshotRules.CaptureFile(pv.FullPath)
            : ProjectSnapshotRules.CaptureDirectory(pv.ProjectDir);
        outcome.BaselineSnapshot = bv.Kind == "hcpp"
            ? ProjectSnapshotRules.CaptureFile(bv.FullPath)
            : ProjectSnapshotRules.CaptureDirectory(bv.ProjectDir);
        outcome.Raw = ProjectSnapshotRules.Diff(outcome.BaselineSnapshot, outcome.ProjectSnapshot);

        // Semantic layer: normalized model read from isolated temp copies.
        ProjectModel projectModel = LoadProjectModelIsolated(pv.FullPath, pv.Kind, warnings);
        ProjectModel baselineModel = LoadProjectModelIsolated(bv.FullPath, bv.Kind, warnings);
        outcome.Architecture = projectModel.Architecture;
        if (!string.Equals(projectModel.Architecture, baselineModel.Architecture, StringComparison.OrdinalIgnoreCase))
            warnings.Add($"Architecture differs: project={projectModel.Architecture}, baseline={baselineModel.Architecture}.");
        outcome.ProjectSemantic = SemanticSnapshotBuilder.FromModel(projectModel);
        outcome.BaselineSemantic = SemanticSnapshotBuilder.FromModel(baselineModel);
        outcome.Semantic = SemanticDiffEngine.Compare(outcome.BaselineSemantic, outcome.ProjectSemantic, scopes);
        outcome.Warnings = warnings;

        JsonObject result = ProjectDiffRules.BuildResult(outcome);
        if (outcome.ReportPath != null)
        {
            if (!TryWriteReportFile("diff_project", outcome.ReportPath, format, "autoshop_diff_project report", result, overwrite, out ArtifactWriteRecord? artRec, out ArtifactWriteResult? artFail))
                return ProjectDiffRules.ErrorResult(artFail!.Code, pv.FullPath, artFail.Error!);
            AttachArtifactManifest(result, "diff_project", artRec!, allowInsideProject: false);
        }
        return result;
    }

    // ------------------------------------------------------------------
    // autoshop_verify_project
    // ------------------------------------------------------------------

    private object HandleVerifyProject(JsonElement args)
    {
        string? rawProject = GetStr(args, "projectPath");
        string? rawBaseline = GetStr(args, "baselinePath");
        bool compile = GetBool(args, "compile", defaultValue: true);
        bool readback = GetBool(args, "readback", defaultValue: true);
        bool strict = GetBool(args, "strict", defaultValue: true);
        string? rawReport = GetStr(args, "reportPath");
        string reportFormat = (GetStr(args, "reportFormat") ?? "json").Trim().ToLowerInvariant();

        PathCheckResult pv = ProjectPaths.ValidateProjectPath(rawProject, isBaseline: false);
        if (!pv.Ok) return ProjectDiffRules.ErrorResult(pv.Code, pv.FullPath, pv.Error!);

        PathCheckResult? bv = null;
        if (!string.IsNullOrWhiteSpace(rawBaseline))
        {
            bv = ProjectPaths.ValidateProjectPath(rawBaseline, isBaseline: true);
            if (!bv.Ok) return ProjectDiffRules.ErrorResult(bv.Code, pv.FullPath, bv.Error!);
        }

        if (reportFormat is not ("json" or "html"))
            return ProjectDiffRules.ErrorResult(ProjectToolCodes.InvalidArgument, pv.FullPath,
                $"INVALID_ARGUMENT: 'reportFormat' must be 'json' or 'html' (got '{reportFormat}').");

        bool reportOverwrite = GetBool(args, "overwrite", defaultValue: false);
        var reportCheck = ProjectPaths.CheckOutputPath(rawReport, pv.ProjectDir, bv?.ProjectDir, reportOverwrite);
        if (!reportCheck.Ok)
            return ProjectDiffRules.ErrorResult(reportCheck.Code, pv.FullPath, reportCheck.Error!);

        var warnings = new List<string>();
        var checks = new List<CheckResult>();
        var issues = new List<ReviewFinding>();
        var outcome = new VerifyOutcome
        {
            ProjectPath = pv.FullPath,
            BaselinePath = bv?.FullPath,
            ReportPath = reportCheck.FullPath.Length > 0 ? reportCheck.FullPath : null,
            GeneratedAtUtc = DateTime.UtcNow,
            Warnings = warnings
        };

        DirectorySnapshot sourceBefore = pv.Kind == "hcpp"
            ? ProjectSnapshotRules.CaptureFile(pv.FullPath)
            : ProjectSnapshotRules.CaptureDirectory(pv.ProjectDir);

        string tempRoot = Path.Combine(Path.GetTempPath(), "inovance-verify-" + Guid.NewGuid().ToString("N"));
        bool tempCleaned = false;
        try
        {
            // Resolve read-only + clone into a fresh private directory (never open the source with the native engine).
            ProjectWorkspaceContext ws0 = HcppContainer.ResolveReadOnly(pv.FullPath);
            if (ws0.SnapshotPath != null)
                warnings.Add($"Live project is locked; read-only archive snapshot '{Path.GetFileName(ws0.SnapshotPath)}' was used for reading (it may be stale and excludes unsaved edits).");

            string readbackRoot = Path.Combine(tempRoot, "readback");
            string readbackDir = CloneProjectToTempDir(ws0, readbackRoot);
            var readbackWs = new ProjectWorkspaceContext
            {
                HcpPath = Path.Combine(readbackDir, Path.GetFileName(ws0.HcpPath)),
                ProjectDir = readbackDir,
                ProjectName = ws0.ProjectName,
                AutoPackHcpp = false
            };

            string oldCwd = Directory.GetCurrentDirectory();
            ProjectModel? model = null;
            try
            {
                // ---- Readback on an independent temp copy ----
                if (!readback)
                {
                    checks.Add(new CheckResult
                    {
                        Id = "readback.model",
                        Required = true,
                        Status = "skipped",
                        Reason = "readback=false: independent readback was not executed; a skipped required check cannot pass verification."
                    });
                }
                else
                {
                    try
                    {
                        model = ReadProjectModel(readbackWs, warnings);
                        checks.Add(new CheckResult
                        {
                            Id = "readback.model",
                            Required = true,
                            Status = "passed",
                            Details = new JsonObject
                            {
                                ["architecture"] = model.Architecture,
                                ["fileCount"] = model.FilesOnDisk.Count,
                                ["pouCount"] = model.Pous.Count,
                                ["variableCount"] = model.Variables.Count,
                                ["structCount"] = model.Structs.Count,
                                ["enumCount"] = model.Enums.Count,
                                ["axisCount"] = model.Axes.Count
                            }
                        });
                    }
                    catch (Exception ex)
                    {
                        checks.Add(new CheckResult
                        {
                            Id = "readback.model",
                            Required = true,
                            Status = "failed",
                            Reason = "Project could not be read back: " + ex.Message
                        });
                    }
                }

                if (model != null)
                {
                    outcome.Architecture = model.Architecture;

                    // .hcp/.hcpp unpack + reread + required files
                    bool filesOk = model.MissingRequiredFiles.Count == 0;
                    checks.Add(new CheckResult
                    {
                        Id = "readback.files",
                        Required = true,
                        Status = filesOk ? "passed" : "failed",
                        Reason = filesOk ? null : $"Missing project file(s): {string.Join(", ", model.MissingRequiredFiles)}",
                        Details = new JsonObject
                        {
                            ["projectFileCount"] = model.FilesOnDisk.Count,
                            ["missingRequiredFiles"] = ProjectDiffRules.StringArray(model.MissingRequiredFiles)
                        }
                    });

                    // POUs
                    var missingPous = model.Pous.Where(p => !p.Exists).Select(p => p.Name).ToList();
                    var emptyPous = model.Pous.Where(p => p.Exists && string.IsNullOrWhiteSpace(p.Body)).Select(p => p.Name).ToList();
                    // A POU whose source file contains only the AutoShop header (no code at all) is legitimately empty;
                    // only a POU that has source content but reads back empty is a readback failure.
                    var sourceEmptyPous = new List<string>();
                    foreach (string name in emptyPous)
                    {
                        PouModel p = model.Pous.First(x => x.Name == name);
                        string srcPath = Path.Combine(readbackDir, p.FileName);
                        long srcLen = File.Exists(srcPath) ? new FileInfo(srcPath).Length : 0;
                        if (srcLen <= 512) sourceEmptyPous.Add(name);
                    }
                    var readbackEmptyPous = emptyPous.Where(n => !sourceEmptyPous.Contains(n)).ToList();
                    foreach (string name in readbackEmptyPous)
                    {
                        PouModel p = model.Pous.First(x => x.Name == name);
                        issues.Add(new ReviewFinding
                        {
                            RuleId = "EMPTY_POU",
                            Severity = "warning",
                            Location = $"POU {name}",
                            File = p.FileName,
                            Snippet = "",
                            Message = $"POU '{name}' ({p.FileName}) has source content but was read back with an empty body."
                        });
                    }
                    bool pousOk = missingPous.Count == 0 && readbackEmptyPous.Count == 0;
                    checks.Add(new CheckResult
                    {
                        Id = "readback.pous",
                        Required = true,
                        Status = pousOk ? "passed" : "failed",
                        Reason = !pousOk ? $"POUs with problems: missing=[{string.Join(", ", missingPous)}] empty=[{string.Join(", ", readbackEmptyPous)}]" : null,
                        Details = new JsonObject
                        {
                            ["pouCount"] = model.Pous.Count,
                            ["missing"] = ProjectDiffRules.StringArray(missingPous),
                            ["emptyBody"] = ProjectDiffRules.StringArray(readbackEmptyPous),
                            ["sourceEmptyBody"] = ProjectDiffRules.StringArray(sourceEmptyPous),
                            ["pous"] = new JsonArray(model.Pous.Select(p => (JsonNode?)new JsonObject
                            {
                                ["name"] = p.Name,
                                ["kind"] = p.Kind,
                                ["language"] = p.Language,
                                ["fileName"] = p.FileName,
                                ["bodySha256"] = ProjectSnapshotRules.ComputeSha256(Encoding.UTF8.GetBytes(p.Body ?? "")),
                                ["bodyLength"] = (p.Body ?? "").Length,
                                ["parameterCount"] = p.Parameters.Count
                            }).ToArray())
                        }
                    });

                    // Variable tables / structs / enums / axes / folders
                    var varFailures = model.ReadFailures.Where(f => f.Contains("variable table", StringComparison.OrdinalIgnoreCase)).ToList();
                    checks.Add(new CheckResult
                    {
                        Id = "readback.variables",
                        Required = true,
                        Status = varFailures.Count == 0 ? "passed" : "failed",
                        Reason = varFailures.Count == 0 ? null : string.Join("; ", varFailures),
                        Details = new JsonObject
                        {
                            ["variableCount"] = model.Variables.Count,
                            ["tables"] = new JsonArray(model.Variables.Select(v => v.Table).Distinct(StringComparer.OrdinalIgnoreCase)
                                .Select(t => (JsonNode?)JsonValue.Create(t)).ToArray()),
                            ["gvtTablesOnDisk"] = ProjectDiffRules.StringArray(model.GvtTablesOnDisk),
                            ["hcpGvtTables"] = ProjectDiffRules.StringArray(model.HcpGvtTables)
                        }
                    });

                    var structFailures = model.ReadFailures.Where(f => f.StartsWith("struct", StringComparison.OrdinalIgnoreCase)).ToList();
                    var emptyStructs = model.Structs.Where(s => s.Members.Count == 0).Select(s => s.Name).ToList();
                    bool structsOk = structFailures.Count == 0 && (emptyStructs.Count == 0 || !strict);
                    checks.Add(new CheckResult
                    {
                        Id = "readback.structs",
                        Required = true,
                        Status = structsOk ? "passed" : "failed",
                        Reason = structsOk ? null : $"struct problems: missing=[{string.Join(", ", structFailures)}] empty=[{string.Join(", ", emptyStructs)}]",
                        Details = new JsonObject
                        {
                            ["structCount"] = model.Structs.Count,
                            ["memberCount"] = model.Structs.Sum(s => s.Members.Count),
                            ["emptyStructs"] = ProjectDiffRules.StringArray(emptyStructs)
                        }
                    });

                    var enumFailures = model.ReadFailures.Where(f => f.StartsWith("enum", StringComparison.OrdinalIgnoreCase)).ToList();
                    var emptyEnums = model.Enums.Where(e => e.Members.Count == 0).Select(e => e.Name).ToList();
                    bool enumsOk = enumFailures.Count == 0 && (emptyEnums.Count == 0 || !strict);
                    checks.Add(new CheckResult
                    {
                        Id = "readback.enums",
                        Required = true,
                        Status = enumsOk ? "passed" : "failed",
                        Reason = enumsOk ? null : $"enum problems: missing=[{string.Join(", ", enumFailures)}] empty=[{string.Join(", ", emptyEnums)}]",
                        Details = new JsonObject
                        {
                            ["enumCount"] = model.Enums.Count,
                            ["memberCount"] = model.Enums.Sum(e => e.Members.Count),
                            ["emptyEnums"] = ProjectDiffRules.StringArray(emptyEnums)
                        }
                    });

                    checks.Add(new CheckResult
                    {
                        Id = "readback.hardwareAxes",
                        Required = true,
                        Status = "passed",
                        Details = new JsonObject
                        {
                            ["axisCount"] = model.Axes.Count,
                            ["axes"] = new JsonArray(model.Axes.Select(a => (JsonNode?)JsonValue.Create(a.Name)).ToArray()),
                            ["etherCatCycleUs"] = model.EtherCatCycleUs,
                            ["plcIp"] = model.ConfigIni.TryGetValue("Comm_Param/ip", out string? ip) ? ip : null,
                            ["gl20ModuleCount"] = model.Gl20ModuleCount
                        }
                    });

                    // HMI folder mapping integrity
                    var missingFolderTables = new List<string>();
                    if (model.FolderTxtFound)
                    {
                        foreach (var kv in model.FolderMap)
                        {
                            foreach (string t in kv.Value)
                            {
                                if (!model.GvtTablesOnDisk.Contains(t, StringComparer.OrdinalIgnoreCase))
                                    missingFolderTables.Add($"{kv.Key}/{t}.gvt");
                            }
                        }
                    }
                    checks.Add(new CheckResult
                    {
                        Id = "readback.folders",
                        Required = true,
                        Status = missingFolderTables.Count == 0 ? "passed" : "failed",
                        Reason = missingFolderTables.Count > 0
                            ? $"folder.txt references missing table file(s): {string.Join(", ", missingFolderTables)}"
                            : (model.FolderTxtFound ? null : "folder.txt not present; no HMI folder mapping to verify."),
                        Details = new JsonObject
                        {
                            ["folderTxtFound"] = model.FolderTxtFound,
                            ["folderCount"] = model.FolderMap.Count,
                            ["mappedTableCount"] = model.FolderMap.Values.Sum(v => v.Count),
                            ["missingFolderTables"] = ProjectDiffRules.StringArray(missingFolderTables)
                        }
                    });

                    // Static consistency (call arguments, undefined members/FBs, axes, addresses, expansion)
                    var subset = ProjectReviewRules.Analyze(model);
                    issues.AddRange(subset);
                    // Review-style hints (multiple coils / duplicate drivers) are advisory: a real ladder project
                    // legitimately re-drives outputs, so they never fail strict verification. Errors always fail;
                    // in strict mode any other warning fails too.
                    bool staticFail = subset.Any(f => f.Severity == "error") ||
                                      (strict && subset.Any(f => f.Severity == "warning" && f.RuleId != ReviewRuleIds.MultiWrite));
                    checks.Add(new CheckResult
                    {
                        Id = "static.consistency",
                        Required = true,
                        Status = staticFail ? "failed" : "passed",
                        Reason = staticFail ? $"{subset.Count} static issue(s) found (strict={strict})" : null,
                        Details = new JsonObject
                        {
                            ["strict"] = strict,
                            ["issueCount"] = subset.Count,
                            ["errorCount"] = subset.Count(f => f.Severity == "error"),
                            ["warningCount"] = subset.Count(f => f.Severity == "warning")
                        }
                    });
                }

                // ---- Native compile on a SECOND, independent temp copy + fresh session ----
                if (!compile)
                {
                    outcome.Compile = new JsonObject
                    {
                        ["status"] = "skipped",
                        ["passed"] = false,
                        ["reason"] = "compile=false: native compilation was not executed; a skipped required check cannot pass verification."
                    };
                    checks.Add(new CheckResult
                    {
                        Id = "compile",
                        Required = true,
                        Status = "skipped",
                        Reason = "compile=false: native compilation was not executed."
                    });
                }
                else
                {
                    string compileDir = CloneProjectToTempDir(ws0, Path.Combine(tempRoot, "compile"));
                    var compileWs = new ProjectWorkspaceContext
                    {
                        HcpPath = Path.Combine(compileDir, Path.GetFileName(ws0.HcpPath)),
                        ProjectDir = compileDir,
                        ProjectName = ws0.ProjectName,
                        AutoPackHcpp = false
                    };
                    try
                    {
                        object compileRes = RunNativeCompileCore(compileWs);
                        JsonObject? node = JsonSerializer.SerializeToNode(compileRes, Program.WireJson) as JsonObject;
                        bool cOk = node?["ok"]?.GetValue<bool>() == true;
                        int errorCount = node?["errorCount"]?.GetValue<int>() ?? -1;
                        bool compilePassed = cOk && errorCount == 0;
                        var diagArr = new JsonArray();
                        if (node?["diagnostics"] is JsonArray diags)
                        {
                            int n = 0;
                            foreach (JsonNode? d in diags)
                            {
                                if (n++ >= 50) break;
                                diagArr.Add(d?.DeepClone());
                            }
                        }
                        outcome.Compile = new JsonObject
                        {
                            ["status"] = compilePassed ? "passed" : "failed",
                            ["passed"] = compilePassed,
                            ["ok"] = cOk,
                            ["errorCount"] = errorCount,
                            ["warningCount"] = node?["warningCount"]?.GetValue<int>() ?? 0,
                            ["compileCompleted"] = node?["compileCompleted"]?.GetValue<bool>() ?? false,
                            ["elapsedMs"] = node?["elapsedMs"]?.GetValue<long>() ?? 0,
                            ["summary"] = node?["summary"]?.ToString() ?? "",
                            ["diagnosticCount"] = node?["diagnostics"] is JsonArray da ? da.Count : 0,
                            ["diagnostics"] = diagArr,
                            ["artifacts"] = node?["artifacts"]?.DeepClone()
                        };
                        checks.Add(new CheckResult
                        {
                            Id = "compile",
                            Required = true,
                            Status = compilePassed ? "passed" : "failed",
                            Reason = compilePassed ? null : $"Native compile failed: ok={cOk}, errorCount={errorCount}",
                            Details = new JsonObject
                            {
                                ["ok"] = cOk,
                                ["errorCount"] = errorCount,
                                ["elapsedMs"] = node?["elapsedMs"]?.GetValue<long>() ?? 0
                            }
                        });
                    }
                    catch (Exception ex)
                    {
                        outcome.Compile = new JsonObject
                        {
                            ["status"] = "failed",
                            ["passed"] = false,
                            ["ok"] = false,
                            ["reason"] = "Native compilation could not be executed: " + ex.Message
                        };
                        checks.Add(new CheckResult
                        {
                            Id = "compile",
                            Required = true,
                            Status = "failed",
                            Reason = "Native compilation could not be executed: " + ex.Message
                        });
                    }
                }

                // ---- Optional baseline semantic diff ----
                if (bv != null)
                {
                    try
                    {
                        ProjectModel baselineModel = LoadProjectModelIsolated(bv.FullPath, bv.Kind, warnings);
                        SemanticSnapshot baseSnap = SemanticSnapshotBuilder.FromModel(baselineModel);
                        SemanticSnapshot curSnap = SemanticSnapshotBuilder.FromModel(model ?? ReadProjectModel(readbackWs, warnings));
                        List<SemanticChange> changes = SemanticDiffEngine.Compare(baseSnap, curSnap, null);
                        var arr = new JsonArray();
                        foreach (SemanticChange c in changes)
                        {
                            var cn = new JsonObject { ["scope"] = c.Scope, ["key"] = c.Key, ["kind"] = c.Kind, ["changeType"] = c.ChangeType };
                            if (c.ChangeType == "modified")
                            {
                                var chArr = new JsonArray();
                                foreach (FieldChange fc in c.Changes)
                                    chArr.Add(new JsonObject { ["field"] = fc.Field, ["before"] = fc.Before, ["after"] = fc.After });
                                cn["changes"] = chArr;
                            }
                            arr.Add(cn);
                        }
                        outcome.BaselineDiff = new JsonObject
                        {
                            ["baselinePath"] = bv.FullPath,
                            ["hasDifferences"] = changes.Count > 0,
                            ["changeCount"] = changes.Count,
                            ["changes"] = arr
                        };
                        checks.Add(new CheckResult
                        {
                            Id = "baseline.diff",
                            Required = true,
                            Status = "passed",
                            Details = new JsonObject { ["changeCount"] = changes.Count, ["hasDifferences"] = changes.Count > 0 }
                        });
                    }
                    catch (Exception ex)
                    {
                        checks.Add(new CheckResult
                        {
                            Id = "baseline.diff",
                            Required = true,
                            Status = "failed",
                            Reason = "Baseline could not be read for comparison: " + ex.Message
                        });
                    }
                }
            }
            finally
            {
                try { Directory.SetCurrentDirectory(oldCwd); } catch { }
            }
        }
        catch (Exception ex)
        {
            checks.Add(new CheckResult { Id = "verify.execution", Required = true, Status = "failed", Reason = ex.Message });
        }
        finally
        {
            TryDeleteDirectory(tempRoot);
            tempCleaned = !Directory.Exists(tempRoot);
        }

        // ---- Source read-only verification (full directory hash/list/mtime) ----
        DirectorySnapshot sourceAfter = pv.Kind == "hcpp"
            ? ProjectSnapshotRules.CaptureFile(pv.FullPath)
            : ProjectSnapshotRules.CaptureDirectory(pv.ProjectDir);
        bool sourceUnchanged = ProjectSnapshotRules.SameSourceState(sourceBefore, sourceAfter);
        outcome.SourceUnchanged = sourceUnchanged;
        checks.Add(new CheckResult
        {
            Id = "source.readonly",
            Required = true,
            Status = sourceUnchanged ? "passed" : "failed",
            Reason = sourceUnchanged ? null : "Source project changed during verification (fingerprint/mtime mismatch).",
            Details = new JsonObject
            {
                ["fingerprintBefore"] = sourceBefore.Fingerprint,
                ["fingerprintAfter"] = sourceAfter.Fingerprint,
                ["fileCount"] = sourceBefore.Files.Count
            }
        });

        outcome.Checks = checks;
        outcome.Issues = issues;
        outcome.Readback = new JsonObject
        {
            ["executed"] = readback,
            ["architecture"] = outcome.Architecture,
            ["fileCount"] = sourceBefore.Files.Count,
            ["files"] = new JsonArray(sourceBefore.Files.Values.Select(f => (JsonNode?)new JsonObject
            {
                ["path"] = f.RelativePath,
                ["sizeBytes"] = f.SizeBytes,
                ["sha256"] = f.Sha256,
                ["lastWriteTicksUtc"] = f.LastWriteTicksUtc
            }).ToArray())
        };
        outcome.Evidence = new JsonObject
        {
            ["tool"] = "autoshop_verify_project",
            ["toolVersion"] = ProjectToolCodes.ToolVersion,
            ["generatedAtUtc"] = outcome.GeneratedAtUtc.ToString("O", CultureInfo.InvariantCulture),
            ["architecture"] = outcome.Architecture,
            ["autoShopVersion"] = AutoShopVersion,
            ["projectKind"] = pv.Kind,
            ["fileCount"] = sourceBefore.Files.Count,
            ["totalBytes"] = sourceBefore.TotalBytes,
            ["sourceFingerprintBefore"] = sourceBefore.Fingerprint,
            ["sourceFingerprintAfter"] = sourceAfter.Fingerprint,
            ["sourceUnchanged"] = sourceUnchanged,
            ["sourceFiles"] = new JsonArray(sourceBefore.Files.Values.Select(f => (JsonNode?)new JsonObject
            {
                ["path"] = f.RelativePath,
                ["sizeBytes"] = f.SizeBytes,
                ["sha256"] = f.Sha256
            }).ToArray()),
            ["isolatedTempCopiesUsed"] = true,
            ["tempDirCleaned"] = tempCleaned,
            ["compileExecuted"] = compile,
            ["readbackExecuted"] = readback,
            ["strict"] = strict
        };

        JsonObject result = ProjectVerifyRules.BuildResult(outcome);
        if (outcome.ReportPath != null)
        {
            if (!TryWriteReportFile("verify_project", outcome.ReportPath, reportFormat, "autoshop_verify_project report", result, reportOverwrite, out ArtifactWriteRecord? artRec, out ArtifactWriteResult? artFail))
                return ProjectDiffRules.ErrorResult(artFail!.Code, pv.FullPath, artFail.Error!);
            AttachArtifactManifest(result, "verify_project", artRec!, allowInsideProject: false);
        }
        return result;
    }

    // ------------------------------------------------------------------
    // autoshop_review_project
    // ------------------------------------------------------------------

    private object HandleReviewProject(JsonElement args)
    {
        string? rawProject = GetStr(args, "projectPath");
        string? rawReport = GetStr(args, "reportPath");
        string reportFormat = (GetStr(args, "reportFormat") ?? "json").Trim().ToLowerInvariant();
        List<string> requestedRules = ReadStringListArg(args, "rules");

        PathCheckResult pv = ProjectPaths.ValidateProjectPath(rawProject, isBaseline: false);
        if (!pv.Ok) return ProjectDiffRules.ErrorResult(pv.Code, pv.FullPath, pv.Error!);

        if (reportFormat is not ("json" or "html"))
            return ProjectDiffRules.ErrorResult(ProjectToolCodes.InvalidArgument, pv.FullPath,
                $"INVALID_ARGUMENT: 'reportFormat' must be 'json' or 'html' (got '{reportFormat}').");

        bool reviewOverwrite = GetBool(args, "overwrite", defaultValue: false);
        var reportCheck = ProjectPaths.CheckOutputPath(rawReport, pv.ProjectDir, null, reviewOverwrite);
        if (!reportCheck.Ok)
            return ProjectDiffRules.ErrorResult(reportCheck.Code, pv.FullPath, reportCheck.Error!);

        var warnings = new List<string>();
        var rules = new List<string>();
        foreach (string r in requestedRules)
        {
            if (ReviewRuleIds.All.Contains(r, StringComparer.OrdinalIgnoreCase))
                rules.Add(ReviewRuleIds.All.First(a => a.Equals(r, StringComparison.OrdinalIgnoreCase)));
            else
                warnings.Add($"Unknown ruleId ignored: {r}. Valid rules: {string.Join(", ", ReviewRuleIds.All)}.");
        }
        var evaluated = rules.Count > 0 ? rules : ReviewRuleIds.All.ToList();

        DirectorySnapshot sourceBefore = pv.Kind == "hcpp"
            ? ProjectSnapshotRules.CaptureFile(pv.FullPath)
            : ProjectSnapshotRules.CaptureDirectory(pv.ProjectDir);

        ProjectModel model = LoadProjectModelIsolated(pv.FullPath, pv.Kind, warnings);
        List<ReviewFinding> findings = ProjectReviewRules.Analyze(model, rules.Count > 0 ? rules : null);

        DirectorySnapshot sourceAfter = pv.Kind == "hcpp"
            ? ProjectSnapshotRules.CaptureFile(pv.FullPath)
            : ProjectSnapshotRules.CaptureDirectory(pv.ProjectDir);
        bool sourceUnchanged = ProjectSnapshotRules.SameSourceState(sourceBefore, sourceAfter);
        if (!sourceUnchanged)
            warnings.Add("Source project changed during static review (fingerprint/mtime mismatch).");

        var outcome = new ReviewOutcome
        {
            ProjectPath = pv.FullPath,
            Findings = findings,
            RulesEvaluated = evaluated,
            Warnings = warnings,
            ReportPath = reportCheck.FullPath.Length > 0 ? reportCheck.FullPath : null,
            GeneratedAtUtc = DateTime.UtcNow,
            Architecture = model.Architecture,
            Evidence = new JsonObject
            {
                ["tool"] = "autoshop_review_project",
                ["toolVersion"] = ProjectToolCodes.ToolVersion,
                ["generatedAtUtc"] = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture),
                ["architecture"] = model.Architecture,
                ["projectKind"] = pv.Kind,
                ["fileCount"] = sourceBefore.Files.Count,
                ["sourceFingerprintBefore"] = sourceBefore.Fingerprint,
                ["sourceFingerprintAfter"] = sourceAfter.Fingerprint,
                ["sourceUnchanged"] = sourceUnchanged,
                ["projectModified"] = !sourceUnchanged,
                ["autoFixApplied"] = false,
                ["pouCount"] = model.Pous.Count,
                ["variableCount"] = model.Variables.Count,
                ["structCount"] = model.Structs.Count,
                ["enumCount"] = model.Enums.Count,
                ["axisCount"] = model.Axes.Count,
                ["folderCount"] = model.FolderMap.Count
            }
        };

        JsonObject result = ProjectReviewReport.BuildResult(outcome);
        if (outcome.ReportPath != null)
        {
            if (!TryWriteReportFile("review_project", outcome.ReportPath, reportFormat, "autoshop_review_project report", result, reviewOverwrite, out ArtifactWriteRecord? artRec, out ArtifactWriteResult? artFail))
                return ProjectDiffRules.ErrorResult(artFail!.Code, pv.FullPath, artFail.Error!);
            AttachArtifactManifest(result, "review_project", artRec!, allowInsideProject: false);
        }
        return result;
    }
}
