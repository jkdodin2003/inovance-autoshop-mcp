using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using InovanceAutoshop.Worker;
using Xunit;

namespace InovanceAutoshop.Tests;

// Optional live end-to-end coverage for the P0-B transaction layer.
// Set AUTOSHOP_P0B_E2E_PROJECT to a DISPOSABLE COPY of an AutoShop project
// (.hcp file or project directory). The test copies it again into %TEMP% and
// runs every write against that copy only; the env project is never modified.
public class ProjectTransactionLiveTests
{
    private static string RepoRoot => McpTestHost.RepoRoot;

    private static string McpExePath => McpTestHost.ResolveMcpExePath();

    private static (int ExitCode, string Stdout) RunCli(string tool, object argsObj, string txHome)
    {
        string argFile = Path.Combine(Path.GetTempPath(), "mcp_tx_arg_" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            File.WriteAllText(argFile, JsonSerializer.Serialize(argsObj), new UTF8Encoding(false));
            var psi = new ProcessStartInfo
            {
                FileName = McpExePath,
                WorkingDirectory = RepoRoot,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };
            psi.ArgumentList.Add("cli");
            psi.ArgumentList.Add(tool);
            psi.ArgumentList.Add("@" + argFile);
            psi.Environment["AUTOSHOP_TX_HOME"] = txHome;
            using Process p = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start inovance-autoshop-mcp.exe");
            string stdout = p.StandardOutput.ReadToEnd();
            _ = p.StandardError.ReadToEnd();
            p.WaitForExit(240_000);
            return (p.ExitCode, stdout);
        }
        finally
        {
            try { if (File.Exists(argFile)) File.Delete(argFile); } catch { }
        }
    }

