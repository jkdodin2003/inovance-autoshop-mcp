using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;

namespace InovanceAutoshop.Worker;

// ============================================================================
// P0-B transaction layer: safe-write wrapper for source-mutating tools plus
// prepare_edit / apply_edit / cancel_edit / restore_backup.
//
// Every source-mutating tool runs on a private staging clone; the source
// project is only touched at commit time (file-level temp+replace with a full
// backup taken first). Any unexpected file change, failed readback or failed
// commit leaves the source project unchanged or restored from backup.
// ============================================================================

public sealed unsafe partial class AutoshopEngine
{
    private sealed class TxVerificationOutcome
    {
        public bool Performed { get; set; }
        public bool Passed { get; set; } = true;
        public string Method { get; set; } = "readback";
        public string? Reason { get; set; }
        public Dictionary<string, object?> Details { get; set; } = new();
        public JsonObject? RawJson { get; set; }

        public JsonObject ToJson()
        {
            if (RawJson != null) return (JsonObject)RawJson.DeepClone();
            var o = new JsonObject
            {
                ["performed"] = Performed,
                ["passed"] = Performed && Passed,
                ["method"] = Method
            };
            if (!string.IsNullOrEmpty(Reason)) o["reason"] = Reason;
            if (Performed) o["details"] = JsonSerializer.SerializeToNode(Details, ReportJsonOptions);
            return o;
        }
    }

    // ------------------------------------------------------------------
    // Handler lookup for transactional write tools
    // ------------------------------------------------------------------

    private bool TryGetWriteHandler(string tool, out Func<JsonElement, object> handler)
    {
        switch (tool)
        {
            case "upsert_enums": handler = HandleUpsertEnums; return true;
            case "upsert_structs": handler = HandleUpsertStructs; return true;
            case "upsert_variables": handler = HandleUpsertVariables; return true;
            case "upsert_variable_data_values": handler = HandleUpsertVariableDataValues; return true;
            case "delete_variables": handler = HandleDeleteVariables; return true;
            case "write_ladder_il": handler = HandleWriteLadderIl; return true;
            case "convert_ladder_inplace": handler = HandleConvertLadderInplaceIsolated; return true;
            case "upsert_st_pou": handler = HandleUpsertStPou; return true;
            case "delete_pou": handler = HandleDeletePou; return true;
            case "rename_pou": handler = HandleRenamePou; return true;
            case "import_library": handler = HandleImportLibrary; return true;
            case "configure_motion_axes": handler = HandleConfigureMotionAxes; return true;
            case "configure_hardware": handler = HandleConfigureHardware; return true;
            default: handler = null!; return false;
        }
    }

    private object HandleConvertLadderInplaceIsolated(JsonElement args)
        => IsolatedConversionRunner.Run(AutoShopDir, args);

    private object HandleTransactionalAction(string action, JsonElement args)
    {
        if (!TryGetWriteHandler(action, out Func<JsonElement, object> handler))
            return new { ok = false, code = TransactionCodes.InvalidArgument, error = $"INVALID_ARGUMENT: '{action}' is not a transactional write tool." };
        return RunTransactionalWrite(action, args, handler);
    }

    // ------------------------------------------------------------------
    // Small JSON helpers
    // ------------------------------------------------------------------

    private static JsonArray TxStrArray(IEnumerable<string> items)
    {
        var arr = new JsonArray();
        foreach (string s in items) arr.Add(s);
        return arr;
    }

    private static JsonNode? TxToNode(object? result)
    {
        if (result == null) return null;
        if (result is JsonNode jn) return jn;
        return JsonSerializer.SerializeToNode(result, ReportJsonOptions);
    }

    private static JsonObject TxError(string code, string? message, string tool, object? extra = null)
    {
        var o = new JsonObject
        {
            ["ok"] = false,
            ["code"] = code,
            ["error"] = message ?? code,
            ["tool"] = tool,
            ["toolVersion"] = TransactionCodes.ToolVersion
        };
        if (extra != null && JsonSerializer.SerializeToNode(extra, ReportJsonOptions) is JsonObject eo)
        {
            foreach (var kv in eo.ToList())
            {
                eo.Remove(kv.Key);
                o[kv.Key] = kv.Value;
            }
        }
        return o;
    }

    private static JsonElement TxRewriteArgsForStaging(JsonElement args, string stagedProjectPath)
    {
        JsonObject node = args.ValueKind == JsonValueKind.Object
            ? JsonNode.Parse(args.GetRawText())!.AsObject()
            : new JsonObject();
        node["projectPath"] = stagedProjectPath;
        foreach (string k in new[] { "dryRun", "backupRoot", "confirm", "verify", "ttlMinutes", "planId" })
            node.Remove(k);
        // A staged .hcpp transaction must always repack the archive: with packHcpp=false the unpacked
        // "<stem>_project/" work dir would survive the staging run and could be committed as source files.
        if (stagedProjectPath.EndsWith(".hcpp", StringComparison.OrdinalIgnoreCase))
            node["packHcpp"] = true;
        using JsonDocument doc = JsonDocument.Parse(node.ToJsonString());
        return doc.RootElement.Clone();
    }

    private static JsonObject TxChangeDetail(FileChange c)
    {
        return new JsonObject
        {
            ["path"] = c.RelativePath,
            ["changeType"] = c.ChangeType,
            ["beforeSizeBytes"] = c.BeforeSizeBytes,
            ["afterSizeBytes"] = c.AfterSizeBytes,
            ["beforeSha256"] = c.BeforeSha256,
            ["afterSha256"] = c.AfterSha256
        };
    }

    private static JsonArray TxChangeDetails(IEnumerable<FileChange> changes)
    {
        var arr = new JsonArray();
        foreach (var c in changes) arr.Add(TxChangeDetail(c));
        return arr;
    }

    // ------------------------------------------------------------------
    // Verification: readback on an isolated copy of the staged project
    // ------------------------------------------------------------------

    private TxVerificationOutcome VerifyStagedProject(TransactionProjectScope scope, string stagingRoot, string stagingDir, List<string> warnings)
    {
        var outcome = new TxVerificationOutcome { Performed = true, Passed = false, Method = "readback" };
        string verifyRoot = Path.Combine(stagingRoot, "verify-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            StagingWorkspace.CopyDirectory(stagingDir, verifyRoot);
            string hcpRel = scope.StagedHcpRelativePath();
            string hcpPath = TransactionRules.EnsureStagedHcp(scope, verifyRoot);
            if (!File.Exists(hcpPath))
            {
                outcome.Reason = $"readback: staged project file not found: {hcpRel}";
                return outcome;
            }
            var ws = new ProjectWorkspaceContext
            {
                HcpPath = hcpPath,
                ProjectDir = Path.GetDirectoryName(hcpPath) ?? verifyRoot,
                ProjectName = Path.GetFileNameWithoutExtension(hcpPath),
                AutoPackHcpp = false
            };
            var vWarnings = new List<string>();
            string oldCwd = Directory.GetCurrentDirectory();
            try
            {
                ProjectModel model = ReadProjectModel(ws, vWarnings);
                var missingPous = model.Pous.Where(p => !p.Exists).Select(p => p.Name).ToList();
                outcome.Details["pouCount"] = model.Pous.Count;
                outcome.Details["variableCount"] = model.Variables.Count;
                outcome.Details["structCount"] = model.Structs.Count;
                outcome.Details["enumCount"] = model.Enums.Count;
                outcome.Details["missingRequiredFiles"] = model.MissingRequiredFiles;
                outcome.Details["missingPous"] = missingPous;
                outcome.Passed = model.MissingRequiredFiles.Count == 0 && missingPous.Count == 0;
                if (!outcome.Passed)
                    outcome.Reason = $"readback failed: {model.MissingRequiredFiles.Count} missing required file(s), {missingPous.Count} unreadable POU(s)";
            }
            finally
            {
                try { Directory.SetCurrentDirectory(oldCwd); } catch { }
            }
            if (vWarnings.Count > 0)
                warnings.AddRange(vWarnings.Take(10).Select(w => "readback: " + w));
            return outcome;
        }
        catch (Exception ex)
        {
            outcome.Passed = false;
            outcome.Reason = "readback failed: " + ex.Message;
            return outcome;
        }
        finally
        {
            StagingWorkspace.DeleteRoot(verifyRoot);
        }
    }

    // Managed-only readback for convert_ladder_inplace. The isolated conversion child already
    // verifies each converted POU after save+reopen (IL/STB/geometry). The generic readback above
    // opens a native project session in the long-lived parent worker, which leaks native memory and
    // handles on every call (measured +25..35 MB / +9 handles per call on 4.12.0.3); keep the parent
    // check managed-only (hcp XML + required files present on disk) so repeated conversions stay flat.
    private TxVerificationOutcome VerifyStagedConvertProjectManaged(
        TransactionProjectScope scope, string stagingRoot, string stagingDir, List<string> warnings)
    {
        var outcome = new TxVerificationOutcome { Performed = true, Passed = false, Method = "managed-readback" };
        string? tempExtract = null;
        try
        {
            string hcpRel = scope.StagedHcpRelativePath();
            string hcpPath = Path.Combine(stagingDir, hcpRel.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(hcpPath) && scope.Kind == "hcpp")
            {
                string archive = Path.Combine(stagingDir, scope.HcppFileName);
                if (!File.Exists(archive))
                {
                    outcome.Reason = $"managed-readback: staged archive not found: {scope.HcppFileName}";
                    return outcome;
                }
                tempExtract = Path.Combine(stagingRoot, "verify-managed-" + Guid.NewGuid().ToString("N")[..8]);
                HcppContainer.Unpack(archive, tempExtract, out string? mainHcp, out _, out _);
                if (!string.IsNullOrEmpty(mainHcp) && File.Exists(mainHcp))
                {
                    hcpPath = mainHcp;
                }
                else
                {
                    string? anyHcp = Directory.Exists(tempExtract)
                        ? Directory.GetFiles(tempExtract, "*.hcp", SearchOption.TopDirectoryOnly).FirstOrDefault()
                        : null;
                    if (anyHcp != null) hcpPath = anyHcp;
                }
            }
            if (!File.Exists(hcpPath))
            {
                outcome.Reason = $"managed-readback: staged project file not found: {hcpRel}";
                return outcome;
            }
            string projectDir = Path.GetDirectoryName(hcpPath) ?? stagingDir;
            XDocument doc = HcpProjectXml.LoadHcp(hcpPath);
            var fileRecords = HcpProjectXml.GetFileRecords(doc);
            string[] requiredExts = { ".LD", ".ST", ".FB", ".FC", ".stru", ".enum", ".gvt", ".fbi", ".fci" };
            var missing = new List<string>();
            foreach (HcpFileRecord rec in fileRecords)
            {
                string ext = Path.GetExtension(rec.FileName);
                if (requiredExts.Contains(ext, StringComparer.OrdinalIgnoreCase) &&
                    !File.Exists(Path.Combine(projectDir, rec.FileName)))
                {
                    missing.Add(rec.FileName);
                }
            }
            outcome.Details["hcpFileRecordCount"] = fileRecords.Count;
            outcome.Details["missingRequiredFiles"] = missing;
            outcome.Details["nativeSessionUsed"] = false;
            outcome.Passed = missing.Count == 0;
            if (!outcome.Passed)
                outcome.Reason = $"managed-readback failed: {missing.Count} missing required file(s)";
            return outcome;
        }
        catch (Exception ex)
        {
            outcome.Passed = false;
            outcome.Reason = "managed-readback failed: " + ex.Message;
            return outcome;
        }
        finally
        {
            if (tempExtract != null)
            {
                try { StagingWorkspace.DeleteRoot(tempExtract); } catch { }
            }
        }
    }

