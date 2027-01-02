using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using InovanceAutoshop.Worker;
using Xunit;

namespace InovanceAutoshop.Tests;

public class ProjectTransactionUnitTests
{
    private static string TempRoot(string tag)
    {
        string dir = Path.Combine(Path.GetTempPath(), "inovance_tx_unit_" + tag + "_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void Write(string root, string rel, string content)
    {
        string path = Path.Combine(root, rel.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content, new UTF8Encoding(false));
    }

    [Fact]
    public void WriteToolCatalog_DeclaresRequiredToolsAndMetadata()
    {
        string[] required =
        {
            "import_library", "configure_hardware", "configure_motion_axes", "upsert_enums", "upsert_structs",
            "upsert_variables", "delete_variables", "write_ladder_il", "upsert_st_pou", "rename_pou", "delete_pou"
        };
        foreach (string tool in required)
        {
            WriteToolMeta m = WriteToolCatalog.Get(tool);
            Assert.Equal("sourceMutation", m.WriteMode);
            Assert.Equal("never", m.AllowedInsideProject);
            Assert.NotEmpty(m.AllowedSourceGlobs);
            Assert.Empty(m.AllowedArtifactGlobs);
            Assert.True(WriteToolCatalog.IsSourceMutator(tool));
        }
        Assert.True(WriteToolCatalog.Get("delete_variables").RequiresConfirm);
        Assert.True(WriteToolCatalog.Get("delete_pou").RequiresConfirm);
        Assert.True(WriteToolCatalog.Get("rename_pou").RequiresConfirm);
        Assert.False(WriteToolCatalog.Get("upsert_st_pou").RequiresConfirm);
        Assert.Throws<TransactionException>(() => WriteToolCatalog.Get("compile_project"));
        Assert.Throws<TransactionException>(() => WriteToolCatalog.Get("delete_everything"));
    }

    [Fact]
    public void LegacyCompatPolicy_ConfirmResolution_OnlyExemptsPreExistingMainTools()
    {
        foreach (string truthy in new[] { "1", "true", " TRUE ", "yes", "on" })
            Assert.True(LegacyCompatPolicy.ParseEnabled(truthy), truthy);
        foreach (string? falsy in new[] { null, "", "  ", "0", "false", "no", "off", "maybe" })
            Assert.False(LegacyCompatPolicy.ParseEnabled(falsy), falsy ?? "<null>");

        string[] legacyTools = { "delete_variables", "delete_pou", "rename_pou", "build_project" };
        foreach (string tool in legacyTools)
        {
            Assert.True(LegacyCompatPolicy.IsLegacyConfirmExempt(tool));
            Assert.False(LegacyCompatPolicy.ResolveConfirm(tool, null, compatEnabled: false), tool + " default-off omitted");
            Assert.True(LegacyCompatPolicy.ResolveConfirm(tool, null, compatEnabled: true), tool + " legacy omitted");
            Assert.False(LegacyCompatPolicy.ResolveConfirm(tool, false, compatEnabled: true), tool + " explicit false");
            Assert.True(LegacyCompatPolicy.ResolveConfirm(tool, true, compatEnabled: false), tool + " explicit true");
        }

        foreach (string tool in new[] { "convert_ladder_inplace", "restore_backup", "apply_edit", "upsert_st_pou", "compile_project", "" })
        {
            Assert.False(LegacyCompatPolicy.IsLegacyConfirmExempt(tool), tool);
            Assert.False(LegacyCompatPolicy.ResolveConfirm(tool, null, compatEnabled: true), tool + " stays strict");
        }

        Assert.True(LegacyCompatPolicy.IsLegacyConfirmExempt("DELETE_POU"));
        Assert.True(LegacyCompatPolicy.IsLegacyConfirmExempt("Build_Project"));
    }

    [Fact]
    public void LegacyCompatPolicy_ParseConfirmArgument_MalformedValueRejectsInsteadOfOmitted()
    {
        static bool? Parse(string json)
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            return LegacyCompatPolicy.ParseConfirmArgument(doc.RootElement);
        }

        Assert.Null(Parse("{}"));
        Assert.Null(Parse("{\"confirm\":null}"));
        Assert.True(Parse("{\"confirm\":true}"));
        Assert.False(Parse("{\"confirm\":false}"));
        Assert.True(Parse("{\"confirm\":\"true\"}"));
        Assert.True(Parse("{\"confirm\":\" TRUE \"}"));
        Assert.False(Parse("{\"confirm\":\"false\"}"));
        Assert.False(Parse("{\"confirm\":\"maybe\"}"));
        Assert.False(Parse("{\"confirm\":\"\"}"));
        Assert.False(Parse("{\"confirm\":1}"));
        Assert.False(Parse("{\"confirm\":0}"));
        Assert.False(Parse("{\"confirm\":{}}"));
        Assert.False(Parse("{\"confirm\":[]}"));

        // A malformed explicit confirm must not be treated as omitted under the compat switch.
        Assert.False(LegacyCompatPolicy.ResolveConfirm("delete_pou", Parse("{\"confirm\":\"maybe\"}"), compatEnabled: true));
        Assert.False(LegacyCompatPolicy.ResolveConfirm("delete_pou", Parse("{\"confirm\":1}"), compatEnabled: true));
        Assert.True(LegacyCompatPolicy.ResolveConfirm("delete_pou", Parse("{}"), compatEnabled: true));
        Assert.True(LegacyCompatPolicy.ResolveConfirm("delete_pou", Parse("{\"confirm\":null}"), compatEnabled: true));
        Assert.False(LegacyCompatPolicy.ResolveConfirm("delete_pou", Parse("{}"), compatEnabled: false));
    }

    [Fact]
    public void ScopeRules_ResolveHcpDirectoryAndHcppScopes()
    {
        string root = TempRoot("scope");
        try
        {
            string dir = Path.Combine(root, "proj");
            Directory.CreateDirectory(dir);
            Write(dir, "P1.hcp", "<x/>");
            string hcppDir = Path.Combine(root, "packed");
            Directory.CreateDirectory(hcppDir);
            Write(hcppDir, "P2.hcpp", "PPCH");
            Write(hcppDir, "P2_project/Main.gvt", "g");
            Write(hcppDir, "unrelated.txt", "ignore");

            var byHcp = TransactionScopeRules.Resolve(Path.Combine(dir, "P1.hcp"));
            Assert.Equal("hcp", byHcp.Kind);
            Assert.Equal(dir, byHcp.RootDir);
            Assert.Equal("P1.hcp", byHcp.HcpFileName);
            Assert.True(byHcp.MatchesScope("anything/inside.gvt"));

            var byDir = TransactionScopeRules.Resolve(dir);
            Assert.Equal("directory", byDir.Kind);
            Assert.Equal("P1.hcp", byDir.HcpFileName);

            var byHcpp = TransactionScopeRules.Resolve(Path.Combine(hcppDir, "P2.hcpp"));
            Assert.Equal("hcpp", byHcpp.Kind);
            Assert.Equal(hcppDir, byHcpp.RootDir);
            Assert.True(byHcpp.MatchesScope("P2.hcpp"));
            Assert.True(byHcpp.MatchesScope("P2_project/Main.gvt"));
            Assert.False(byHcpp.MatchesScope("unrelated.txt"));
            Assert.Equal(Path.Combine("stage", "P2.hcpp"), byHcpp.StagedProjectPath("stage"));
            Assert.Equal("P2_project/P2.hcp", byHcpp.StagedHcpRelativePath());

            DirectorySnapshot snap = TransactionRules.CaptureScope(byHcpp, hcppDir);
            Assert.Equal(2, snap.Files.Count);
            Assert.DoesNotContain("unrelated.txt", snap.Files.Keys);

            Assert.Throws<TransactionException>(() => TransactionScopeRules.Resolve(Path.Combine(root, "missing.hcp")));
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public void Classify_SeparatesSourceArtifactsAndUnexpectedChanges()
    {
        var diff = new FileDiff();
        diff.Modified.Add(new FileChange("Main.gvt", "modified", 1, 2, "a", "b"));
        diff.Added.Add(new FileChange("P2_project/Main.gvt", "added", null, 2, null, "c"));
        diff.Modified.Add(new FileChange("exports/hmi.csv", "modified", 1, 1, "a", "c"));
        diff.Added.Add(new FileChange("exports/new.csv", "added", null, 1, null, "d"));
        diff.Removed.Add(new FileChange("reports/old.csv", "removed", 1, null, "e", null));
        diff.Added.Add(new FileChange("leftover.tmp", "added", null, 1, null, "f"));
        diff.Modified.Add(new FileChange("tool.exe", "modified", 1, 1, "a", "b"));
        diff.Removed.Add(new FileChange("folder.txt", "removed", 5, null, "g", null));

        var cls = TransactionRules.Classify(diff, WriteToolCatalog.SourceGlobs, WriteToolCatalog.ArtifactGlobs);

        Assert.Equal(3, cls.SourceChanged.Count); // Main.gvt, _project/Main.gvt, folder.txt
        Assert.Contains(cls.SourceChanged, c => c.RelativePath == "folder.txt" && c.ChangeType == "removed");
        Assert.Single(cls.ArtifactsOverwritten);
        Assert.Equal("exports/hmi.csv", cls.ArtifactsOverwritten[0].RelativePath);
        Assert.Single(cls.ArtifactsCreated);
        Assert.Equal("exports/new.csv", cls.ArtifactsCreated[0].RelativePath);
        Assert.Single(cls.ArtifactsDeleted);
        Assert.Equal("reports/old.csv", cls.ArtifactsDeleted[0].RelativePath);
        Assert.Equal(2, cls.Unexpected.Count);
        Assert.Contains(cls.Unexpected, c => c.RelativePath == "leftover.tmp");
        Assert.Contains(cls.Unexpected, c => c.RelativePath == "tool.exe");
        Assert.True(cls.HasUnexpected);
    }

    [Fact]
    public void CompareExpected_DetectsExactExtraMissingAndMismatch()
    {
        var expected = new List<FileChange>
        {
            new("Main.gvt", "modified", 3, 3, "aa", "bb"),
            new("New.ST", "added", null, 2, null, "cc"),
            new("Old.ST", "removed", 2, null, "dd", null)
        };
        var exact = expected.Select(c => c with { }).ToList();
        Assert.True(TransactionRules.CompareExpected(expected, exact).IsExact);

        var withExtra = expected.Concat(new[] { new FileChange("Extra.ST", "added", null, 1, null, "ee") }).ToList();
        var cmpExtra = TransactionRules.CompareExpected(expected, withExtra);
        Assert.Single(cmpExtra.Extra);
        Assert.False(cmpExtra.IsExact);

        var withMissing = expected.Take(2).ToList();
        var cmpMissing = TransactionRules.CompareExpected(expected, withMissing);
        Assert.Single(cmpMissing.Missing);
        Assert.Equal("Old.ST", cmpMissing.Missing[0].RelativePath);

        var withMismatch = expected.Select(c => c.RelativePath == "Main.gvt" ? c with { AfterSha256 = "zz" } : c).ToList();
        var cmpMismatch = TransactionRules.CompareExpected(expected, withMismatch);
        Assert.Single(cmpMismatch.Mismatched);
        Assert.False(cmpMismatch.IsExact);
    }

    [Fact]
    public void WriteLock_IsExclusive_RemovesOnRelease_AndCleansStaleLocks()
    {
        string root = TempRoot("lock");
        try
        {
            string locks = Path.Combine(root, "locks");
            string project = Path.Combine(root, "proj");
            Directory.CreateDirectory(project);

            ProjectWriteLock? first = ProjectWriteLock.TryAcquire(locks, project, "test-1", out string? err);
            Assert.NotNull(first);
            Assert.Null(err);

            ProjectWriteLock? second = ProjectWriteLock.TryAcquire(locks, project, "test-2", out string? err2);
            Assert.Null(second);
            Assert.Contains("PROJECT_LOCKED", err2);

            string lockFile = first!.LockPath;
            Assert.True(File.Exists(lockFile));
            first.Dispose();
            Assert.False(File.Exists(lockFile));

            ProjectWriteLock? third = ProjectWriteLock.TryAcquire(locks, project, "test-3", out _);
            Assert.NotNull(third);
            third!.Dispose();

            // Simulate a stale lock left behind by a crashed writer.
            File.WriteAllText(lockFile, "{\"pid\":1}");
            File.SetLastWriteTimeUtc(lockFile, DateTime.UtcNow.AddHours(-1));
            ProjectWriteLock? staleRetry = ProjectWriteLock.TryAcquire(locks, project, "test-4", out string? err4, TimeSpan.FromMinutes(5));
            Assert.NotNull(staleRetry);
            Assert.Null(err4);
            staleRetry!.Dispose();
            Assert.False(File.Exists(lockFile));
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public void Backup_CreateVerifyRestore_RoundTripsAndDetectsTampering()
    {
        string root = TempRoot("backup");
        try
        {
            string backups = Path.Combine(root, "backups");
            string proj = Path.Combine(root, "proj");
            Write(proj, "Main.hcp", "<hcp/>");
            Write(proj, "Main.gvt", "gvt-v1");
            Write(proj, "Old.ST", "old");
            Write(proj, "Sub/Inner.stru", "s1");

            DirectorySnapshot before = ProjectSnapshotRules.CaptureDirectory(proj);
            BackupManifest manifest = ProjectBackupStore.Create(backups, proj, includeRel: null, "test", "unit");
            Assert.Equal(4, manifest.FileCount);
            Assert.Equal(before.Fingerprint, manifest.ProjectFingerprint);
            Assert.True(File.Exists(Path.Combine(manifest.BackupPath, ProjectBackupStore.ManifestFileName)));

            // mutate: modify, add, remove
            Write(proj, "Main.gvt", "gvt-v2-CHANGED");
            Write(proj, "New.ST", "new-file");
            File.Delete(Path.Combine(proj, "Old.ST"));
            Write(proj, "Sub/Inner.stru", "s2");

            var (dir, loaded) = ProjectBackupStore.FindAndVerify(backups, manifest.BackupId);
            Assert.Equal(manifest.BackupPath, dir);
            ProjectBackupStore.VerifyBackupIntegrity(dir, loaded);

            DirectorySnapshot mid = ProjectSnapshotRules.CaptureDirectory(proj);
            ProjectBackupStore.RestoreOutcome outcome = ProjectBackupStore.RestoreInto(dir, loaded, proj, mid);
            Assert.Contains("New.ST", outcome.Removed);
            Assert.Contains("Old.ST", outcome.Added);
            Assert.Contains("Main.gvt", outcome.Restored);
            Assert.Contains("Sub/Inner.stru", outcome.Restored);

            DirectorySnapshot after = ProjectSnapshotRules.CaptureDirectory(proj);
            Assert.Equal(before.Fingerprint, after.Fingerprint);
            Assert.Equal(4, after.Files.Count);

            // Tampered backup is rejected.
            string backupFile = Path.Combine(dir, "Main.gvt");
            File.AppendAllText(backupFile, "corrupt");
            var ex = Assert.Throws<TransactionException>(() => ProjectBackupStore.FindAndVerify(backups, manifest.BackupId));
            Assert.Equal(TransactionCodes.BackupMismatch, ex.Code);

            // Missing backup -> BACKUP_NOT_FOUND; traversal id rejected.
            var missing = Assert.Throws<TransactionException>(() => ProjectBackupStore.FindAndVerify(backups, "bk-does-not-exist"));
            Assert.Equal(TransactionCodes.BackupNotFound, missing.Code);
            var traversal = Assert.Throws<TransactionException>(() => ProjectBackupStore.FindAndVerify(backups, "../proj"));
            Assert.Equal(TransactionCodes.BackupNotFound, traversal.Code);
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public void Commit_AppliesChanges_AndRollsBackOnFaultInjection()
    {
        string root = TempRoot("commit");
        try
        {
            string proj = Path.Combine(root, "proj");
            Write(proj, "Main.hcp", "<hcp/>");
            Write(proj, "A.gvt", "a-v1");
            Write(proj, "B.gvt", "b-v1");
            Write(proj, "Old.ST", "old-body");
            var scope = TransactionScopeRules.Resolve(proj);

            DirectorySnapshot baseline = TransactionRules.CaptureScope(scope, proj);
            string staging = Path.Combine(root, "staging");
            StagingWorkspace.CopyDirectory(proj, staging);
            Write(staging, "A.gvt", "a-v2");
            Write(staging, "B.gvt", "b-v2");
            File.Delete(Path.Combine(staging, "Old.ST"));
            Write(staging, "New.ST", "new-body");
            DirectorySnapshot stagedSnap = TransactionRules.CaptureScope(scope, staging);
            FileDiff diff = ProjectSnapshotRules.Diff(baseline, stagedSnap);
            Assert.Single(diff.Added);
            Assert.Equal(2, diff.Modified.Count);
            Assert.Single(diff.Removed);

            string backups = Path.Combine(root, "backups");
            BackupManifest backup = ProjectBackupStore.Create(backups, proj, null, "pre-commit", "unit");

            // 1) Fault injection mid-commit -> rollback to baseline, nothing left behind.
            var res = TransactionCommitter.Commit(scope, staging, proj, backup.BackupPath, baseline, diff,
                (kind, rel) => { if (kind == "removed") throw new IOException("injected fault at " + rel); });
            Assert.False(res.Ok);
            Assert.True(res.RolledBack);
            Assert.False(res.RollbackFailed);
            Assert.Contains("injected fault", res.Error);
            DirectorySnapshot afterFault = TransactionRules.CaptureScope(scope, proj);
            Assert.Equal(baseline.Fingerprint, afterFault.Fingerprint);
            Assert.False(File.Exists(Path.Combine(proj, "New.ST")));
            Assert.Empty(Directory.EnumerateFiles(proj, "*.tx-tmp-*", SearchOption.AllDirectories));

            // 2) Real commit applies all changes.
            var ok = TransactionCommitter.Commit(scope, staging, proj, backup.BackupPath, baseline, diff, null);
            Assert.True(ok.Ok);
            DirectorySnapshot afterOk = TransactionRules.CaptureScope(scope, proj);
            Assert.Equal(stagedSnap.Fingerprint, afterOk.Fingerprint);
            Assert.Equal("a-v2", File.ReadAllText(Path.Combine(proj, "A.gvt")));
            Assert.True(File.Exists(Path.Combine(proj, "New.ST")));
            Assert.False(File.Exists(Path.Combine(proj, "Old.ST")));
            Assert.Empty(Directory.EnumerateFiles(proj, "*.tx-tmp-*", SearchOption.AllDirectories));
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public void ArtifactOutputs_CreateBackupBeforeOverwriteAndManifest()
    {
        string root = TempRoot("artifact");
        try
        {
            var store = new TransactionStore(Path.Combine(root, "tx"));
            string outFile = Path.Combine(root, "report.json");
            byte[] first = Encoding.UTF8.GetBytes("{\"v\":1}");
            byte[] second = Encoding.UTF8.GetBytes("{\"v\":2}");

            var w1 = ArtifactOutputs.WriteBytes(store, outFile, first, overwrite: false);
            Assert.True(w1.Ok);
            Assert.False(w1.Record.Overwritten);
            Assert.Equal("created", w1.Record.ChangeType);
            Assert.Equal(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(first)).ToLowerInvariant(), w1.Record.Sha256);
            Assert.Equal(first, File.ReadAllBytes(outFile));
            var m1 = ArtifactOutputs.BuildManifest(w1.Record, true);
            Assert.Equal("artifactOutput", m1["writeMode"]!.GetValue<string>());
            Assert.Single(m1["artifactsCreated"]!.AsArray());
            Assert.Empty(m1["artifactsOverwritten"]!.AsArray());

            // Existing file without overwrite -> OUTPUT_EXISTS, file untouched.
            var w2 = ArtifactOutputs.WriteBytes(store, outFile, second, overwrite: false);
            Assert.False(w2.Ok);
            Assert.Equal(TransactionCodes.OutputExists, w2.Code);
            Assert.Equal(first, File.ReadAllBytes(outFile));

            // Overwrite -> old bytes backed up, before/after hashes recorded.
            var w3 = ArtifactOutputs.WriteBytes(store, outFile, second, overwrite: true);
            Assert.True(w3.Ok);
            Assert.True(w3.Record.Overwritten);
            Assert.Equal(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(first)).ToLowerInvariant(), w3.Record.Sha256Before);
            Assert.Equal(w1.Record.Sha256, w3.Record.Sha256Before);
            Assert.Equal(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(second)).ToLowerInvariant(), w3.Record.Sha256);
            Assert.True(File.Exists(w3.Record.BackupPath));
            Assert.Equal(first, File.ReadAllBytes(w3.Record.BackupPath!));
            Assert.StartsWith(ArtifactOutputs.BackupRoot(store), w3.Record.BackupPath!);
            var m3 = ArtifactOutputs.BuildManifest(w3.Record, false);
            Assert.Empty(m3["artifactsCreated"]!.AsArray());
            Assert.Single(m3["artifactsOverwritten"]!.AsArray());
            Assert.Equal(w3.Record.BackupPath, m3["artifactsOverwritten"]![0]!["backupPath"]!.GetValue<string>());
            Assert.Equal(second, File.ReadAllBytes(outFile));
            Assert.Empty(Directory.EnumerateFiles(root, "*.tmp-*", SearchOption.AllDirectories));

            string ledger = ArtifactOutputs.WriteLedger(store, "diff_project", w3.Record, false);
            Assert.True(File.Exists(ledger));
            Assert.Contains("artifact-write", File.ReadAllText(ledger));
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public void Store_SavesLoadsDeletesPlans_AndRejectsInvalidInputs()
    {
        string root = TempRoot("store");
        try
        {
            string data = Path.Combine(root, "data");
            string proj = Path.Combine(root, "proj");
            Directory.CreateDirectory(proj);
            var store = new TransactionStore(data);
            Assert.Equal(Path.Combine(data, "plans"), store.PlansDir);

            var plan = new TransactionPlan
            {
                PlanId = "plan-20261231-120000-abcd1234",
                State = "prepared",
                ProjectPath = proj,
                ProjectDir = proj,
                ProjectKind = "directory",
                BaseFingerprint = "f",
                ExpectedChanges = new List<FileChange> { new("A.gvt", "modified", 1, 2, "x", "y") }
            };
            store.SavePlan(plan);
            TransactionPlan loaded = store.LoadPlan(plan.PlanId);
            Assert.Equal(plan.PlanId, loaded.PlanId);
            Assert.Single(loaded.ExpectedChanges);
            Assert.Equal("y", loaded.ExpectedChanges[0].AfterSha256);
            store.DeletePlan(plan.PlanId);
            var nf = Assert.Throws<TransactionException>(() => store.LoadPlan(plan.PlanId));
            Assert.Equal(TransactionCodes.PlanNotFound, nf.Code);
            var bad = Assert.Throws<TransactionException>(() => store.LoadPlan("../evil"));
            Assert.Equal(TransactionCodes.PlanNotFound, bad.Code);

            // Backup root inside the project is refused; outside is accepted.
            var inside = Assert.Throws<TransactionException>(() => store.ResolveBackupRoot(Path.Combine(proj, "baks"), proj));
            Assert.Equal(TransactionCodes.BackupInsideSource, inside.Code);
            string outside = store.ResolveBackupRoot(Path.Combine(root, "baks"), proj);
            Assert.Equal(Path.GetFullPath(Path.Combine(root, "baks")), outside);
            string defaultRoot = store.ResolveBackupRoot(null, proj);
            Assert.Equal(Path.Combine(data, "backups"), defaultRoot);
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public void NewProjectTargetRules_DetectsClearAndOccupiedTargets()
    {
        string root = TempRoot("newproj");
        try
        {
            // .hcp target inside a directory that does not exist yet -> clear
            string missingDir = Path.Combine(root, "fresh");
            NewProjectTargetProbe p1 = NewProjectTargetRules.Probe(Path.Combine(missingDir, "P1.hcp"));
            Assert.Equal("hcp", p1.Kind);
            Assert.True(p1.IsClear);
            Assert.Equal(Path.Combine(missingDir, "P1.hcp"), p1.TargetHcpPath);

            // empty existing directory -> clear
            string emptyDir = Path.Combine(root, "empty");
            Directory.CreateDirectory(emptyDir);
            Assert.True(NewProjectTargetRules.Probe(Path.Combine(emptyDir, "P1.hcp")).IsClear);
            Assert.True(NewProjectTargetRules.Probe(emptyDir).IsClear);

            // existing .hcp file -> not clear
            Write(emptyDir, "P1.hcp", "<x/>");
            NewProjectTargetProbe p3 = NewProjectTargetRules.Probe(Path.Combine(emptyDir, "P1.hcp"));
            Assert.False(p3.IsClear);
            Assert.True(p3.TargetFileExists);
            Assert.Contains(Path.Combine(emptyDir, "P1.hcp"), p3.ExistingPaths());

            // directory path whose dir already holds files -> not clear
            NewProjectTargetProbe p4 = NewProjectTargetRules.Probe(emptyDir);
            Assert.Equal("directory", p4.Kind);
            Assert.False(p4.IsClear);
            Assert.False(p4.TargetDirEmpty);
            Assert.Equal(Path.Combine(emptyDir, "empty.hcp"), p4.TargetHcpPath);

            // .hcpp target: existing working dir with content -> not clear
            string packParent = Path.Combine(root, "pack");
            Directory.CreateDirectory(packParent);
            NewProjectTargetProbe p5 = NewProjectTargetRules.Probe(Path.Combine(packParent, "Line.hcpp"));
            Assert.Equal("hcpp", p5.Kind);
            Assert.True(p5.IsClear);
            string workDir = Path.Combine(packParent, "Line_project");
            Write(workDir, "Line.hcp", "<x/>");
            NewProjectTargetProbe p6 = NewProjectTargetRules.Probe(Path.Combine(packParent, "Line.hcpp"));
            Assert.False(p6.IsClear);
            Assert.True(p6.WorkDirExists);
            Assert.False(p6.WorkDirEmpty);
            Assert.Contains(workDir, p6.ExistingPaths());
            // .hcpp archive alone also counts as existing content
            File.WriteAllText(Path.Combine(packParent, "Other.hcpp"), "x");
            NewProjectTargetProbe p7 = NewProjectTargetRules.Probe(Path.Combine(packParent, "Other.hcpp"));
            Assert.False(p7.IsClear);
            Assert.True(p7.TargetFileExists);
            Assert.False(p7.TargetDirExists);
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public void BuildOverwriteRules_ComparesBackupManifestToRebuiltProject()
    {
        string root = TempRoot("buildovr");
        try
        {
            string proj = Path.Combine(root, "proj");
            Write(proj, "a.st", "A1");
            Write(proj, "b.gvt", "B1");
            Write(proj, "sub/c.ld", "C1");
            string backupsRoot = Path.Combine(root, "backups");
            BackupManifest manifest = ProjectBackupStore.Create(backupsRoot, proj, null, "pre-build-overwrite", "build_project");
            Assert.Equal(ProjectPaths.Normalize(proj), manifest.ProjectDir);
            Assert.Equal(3, manifest.FileCount);

            // manifestProjectDir override records the real target while backing up another temp copy
            string other = Path.Combine(root, "unpacked");
            Write(other, "x.hcp", "<x/>");
            BackupManifest overridden = ProjectBackupStore.Create(backupsRoot, other, null, "pre-build-overwrite", "build_project", manifestProjectDir: proj);
            Assert.Equal(ProjectPaths.Normalize(proj), overridden.ProjectDir);
            Assert.Equal(1, overridden.FileCount);

            // rebuild simulation: modify a, delete b, keep sub/c identical, create d.hcp
            File.WriteAllText(Path.Combine(proj, "a.st"), "A2");
            File.Delete(Path.Combine(proj, "b.gvt"));
            File.WriteAllText(Path.Combine(proj, "d.hcp"), "<hcp/>");

            BuildOverwriteDiff diff = BuildOverwriteRules.CompareWithManifest(manifest, proj);
            Assert.True(diff.HasChanges);
            Assert.Equal(new[] { "d.hcp" }, diff.Created);
            Assert.Equal(new[] { "a.st" }, diff.Modified);
            Assert.Equal(new[] { "b.gvt" }, diff.Removed);
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public void PlanUsesManagedConvertReadback_OnlyWhenAllOperationsAreConvert()
    {
        Assert.False(TransactionRules.PlanUsesManagedConvertReadback(null));
        Assert.False(TransactionRules.PlanUsesManagedConvertReadback(new List<PlanOperation>()));
        Assert.False(TransactionRules.PlanUsesManagedConvertReadback(new List<PlanOperation>
        {
            new() { Tool = "upsert_st_pou" }
        }));
        Assert.True(TransactionRules.PlanUsesManagedConvertReadback(new List<PlanOperation>
        {
            new() { Tool = "convert_ladder_inplace" }
        }));
        Assert.True(TransactionRules.PlanUsesManagedConvertReadback(new List<PlanOperation>
        {
            new() { Tool = "convert_ladder_inplace" },
            new() { Tool = "convert_ladder_inplace" }
        }));
        Assert.False(TransactionRules.PlanUsesManagedConvertReadback(new List<PlanOperation>
        {
            new() { Tool = "convert_ladder_inplace" },
            new() { Tool = "upsert_st_pou" }
        }));
    }
}