    private static Dictionary<string, string> Snapshot(string dir)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
        {
            string rel = Path.GetRelativePath(dir, file).Replace('\\', '/');
            map[rel] = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file))).ToLowerInvariant();
        }
        return map;
    }

    private static void AssertSameSnapshot(Dictionary<string, string> a, Dictionary<string, string> b, string context)
    {
        Assert.True(a.Count == b.Count, $"{context}: file count {a.Count} != {b.Count}");
        foreach (var kv in a)
        {
            Assert.True(b.TryGetValue(kv.Key, out string? h), $"{context}: missing file {kv.Key}");
            Assert.Equal(kv.Value, h);
        }
    }

    private static void CopyDir(string src, string dst)
    {
        Directory.CreateDirectory(dst);
        foreach (string file in Directory.EnumerateFiles(src, "*", SearchOption.AllDirectories))
        {
            string rel = Path.GetRelativePath(src, file);
            string target = Path.Combine(dst, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target, overwrite: true);
        }
    }

    private static bool TryCreateJunction(string linkPath, string targetPath)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = $"/c mklink /J \"{linkPath}\" \"{targetPath}\"",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            using Process p = Process.Start(psi)!;
            p.WaitForExit(15000);
            return p.ExitCode == 0 && Directory.Exists(linkPath);
        }
        catch { return false; }
    }

    private static Dictionary<string, string> SnapshotWithMeta(string dir)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
        {
            string rel = Path.GetRelativePath(dir, file).Replace('\\', '/');
            var fi = new FileInfo(file);
            string sha = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file))).ToLowerInvariant();
            map[rel] = $"{fi.Length}|{fi.LastWriteTimeUtc.Ticks}|{sha}";
        }
        return map;
    }

    private static void AssertSameMeta(Dictionary<string, string> a, Dictionary<string, string> b, string context)
    {
        Assert.True(a.Count == b.Count, $"{context}: file count {a.Count} != {b.Count}");
        foreach (var kv in a)
        {
            Assert.True(b.TryGetValue(kv.Key, out string? v), $"{context}: missing file {kv.Key}");
            Assert.Equal(kv.Value, v);
        }
    }

    // Restore rewrites changed files, so mtime is not preserved; bytes (size|sha) must be.
    private static void AssertSameContent(Dictionary<string, string> a, Dictionary<string, string> b, string context)
    {
        static string Content(string meta)
        {
            string[] parts = meta.Split('|');
            return parts.Length >= 3 ? parts[0] + "|" + parts[2] : meta;
        }
        Assert.True(a.Count == b.Count, $"{context}: file count {a.Count} != {b.Count}");
        foreach (var kv in a)
        {
            Assert.True(b.TryGetValue(kv.Key, out string? v), $"{context}: missing file {kv.Key}");
            Assert.Equal(Content(kv.Value), Content(v!));
        }
    }

    private static (Process Proc, string ArgFile) StartCliRaw(string tool, string jsonArgs, string txHome)
    {
        string argFile = Path.Combine(Path.GetTempPath(), "mcp_tx_arg_" + Guid.NewGuid().ToString("N") + ".json");
        File.WriteAllText(argFile, jsonArgs, new UTF8Encoding(false));
        var psi = new ProcessStartInfo
        {
            FileName = McpExePath,
            WorkingDirectory = RepoRoot,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        psi.ArgumentList.Add("cli");
        psi.ArgumentList.Add(tool);
        psi.ArgumentList.Add("@" + argFile);
        psi.Environment["AUTOSHOP_TX_HOME"] = txHome;
        Process p = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start inovance-autoshop-mcp.exe");
        return (p, argFile);
    }

    [SkippableFact]
    public void TransactionLayer_OptionalLiveProject_DryRunConfirmPrepareApplyAndRestore()
    {
        string? envProject = Environment.GetEnvironmentVariable("AUTOSHOP_P0B_E2E_PROJECT");
        if (string.IsNullOrWhiteSpace(envProject) || (!File.Exists(envProject) && !Directory.Exists(envProject)))
            Skip.If(true, "Set AUTOSHOP_P0B_E2E_PROJECT to a disposable copy of an AutoShop project (.hcp or directory) to run the transaction layer live test.");
        Assert.True(File.Exists(McpExePath), $"Build solution first so '{McpExePath}' exists.");

        string tmpRoot = Path.Combine(Path.GetTempPath(), "inovance_p0b_e2e_" + Guid.NewGuid().ToString("N")[..8]);
        string txHome = Path.Combine(tmpRoot, "txhome");
        string srcDir = Directory.Exists(envProject!) ? envProject! : Path.GetDirectoryName(envProject!)!;
        string projDir = Path.Combine(tmpRoot, "proj");
        try
        {
            CopyDir(srcDir, projDir);
            string hcpName = Path.GetFileName(envProject!);
            if (Directory.Exists(envProject!))
                hcpName = Directory.GetFiles(projDir, "*.hcp", SearchOption.TopDirectoryOnly).Select(Path.GetFileName).First()!;
            string hcp = Path.Combine(projDir, hcpName);
            var before = Snapshot(projDir);

            // 0) Declaration guards: create_project never overwrites an existing project;
            //    build_project over an existing target requires confirm=true and writes nothing otherwise.
            var (_, outCreate) = RunCli("autoshop_create_project", new { projectPath = hcp, model = "H5U" }, txHome);
            using (var d = JsonDocument.Parse(outCreate))
            {
                Assert.False(d.RootElement.GetProperty("ok").GetBoolean());
                Assert.Equal("OUTPUT_EXISTS", d.RootElement.GetProperty("code").GetString());
            }
            AssertSameSnapshot(before, Snapshot(projDir), "after create_project guard");

            var (_, outBuild) = RunCli("autoshop_build_project", new
            {
                projectPath = hcp,
                model = "H5U",
                pous = new object[] { new { name = "MAIN", language = "LD", kind = "MAIN", il = "LD M8000\nOUT Y0" } }
            }, txHome);
            using (var d = JsonDocument.Parse(outBuild))
            {
                Assert.False(d.RootElement.GetProperty("ok").GetBoolean());
                Assert.Equal("CONFIRM_REQUIRED", d.RootElement.GetProperty("code").GetString());
            }
            AssertSameSnapshot(before, Snapshot(projDir), "after build_project guard");

            // 1) dryRun: tool reports the predicted change set, source stays byte-identical.
            var (rcDry, outDry) = RunCli("autoshop_upsert_st_pou", new { projectPath = hcp, pouName = "SBR_TX_D0", pouKind = "SBR", code = "g_tx := 1;", dryRun = true }, txHome);
            Assert.True(rcDry == 0, $"dryRun failed: {outDry}");
            using (var d = JsonDocument.Parse(outDry))
            {
                Assert.True(d.RootElement.GetProperty("ok").GetBoolean(), outDry);
                JsonElement tx = d.RootElement.GetProperty("transaction");
                Assert.True(tx.GetProperty("dryRun").GetBoolean());
                Assert.False(tx.GetProperty("applied").GetBoolean());
                Assert.True(tx.GetProperty("rollbackAvailable").GetBoolean() == false);
            }
            AssertSameSnapshot(before, Snapshot(projDir), "after dryRun");

            // 2) destructive tool without confirm -> CONFIRM_REQUIRED, source untouched.
            var (_, outConfirm) = RunCli("autoshop_delete_pou", new { projectPath = hcp, pouName = "SBR_TX_D0" }, txHome);
            using (var d = JsonDocument.Parse(outConfirm))
            {
                Assert.False(d.RootElement.GetProperty("ok").GetBoolean());
                Assert.Equal("CONFIRM_REQUIRED", d.RootElement.GetProperty("code").GetString());
            }
            AssertSameSnapshot(before, Snapshot(projDir), "after CONFIRM_REQUIRED");

            // 3) prepare_edit (plan only) + apply_edit + restore_backup round-trip.
            var (_, outPrep) = RunCli("autoshop_prepare_edit", new
            {
                projectPath = hcp,
                operations = new object[] { new { tool = "upsert_st_pou", args = new { pouName = "SBR_TX_E2E", pouKind = "SBR", code = "g_tx := 2;" } } }
            }, txHome);
            string planId, backupId, baseFp;
            using (var d = JsonDocument.Parse(outPrep))
            {
                Assert.True(d.RootElement.GetProperty("ok").GetBoolean(), outPrep);
                planId = d.RootElement.GetProperty("planId").GetString()!;
                backupId = d.RootElement.GetProperty("backupId").GetString()!;
                baseFp = d.RootElement.GetProperty("baselineFingerprint").GetString()!;
                Assert.False(string.IsNullOrWhiteSpace(planId));
                Assert.True(File.Exists(Path.Combine(txHome, "plans", planId + ".json")));
                JsonElement sem = d.RootElement.GetProperty("semanticChanges");
                Assert.True(sem.GetProperty("available").GetBoolean(), outPrep);
                Assert.Contains(sem.GetProperty("changes").EnumerateArray(),
                    c => c.GetProperty("changeType").GetString() == "added" && c.GetProperty("key").GetString() == "SBR_TX_E2E");
            }
            AssertSameSnapshot(before, Snapshot(projDir), "after prepare_edit");

            var (_, outApply) = RunCli("autoshop_apply_edit", new { planId, confirm = true }, txHome);
            using (var d = JsonDocument.Parse(outApply))
            {
                Assert.True(d.RootElement.GetProperty("ok").GetBoolean(), outApply);
                Assert.True(d.RootElement.GetProperty("applied").GetBoolean());
                Assert.Equal(baseFp, d.RootElement.GetProperty("beforeSha256").GetString());
                JsonElement changed = d.RootElement.GetProperty("changedFiles");
                Assert.Contains(changed.EnumerateArray(), e => e.GetString() == "SBR_TX_E2E.ST");
                Assert.Equal(0, d.RootElement.GetProperty("unexpectedChanges").GetArrayLength());
                Assert.True(d.RootElement.GetProperty("verification").GetProperty("passed").GetBoolean());
                JsonElement semApplied = d.RootElement.GetProperty("semanticChanges");
                Assert.True(semApplied.GetProperty("available").GetBoolean());
                Assert.Equal("plan", semApplied.GetProperty("source").GetString());
                Assert.Contains(semApplied.GetProperty("changes").EnumerateArray(),
                    c => c.GetProperty("key").GetString() == "SBR_TX_E2E");
            }
            Assert.True(File.Exists(Path.Combine(projDir, "SBR_TX_E2E.ST")));

            var (_, outAgain) = RunCli("autoshop_apply_edit", new { planId, confirm = true }, txHome);
            using (var d = JsonDocument.Parse(outAgain))
            {
                Assert.Equal("PLAN_ALREADY_APPLIED", d.RootElement.GetProperty("code").GetString());
            }

            var (_, outRestore) = RunCli("autoshop_restore_backup", new { backupId, projectPath = hcp, confirm = true }, txHome);
            using (var d = JsonDocument.Parse(outRestore))
            {
                Assert.True(d.RootElement.GetProperty("ok").GetBoolean(), outRestore);
                Assert.True(d.RootElement.GetProperty("restored").GetBoolean());
                Assert.True(d.RootElement.GetProperty("verifiedRestored").GetBoolean());
                Assert.Equal(baseFp, d.RootElement.GetProperty("afterSha256").GetString());
            }
            AssertSameSnapshot(before, Snapshot(projDir), "after restore_backup");
            Assert.False(File.Exists(Path.Combine(projDir, "SBR_TX_E2E.ST")));
        }
        finally
        {
            try { if (Directory.Exists(tmpRoot)) Directory.Delete(tmpRoot, true); } catch { }
        }
    }

    // Optional live coverage for prepare_edit/apply_edit compile=true (runs the real native compiler).
    // Set AUTOSHOP_P0B_E2E_PROJECT and AUTOSHOP_P0B_E2E_COMPILE=1. Slow: several native compiles.
    [SkippableFact]
    public void TransactionLayer_OptionalLiveProject_CompileVerification()
    {
        string? envProject = Environment.GetEnvironmentVariable("AUTOSHOP_P0B_E2E_PROJECT");
        string? flag = Environment.GetEnvironmentVariable("AUTOSHOP_P0B_E2E_COMPILE");
        if (string.IsNullOrWhiteSpace(envProject) || (!File.Exists(envProject) && !Directory.Exists(envProject)) || flag != "1")
            Skip.If(true, "Set AUTOSHOP_P0B_E2E_PROJECT to a disposable project copy and AUTOSHOP_P0B_E2E_COMPILE=1 to run the compile verification live test.");
        Assert.True(File.Exists(McpExePath), $"Build solution first so '{McpExePath}' exists.");

        string tmpRoot = Path.Combine(Path.GetTempPath(), "inovance_p0b_cmp_" + Guid.NewGuid().ToString("N")[..8]);
        string txHome = Path.Combine(tmpRoot, "txhome");
        string srcDir = Directory.Exists(envProject!) ? envProject! : Path.GetDirectoryName(envProject!)!;
        string projDir = Path.Combine(tmpRoot, "proj");
        try
        {
            CopyDir(srcDir, projDir);
            string hcpName = Path.GetFileName(envProject!);
            if (Directory.Exists(envProject!))
                hcpName = Directory.GetFiles(projDir, "*.hcp", SearchOption.TopDirectoryOnly).Select(Path.GetFileName).First()!;
            string hcp = Path.Combine(projDir, hcpName);
            var before = Snapshot(projDir);

            // A) compile failure on staged copy -> VERIFICATION_FAILED, no plan, source untouched.
            var (_, outBad) = RunCli("autoshop_prepare_edit", new
            {
                projectPath = hcp,
                compile = true,
                operations = new object[]
                {
                    new { tool = "upsert_st_pou", args = new { pouName = "SBR_TX_BAD", pouKind = "SBR", code = "g_no_such_var_xyz := 1;" } }
                }
            }, txHome);
            using (var d = JsonDocument.Parse(outBad))
            {
                Assert.False(d.RootElement.GetProperty("ok").GetBoolean(), outBad);
                Assert.Equal("VERIFICATION_FAILED", d.RootElement.GetProperty("code").GetString());
                JsonElement ver = d.RootElement.GetProperty("verification");
                Assert.False(ver.GetProperty("passed").GetBoolean());
                Assert.Equal("readback+compile", ver.GetProperty("method").GetString());
                JsonElement comp = d.RootElement.GetProperty("compilation");
                Assert.False(comp.GetProperty("passed").GetBoolean());
                Assert.True(comp.GetProperty("errorCount").GetInt32() > 0);
            }
            Assert.False(Directory.Exists(Path.Combine(txHome, "plans")) &&
                         Directory.EnumerateFiles(Path.Combine(txHome, "plans"), "*.json").Any(),
                         "compile failure must not create a plan");
            AssertSameSnapshot(before, Snapshot(projDir), "after compile-failed prepare");

            // B) compile-safe plan -> prepare and apply both verify with the native compiler.
            var (_, outGood) = RunCli("autoshop_prepare_edit", new
            {
                projectPath = hcp,
                compile = true,
                operations = new object[]
                {
                    new { tool = "upsert_variables", args = new { tableName = "MainVar", variables = new object[] { new { name = "g_tx_cmp", dataType = "INT", initValue = "0" } } } },
                    new { tool = "upsert_st_pou", args = new { pouName = "SBR_TX_CMP", pouKind = "SBR", code = "g_tx_cmp := 1;" } }
                }
            }, txHome);
            string planId, backupId;
            using (var d = JsonDocument.Parse(outGood))
            {
                Assert.True(d.RootElement.GetProperty("ok").GetBoolean(), outGood);
                Assert.True(d.RootElement.GetProperty("compile").GetBoolean());
                Assert.True(d.RootElement.GetProperty("compilation").GetProperty("passed").GetBoolean(), outGood);
                Assert.Equal("readback+compile", d.RootElement.GetProperty("verification").GetProperty("method").GetString());
                planId = d.RootElement.GetProperty("planId").GetString()!;
                backupId = d.RootElement.GetProperty("backupId").GetString()!;
            }
            AssertSameSnapshot(before, Snapshot(projDir), "after compile-safe prepare");

            var (_, outApply) = RunCli("autoshop_apply_edit", new { planId, confirm = true }, txHome);
            using (var d = JsonDocument.Parse(outApply))
            {
                Assert.True(d.RootElement.GetProperty("ok").GetBoolean(), outApply);
                Assert.True(d.RootElement.GetProperty("applied").GetBoolean());
                JsonElement comp = d.RootElement.GetProperty("compilation");
                Assert.True(comp.GetProperty("passed").GetBoolean(), outApply);
                Assert.Equal(0, comp.GetProperty("errorCount").GetInt32());
                Assert.Equal("readback+compile", d.RootElement.GetProperty("verification").GetProperty("method").GetString());
                Assert.True(d.RootElement.GetProperty("semanticChanges").GetProperty("available").GetBoolean());
            }

            var (_, outRestore) = RunCli("autoshop_restore_backup", new { backupId, projectPath = hcp, confirm = true }, txHome);
            using (var d = JsonDocument.Parse(outRestore))
            {
                Assert.True(d.RootElement.GetProperty("ok").GetBoolean(), outRestore);
                Assert.True(d.RootElement.GetProperty("restored").GetBoolean());
            }
            AssertSameSnapshot(before, Snapshot(projDir), "after restore_backup (compile test)");
        }
        finally
        {
            try { if (Directory.Exists(tmpRoot)) Directory.Delete(tmpRoot, true); } catch { }
        }
    }

    // Optional live acceptance coverage for task book §4 items 1/2/3/6/7/8/9/11/13/14:
    // mtime invariance, PROJECT_LOCKED, concurrent apply+write conflict, PLAN_STALE / PLAN_EXPIRED /
    // PLAN_NOT_FOUND, delete CONFIRM_REQUIRED, no temp leftovers, Chinese+space project path,
    // report output guard + artifact overwrite lifecycle.
    [SkippableFact]
    public void TransactionLayer_OptionalLiveProject_GuardsLocksFailuresAndLeftovers()
    {
        string? envProject = Environment.GetEnvironmentVariable("AUTOSHOP_P0B_E2E_PROJECT");
        if (string.IsNullOrWhiteSpace(envProject) || (!File.Exists(envProject) && !Directory.Exists(envProject)))
            Skip.If(true, "Set AUTOSHOP_P0B_E2E_PROJECT to a disposable copy of an AutoShop project (.hcp or directory) to run this live acceptance test.");
        Assert.True(File.Exists(McpExePath), $"Build solution first so '{McpExePath}' exists.");

        string tmpRoot = Path.Combine(Path.GetTempPath(), "inovance_p0b_guard_" + Guid.NewGuid().ToString("N")[..8]);
        string txHome = Path.Combine(tmpRoot, "txhome");
        string srcDir = Directory.Exists(envProject!) ? envProject! : Path.GetDirectoryName(envProject!)!;
        // Chinese + space path exercises §4.9 on every call below.
        string projDir = Path.Combine(tmpRoot, "验收 副本", "proj");
        try
        {
            CopyDir(srcDir, projDir);
            string hcpName = Path.GetFileName(envProject!);
            if (Directory.Exists(envProject!))
                hcpName = Directory.GetFiles(projDir, "*.hcp", SearchOption.TopDirectoryOnly).Select(Path.GetFileName).First()!;
            string hcp = Path.Combine(projDir, hcpName);
            var beforeMeta = SnapshotWithMeta(projDir);
            var beforeHash = Snapshot(projDir);
            var tempBefore = new HashSet<string>(
                Directory.GetDirectories(Path.GetTempPath(), "inovance-tx-*").Select(Path.GetFileName)!,
                StringComparer.OrdinalIgnoreCase);

            // 1) dryRun: file list, sizes, hashes AND mtimes stay identical (§4.1).
            var (_, outDry) = RunCli("autoshop_upsert_st_pou", new { projectPath = hcp, pouName = "SBR_TX_DRY", pouKind = "SBR", code = "g_dry := 1;", dryRun = true }, txHome);
            using (var d = JsonDocument.Parse(outDry))
                Assert.True(d.RootElement.GetProperty("ok").GetBoolean(), outDry);
            AssertSameMeta(beforeMeta, SnapshotWithMeta(projDir), "after dryRun");

            // 2) externally held exclusive lock -> PROJECT_LOCKED, source untouched (§4.2).
            string locksDir = Path.Combine(txHome, "locks");
            Directory.CreateDirectory(locksDir);
            string lockPath = Path.Combine(locksDir, ProjectWriteLock.LockKey(projDir) + ".lock");
            using (var fs = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
            {
                var (_, outLocked) = RunCli("autoshop_upsert_st_pou", new { projectPath = hcp, pouName = "SBR_TX_LK", pouKind = "SBR", code = "g_lk := 1;" }, txHome);
                using var d = JsonDocument.Parse(outLocked);
                Assert.False(d.RootElement.GetProperty("ok").GetBoolean(), outLocked);
                Assert.Equal("PROJECT_LOCKED", d.RootElement.GetProperty("code").GetString());
            }
            AssertSameMeta(beforeMeta, SnapshotWithMeta(projDir), "after PROJECT_LOCKED");

            // 3) delete_variables without confirm -> CONFIRM_REQUIRED, source untouched (§4.7).
            var (_, outDel) = RunCli("autoshop_delete_variables", new { projectPath = hcp, names = new[] { "NoSuchVar_Tx" } }, txHome);
            using (var d = JsonDocument.Parse(outDel))
            {
                Assert.False(d.RootElement.GetProperty("ok").GetBoolean(), outDel);
                Assert.Equal("CONFIRM_REQUIRED", d.RootElement.GetProperty("code").GetString());
            }
            AssertSameMeta(beforeMeta, SnapshotWithMeta(projDir), "after delete_variables CONFIRM_REQUIRED");

            // 4) PLAN_STALE: source modified after prepare -> apply refuses.
            var (_, outPrep) = RunCli("autoshop_prepare_edit", new
            {
                projectPath = hcp,
                operations = new object[] { new { tool = "upsert_st_pou", args = new { pouName = "SBR_TX_GUARD", pouKind = "SBR", code = "g_guard := 1;" } } }
            }, txHome);
            string stalePlan;
            using (var d = JsonDocument.Parse(outPrep))
            {
                Assert.True(d.RootElement.GetProperty("ok").GetBoolean(), outPrep);
                stalePlan = d.RootElement.GetProperty("planId").GetString()!;
            }
            AssertSameMeta(beforeMeta, SnapshotWithMeta(projDir), "after prepare_edit (guards test)");
            string marker = Path.Combine(projDir, "tx_guard_marker.txt");
            File.WriteAllText(marker, "marker", new UTF8Encoding(false));
            var (_, outStale) = RunCli("autoshop_apply_edit", new { planId = stalePlan, confirm = true }, txHome);
            using (var d = JsonDocument.Parse(outStale))
            {
                Assert.False(d.RootElement.GetProperty("ok").GetBoolean(), outStale);
                Assert.Equal("PLAN_STALE", d.RootElement.GetProperty("code").GetString());
            }
            File.Delete(marker);
            AssertSameMeta(beforeMeta, SnapshotWithMeta(projDir), "after PLAN_STALE");

            // 5) PLAN_EXPIRED (tampered expiry) then cancel -> PLAN_NOT_FOUND.
            string planFile = Path.Combine(txHome, "plans", stalePlan + ".json");
            JsonObject planNode = JsonNode.Parse(File.ReadAllText(planFile))!.AsObject();
            string expiryKey = planNode.Select(kv => kv.Key).FirstOrDefault(k => k.Equals("expiresAtUtc", StringComparison.OrdinalIgnoreCase)) ?? "expiresAtUtc";
            planNode[expiryKey] = DateTime.UtcNow.AddMinutes(-5).ToString("o");
            File.WriteAllText(planFile, planNode.ToJsonString(), new UTF8Encoding(false));
            var (_, outExp) = RunCli("autoshop_apply_edit", new { planId = stalePlan, confirm = true }, txHome);
            using (var d = JsonDocument.Parse(outExp))
            {
                Assert.False(d.RootElement.GetProperty("ok").GetBoolean(), outExp);
                Assert.Equal("PLAN_EXPIRED", d.RootElement.GetProperty("code").GetString());
            }
            AssertSameMeta(beforeMeta, SnapshotWithMeta(projDir), "after PLAN_EXPIRED");
            var (_, outCancel) = RunCli("autoshop_cancel_edit", new { planId = stalePlan }, txHome);
            using (var d = JsonDocument.Parse(outCancel))
                Assert.True(d.RootElement.GetProperty("cancelled").GetBoolean(), outCancel);
            var (_, outGone) = RunCli("autoshop_apply_edit", new { planId = stalePlan, confirm = true }, txHome);
            using (var d = JsonDocument.Parse(outGone))
                Assert.Equal("PLAN_NOT_FOUND", d.RootElement.GetProperty("code").GetString());

            // 6) concurrent write while apply holds the project lock -> PROJECT_LOCKED (§4.3).
            var (_, outPrep2) = RunCli("autoshop_prepare_edit", new
            {
                projectPath = hcp,
                operations = new object[] { new { tool = "upsert_st_pou", args = new { pouName = "SBR_TX_RACE", pouKind = "SBR", code = "g_race := 1;" } } }
            }, txHome);
            string racePlan, raceBackup;
            using (var d = JsonDocument.Parse(outPrep2))
            {
                Assert.True(d.RootElement.GetProperty("ok").GetBoolean(), outPrep2);
                racePlan = d.RootElement.GetProperty("planId").GetString()!;
                raceBackup = d.RootElement.GetProperty("backupId").GetString()!;
            }
            var (applyProc, applyArgFile) = StartCliRaw("autoshop_apply_edit", JsonSerializer.Serialize(new { planId = racePlan, confirm = true }), txHome);
            string raceOut;
            try
            {
                Thread.Sleep(900);
                var (_, outBusy) = RunCli("autoshop_upsert_st_pou", new { projectPath = hcp, pouName = "SBR_TX_BUSY", pouKind = "SBR", code = "g_busy := 1;", dryRun = true }, txHome);
                using (var d = JsonDocument.Parse(outBusy))
                {
                    Assert.False(d.RootElement.GetProperty("ok").GetBoolean(), outBusy);
                    Assert.Equal("PROJECT_LOCKED", d.RootElement.GetProperty("code").GetString());
                }
                raceOut = applyProc.StandardOutput.ReadToEnd();
                _ = applyProc.StandardError.ReadToEnd();
                applyProc.WaitForExit(240_000);
            }
            finally
            {
                try { if (!applyProc.HasExited) applyProc.Kill(true); } catch { }
                try { if (File.Exists(applyArgFile)) File.Delete(applyArgFile); } catch { }
            }
            using (var d = JsonDocument.Parse(raceOut))
            {
                Assert.True(d.RootElement.GetProperty("ok").GetBoolean(), raceOut);
                Assert.True(d.RootElement.GetProperty("applied").GetBoolean(), raceOut);
            }
            var (_, outRestore) = RunCli("autoshop_restore_backup", new { backupId = raceBackup, projectPath = hcp, confirm = true }, txHome);
            using (var d = JsonDocument.Parse(outRestore))
                Assert.True(d.RootElement.GetProperty("restored").GetBoolean(), outRestore);
            AssertSameSnapshot(beforeHash, Snapshot(projDir), "after race restore (content)");

            // 7) report outputs: inside-source rejected (§4.11/13); outside artifact overwrite lifecycle (§4.14).
            var (_, outRepIn) = RunCli("autoshop_review_project", new { projectPath = hcp, reportPath = Path.Combine(projDir, "reports", "review.json") }, txHome);
            using (var d = JsonDocument.Parse(outRepIn))
            {
                Assert.False(d.RootElement.GetProperty("ok").GetBoolean(), outRepIn);
                Assert.Equal("OUTPUT_INSIDE_SOURCE", d.RootElement.GetProperty("code").GetString());
            }
            Assert.False(Directory.Exists(Path.Combine(projDir, "reports")));
            AssertSameMeta(beforeMeta, SnapshotWithMeta(projDir), "after report OUTPUT_INSIDE_SOURCE");

            string outReport = Path.Combine(tmpRoot, "out", "review.json");
            var (_, outRep1) = RunCli("autoshop_review_project", new { projectPath = hcp, reportPath = outReport }, txHome);
            using (var d = JsonDocument.Parse(outRep1))
            {
                Assert.True(d.RootElement.GetProperty("ok").GetBoolean(), outRep1);
                JsonElement man = d.RootElement.GetProperty("artifactManifest");
                Assert.Equal(1, man.GetProperty("artifactsCreated").GetArrayLength());
                Assert.Equal(0, man.GetProperty("artifactsOverwritten").GetArrayLength());
            }
            Assert.True(File.Exists(outReport));
            var (_, outRep2) = RunCli("autoshop_review_project", new { projectPath = hcp, reportPath = outReport }, txHome);
            using (var d = JsonDocument.Parse(outRep2))
            {
                Assert.False(d.RootElement.GetProperty("ok").GetBoolean(), outRep2);
                Assert.Equal("OUTPUT_EXISTS", d.RootElement.GetProperty("code").GetString());
            }
            var (_, outRep3) = RunCli("autoshop_review_project", new { projectPath = hcp, reportPath = outReport, overwrite = true }, txHome);
            using (var d = JsonDocument.Parse(outRep3))
            {
                Assert.True(d.RootElement.GetProperty("ok").GetBoolean(), outRep3);
                JsonElement man = d.RootElement.GetProperty("artifactManifest");
                Assert.Equal(1, man.GetProperty("artifactsOverwritten").GetArrayLength());
                JsonElement ow = man.GetProperty("artifactsOverwritten")[0];
                Assert.False(string.IsNullOrWhiteSpace(ow.GetProperty("sha256Before").GetString()));
                Assert.True(File.Exists(ow.GetProperty("backupPath").GetString()!));
            }

            // 7b) restore_backup with a backupRoot junction that points INTO the project must be refused
            // (review defect 3): resolve the real path, not just the lexical one.
            string bkLink = Path.Combine(tmpRoot, "bk 别名");
            if (TryCreateJunction(bkLink, projDir))
            {
                var (_, outJuncBk) = RunCli("autoshop_restore_backup", new { backupId = "bk-does-not-matter", projectPath = hcp, backupRoot = bkLink, confirm = true }, txHome);
                using (var d = JsonDocument.Parse(outJuncBk))
                {
                    Assert.False(d.RootElement.GetProperty("ok").GetBoolean(), outJuncBk);
                    Assert.Equal("BACKUP_INSIDE_SOURCE", d.RootElement.GetProperty("code").GetString());
                }
                try { Directory.Delete(bkLink); } catch { }
            }

            // 8) no leftovers after failures/commits (§4.8): staging temp roots, commit temp files, plan temp files.
            var tempAfter = Directory.GetDirectories(Path.GetTempPath(), "inovance-tx-*").Select(Path.GetFileName).ToHashSet(StringComparer.OrdinalIgnoreCase);
            tempAfter.ExceptWith(tempBefore);
            Assert.Empty(tempAfter);
            Assert.Empty(Directory.EnumerateFiles(projDir, "*.tx-tmp-*", SearchOption.AllDirectories));
            Assert.Empty(Directory.EnumerateFiles(projDir, "*.tmp-*", SearchOption.AllDirectories));
            if (Directory.Exists(Path.Combine(txHome, "plans")))
                Assert.Empty(Directory.EnumerateFiles(Path.Combine(txHome, "plans"), "*.tmp*", SearchOption.AllDirectories));
        }
        finally
        {
            try { if (Directory.Exists(tmpRoot)) Directory.Delete(tmpRoot, true); } catch { }
        }
    }

    // Live acceptance for the .hcpp build pre-backup / restore loop (§4.5/§4.14 follow-up):
    // build_project over an existing .hcpp backs up the archive (+ "<stem>_project/" scope) with the
    // scope root as manifest ProjectDir, so restore_backup with the same .hcpp path restores the old
    // archive instead of failing with BACKUP_MISMATCH.
    [SkippableFact]
    public void TransactionLayer_OptionalLiveProject_HcppBuildConfirmBackupRestoresArchive()
    {
        string? envProject = Environment.GetEnvironmentVariable("AUTOSHOP_P0B_E2E_PROJECT");
        if (string.IsNullOrWhiteSpace(envProject) || (!File.Exists(envProject) && !Directory.Exists(envProject)))
            Skip.If(true, "Set AUTOSHOP_P0B_E2E_PROJECT to a disposable copy of an AutoShop project (.hcp or directory) to run this live acceptance test.");
        Assert.True(File.Exists(McpExePath), $"Build solution first so '{McpExePath}' exists.");

        string tmpRoot = Path.Combine(Path.GetTempPath(), "inovance_p0b_hcpp_" + Guid.NewGuid().ToString("N")[..8]);
        string txHome = Path.Combine(tmpRoot, "txhome");
        string srcDir = Directory.Exists(envProject!) ? envProject! : Path.GetDirectoryName(envProject!)!;
        string projDir = Path.Combine(tmpRoot, "构建 副本");
        try
        {
            Directory.CreateDirectory(projDir);
            string hcpp = Path.Combine(projDir, "TxBuildSample.hcpp");
            HcppContainer.Pack(srcDir, hcpp);
            string beforeSha = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(hcpp))).ToLowerInvariant();
            string backupRoot = Path.Combine(tmpRoot, "bk");

            // confirm=false -> CONFIRM_REQUIRED, archive untouched.
            var (_, outNo) = RunCli("autoshop_build_project", new { projectPath = hcpp, compile = false, backupRoot }, txHome);
            using (var d = JsonDocument.Parse(outNo))
            {
                Assert.False(d.RootElement.GetProperty("ok").GetBoolean(), outNo);
                Assert.Equal("CONFIRM_REQUIRED", d.RootElement.GetProperty("code").GetString());
            }
            Assert.Equal(beforeSha, Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(hcpp))).ToLowerInvariant());

            // confirm=true -> backup first; result declares buildOutput and the overwritten archive.
            var (_, outBuild) = RunCli("autoshop_build_project", new { projectPath = hcpp, confirm = true, compile = false, backupRoot }, txHome);
            string backupId;
            using (var d = JsonDocument.Parse(outBuild))
            {
                Assert.True(d.RootElement.GetProperty("ok").GetBoolean(), outBuild);
                Assert.Equal("buildOutput", d.RootElement.GetProperty("writeMode").GetString());
                backupId = d.RootElement.GetProperty("backupId").GetString()!;
                JsonElement arc = d.RootElement.GetProperty("overwrittenExistingProject").GetProperty("hcppArchive");
                Assert.Equal(beforeSha, arc.GetProperty("beforeSha256").GetString());
                Assert.Equal("modified", arc.GetProperty("change").GetString());
                Assert.NotEqual(beforeSha, arc.GetProperty("afterSha256").GetString());
            }
            Assert.NotEqual(beforeSha, Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(hcpp))).ToLowerInvariant());

            // restore_backup with the same .hcpp path succeeds and restores the old archive bytes.
            var (_, outRestore) = RunCli("autoshop_restore_backup", new { backupId, projectPath = hcpp, backupRoot, confirm = true }, txHome);
            using (var d = JsonDocument.Parse(outRestore))
            {
                Assert.True(d.RootElement.GetProperty("ok").GetBoolean(), outRestore);
                Assert.True(d.RootElement.GetProperty("verifiedRestored").GetBoolean(), outRestore);
            }
            Assert.Equal(beforeSha, Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(hcpp))).ToLowerInvariant());

            // Restoring again is a no-op.
            var (_, outAgain) = RunCli("autoshop_restore_backup", new { backupId, projectPath = hcpp, backupRoot, confirm = true }, txHome);
            using (var d = JsonDocument.Parse(outAgain))
            {
                Assert.True(d.RootElement.GetProperty("ok").GetBoolean(), outAgain);
                Assert.True(d.RootElement.GetProperty("noChanges").GetBoolean(), outAgain);
            }
        }
        finally
        {
            try { if (Directory.Exists(tmpRoot)) Directory.Delete(tmpRoot, true); } catch { }
        }
    }

    private static string FileSha(string path) =>
        Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant();

    // Live acceptance for a .hcpp project transaction (review defects 1+2):
    // prepare_edit/apply_edit must work on the archive-only .hcpp scope, commit only the archive
    // (no transient "<stem>_project/" files), verify readback in the right directory and restore.
    [SkippableFact]
    public void TransactionLayer_OptionalLiveProject_HcppPrepareApplyReadbackRestore()
    {
        string? envProject = Environment.GetEnvironmentVariable("AUTOSHOP_P0B_E2E_PROJECT");
        if (string.IsNullOrWhiteSpace(envProject) || (!File.Exists(envProject) && !Directory.Exists(envProject)))
            Skip.If(true, "Set AUTOSHOP_P0B_E2E_PROJECT to a disposable copy of an AutoShop project (.hcp or directory) to run this live acceptance test.");
        Assert.True(File.Exists(McpExePath), $"Build solution first so '{McpExePath}' exists.");

        string tmpRoot = Path.Combine(Path.GetTempPath(), "inovance_p0b_hcpptx_" + Guid.NewGuid().ToString("N")[..8]);
        string txHome = Path.Combine(tmpRoot, "txhome");
        string srcDir = Directory.Exists(envProject!) ? envProject! : Path.GetDirectoryName(envProject!)!;
        string projDir = Path.Combine(tmpRoot, "归档 副本");
        try
        {
            Directory.CreateDirectory(projDir);
            string hcpp = Path.Combine(projDir, "TxHcppSample.hcpp");
            HcppContainer.Pack(srcDir, hcpp);
            string beforeSha = FileSha(hcpp);

            var (_, outPrep) = RunCli("autoshop_prepare_edit", new
            {
                projectPath = hcpp,
                operations = new object[]
                {
                    new { tool = "upsert_variables", args = new { tableName = "MainVar", variables = new object[] { new { name = "g_hcppCmp", dataType = "REAL", initValue = "0" } } } },
                    new { tool = "upsert_st_pou", args = new { pouName = "SBR_HCPP_TX", pouKind = "SBR", code = "g_hcppCmp := 1;", packHcpp = false } }
                },
                verify = true,
                compile = true
            }, txHome);
            string planId;
            string backupId;
            using (var d = JsonDocument.Parse(outPrep))
            {
                Assert.True(d.RootElement.GetProperty("ok").GetBoolean(), outPrep);
                planId = d.RootElement.GetProperty("planId").GetString()!;
                backupId = d.RootElement.GetProperty("backupId").GetString()!;
                JsonElement ver = d.RootElement.GetProperty("verification");
                Assert.Equal("readback+compile", ver.GetProperty("method").GetString());
                Assert.True(ver.GetProperty("passed").GetBoolean(), outPrep);
                var expected = d.RootElement.GetProperty("expectedChangedFiles").EnumerateArray().Select(e => e.GetString()).ToList();
                Assert.Equal(new[] { "TxHcppSample.hcpp" }, expected.ToArray());
                Assert.Contains("SBR_HCPP_TX", outPrep);
            }
            Assert.Equal(new[] { "TxHcppSample.hcpp" }, Directory.GetFileSystemEntries(projDir).Select(Path.GetFileName).ToArray());
            Assert.Equal(beforeSha, FileSha(hcpp));

            var (_, outApply) = RunCli("autoshop_apply_edit", new { planId, confirm = true }, txHome);
            using (var d = JsonDocument.Parse(outApply))
            {
                Assert.True(d.RootElement.GetProperty("ok").GetBoolean(), outApply);
                var changed = d.RootElement.GetProperty("changedFiles").EnumerateArray().Select(e => e.GetString()).ToList();
                Assert.Equal(new[] { "TxHcppSample.hcpp" }, changed.ToArray());
            }
            Assert.NotEqual(beforeSha, FileSha(hcpp));
            Assert.Equal(new[] { "TxHcppSample.hcpp" }, Directory.GetFileSystemEntries(projDir).Select(Path.GetFileName).ToArray());

            var (_, outRestore) = RunCli("autoshop_restore_backup", new { backupId, projectPath = hcpp, confirm = true }, txHome);
            using (var d = JsonDocument.Parse(outRestore))
            {
                Assert.True(d.RootElement.GetProperty("ok").GetBoolean(), outRestore);
                Assert.True(d.RootElement.GetProperty("verifiedRestored").GetBoolean(), outRestore);
            }
            Assert.Equal(beforeSha, FileSha(hcpp));
        }
        finally
        {
            try { if (Directory.Exists(tmpRoot)) Directory.Delete(tmpRoot, true); } catch { }
        }
    }

    // Live acceptance for review defect 4: a failed rebuild of an existing target must roll
    // back to the pre-build backup and leave the project byte/timestamp identical.
    [SkippableFact]
    public void TransactionLayer_OptionalLiveProject_BuildFailureRollsBackExistingTarget()
    {
        string? envProject = Environment.GetEnvironmentVariable("AUTOSHOP_P0B_E2E_PROJECT");
        if (string.IsNullOrWhiteSpace(envProject) || (!File.Exists(envProject) && !Directory.Exists(envProject)))
            Skip.If(true, "Set AUTOSHOP_P0B_E2E_PROJECT to a disposable copy of an AutoShop project (.hcp or directory) to run this live acceptance test.");
        Assert.True(File.Exists(McpExePath), $"Build solution first so '{McpExePath}' exists.");

        string tmpRoot = Path.Combine(Path.GetTempPath(), "inovance_p0b_buildrb_" + Guid.NewGuid().ToString("N")[..8]);
        string txHome = Path.Combine(tmpRoot, "txhome");
        string srcDir = Directory.Exists(envProject!) ? envProject! : Path.GetDirectoryName(envProject!)!;
        string projDir = Path.Combine(tmpRoot, "失败 副本", "proj");
        try
        {
            CopyDir(srcDir, projDir);
            string hcpName = Directory.Exists(envProject!) ? Directory.GetFiles(projDir, "*.hcp", SearchOption.TopDirectoryOnly).Select(Path.GetFileName).First()! : Path.GetFileName(envProject!);
            string hcp = Path.Combine(projDir, hcpName);
            var beforeMeta = SnapshotWithMeta(projDir);
            string backupRoot = Path.Combine(tmpRoot, "bk");

            // A declarative ST POU without "code" makes the build body throw after the clean project
            // was already written over the target -> must restore the pre-build backup.
            var (_, outBuild) = RunCli("autoshop_build_project", new
            {
                projectPath = hcp,
                confirm = true,
                compile = false,
                backupRoot,
                pous = new object[] { new { name = "SBR_NO_CODE", kind = "SBR", language = "ST" } }
            }, txHome);
            using (var d = JsonDocument.Parse(outBuild))
            {
                Assert.False(d.RootElement.GetProperty("ok").GetBoolean(), outBuild);
                Assert.Equal("APPLY_FAILED_ROLLED_BACK", d.RootElement.GetProperty("code").GetString());
                Assert.True(d.RootElement.GetProperty("rolledBack").GetBoolean(), outBuild);
                string bid = d.RootElement.GetProperty("backupId").GetString()!;
                Assert.False(string.IsNullOrWhiteSpace(bid));
                Assert.True(File.Exists(Path.Combine(d.RootElement.GetProperty("backupPath").GetString()!, "manifest.json")), outBuild);
            }
            AssertSameContent(beforeMeta, SnapshotWithMeta(projDir), "after failed build rollback");
        }
        finally
        {
            try { if (Directory.Exists(tmpRoot)) Directory.Delete(tmpRoot, true); } catch { }
        }
    }

    // Live acceptance for review defect 4 (compile-failure path): native compile reports failure
    // as an ok=false result object instead of throwing; an existing target must still be rolled back.
    [SkippableFact]
    public void TransactionLayer_OptionalLiveProject_BuildCompileFailureRollsBackExistingTarget()
    {
        string? envProject = Environment.GetEnvironmentVariable("AUTOSHOP_P0B_E2E_PROJECT");
        if (string.IsNullOrWhiteSpace(envProject) || (!File.Exists(envProject) && !Directory.Exists(envProject)))
            Skip.If(true, "Set AUTOSHOP_P0B_E2E_PROJECT to a disposable copy of an AutoShop project (.hcp or directory) to run this live acceptance test.");
        Assert.True(File.Exists(McpExePath), $"Build solution first so '{McpExePath}' exists.");

        string tmpRoot = Path.Combine(Path.GetTempPath(), "inovance_p0b_buildcmprb_" + Guid.NewGuid().ToString("N")[..8]);
        string txHome = Path.Combine(tmpRoot, "txhome");
        string srcDir = Directory.Exists(envProject!) ? envProject! : Path.GetDirectoryName(envProject!)!;
        string projDir = Path.Combine(tmpRoot, "编译失败 副本", "proj");
        try
        {
            CopyDir(srcDir, projDir);
            string hcpName = Directory.Exists(envProject!) ? Directory.GetFiles(projDir, "*.hcp", SearchOption.TopDirectoryOnly).Select(Path.GetFileName).First()! : Path.GetFileName(envProject!);
            string hcp = Path.Combine(projDir, hcpName);
            var beforeMeta = SnapshotWithMeta(projDir);
            string backupRoot = Path.Combine(tmpRoot, "bk");

            // Compiles a POU that references an undefined variable: native compile returns ok=false with
            // errorCount>0 (no exception) after the target has already been rebuilt.
            var (_, outBuild) = RunCli("autoshop_build_project", new
            {
                projectPath = hcp,
                model = "H5U",
                confirm = true,
                compile = true,
                backupRoot,
                pous = new object[] { new { name = "SBR_COMPILE_FAIL", kind = "SBR", language = "ST", code = "g_not_defined_xyz := 1;" } }
            }, txHome);
            using (var d = JsonDocument.Parse(outBuild))
            {
                Assert.False(d.RootElement.GetProperty("ok").GetBoolean(), outBuild);
                Assert.Equal("APPLY_FAILED_ROLLED_BACK", d.RootElement.GetProperty("code").GetString());
                Assert.True(d.RootElement.GetProperty("rolledBack").GetBoolean(), outBuild);
                JsonElement comp = d.RootElement.GetProperty("compile");
                Assert.False(comp.GetProperty("ok").GetBoolean(), outBuild);
                Assert.True(comp.GetProperty("errorCount").GetInt32() >= 1, outBuild);
                string bid = d.RootElement.GetProperty("backupId").GetString()!;
                Assert.False(string.IsNullOrWhiteSpace(bid));
                Assert.True(File.Exists(Path.Combine(d.RootElement.GetProperty("backupPath").GetString()!, "manifest.json")), outBuild);
            }
            AssertSameContent(beforeMeta, SnapshotWithMeta(projDir), "after failed compile rollback");
        }
        finally
        {
            try { if (Directory.Exists(tmpRoot)) Directory.Delete(tmpRoot, true); } catch { }
        }
    }
}