    // ------------------------------------------------------------------
    // Optional native compile verification and semantic diff
    // ------------------------------------------------------------------

    private sealed class TxSemanticDiffOutcome
    {
        public bool Available { get; set; }
        public string? Reason { get; set; }
        public JsonArray Changes { get; set; } = new();

        public JsonObject ToJson()
        {
            var o = new JsonObject
            {
                ["available"] = Available,
                ["changeCount"] = Changes.Count,
                ["changes"] = Changes.DeepClone()
            };
            if (!string.IsNullOrEmpty(Reason)) o["reason"] = Reason;
            return o;
        }
    }

    private static JsonArray TxSemanticChangesToJson(List<SemanticChange> changes)
    {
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
        return arr;
    }

    // Baseline model is read from an isolated copy of the source project; the staged model is read
    // from an isolated copy of the staging clone. The source project is never opened for writing.
    private TxSemanticDiffOutcome ComputeStagedSemanticDiff(TransactionProjectScope scope, string stagingRoot, string stagingDir, List<string> warnings)
    {
        var outcome = new TxSemanticDiffOutcome();
        string semRoot = Path.Combine(stagingRoot, "sem-" + Guid.NewGuid().ToString("N")[..8]);
        string oldCwd = Directory.GetCurrentDirectory();
        try
        {
            var readWarnings = new List<string>();
            ProjectModel baselineModel = LoadProjectModelIsolated(scope.InputPath, scope.Kind, readWarnings);
            StagingWorkspace.CopyDirectory(stagingDir, semRoot);
            string hcpRel = scope.StagedHcpRelativePath();
            string hcpPath = TransactionRules.EnsureStagedHcp(scope, semRoot);
            if (!File.Exists(hcpPath))
            {
                outcome.Reason = $"staged project file not found: {hcpRel}";
                return outcome;
            }
            var sws = new ProjectWorkspaceContext
            {
                HcpPath = hcpPath,
                ProjectDir = Path.GetDirectoryName(hcpPath) ?? semRoot,
                ProjectName = Path.GetFileNameWithoutExtension(hcpPath),
                AutoPackHcpp = false
            };
            ProjectModel stagedModel = ReadProjectModel(sws, readWarnings);
            List<SemanticChange> changes = SemanticDiffEngine.Compare(
                SemanticSnapshotBuilder.FromModel(baselineModel),
                SemanticSnapshotBuilder.FromModel(stagedModel),
                null);
            outcome.Changes = TxSemanticChangesToJson(changes);
            outcome.Available = true;
            if (readWarnings.Count > 0)
                warnings.AddRange(readWarnings.Take(10).Select(w => "semanticDiff: " + w));
            return outcome;
        }
        catch (Exception ex)
        {
            outcome.Available = false;
            outcome.Reason = "semantic diff unavailable: " + ex.Message;
            warnings.Add("semanticDiff: " + ex.Message);
            return outcome;
        }
        finally
        {
            try { Directory.SetCurrentDirectory(oldCwd); } catch { }
            StagingWorkspace.DeleteRoot(semRoot);
        }
    }

    // Runs the real headless native compiler on an isolated copy of the staged project.
    private JsonObject TxCompileStaged(TransactionProjectScope scope, string stagingRoot, string stagingDir, List<string> warnings)
    {
        string compRoot = Path.Combine(stagingRoot, "compile-" + Guid.NewGuid().ToString("N")[..8]);
        string oldCwd = Directory.GetCurrentDirectory();
        try
        {
            StagingWorkspace.CopyDirectory(stagingDir, compRoot);
            string hcpRel = scope.StagedHcpRelativePath();
            string hcpPath = TransactionRules.EnsureStagedHcp(scope, compRoot);
            if (!File.Exists(hcpPath))
            {
                return new JsonObject
                {
                    ["attempted"] = true,
                    ["passed"] = false,
                    ["ok"] = false,
                    ["reason"] = $"staged project file not found: {hcpRel}"
                };
            }
            var cws = new ProjectWorkspaceContext
            {
                HcpPath = hcpPath,
                ProjectDir = Path.GetDirectoryName(hcpPath) ?? compRoot,
                ProjectName = Path.GetFileNameWithoutExtension(hcpPath),
                AutoPackHcpp = false
            };
            object compileRes = RunNativeCompileCore(cws);
            JsonObject? node = JsonSerializer.SerializeToNode(compileRes, Program.WireJson) as JsonObject;
            bool cOk = node?["ok"]?.GetValue<bool>() == true;
            int errorCount = node?["errorCount"]?.GetValue<int>() ?? -1;
            bool passed = cOk && errorCount == 0;
            var diagArr = new JsonArray();
            int diagTotal = 0;
            if (node?["diagnostics"] is JsonArray diags)
            {
                diagTotal = diags.Count;
                int n = 0;
                foreach (JsonNode? d in diags)
                {
                    if (n++ >= 30) break;
                    diagArr.Add(d?.DeepClone());
                }
            }
            return new JsonObject
            {
                ["attempted"] = true,
                ["passed"] = passed,
                ["ok"] = cOk,
                ["errorCount"] = errorCount,
                ["warningCount"] = node?["warningCount"]?.GetValue<int>() ?? 0,
                ["compileCompleted"] = node?["compileCompleted"]?.GetValue<bool>() ?? false,
                ["elapsedMs"] = node?["elapsedMs"]?.GetValue<long>() ?? 0,
                ["summary"] = node?["summary"]?.ToString() ?? "",
                ["diagnosticCount"] = diagTotal,
                ["diagnostics"] = diagArr
            };
        }
        catch (Exception ex)
        {
            return new JsonObject
            {
                ["attempted"] = true,
                ["passed"] = false,
                ["ok"] = false,
                ["errorCount"] = -1,
                ["reason"] = "native compilation could not be executed: " + ex.Message
            };
        }
        finally
        {
            try { Directory.SetCurrentDirectory(oldCwd); } catch { }
            StagingWorkspace.DeleteRoot(compRoot);
        }
    }

    // Raw child action for IsolatedTxNativeRunner: performs the requested native verification /
    // semantic diff / compile tasks on the copies prepared by the parent, then exits so the OS
    // reclaims native AutoShop objects and handles.
    private object HandleTxNativeTasksChild(JsonElement args)
    {
        string scopeInputPath = GetStr(args, "scopeInputPath") ?? "";
        string scopeKind = GetStr(args, "scopeKind") ?? "";
        string stagingRoot = GetStr(args, "stagingRoot") ?? "";
        string stagingDir = GetStr(args, "stagingDir") ?? "";
        if (string.IsNullOrWhiteSpace(scopeInputPath) || string.IsNullOrWhiteSpace(scopeKind) ||
            string.IsNullOrWhiteSpace(stagingRoot) || string.IsNullOrWhiteSpace(stagingDir))
        {
            return new JsonObject
            {
                ["ok"] = false,
                ["error"] = "isolated native-task child requires scopeInputPath, scopeKind, stagingRoot and stagingDir"
            };
        }
        var scope = new TransactionProjectScope
        {
            InputPath = scopeInputPath,
            Kind = scopeKind,
            HcpFileName = GetStr(args, "scopeHcpFileName") ?? "",
            HcppFileName = GetStr(args, "scopeHcppFileName") ?? "",
            ScopePrefix = GetStr(args, "scopePrefix") ?? ""
        };
        bool verifyTask = GetBool(args, "verify", false);
        bool compileTask = GetBool(args, "compile", false);
        bool semanticTask = GetBool(args, "semantic", false);
        var warnings = new List<string>();
        var res = new JsonObject { ["ok"] = true };
        if (verifyTask)
        {
            TxVerificationOutcome ver = VerifyStagedProject(scope, stagingRoot, stagingDir, warnings);
            if (ver.Passed && compileTask)
            {
                JsonObject comp = TxCompileStaged(scope, stagingRoot, stagingDir, warnings);
                bool compPassed = comp["passed"]?.GetValue<bool>() == true;
                ver.Performed = true;
                ver.Method = "readback+compile";
                ver.Details["compile"] = comp;
                if (!compPassed)
                {
                    ver.Passed = false;
                    string? reason = comp["reason"]?.ToString();
                    ver.Reason = string.IsNullOrEmpty(reason)
                        ? $"native compile failed: ok={comp["ok"]}, errorCount={comp["errorCount"]}"
                        : reason;
                }
            }
            res["verification"] = ver.ToJson();
            if (ver.Passed && semanticTask)
                res["semantic"] = ComputeStagedSemanticDiff(scope, stagingRoot, stagingDir, warnings).ToJson();
        }
        else
        {
            bool compilePassed = true;
            if (compileTask)
            {
                JsonObject comp = TxCompileStaged(scope, stagingRoot, stagingDir, warnings);
                res["compilation"] = comp;
                compilePassed = comp["passed"]?.GetValue<bool>() == true;
            }
            if (semanticTask && compilePassed)
                res["semantic"] = ComputeStagedSemanticDiff(scope, stagingRoot, stagingDir, warnings).ToJson();
        }
        res["warnings"] = TxStrArray(warnings);
        return res;
    }

    private static TxVerificationOutcome TxVerificationOutcomeFromJson(JsonObject o)
    {
        var v = new TxVerificationOutcome
        {
            Performed = o["performed"]?.GetValue<bool>() ?? false,
            Passed = o["passed"]?.GetValue<bool>() ?? false,
            Method = o["method"]?.GetValue<string>() ?? "readback",
            Reason = o["reason"]?.GetValue<string>(),
            RawJson = (JsonObject)o.DeepClone()
        };
        if (o["details"] is JsonObject details)
        {
            foreach (var kv in details)
                v.Details[kv.Key] = kv.Value?.DeepClone();
        }
        return v;
    }

    private static TxSemanticDiffOutcome TxSemanticDiffOutcomeFromJson(JsonObject o) => new()
    {
        Available = o["available"]?.GetValue<bool>() ?? false,
        Reason = o["reason"]?.GetValue<string>(),
        Changes = o["changes"] is JsonArray arr ? (JsonArray)arr.DeepClone() : new JsonArray()
    };

    // Readback (optional, default) + native compile (optional, default off) + semantic diff (optional)
    // on staged copies. Native operations run in IsolatedTxNativeRunner's one-shot child so the
    // long-lived parent worker stays flat across repeated prepare_edit/apply_edit calls.
    // Plans that consist only of convert_ladder_inplace keep the parent managed-only readback
    // (the isolated conversion child already verified each converted POU) and skip semantic diff.
    private (TxVerificationOutcome Ver, TxSemanticDiffOutcome? Semantic) TxRunStagedNativeTasks(
        TransactionProjectScope scope,
        string stagingRoot,
        string stagingDir,
        bool verify,
        bool compile,
        bool wantSemantic,
        List<string> warnings,
        bool useManagedConvertReadback)
    {
        var ver = new TxVerificationOutcome { Performed = false, Passed = true, Method = "readback" };
        TxSemanticDiffOutcome? sem = null;
        if (verify && useManagedConvertReadback)
            ver = VerifyStagedConvertProjectManaged(scope, stagingRoot, stagingDir, warnings);
        if (wantSemantic && useManagedConvertReadback)
        {
            sem = new TxSemanticDiffOutcome
            {
                Available = false,
                Reason = "skipped for convert-only plan: the isolated conversion child already verified each POU; native semantic diff is not opened in the long-lived worker to avoid native session leaks"
            };
        }

        bool needNativeVerify = verify && !useManagedConvertReadback;
        bool needSemantic = wantSemantic && !useManagedConvertReadback;
        if (!needNativeVerify && !compile && !needSemantic)
            return (ver, sem);

        var argsObj = new JsonObject
        {
            ["scopeInputPath"] = scope.InputPath,
            ["scopeKind"] = scope.Kind,
            ["scopeHcpFileName"] = scope.HcpFileName,
            ["scopeHcppFileName"] = scope.HcppFileName,
            ["scopePrefix"] = scope.ScopePrefix,
            ["stagingRoot"] = stagingRoot,
            ["stagingDir"] = stagingDir,
            ["verify"] = needNativeVerify,
            ["compile"] = compile,
            ["semantic"] = needSemantic
        };
        using var argsDoc = JsonDocument.Parse(argsObj.ToJsonString());
        JsonObject res = IsolatedTxNativeRunner.Run(AutoShopDir, argsDoc.RootElement.Clone());
        bool resOk = res["ok"]?.GetValue<bool>() == true;
        if (!resOk)
        {
            string code = res["code"]?.GetValue<string>() ?? "E_TX_NATIVE_WORKER_FAILED";
            string err = res["error"]?.GetValue<string>() ?? "isolated native-task worker failed";
            string msg = $"{code}: {err}";
            if (needNativeVerify)
            {
                ver = new TxVerificationOutcome { Performed = true, Passed = false, Method = "readback", Reason = msg };
            }
            else if (compile)
            {
                ver.Performed = true;
                ver.Method = verify ? "readback+compile" : "compile";
                ver.Passed = false;
                ver.Reason = msg;
            }
            if (needSemantic)
            {
                sem = new TxSemanticDiffOutcome { Available = false, Reason = "semantic diff unavailable: " + msg };
                warnings.Add("semanticDiff: " + msg);
            }
            return (ver, sem);
        }

        if (res["warnings"] is JsonArray childWarnings)
        {
            foreach (JsonNode? w in childWarnings)
            {
                if (w?.GetValue<string>() is { Length: > 0 } ws) warnings.Add(ws);
            }
        }

        if (needNativeVerify)
        {
            if (res["verification"] is JsonObject vnode)
                ver = TxVerificationOutcomeFromJson(vnode);
            else
                ver = new TxVerificationOutcome { Performed = true, Passed = false, Method = "readback", Reason = "isolated native-task worker returned no verification node" };
        }
        else if (compile)
        {
            JsonObject comp = res["compilation"] is JsonObject cn
                ? (JsonObject)cn.DeepClone()
                : new JsonObject { ["attempted"] = true, ["passed"] = false, ["ok"] = false, ["reason"] = "isolated native-task worker returned no compilation node" };
            bool compPassed = comp["passed"]?.GetValue<bool>() == true;
            ver.Performed = true;
            ver.Method = verify ? "readback+compile" : "compile";
            ver.Details["compile"] = comp;
            if (!compPassed)
            {
                ver.Passed = false;
                string? reason = comp["reason"]?.ToString();
                ver.Reason = string.IsNullOrEmpty(reason)
                    ? $"native compile failed: ok={comp["ok"]}, errorCount={comp["errorCount"]}"
                    : reason;
            }
        }

        if (needSemantic)
        {
            sem = res["semantic"] is JsonObject sn
                ? TxSemanticDiffOutcomeFromJson(sn)
                : new TxSemanticDiffOutcome { Available = false, Reason = "semantic diff unavailable: isolated native-task worker returned no semantic node" };
        }
        return (ver, sem);
    }

    private static JsonObject TxPlanSemanticChangesJson(TransactionPlan plan)
    {
        JsonArray arr = new();
        if (!string.IsNullOrWhiteSpace(plan.SemanticChangesJson))
        {
            try { arr = JsonNode.Parse(plan.SemanticChangesJson!) as JsonArray ?? new JsonArray(); }
            catch { arr = new JsonArray(); }
        }
        return new JsonObject
        {
            ["available"] = !string.IsNullOrWhiteSpace(plan.SemanticChangesJson),
            ["changeCount"] = arr.Count,
            ["changes"] = arr,
            ["source"] = "plan"
        };
    }

    private static JsonObject? TxCompilationFromVerification(TxVerificationOutcome ver)
    {
        if (ver.Details.TryGetValue("compile", out object? comp) && comp is JsonObject jo)
            return (JsonObject)jo.DeepClone();
        return null;
    }

    // ------------------------------------------------------------------
    // Transaction result builders
    // ------------------------------------------------------------------

    private JsonObject BuildTxSummary(
        string tool,
        bool dryRun,
        bool applied,
        BackupManifest? backup,
        DirectorySnapshot baseline,
        DirectorySnapshot after,
        FileDiff diff,
        TransactionRules.ChangeClassification cls,
        TxVerificationOutcome ver,
        CommitResult? commit,
        JsonObject? rollback,
        string? planId = null)
    {
        var tx = new JsonObject
        {
            ["tool"] = tool,
            ["toolVersion"] = TransactionCodes.ToolVersion,
            ["writeMode"] = WriteToolCatalog.IsSourceMutator(tool) ? WriteToolCatalog.Get(tool).WriteMode : "sourceMutation",
            ["dryRun"] = dryRun,
            ["applied"] = applied,
            ["sourceUntouched"] = !applied,
            ["planId"] = planId,
            ["backupId"] = backup?.BackupId,
            ["backupPath"] = backup?.BackupPath,
            ["rollbackAvailable"] = backup != null,
            ["baselineFingerprint"] = baseline.Fingerprint,
            ["beforeSha256"] = baseline.Fingerprint,
            ["afterFingerprint"] = after.Fingerprint,
            ["afterSha256"] = after.Fingerprint,
            ["baselineFileCount"] = baseline.Files.Count,
            ["changedFiles"] = TxStrArray(cls.All.Select(c => c.RelativePath)),
            ["sourceFilesChanged"] = TxStrArray(cls.SourceChanged.Select(c => c.RelativePath)),
            ["artifactsCreated"] = TxStrArray(cls.ArtifactsCreated.Select(c => c.RelativePath)),
            ["artifactsOverwritten"] = TxStrArray(cls.ArtifactsOverwritten.Select(c => c.RelativePath)),
            ["artifactsDeleted"] = TxStrArray(cls.ArtifactsDeleted.Select(c => c.RelativePath)),
            ["unexpectedChanges"] = new JsonArray(),
            ["changes"] = TxChangeDetails(cls.All),
            ["verification"] = ver.ToJson(),
            ["rollback"] = rollback != null
                ? rollback.DeepClone()
                : new JsonObject
                {
                    ["performed"] = false,
                    ["rolledBack"] = false,
                    ["rollbackFailed"] = false
                }
        };
        if (commit != null)
        {
            tx["commit"] = new JsonObject
            {
                ["ok"] = commit.Ok,
                ["appliedFiles"] = TxStrArray(commit.AppliedFiles)
            };
        }
        return tx;
    }

    private JsonObject TxUnexpected(string tool, TransactionRules.ChangeClassification cls, DirectorySnapshot baseline, TransactionProjectScope scope)
    {
        return TxError(TransactionCodes.UnexpectedSourceMutation,
            $"UNEXPECTED_SOURCE_MUTATION: '{tool}' changed {cls.Unexpected.Count} file(s) outside its declared write scope ({string.Join(", ", cls.Unexpected.Select(c => c.RelativePath).Take(8))}{(cls.Unexpected.Count > 8 ? ", ..." : "")}). Nothing was committed; the source project is unchanged.",
            tool,
            new
            {
                applied = false,
                committed = false,
                sourceUntouched = true,
                baselineFingerprint = baseline.Fingerprint,
                unexpectedChanges = cls.Unexpected.Select(c => new { path = c.RelativePath, changeType = c.ChangeType, beforeSizeBytes = c.BeforeSizeBytes, afterSizeBytes = c.AfterSizeBytes, beforeSha256 = c.BeforeSha256, afterSha256 = c.AfterSha256 }),
                unexpectedChangeDetails = cls.Unexpected,
                declaredChanges = cls.All.Where(c => !cls.Unexpected.Contains(c)).Select(c => c.RelativePath)
            });
    }

    private JsonObject TxVerificationFailed(string tool, TxVerificationOutcome ver, TransactionRules.ChangeClassification cls)
    {
        return TxError(TransactionCodes.VerificationFailed,
            $"VERIFICATION_FAILED: staged verification failed ({ver.Reason}); nothing was committed to the source project (auto-rollback: source untouched).",
            tool,
            new
            {
                applied = false,
                sourceUntouched = true,
                rolledBack = true,
                rollbackFailed = false,
                verification = ver.ToJson(),
                compilation = TxCompilationFromVerification(ver),
                changes = cls.All.Select(c => new { path = c.RelativePath, changeType = c.ChangeType, beforeSha256 = c.BeforeSha256, afterSha256 = c.AfterSha256 })
            });
    }

    private static JsonObject TxAttachTransaction(JsonNode? resultNode, JsonObject tx)
    {
        JsonObject root;
        if (resultNode is JsonObject jo)
        {
            root = jo;
        }
        else
        {
            root = new JsonObject { ["ok"] = true, ["result"] = resultNode };
        }
        root["transaction"] = tx;
        // Convenience aliases at top level (task book §3.3: return backup path and rollbackAvailable).
        foreach (string key in new[] { "applied", "dryRun", "sourceUntouched", "backupId", "backupPath", "rollbackAvailable", "changedFiles", "sourceFilesChanged", "baselineFingerprint", "afterFingerprint", "beforeSha256", "afterSha256", "commitLogPath", "verification" })
        {
            if (tx[key] != null) root[key] = tx[key]!.DeepClone();
        }
        return root;
    }

    // ------------------------------------------------------------------
    // Direct write tool wrapper: handler(args) -> run on staging -> commit
    // ------------------------------------------------------------------

    private static string[] TxLockProbeFiles(TransactionProjectScope scope)
    {
        var probe = new List<string>();
        if (!string.IsNullOrWhiteSpace(scope.InputPath) && File.Exists(scope.InputPath))
            probe.Add(scope.InputPath);
        if (scope.Kind != "hcpp" && !string.IsNullOrWhiteSpace(scope.HcpFileName))
        {
            string hcp = Path.Combine(scope.RootDir, scope.HcpFileName);
            if (File.Exists(hcp)) probe.Add(hcp);
        }
        else if (scope.Kind == "hcpp")
        {
            string relHcp = scope.StagedHcpRelativePath().Replace('/', Path.DirectorySeparatorChar);
            string hcp = Path.Combine(scope.RootDir, relHcp);
            if (File.Exists(hcp)) probe.Add(hcp);
        }
        return probe.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private object RunTransactionalWrite(string tool, JsonElement args, Func<JsonElement, object> handler)
    {
        var store = new TransactionStore();
        try
        {
            WriteToolMeta meta = WriteToolCatalog.Get(tool);
            string rawProject = GetStr(args, "projectPath") ?? "";
            TransactionProjectScope scope = TransactionScopeRules.Resolve(rawProject);
            bool dryRun = GetBool(args, "dryRun", defaultValue: false);
            bool confirm = LegacyCompatPolicy.ResolveConfirm(
                tool, LegacyCompatPolicy.ParseConfirmArgument(args), LegacyCompatPolicy.IsConfirmCompatEnabled());
            bool verify = GetBool(args, "verify", defaultValue: true);

            if (meta.RequiresConfirm && !confirm && !dryRun)
                throw new TransactionException(TransactionCodes.ConfirmRequired,
                    $"CONFIRM_REQUIRED: '{tool}' is a destructive write tool (deletes/overwrites project content). Re-run with confirm=true, or use dryRun=true to preview without changing the source project.");

            string backupRoot = store.ResolveBackupRoot(GetStr(args, "backupRoot"), scope.RootDir);
            ProjectWriteLock? writeLock = ProjectWriteLock.TryAcquireEx(store.LocksDir, scope.RootDir, "write:" + tool, TxLockProbeFiles(scope), out string? lockError, out string? lockErrorCode);
            if (writeLock == null)
                throw new TransactionException(lockErrorCode ?? TransactionCodes.ProjectLocked, lockError ?? "PROJECT_LOCKED: project is locked by another write transaction.");

            try
            {
                DirectorySnapshot baseline = TransactionRules.CaptureScope(scope, scope.RootDir);
                string stagingRoot = StagingWorkspace.CreateRoot();
                try
                {
                    string stagingDir = StagingWorkspace.CloneScope(scope, stagingRoot);
                    string stagedProjectPath = scope.StagedProjectPath(stagingDir);
                    JsonElement stagedArgs = TxRewriteArgsForStaging(args, stagedProjectPath);

                    JsonNode? resultNode;
                    var warnings = new List<string>();
                    try
                    {
                        object inner = handler(stagedArgs);
                        resultNode = TxToNode(inner);
                    }
                    catch (ToolErrorException tee)
                    {
                        return TxError(tee.Code, tee.Message, tool,
                            new
                            {
                                applied = false,
                                sourceUntouched = true,
                                rolledBack = true,
                                rollbackFailed = false,
                                baselineFingerprint = baseline.Fingerprint
                            });
                    }
                    catch (Exception ex)
                    {
                        return TxError(TransactionCodes.ApplyFailedRolledBack,
                            $"APPLY_FAILED_ROLLED_BACK: '{tool}' failed before commit: {ex.Message}. No source file was modified.",
                            tool,
                            new
                            {
                                applied = false,
                                sourceUntouched = true,
                                rolledBack = true,
                                rollbackFailed = false,
                                baselineFingerprint = baseline.Fingerprint
                            });
                    }

                    bool innerOk = resultNode is JsonObject rj && rj["ok"] is JsonValue v && v.TryGetValue<bool>(out bool b) && b;
                    if (!innerOk)
                    {
                        // The tool reported a business failure (not found, invalid input...). Source was never touched.
                        var failTx = new JsonObject
                        {
                            ["tool"] = tool,
                            ["dryRun"] = dryRun,
                            ["applied"] = false,
                            ["sourceUntouched"] = true,
                            ["rolledBack"] = true,
                            ["rollbackFailed"] = false,
                            ["baselineFingerprint"] = baseline.Fingerprint,
                            ["afterFingerprint"] = baseline.Fingerprint
                        };
                        if (resultNode is JsonObject fo)
                        {
                            fo["transaction"] = failTx;
                            return fo;
                        }
                        return TxError(TransactionCodes.ApplyFailedRolledBack, $"'{tool}' returned a non-ok result; nothing was committed.", tool, new { result = resultNode, transaction = failTx });
                    }

                    TransactionRules.DropTransientHcppWorkDir(scope, stagingDir, baseline);
                    DirectorySnapshot staged = TransactionRules.CaptureScope(scope, stagingDir);
                    FileDiff diff = ProjectSnapshotRules.Diff(baseline, staged);
                    TransactionRules.ChangeClassification cls = TransactionRules.Classify(diff, meta.AllowedSourceGlobs, meta.AllowedArtifactGlobs);
                    if (cls.HasUnexpected) return TxUnexpected(tool, cls, baseline, scope);

                    TxVerificationOutcome ver = new() { Performed = false, Passed = true, Method = "readback" };
                    if (verify)
                    {
                        ver = tool == "convert_ladder_inplace"
                            ? VerifyStagedConvertProjectManaged(scope, stagingRoot, stagingDir, warnings)
                            : VerifyStagedProject(scope, stagingRoot, stagingDir, warnings);
                        if (!ver.Passed) return TxVerificationFailed(tool, ver, cls);
                    }

                    if (dryRun)
                    {
                        JsonObject txDry = BuildTxSummary(tool, dryRun: true, applied: false, backup: null, baseline, staged, diff, cls, ver, null, null);
                        txDry["warnings"] = TxStrArray(warnings);
                        return TxAttachTransaction(resultNode, txDry);
                    }

                    if (!diff.HasChanges)
                    {
                        JsonObject txNoop = BuildTxSummary(tool, dryRun: false, applied: false, backup: null, baseline, baseline, diff, cls, ver, null, null);
                        txNoop["note"] = "no changes produced by the tool; nothing was committed and no backup was created";
                        txNoop["warnings"] = TxStrArray(warnings);
                        return TxAttachTransaction(resultNode, txNoop);
                    }

                    BackupManifest backup = ProjectBackupStore.Create(backupRoot, scope.RootDir, scope.MatchesScope, "pre-" + tool, tool);
                    CommitResult commit = TransactionCommitter.Commit(scope, stagingDir, scope.RootDir, backup.BackupPath, baseline, diff, null);
                    if (!commit.Ok)
                    {
                        string code = commit.RollbackFailed ? TransactionCodes.ApplyFailedRollbackFailed : TransactionCodes.ApplyFailedRolledBack;
                        return TxError(code,
                            $"{code}: commit of '{tool}' failed at {commit.FailedStep} '{commit.FailedFile}': {commit.Error}. Rollback {(commit.RollbackFailed ? "FAILED - manual recovery required" : "succeeded - source restored to baseline")}.",
                            tool,
                            new
                            {
                                applied = false,
                                committed = false,
                                rolledBack = commit.RolledBack,
                                rollbackFailed = commit.RollbackFailed,
                                failedStep = commit.FailedStep,
                                failedFile = commit.FailedFile,
                                backupId = backup.BackupId,
                                backupPath = backup.BackupPath,
                                baselineFingerprint = baseline.Fingerprint,
                                appliedFiles = commit.AppliedFiles
                            });
                    }

                    DirectorySnapshot after = TransactionRules.CaptureScope(scope, scope.RootDir);
                    var commitLog = new
                    {
                        kind = "direct-commit",
                        tool,
                        projectPath = scope.InputPath,
                        projectDir = scope.RootDir,
                        backupId = backup.BackupId,
                        backupPath = backup.BackupPath,
                        baselineFingerprint = baseline.Fingerprint,
                        afterFingerprint = after.Fingerprint,
                        changedFiles = cls.All.Select(c => c.RelativePath),
                        sourceFilesChanged = cls.SourceChanged.Select(c => c.RelativePath),
                        committedUtc = DateTime.UtcNow.ToString("o")
                    };
                    string commitLogPath = store.WriteCommitLog("commit", commitLog);
                    JsonObject txOk = BuildTxSummary(tool, dryRun: false, applied: true, backup, baseline, after, diff, cls, ver, commit, null);
                    txOk["commitLogPath"] = commitLogPath;
                    txOk["warnings"] = TxStrArray(warnings);
                    return TxAttachTransaction(resultNode, txOk);
                }
                finally
                {
                    StagingWorkspace.DeleteRoot(stagingRoot);
                }
            }
            finally
            {
                writeLock.Dispose();
            }
        }
        catch (TransactionException tex)
        {
            return TxError(tex.Code, tex.Message, tool);
        }
        catch (Exception ex)
        {
            return TxError(TransactionCodes.InternalError, $"INTERNAL_ERROR: {ex.Message}", tool);
        }
    }

    // ------------------------------------------------------------------
    // prepare_edit
    // ------------------------------------------------------------------

    // Raw child action for IsolatedTxNativeRunner.RunOps: replays the transaction's staged write
    // operations in a one-shot child so handlers that open native AutoShop sessions (for example
    // upsert_variables/upsert_structs/upsert_st_pou) do not leak into the long-lived worker.
    private object HandleTxOpsChild(JsonElement args)
    {
        string stagingDir = GetStr(args, "stagingDir") ?? "";
        string scopeKind = GetStr(args, "scopeKind") ?? "";
        if (string.IsNullOrWhiteSpace(stagingDir) || string.IsNullOrWhiteSpace(scopeKind) ||
            !args.TryGetProperty("ops", out JsonElement opsEl) || opsEl.ValueKind != JsonValueKind.Array)
        {
            return new JsonObject
            {
                ["ok"] = false,
                ["operationsOk"] = false,
                ["error"] = "isolated tx ops child requires stagingDir, scopeKind and ops array"
            };
        }
        var scope = new TransactionProjectScope
        {
            Kind = scopeKind,
            HcpFileName = GetStr(args, "scopeHcpFileName") ?? "",
            HcppFileName = GetStr(args, "scopeHcppFileName") ?? "",
            ScopePrefix = GetStr(args, "scopePrefix") ?? "",
            InputPath = GetStr(args, "scopeInputPath") ?? "",
            RootDir = GetStr(args, "scopeRootDir") ?? ""
        };
        var planOps = new List<PlanOperation>();
        foreach (JsonElement opEl in opsEl.EnumerateArray())
        {
            string tool = GetStr(opEl, "tool") ?? "";
            string argsJson = GetStr(opEl, "argsJson") ?? "";
            planOps.Add(new PlanOperation { Tool = tool, ArgsJson = argsJson });
        }
        var results = new List<JsonNode?>();
        bool ok = TxRunOperationList(planOps, scope, stagingDir, results, out int failedIndex, out string error);
        var res = new JsonObject
        {
            ["ok"] = true,
            ["operationsOk"] = ok,
            ["failedIndex"] = failedIndex,
            ["error"] = error
        };
        var resultArr = new JsonArray();
        foreach (JsonNode? node in results) resultArr.Add(node?.DeepClone());
        res["results"] = resultArr;
        return res;
    }

    private bool TxRunOperationListIsolated(List<PlanOperation> ops, TransactionProjectScope scope, string stagingRoot, string stagingDir, List<JsonNode?> results, out int failedIndex, out string error)
    {
        failedIndex = -1;
        error = "";
        var opsArr = new JsonArray();
        foreach (PlanOperation op in ops)
            opsArr.Add(new JsonObject { ["tool"] = op.Tool, ["argsJson"] = op.ArgsJson });
        var argsObj = new JsonObject
        {
            ["scopeInputPath"] = scope.InputPath,
            ["scopeRootDir"] = scope.RootDir,
            ["scopeKind"] = scope.Kind,
            ["scopeHcpFileName"] = scope.HcpFileName,
            ["scopeHcppFileName"] = scope.HcppFileName,
            ["scopePrefix"] = scope.ScopePrefix,
            ["stagingRoot"] = stagingRoot,
            ["stagingDir"] = stagingDir,
            ["ops"] = opsArr
        };
        using var argsDoc = JsonDocument.Parse(argsObj.ToJsonString());
        JsonObject res = IsolatedTxNativeRunner.RunOps(AutoShopDir, argsDoc.RootElement.Clone());
        bool runnerOk = res["ok"]?.GetValue<bool>() == true;
        if (!runnerOk)
        {
            string code = res["code"]?.GetValue<string>() ?? "E_TX_OPS_WORKER_FAILED";
            string err = res["error"]?.GetValue<string>() ?? "isolated tx ops worker failed";
            error = $"{code}: {err}";
            return false;
        }
        if (res["results"] is JsonArray resultArr)
        {
            foreach (JsonNode? n in resultArr) results.Add(n?.DeepClone());
        }
        bool operationsOk = res["operationsOk"]?.GetValue<bool>() == true;
        if (!operationsOk)
        {
            failedIndex = res["failedIndex"]?.GetValue<int>() ?? -1;
            error = res["error"]?.GetValue<string>() ?? "isolated operation replay failed";
            return false;
        }
        return true;
    }

    private bool TxRunOperationList(List<PlanOperation> ops, TransactionProjectScope scope, string stagingDir, List<JsonNode?> results, out int failedIndex, out string error)
    {
        failedIndex = -1;
        error = "";
        string stagedProjectPath = scope.StagedProjectPath(stagingDir);
        for (int i = 0; i < ops.Count; i++)
        {
            PlanOperation op = ops[i];
            if (!TryGetWriteHandler(op.Tool, out Func<JsonElement, object> handler))
            {
                failedIndex = i;
                error = $"unknown write tool '{op.Tool}'";
                return false;
            }
            JsonObject? opArgs;
            try { opArgs = JsonNode.Parse(op.ArgsJson)?.AsObject(); }
            catch (Exception ex) { failedIndex = i; error = $"invalid args JSON for '{op.Tool}': {ex.Message}"; return false; }
            if (opArgs == null) { failedIndex = i; error = $"empty args for '{op.Tool}'"; return false; }
            opArgs["projectPath"] = stagedProjectPath;
            foreach (string k in new[] { "dryRun", "backupRoot", "confirm", "verify", "ttlMinutes", "planId" })
                opArgs.Remove(k);
            // Staged .hcpp operations must always repack the archive (same rule as TxRewriteArgsForStaging):
            // packHcpp=false would leave the unpacked "<stem>_project/" work dir behind for commit.
            if (stagedProjectPath.EndsWith(".hcpp", StringComparison.OrdinalIgnoreCase))
                opArgs["packHcpp"] = true;
            using JsonDocument doc = JsonDocument.Parse(opArgs.ToJsonString());
            try
            {
                object r = handler(doc.RootElement);
                JsonNode? node = TxToNode(r);
                results.Add(node);
                bool ok = node is JsonObject jo && jo["ok"] is JsonValue v && v.TryGetValue<bool>(out bool b) && b;
                if (!ok)
                {
                    string snippet = node?.ToJsonString() ?? "null";
                    if (snippet.Length > 400) snippet = snippet[..400] + "...";
                    failedIndex = i;
                    error = $"operation #{i + 1} ('{op.Tool}') returned ok=false: {snippet}";
                    return false;
                }
            }
            catch (Exception ex)
            {
                failedIndex = i;
                error = $"operation #{i + 1} ('{op.Tool}') threw: {ex.Message}";
                return false;
            }
        }
        return true;
    }

    private object HandlePrepareEdit(JsonElement args)
    {
        var store = new TransactionStore();
        const string toolName = "prepare_edit";
        try
        {
            string rawProject = GetStr(args, "projectPath") ?? "";
            TransactionProjectScope scope = TransactionScopeRules.Resolve(rawProject);
            if (!args.TryGetProperty("operations", out JsonElement opsEl) || opsEl.ValueKind != JsonValueKind.Array || opsEl.GetArrayLength() == 0)
                throw new TransactionException(TransactionCodes.InvalidArgument, "INVALID_ARGUMENT: 'operations' must be a non-empty array of { tool, args }.");

            var planOps = new List<PlanOperation>();
            int idx = 0;
            foreach (JsonElement opEl in opsEl.EnumerateArray())
            {
                idx++;
                if (opEl.ValueKind != JsonValueKind.Object)
                    throw new TransactionException(TransactionCodes.InvalidArgument, $"INVALID_ARGUMENT: operation #{idx} must be an object {{ tool, args }}.");
                string tool = (GetStr(opEl, "tool") ?? "").Trim();
                if (!WriteToolCatalog.IsSourceMutator(tool))
                    throw new TransactionException(TransactionCodes.InvalidArgument,
                        $"INVALID_ARGUMENT: operation #{idx} uses tool '{tool}', which is not in the transactional write whitelist ({string.Join(", ", WriteToolCatalog.SourceMutatingTools)}).");
                JsonObject opArgs;
                if (opEl.TryGetProperty("args", out JsonElement a) && a.ValueKind == JsonValueKind.Object)
                    opArgs = JsonNode.Parse(a.GetRawText())!.AsObject();
                else
                    opArgs = new JsonObject();
                if (opArgs.ContainsKey("projectPath") && !string.Equals(opArgs["projectPath"]?.GetValue<string>(), rawProject, StringComparison.OrdinalIgnoreCase))
                    throw new TransactionException(TransactionCodes.InvalidArgument,
                        $"INVALID_ARGUMENT: operation #{idx} ('{tool}') sets a different projectPath; every operation must target the plan project ('{rawProject}').");
                opArgs["projectPath"] = rawProject;
                planOps.Add(new PlanOperation { Tool = tool, ArgsJson = opArgs.ToJsonString() });
            }

            bool allowDestructive = GetBool(args, "allowDestructive", defaultValue: false);
            bool verify = GetBool(args, "verify", defaultValue: true);
            bool compile = GetBool(args, "compile", defaultValue: false);
            int ttlMinutes = GetNullableInt(args, "ttlMinutes") ?? 30;
            if (ttlMinutes < 1 || ttlMinutes > 1440)
                throw new TransactionException(TransactionCodes.InvalidArgument, "INVALID_ARGUMENT: ttlMinutes must be between 1 and 1440.");

            string backupRoot = store.ResolveBackupRoot(GetStr(args, "backupRoot"), scope.RootDir);
            ProjectWriteLock? writeLock = ProjectWriteLock.TryAcquireEx(store.LocksDir, scope.RootDir, "prepare_edit", TxLockProbeFiles(scope), out string? lockError, out string? lockErrorCode);
            if (writeLock == null)
                throw new TransactionException(lockErrorCode ?? TransactionCodes.ProjectLocked, lockError ?? "PROJECT_LOCKED");

            try
            {
                DirectorySnapshot baseline = TransactionRules.CaptureScope(scope, scope.RootDir);
                string stagingRoot = StagingWorkspace.CreateRoot();
                try
                {
                    string stagingDir = StagingWorkspace.CloneScope(scope, stagingRoot);
                    var opResults = new List<JsonNode?>();
                    if (!TxRunOperationListIsolated(planOps, scope, stagingRoot, stagingDir, opResults, out int failedIdx, out string opError))
                    {
                        return TxError(TransactionCodes.PrepareFailed,
                            $"PREPARE_FAILED: {opError}. No plan was created and the source project is unchanged.",
                            toolName,
                            new { failedOperationIndex = failedIdx, operationResults = opResults, applied = false, sourceUntouched = true });
                    }

                    TransactionRules.DropTransientHcppWorkDir(scope, stagingDir, baseline);
                    DirectorySnapshot staged = TransactionRules.CaptureScope(scope, stagingDir);
                    FileDiff diff = ProjectSnapshotRules.Diff(baseline, staged);
                    string[] sourceGlobs = planOps.SelectMany(o => WriteToolCatalog.Get(o.Tool).AllowedSourceGlobs).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                    string[] artifactGlobs = Array.Empty<string>();
                    TransactionRules.ChangeClassification cls = TransactionRules.Classify(diff, sourceGlobs, artifactGlobs);
                    if (cls.HasUnexpected) return TxUnexpected(toolName, cls, baseline, scope);

                    var warnings = new List<string>();
                    bool managedConvert = TransactionRules.PlanUsesManagedConvertReadback(planOps);
                    var txNative = TxRunStagedNativeTasks(scope, stagingRoot, stagingDir, verify, compile, wantSemantic: true, warnings, managedConvert);
                    TxVerificationOutcome ver = txNative.Ver;
                    if (!ver.Passed) return TxVerificationFailed(toolName, ver, cls);
                    TxSemanticDiffOutcome sem = txNative.Semantic ?? new TxSemanticDiffOutcome
                    {
                        Available = false,
                        Reason = "semantic diff unavailable: isolated native-task worker returned no semantic result"
                    };

                    bool destructiveTool = planOps.Any(o => WriteToolCatalog.Get(o.Tool).RequiresConfirm);
                    bool removedFile = cls.SourceChanged.Any(c => c.ChangeType == "removed");
                    bool destructive = destructiveTool || removedFile;
                    bool requiresConfirm = destructive && !allowDestructive;

                    if (destructive && allowDestructive)
                        warnings.Add("allowDestructive=true recorded in the plan: destructive operations were explicitly pre-approved at prepare time.");

                    BackupManifest backup = ProjectBackupStore.Create(backupRoot, scope.RootDir, scope.MatchesScope, "prep-edit", toolName);
                    DateTime created = DateTime.UtcNow;
                    string planId = "plan-" + created.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + "-" + Guid.NewGuid().ToString("N")[..8];
                    var plan = new TransactionPlan
                    {
                        PlanId = planId,
                        State = "prepared",
                        CreatedUtc = created.ToString("o"),
                        ExpiresAtUtc = created.AddMinutes(ttlMinutes).ToString("o"),
                        ToolVersion = TransactionCodes.ToolVersion,
                        ProjectPath = scope.InputPath,
                        ProjectDir = scope.RootDir,
                        ProjectKind = scope.Kind,
                        WriteMode = "sourceMutation",
                        Operations = planOps,
                        AllowedSourceGlobs = sourceGlobs.ToList(),
                        AllowedArtifactGlobs = artifactGlobs.ToList(),
                        ExpectedChanges = cls.All,
                        ExpectedChangedFiles = cls.SourceChanged.Select(c => c.RelativePath).ToList(),
                        ExpectedArtifacts = cls.ArtifactsCreated.Concat(cls.ArtifactsOverwritten).Select(c => c.RelativePath).ToList(),
                        BackupId = backup.BackupId,
                        BackupPath = backup.BackupPath,
                        BackupRoot = backupRoot,
                        BaseFingerprint = baseline.Fingerprint,
                        BaseFileCount = baseline.Files.Count,
                        Destructive = destructive,
                        RequiresConfirm = requiresConfirm,
                        AllowDestructive = allowDestructive,
                        Verify = verify,
                        Compile = compile,
                        SemanticChangesJson = sem.Available ? sem.Changes.ToJsonString() : null,
                        VerificationSummary = ver.Performed ? (ver.Passed ? "passed" : "failed") : "skipped",
                        Warnings = warnings
                    };
                    store.SavePlan(plan);

                    var resp = new JsonObject
                    {
                        ["ok"] = true,
                        ["code"] = TransactionCodes.Ok,
                        ["tool"] = toolName,
                        ["toolVersion"] = TransactionCodes.ToolVersion,
                        ["planId"] = planId,
                        ["state"] = "prepared",
                        ["projectPath"] = plan.ProjectPath,
                        ["projectDir"] = plan.ProjectDir,
                        ["createdUtc"] = plan.CreatedUtc,
                        ["expiresAtUtc"] = plan.ExpiresAtUtc,
                        ["expiresInMinutes"] = ttlMinutes,
                        ["writeMode"] = plan.WriteMode,
                        ["allowedWriteScope"] = new JsonObject
                        {
                            ["sourceGlobs"] = TxStrArray(sourceGlobs),
                            ["artifactGlobs"] = new JsonArray()
                        },
                        ["backupId"] = backup.BackupId,
                        ["backupPath"] = backup.BackupPath,
                        ["backupRoot"] = backupRoot,
                        ["rollbackAvailable"] = true,
                        ["baselineFingerprint"] = baseline.Fingerprint,
                        ["baseFileCount"] = baseline.Files.Count,
                        ["destructive"] = destructive,
                        ["requiresConfirm"] = requiresConfirm,
                        ["allowDestructive"] = allowDestructive,
                        ["operations"] = TxStrArray(planOps.Select(o => o.Tool)),
                        ["operationResults"] = new JsonArray(opResults.ToArray()),
                        ["expectedChangedFiles"] = TxStrArray(plan.ExpectedChangedFiles),
                        ["expectedArtifacts"] = TxStrArray(plan.ExpectedArtifacts),
                        ["expectedChanges"] = TxChangeDetails(cls.All),
                        ["sourceFilesChanged"] = TxStrArray(cls.SourceChanged.Select(c => c.RelativePath)),
                        ["artifactsCreated"] = TxStrArray(cls.ArtifactsCreated.Select(c => c.RelativePath)),
                        ["artifactsOverwritten"] = TxStrArray(cls.ArtifactsOverwritten.Select(c => c.RelativePath)),
                        ["artifactsDeleted"] = TxStrArray(cls.ArtifactsDeleted.Select(c => c.RelativePath)),
                        ["unexpectedChanges"] = new JsonArray(),
                        ["verification"] = ver.ToJson(),
                        ["compile"] = compile,
                        ["compilation"] = TxCompilationFromVerification(ver),
                        ["semanticChanges"] = sem.ToJson(),
                        ["warnings"] = TxStrArray(warnings),
                        ["sourceUntouched"] = true
                    };
                    return resp;
                }
                finally
                {
                    StagingWorkspace.DeleteRoot(stagingRoot);
                }
            }
            finally
            {
                writeLock.Dispose();
            }
        }
        catch (TransactionException tex)
        {
            return TxError(tex.Code, tex.Message, toolName);
        }
        catch (Exception ex)
        {
            return TxError(TransactionCodes.InternalError, $"INTERNAL_ERROR: {ex.Message}", toolName);
        }
    }

    // ------------------------------------------------------------------
    // apply_edit
    // ------------------------------------------------------------------

    private object HandleApplyEdit(JsonElement args)
    {
        var store = new TransactionStore();
        const string toolName = "apply_edit";
        try
        {
            string planId = (GetStr(args, "planId") ?? "").Trim();
            TransactionPlan plan = store.LoadPlan(planId);
            if (string.Equals(plan.State, "applied", StringComparison.OrdinalIgnoreCase))
                throw new TransactionException(TransactionCodes.PlanAlreadyApplied,
                    $"PLAN_ALREADY_APPLIED: plan '{planId}' was already applied at {plan.AppliedUtc}; use restore_backup with backupId '{plan.BackupId}' to roll it back.");
            if (DateTime.TryParse(plan.ExpiresAtUtc, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTime expires) && DateTime.UtcNow > expires.ToUniversalTime())
                throw new TransactionException(TransactionCodes.PlanExpired,
                    $"PLAN_EXPIRED: plan '{planId}' expired at {plan.ExpiresAtUtc}. Prepare a new plan.");
            bool confirm = GetBool(args, "confirm", defaultValue: false);
            if (plan.RequiresConfirm && !confirm && !plan.AllowDestructive)
                throw new TransactionException(TransactionCodes.ConfirmRequired,
                    $"CONFIRM_REQUIRED: plan '{planId}' is destructive (operations: {string.Join(", ", plan.Operations.Select(o => o.Tool))}; {plan.ExpectedChanges.Count(c => c.ChangeType == "removed")} file(s) removed). Pass confirm=true to apply.");

            TransactionProjectScope scope = TransactionScopeRules.Resolve(plan.ProjectPath);
            if (!string.Equals(scope.RootDir, plan.ProjectDir, StringComparison.OrdinalIgnoreCase) || !string.Equals(scope.Kind, plan.ProjectKind, StringComparison.OrdinalIgnoreCase))
                throw new TransactionException(TransactionCodes.PlanStale,
                    $"PLAN_STALE: plan target '{plan.ProjectDir}' no longer matches resolved project '{scope.RootDir}'.");

            if (string.IsNullOrWhiteSpace(plan.BackupId) || string.IsNullOrWhiteSpace(plan.BackupPath))
                throw new TransactionException(TransactionCodes.BackupNotFound, "BACKUP_NOT_FOUND: plan has no backup reference.");
            if (!File.Exists(Path.Combine(plan.BackupPath!, ProjectBackupStore.ManifestFileName)))
                throw new TransactionException(TransactionCodes.BackupNotFound, $"BACKUP_NOT_FOUND: backup directory for plan '{planId}' is missing: {plan.BackupPath}");
            BackupManifest manifest = ProjectBackupStore.LoadManifestAt(plan.BackupPath!);
            ProjectBackupStore.VerifyBackupIntegrity(plan.BackupPath!, manifest);
            if (!string.Equals(manifest.ProjectDir, scope.RootDir, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(manifest.ProjectFingerprint, plan.BaseFingerprint, StringComparison.OrdinalIgnoreCase))
                throw new TransactionException(TransactionCodes.BackupMismatch, "BACKUP_MISMATCH: the plan backup does not match the plan baseline/project.");

            ProjectWriteLock? writeLock = ProjectWriteLock.TryAcquireEx(store.LocksDir, scope.RootDir, "apply:" + planId, TxLockProbeFiles(scope), out string? lockError, out string? lockErrorCode);
            if (writeLock == null)
                throw new TransactionException(lockErrorCode ?? TransactionCodes.ProjectLocked, lockError ?? "PROJECT_LOCKED");

            try
            {
                DirectorySnapshot baseline = TransactionRules.CaptureScope(scope, scope.RootDir);
                if (!string.Equals(baseline.Fingerprint, plan.BaseFingerprint, StringComparison.OrdinalIgnoreCase))
                    throw new TransactionException(TransactionCodes.PlanStale,
                        $"PLAN_STALE: project content changed since the plan was prepared (current {baseline.Fingerprint[..16]}..., planned {plan.BaseFingerprint[..16]}...). Prepare a new plan.");

                string stagingRoot = StagingWorkspace.CreateRoot();
                try
                {
                    string stagingDir = StagingWorkspace.CloneScope(scope, stagingRoot);
                    var opResults = new List<JsonNode?>();
                    if (!TxRunOperationListIsolated(plan.Operations, scope, stagingRoot, stagingDir, opResults, out int failedIdx, out string opError))
                    {
                        return TxError(TransactionCodes.ApplyFailedRolledBack,
                            $"APPLY_FAILED_ROLLED_BACK: replayed operation failed before commit ({opError}). Nothing was committed; the source project is unchanged.",
                            toolName,
                            new { planId, failedOperationIndex = failedIdx, operationResults = opResults, applied = false, sourceUntouched = true, rolledBack = true, rollbackFailed = false, backupId = manifest.BackupId, backupPath = manifest.BackupPath });
                    }

                    TransactionRules.DropTransientHcppWorkDir(scope, stagingDir, baseline);
                    DirectorySnapshot staged = TransactionRules.CaptureScope(scope, stagingDir);
                    FileDiff diff = ProjectSnapshotRules.Diff(baseline, staged);
                    TransactionRules.ChangeClassification cls = TransactionRules.Classify(diff, plan.AllowedSourceGlobs, plan.AllowedArtifactGlobs);
                    if (cls.HasUnexpected) return TxUnexpected(toolName, cls, baseline, scope);

                    TransactionRules.ChangeComparison cmp = TransactionRules.CompareExpected(plan.ExpectedChanges, cls.All);
                    if (cmp.Extra.Count > 0)
                    {
                        return TxError(TransactionCodes.UnexpectedSourceMutation,
                            $"UNEXPECTED_SOURCE_MUTATION: apply replayed {cmp.Extra.Count} change(s) not declared in plan '{planId}' ({string.Join(", ", cmp.Extra.Select(c => c.RelativePath).Take(8))}). Nothing was committed; the source project is unchanged.",
                            toolName,
                            new { planId, applied = false, committed = false, sourceUntouched = true, unexpectedChanges = cmp.Extra.Select(c => new { path = c.RelativePath, changeType = c.ChangeType, beforeSizeBytes = c.BeforeSizeBytes, afterSizeBytes = c.AfterSizeBytes, beforeSha256 = c.BeforeSha256, afterSha256 = c.AfterSha256 }), plannedChanges = plan.ExpectedChanges });
                    }
                    if (cmp.Missing.Count > 0)
                        throw new TransactionException(TransactionCodes.PlanStale,
                            $"PLAN_STALE: {cmp.Missing.Count} planned change(s) are no longer produced by the replayed operations ({string.Join(", ", cmp.Missing.Select(c => c.RelativePath).Take(8))}). Prepare a new plan.");

                    var warnings = new List<string>(plan.Warnings);
                    // Native-session metadata files (varid.vid, varsinfo.foid, *.hcp timestamps...) are regenerated with
                    // different bytes on every run; the planned file set/change types must match, byte drift is reported.
                    if (cmp.Mismatched.Count > 0)
                        warnings.Add($"PLAN_HASH_DRIFT: {cmp.Mismatched.Count} planned file(s) were regenerated with different bytes than the prepare preview ({string.Join(", ", cmp.Mismatched.Select(c => c.RelativePath).Take(8))}); the committed file set matches the plan.");
                    var txNative = TxRunStagedNativeTasks(scope, stagingRoot, stagingDir, plan.Verify, plan.Compile, wantSemantic: false, warnings, TransactionRules.PlanUsesManagedConvertReadback(plan.Operations));
                    TxVerificationOutcome ver = txNative.Ver;
                    if (!ver.Passed) return TxVerificationFailed(toolName, ver, cls);

                    CommitResult commit = TransactionCommitter.Commit(scope, stagingDir, scope.RootDir, manifest.BackupPath!, baseline, diff, null);
                    if (!commit.Ok)
                    {
                        string code = commit.RollbackFailed ? TransactionCodes.ApplyFailedRollbackFailed : TransactionCodes.ApplyFailedRolledBack;
                        return TxError(code,
                            $"{code}: commit of plan '{planId}' failed at {commit.FailedStep} '{commit.FailedFile}': {commit.Error}. Rollback {(commit.RollbackFailed ? "FAILED - manual recovery required" : "succeeded - source restored to baseline")}.",
                            toolName,
                            new
                            {
                                planId,
                                applied = false,
                                committed = false,
                                rolledBack = commit.RolledBack,
                                rollbackFailed = commit.RollbackFailed,
                                failedStep = commit.FailedStep,
                                failedFile = commit.FailedFile,
                                backupId = manifest.BackupId,
                                backupPath = manifest.BackupPath,
                                baselineFingerprint = baseline.Fingerprint,
                                appliedFiles = commit.AppliedFiles
                            });
                    }

                    DirectorySnapshot after = TransactionRules.CaptureScope(scope, scope.RootDir);
                    string commitLogPath = store.WriteCommitLog("apply", new
                    {
                        kind = "apply-edit",
                        planId,
                        projectPath = plan.ProjectPath,
                        projectDir = scope.RootDir,
                        backupId = manifest.BackupId,
                        backupPath = manifest.BackupPath,
                        baselineFingerprint = baseline.Fingerprint,
                        afterFingerprint = after.Fingerprint,
                        changedFiles = cls.All.Select(c => c.RelativePath),
                        sourceFilesChanged = cls.SourceChanged.Select(c => c.RelativePath),
                        artifactsCreated = cls.ArtifactsCreated.Select(c => c.RelativePath),
                        committedUtc = DateTime.UtcNow.ToString("o")
                    });

                    plan.State = "applied";
                    plan.AppliedUtc = DateTime.UtcNow.ToString("o");
                    plan.AfterFingerprint = after.Fingerprint;
                    plan.CommitLogPath = commitLogPath;
                    plan.ApplyChangedFilesJson = JsonSerializer.Serialize(cls.All.Select(c => c.RelativePath).ToList());
                    store.SavePlan(plan);

                    var rollbackInfo = new JsonObject
                    {
                        ["available"] = true,
                        ["performed"] = false,
                        ["rolledBack"] = false,
                        ["rollbackFailed"] = false,
                        ["backupId"] = manifest.BackupId,
                        ["backupPath"] = manifest.BackupPath
                    };
                    JsonObject tx = BuildTxSummary(toolName, dryRun: false, applied: true, manifest, baseline, after, diff, cls, ver, commit, rollbackInfo, planId);
                    tx["commitLogPath"] = commitLogPath;
                    tx["warnings"] = TxStrArray(warnings);

                    var resp = new JsonObject
                    {
                        ["ok"] = true,
                        ["code"] = TransactionCodes.Ok,
                        ["tool"] = toolName,
                        ["toolVersion"] = TransactionCodes.ToolVersion,
                        ["planId"] = planId,
                        ["projectPath"] = plan.ProjectPath,
                        ["projectDir"] = plan.ProjectDir,
                        ["applied"] = true,
                        ["backupId"] = manifest.BackupId,
                        ["backupPath"] = manifest.BackupPath,
                        ["rollbackAvailable"] = true,
                        ["beforeSha256"] = baseline.Fingerprint,
                        ["afterSha256"] = after.Fingerprint,
                        ["changedFiles"] = TxStrArray(cls.All.Select(c => c.RelativePath)),
                        ["sourceFilesChanged"] = TxStrArray(cls.SourceChanged.Select(c => c.RelativePath)),
                        ["artifactsCreated"] = TxStrArray(cls.ArtifactsCreated.Select(c => c.RelativePath)),
                        ["artifactsOverwritten"] = TxStrArray(cls.ArtifactsOverwritten.Select(c => c.RelativePath)),
                        ["artifactsDeleted"] = TxStrArray(cls.ArtifactsDeleted.Select(c => c.RelativePath)),
                        ["unexpectedChanges"] = new JsonArray(),
                        ["changes"] = TxChangeDetails(cls.All),
                        ["verification"] = ver.ToJson(),
                        ["compilation"] = TxCompilationFromVerification(ver),
                        ["semanticChanges"] = TxPlanSemanticChangesJson(plan),
                        ["rollback"] = rollbackInfo,
                        ["commitLogPath"] = commitLogPath,
                        ["operationResults"] = new JsonArray(opResults.ToArray()),
                        ["warnings"] = TxStrArray(warnings),
                        ["transaction"] = tx
                    };
                    return resp;
                }
                finally
                {
                    StagingWorkspace.DeleteRoot(stagingRoot);
                }
            }
            finally
            {
                writeLock.Dispose();
            }
        }
        catch (TransactionException tex)
        {
            return TxError(tex.Code, tex.Message, toolName);
        }
        catch (Exception ex)
        {
            return TxError(TransactionCodes.InternalError, $"INTERNAL_ERROR: {ex.Message}", toolName);
        }
    }

    // ------------------------------------------------------------------
    // cancel_edit
    // ------------------------------------------------------------------

    private object HandleCancelEdit(JsonElement args)
    {
        var store = new TransactionStore();
        const string toolName = "cancel_edit";
        try
        {
            string planId = (GetStr(args, "planId") ?? "").Trim();
            TransactionPlan plan = store.LoadPlan(planId);
            if (string.Equals(plan.State, "applied", StringComparison.OrdinalIgnoreCase))
                throw new TransactionException(TransactionCodes.PlanAlreadyApplied,
                    $"PLAN_ALREADY_APPLIED: plan '{planId}' was already applied; use restore_backup with backupId '{plan.BackupId}' to roll a committed edit back.");
            store.DeletePlan(planId);
            return new JsonObject
            {
                ["ok"] = true,
                ["code"] = TransactionCodes.Ok,
                ["tool"] = toolName,
                ["toolVersion"] = TransactionCodes.ToolVersion,
                ["planId"] = planId,
                ["state"] = "cancelled",
                ["cancelled"] = true,
                ["backupId"] = plan.BackupId,
                ["backupPath"] = plan.BackupPath,
                ["backupKept"] = true,
                ["message"] = "Plan cancelled; existing backups were not deleted."
            };
        }
        catch (TransactionException tex)
        {
            return TxError(tex.Code, tex.Message, toolName);
        }
        catch (Exception ex)
        {
            return TxError(TransactionCodes.InternalError, $"INTERNAL_ERROR: {ex.Message}", toolName);
        }
    }

    // ------------------------------------------------------------------
    // restore_backup
    // ------------------------------------------------------------------

    private object HandleRestoreBackup(JsonElement args)
    {
        var store = new TransactionStore();
        const string toolName = "restore_backup";
        try
        {
            string backupId = (GetStr(args, "backupId") ?? "").Trim();
            string rawProject = GetStr(args, "projectPath") ?? "";
            TransactionProjectScope scope = TransactionScopeRules.Resolve(rawProject);
            // backupRoot goes through the same guard as every other backup path: UNC/invalid chars
            // rejected, and the root (including junction/symlink aliases) must resolve OUTSIDE the
            // source project root.
            string backupsRoot = store.ResolveBackupRoot(GetStr(args, "backupRoot") ?? "", scope.RootDir);
            (string backupDir, BackupManifest manifest) = ProjectBackupStore.FindAndVerify(backupsRoot, backupId);

            if (!string.Equals(scope.RootDir, manifest.ProjectDir, StringComparison.OrdinalIgnoreCase))
                throw new TransactionException(TransactionCodes.BackupMismatch,
                    $"BACKUP_MISMATCH: backup '{manifest.BackupId}' belongs to project directory '{manifest.ProjectDir}', not to '{scope.RootDir}'. Cross-project restore is refused.");
            if (!GetBool(args, "confirm", defaultValue: false))
                throw new TransactionException(TransactionCodes.ConfirmRequired,
                    $"CONFIRM_REQUIRED: restore_backup overwrites project '{scope.RootDir}' with backup '{manifest.BackupId}'. Pass confirm=true.");

            string backupParentRoot = Path.GetDirectoryName(TransactionPathUtil.Normalize(backupDir)) ?? store.BackupsDir;
            if (ProjectPaths.IsInside(backupParentRoot, scope.RootDir) || PathEscapeRules.ResolvesInside(backupParentRoot, scope.RootDir))
                throw new TransactionException(TransactionCodes.BackupInsideSource,
                    $"BACKUP_INSIDE_SOURCE: backup root '{backupParentRoot}' is inside the source project directory.");

            ProjectWriteLock? writeLock = ProjectWriteLock.TryAcquireEx(store.LocksDir, scope.RootDir, "restore:" + backupId, TxLockProbeFiles(scope), out string? lockError, out string? lockErrorCode);
            if (writeLock == null)
                throw new TransactionException(lockErrorCode ?? TransactionCodes.ProjectLocked, lockError ?? "PROJECT_LOCKED");

            try
            {
                DirectorySnapshot before = TransactionRules.CaptureScope(scope, scope.RootDir);
                if (string.Equals(before.Fingerprint, manifest.ProjectFingerprint, StringComparison.OrdinalIgnoreCase))
                {
                    return new JsonObject
                    {
                        ["ok"] = true,
                        ["code"] = TransactionCodes.Ok,
                        ["tool"] = toolName,
                        ["toolVersion"] = TransactionCodes.ToolVersion,
                        ["backupId"] = manifest.BackupId,
                        ["backupPath"] = backupDir,
                        ["projectPath"] = scope.InputPath,
                        ["projectDir"] = scope.RootDir,
                        ["restored"] = false,
                        ["noChanges"] = true,
                        ["verifiedRestored"] = true,
                        ["restoredFiles"] = new JsonArray(),
                        ["removedFiles"] = new JsonArray(),
                        ["beforeSha256"] = before.Fingerprint,
                        ["afterSha256"] = before.Fingerprint,
                        ["expectedSha256"] = manifest.ProjectFingerprint
                    };
                }

                // Save the current project state first so a mistaken restore can be undone (task book §3.2).
                BackupManifest pre = ProjectBackupStore.Create(backupParentRoot, scope.RootDir, scope.MatchesScope, "pre-restore-" + manifest.BackupId, toolName);

                ProjectBackupStore.RestoreOutcome outcome;
                try
                {
                    outcome = ProjectBackupStore.RestoreInto(backupDir, manifest, scope.RootDir, before);
                }
                catch (Exception rex)
                {
                    // Roll back to the pre-restore state.
                    bool recovered = false;
                    try
                    {
                        DirectorySnapshot mid = TransactionRules.CaptureScope(scope, scope.RootDir);
                        ProjectBackupStore.RestoreInto(pre.BackupPath, pre, scope.RootDir, mid);
                        DirectorySnapshot check = TransactionRules.CaptureScope(scope, scope.RootDir);
                        recovered = string.Equals(check.Fingerprint, before.Fingerprint, StringComparison.OrdinalIgnoreCase);
                    }
                    catch { recovered = false; }
                    string code = recovered ? TransactionCodes.ApplyFailedRolledBack : TransactionCodes.ApplyFailedRollbackFailed;
                    return TxError(code,
                        $"{code}: restore of backup '{manifest.BackupId}' failed: {rex.Message}. {(recovered ? "Project was restored to its pre-restore state." : "Rollback to the pre-restore state FAILED - manual recovery required.")}",
                        toolName,
                        new
                        {
                            backupId = manifest.BackupId,
                            backupPath = backupDir,
                            preRestoreBackupId = pre.BackupId,
                            preRestoreBackupPath = pre.BackupPath,
                            rolledBack = recovered,
                            rollbackFailed = !recovered,
                            beforeSha256 = before.Fingerprint
                        });
                }

                DirectorySnapshot after = TransactionRules.CaptureScope(scope, scope.RootDir);
                bool verified = string.Equals(after.Fingerprint, manifest.ProjectFingerprint, StringComparison.OrdinalIgnoreCase)
                                && after.Files.Count == manifest.FileCount;
                var restoredFiles = outcome.Added.Concat(outcome.Restored).ToList();
                string commitLogPath = store.WriteCommitLog("restore", new
                {
                    kind = "restore-backup",
                    backupId = manifest.BackupId,
                    projectDir = scope.RootDir,
                    preRestoreBackupId = pre.BackupId,
                    preRestoreBackupPath = pre.BackupPath,
                    beforeFingerprint = before.Fingerprint,
                    afterFingerprint = after.Fingerprint,
                    expectedFingerprint = manifest.ProjectFingerprint,
                    verified,
                    restoredFiles,
                    removedFiles = outcome.Removed,
                    restoredUtc = DateTime.UtcNow.ToString("o")
                });

                if (!verified)
                {
                    return TxError(TransactionCodes.ApplyFailedRollbackFailed,
                        $"APPLY_FAILED_ROLLBACK_FAILED: project was overwritten from backup '{manifest.BackupId}' but the resulting fingerprint does not match the backup manifest. Pre-restore backup: {pre.BackupId}.",
                        toolName,
                        new { backupId = manifest.BackupId, backupPath = backupDir, preRestoreBackupId = pre.BackupId, preRestoreBackupPath = pre.BackupPath, restoredFiles, removedFiles = outcome.Removed, beforeSha256 = before.Fingerprint, afterSha256 = after.Fingerprint, expectedSha256 = manifest.ProjectFingerprint, commitLogPath });
                }

                return new JsonObject
                {
                    ["ok"] = true,
                    ["code"] = TransactionCodes.Ok,
                    ["tool"] = toolName,
                    ["toolVersion"] = TransactionCodes.ToolVersion,
                    ["backupId"] = manifest.BackupId,
                    ["backupPath"] = backupDir,
                    ["projectPath"] = scope.InputPath,
                    ["projectDir"] = scope.RootDir,
                    ["restored"] = true,
                    ["verifiedRestored"] = true,
                    ["restoredFiles"] = TxStrArray(restoredFiles),
                    ["removedFiles"] = TxStrArray(outcome.Removed),
                    ["preRestoreBackupId"] = pre.BackupId,
                    ["preRestoreBackupPath"] = pre.BackupPath,
                    ["beforeSha256"] = before.Fingerprint,
                    ["afterSha256"] = after.Fingerprint,
                    ["expectedSha256"] = manifest.ProjectFingerprint,
                    ["commitLogPath"] = commitLogPath
                };
            }
            finally
            {
                writeLock.Dispose();
            }
        }
        catch (TransactionException tex)
        {
            return TxError(tex.Code, tex.Message, toolName);
        }
        catch (Exception ex)
        {
            return TxError(TransactionCodes.InternalError, $"INTERNAL_ERROR: {ex.Message}", toolName);
        }
    }
}
