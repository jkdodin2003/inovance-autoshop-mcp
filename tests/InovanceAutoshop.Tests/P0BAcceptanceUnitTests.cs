using System.Diagnostics;
using System.Text;
using System.Text.Json;
using InovanceAutoshop.Worker;
using Xunit;

namespace InovanceAutoshop.Tests;

// Acceptance coverage for the P0-B checklist items that can be verified without AutoShop:
//  - §4.17 path escapes (.. / junction / case / trailing-space variants, report outputs, backup root)
//  - §4.16 artifact output failure cleanup (existing artifact intact, no temp leftovers)
//  - §4.9  read-only target / long path explicit failures
//  - §4.3  concurrent lock acquisition
public class P0BAcceptanceUnitTests
{
    private static string TempRoot(string tag)
    {
        string dir = Path.Combine(Path.GetTempPath(), "inovance_p0b_acc_" + tag + "_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void Write(string root, string rel, string content)
    {
        string path = Path.Combine(root, rel.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content, new UTF8Encoding(false));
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

    [Fact]
    public void OutputPolicy_RejectsTraversalJunctionCaseAndTrailingVariants()
    {
        string root = TempRoot("escape");
        try
        {
            string proj = Path.Combine(root, "proj");
            Write(proj, "folder.txt", "folder-index");
            Write(proj, "Main.hcp", "<hcp/>");
            Write(proj, "exports/old.csv", "old-artifact");
            Directory.CreateDirectory(Path.Combine(proj, "exports", "sub"));
            string outside = Path.Combine(root, "outside");
            Directory.CreateDirectory(outside);

            // Baseline: inside source without opt-in -> OUTPUT_INSIDE_SOURCE; with opt-in + glob -> allowed.
            var c1 = HmiOutputPolicy.Check(Path.Combine(proj, "exports", "new.csv"), proj, overwrite: false, allowInsideProject: false);
            Assert.Equal(HmiOutputPolicy.CodeOutputInsideSource, c1.Code);
            var c2 = HmiOutputPolicy.Check(Path.Combine(proj, "exports", "new.csv"), proj, overwrite: false, allowInsideProject: true);
            Assert.True(c2.Ok, c2.Error);
            Assert.True(c2.InsideSource);

            // '..' traversal resolves inside source: cannot dodge the glob or the source-file overwrite ban.
            var c3 = HmiOutputPolicy.Check(Path.Combine(proj, "exports", "..", "new.csv"), proj, overwrite: false, allowInsideProject: true);
            Assert.Equal(HmiOutputPolicy.CodeOutputInsideSource, c3.Code);
            var c4 = HmiOutputPolicy.Check(Path.Combine(proj, "exports", "..", "folder.txt"), proj, overwrite: true, allowInsideProject: true);
            Assert.Equal(HmiOutputPolicy.CodeSourceOverwriteForbidden, c4.Code);
            var c5 = HmiOutputPolicy.Check(Path.Combine(proj, "exports", "sub", "..", "..", "folder.txt"), proj, overwrite: true, allowInsideProject: true);
            Assert.Equal(HmiOutputPolicy.CodeSourceOverwriteForbidden, c5.Code);
            // Existing non-glob source file inside a glob folder is still protected.
            var c6 = HmiOutputPolicy.Check(Path.Combine(proj, "Main.hcp"), proj, overwrite: true, allowInsideProject: true);
            Assert.Equal(HmiOutputPolicy.CodeSourceOverwriteForbidden, c6.Code);

            // Case variants match the declared globs (same file on Windows), trailing space trims to the same path
            // and therefore still hits the source-file overwrite ban.
            var c7 = HmiOutputPolicy.Check(Path.Combine(proj, "EXPORTS", "NEW.CSV"), proj, overwrite: false, allowInsideProject: true);
            Assert.True(c7.Ok, c7.Error);
            var c8 = HmiOutputPolicy.Check(Path.Combine(proj, "exports", "new.csv") + " ", proj, overwrite: false, allowInsideProject: true);
            Assert.True(c8.Ok, c8.Error);
            var c9 = HmiOutputPolicy.Check(Path.Combine(proj, "folder.txt") + " ", proj, overwrite: true, allowInsideProject: true);
            Assert.Equal(HmiOutputPolicy.CodeSourceOverwriteForbidden, c9.Code);
            var c10 = HmiOutputPolicy.Check(Path.Combine(proj, "exports ") + Path.DirectorySeparatorChar + "new.csv", proj, overwrite: false, allowInsideProject: true);
            Assert.Equal(HmiOutputPolicy.CodeOutputInsideSource, c10.Code);

            // A junction inside the project pointing outside: writes through it are refused.
            string juncOut = Path.Combine(proj, "exports", "junc_out");
            if (TryCreateJunction(juncOut, outside))
            {
                var c11 = HmiOutputPolicy.Check(Path.Combine(juncOut, "evil.csv"), proj, overwrite: false, allowInsideProject: true);
                Assert.Equal(HmiOutputPolicy.CodeOutputInsideSource, c11.Code);
            }

            // A junction OUTSIDE pointing into the project: the path looks outside lexically but resolves inside.
            string juncIn = Path.Combine(outside, "junc_in");
            Assert.True(TryCreateJunction(juncIn, proj), "could not create test junction (mklink /J)");
            var c12 = HmiOutputPolicy.Check(Path.Combine(juncIn, "exports", "new.csv"), proj, overwrite: false, allowInsideProject: false);
            Assert.Equal(HmiOutputPolicy.CodeOutputInsideSource, c12.Code);
            var c13 = HmiOutputPolicy.Check(Path.Combine(juncIn, "folder.txt"), proj, overwrite: true, allowInsideProject: true);
            Assert.Equal(HmiOutputPolicy.CodeOutputInsideSource, c13.Code);

            // UNC / device paths remain unsupported; outside paths remain allowed.
            var c14 = HmiOutputPolicy.Check(@"\\server\share\x.csv", proj, overwrite: false, allowInsideProject: true);
            Assert.Equal(HmiOutputPolicy.CodeUnsupportedPath, c14.Code);
            var c15 = HmiOutputPolicy.Check(Path.Combine(outside, "ok.csv"), proj, overwrite: false, allowInsideProject: false);
            Assert.True(c15.Ok, c15.Error);
            Assert.False(c15.InsideSource);
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public void ReportOutputPolicy_AndBackupRoot_RejectJunctionIntoSource()
    {
        string root = TempRoot("esc2");
        try
        {
            string proj = Path.Combine(root, "proj");
            Write(proj, "Main.hcp", "<hcp/>");
            Write(proj, "reports/old.csv", "old-report");
            string outside = Path.Combine(root, "outside");
            Directory.CreateDirectory(outside);
            string juncIn = Path.Combine(outside, "junc_in");
            Assert.True(TryCreateJunction(juncIn, proj), "could not create test junction (mklink /J)");

            // Report tools (diff/verify/review) reject any output inside source, lexically or via junction.
            var r1 = ProjectPaths.CheckOutputPath(Path.Combine(juncIn, "reports", "r.json"), proj, null, overwrite: false);
            Assert.False(r1.Ok);
            Assert.Equal("OUTPUT_INSIDE_SOURCE", r1.Code);
            var r2 = ProjectPaths.CheckOutputPath(Path.Combine(outside, "report.json"), proj, null, overwrite: false);
            Assert.True(r2.Ok, r2.Error);
            var r3 = ProjectPaths.CheckOutputPath(Path.Combine(proj, "reports", "r.json"), proj, null, overwrite: false);
            Assert.Equal("OUTPUT_INSIDE_SOURCE", r3.Code);
            // Non-existing paths below a junction still resolve and get rejected.
            var r4 = ProjectPaths.CheckOutputPath(Path.Combine(juncIn, "deep", "not-yet", "r.json"), proj, null, overwrite: false);
            Assert.Equal("OUTPUT_INSIDE_SOURCE", r4.Code);

            // Backup root must stay outside the source: a junction cannot sneak it inside.
            var store = new TransactionStore(Path.Combine(root, "tx"));
            var ex = Assert.Throws<TransactionException>(() => store.ResolveBackupRoot(Path.Combine(juncIn, "baks"), proj));
            Assert.Equal(TransactionCodes.BackupInsideSource, ex.Code);
            var ex2 = Assert.Throws<TransactionException>(() => store.ResolveBackupRoot(Path.Combine(proj, "baks"), proj));
            Assert.Equal(TransactionCodes.BackupInsideSource, ex2.Code);
            string okRoot = store.ResolveBackupRoot(Path.Combine(outside, "baks"), proj);
            Assert.Equal(Path.GetFullPath(Path.Combine(outside, "baks")), okRoot);
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public void ArtifactOutputs_FailureKeepsExistingArtifactIntactAndCleansTemp()
    {
        string root = TempRoot("artfail");
        try
        {
            var store = new TransactionStore(Path.Combine(root, "tx"));
            string artifacts = Path.Combine(root, "artifacts");
            Directory.CreateDirectory(artifacts);

            // 1) Overwrite of a read-only existing artifact fails explicitly; the old artifact is untouched,
            //    its backup keeps the old bytes, and no temp file is left behind.
            string target = Path.Combine(artifacts, "report.csv");
            File.WriteAllText(target, "old-content", new UTF8Encoding(false));
            File.SetAttributes(target, FileAttributes.ReadOnly);
            try
            {
                ArtifactWriteResult r = ArtifactOutputs.WriteBytes(store, target, Encoding.UTF8.GetBytes("new-content"), overwrite: true);
                bool isWindowsReadOnlyBlocksReplace = !r.Ok;
                if (isWindowsReadOnlyBlocksReplace)
                {
                    Assert.Equal(TransactionCodes.ArtifactWriteFailed, r.Code);
                    Assert.Equal("old-content", File.ReadAllText(target));
                    Assert.True(r.Record.Overwritten);
                    Assert.NotNull(r.Record.BackupPath);
                    Assert.True(File.Exists(r.Record.BackupPath!));
                    Assert.Equal("old-content", File.ReadAllText(r.Record.BackupPath!));
                }
                Assert.Empty(Directory.EnumerateFiles(artifacts, "*.tmp-*"));
            }
            finally
            {
                File.SetAttributes(target, FileAttributes.Normal);
            }

            // 2) Create where the parent path is blocked by a file: explicit failure, nothing created, no temp.
            string blocker = Path.Combine(artifacts, "blocker");
            File.WriteAllText(blocker, "x");
            ArtifactWriteResult r2 = ArtifactOutputs.WriteBytes(store, Path.Combine(blocker, "child.csv"), Encoding.UTF8.GetBytes("data"), overwrite: false);
            Assert.False(r2.Ok);
            Assert.Equal(TransactionCodes.ArtifactWriteFailed, r2.Code);
            Assert.False(File.Exists(Path.Combine(blocker, "child.csv")));
            Assert.Empty(Directory.EnumerateFiles(artifacts, "*.tmp-*", SearchOption.AllDirectories));

            // 3) Normal overwrite still works after the failures.
            File.SetAttributes(target, FileAttributes.Normal);
            ArtifactWriteResult r3 = ArtifactOutputs.WriteBytes(store, target, Encoding.UTF8.GetBytes("new-content"), overwrite: true);
            Assert.True(r3.Ok, r3.Error);
            Assert.Equal("new-content", File.ReadAllText(target));
            Assert.True(r3.Record.Overwritten);
            Assert.Equal("old-content", File.ReadAllText(r3.Record.BackupPath!));
            Assert.Empty(Directory.EnumerateFiles(artifacts, "*.tmp-*"));
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public void Commit_ReadOnlyTarget_FailsExplicitlyAndRollsBack()
    {
        string root = TempRoot("ro");
        try
        {
            string proj = Path.Combine(root, "proj");
            Write(proj, "Main.hcp", "<hcp/>");
            Write(proj, "A.gvt", "a-v1");
            Write(proj, "B.gvt", "b-v1");
            var scope = TransactionScopeRules.Resolve(proj);
            DirectorySnapshot baseline = TransactionRules.CaptureScope(scope, proj);
            string staging = Path.Combine(root, "staging");
            StagingWorkspace.CopyDirectory(proj, staging);
            Write(staging, "A.gvt", "a-v2");
            Write(staging, "B.gvt", "b-v2");
            DirectorySnapshot stagedSnap = TransactionRules.CaptureScope(scope, staging);
            FileDiff diff = ProjectSnapshotRules.Diff(baseline, stagedSnap);
            BackupManifest backup = ProjectBackupStore.Create(Path.Combine(root, "backups"), proj, null, "pre-commit", "unit");

            string aPath = Path.Combine(proj, "A.gvt");
            File.SetAttributes(aPath, FileAttributes.ReadOnly);
            try
            {
                CommitResult res = TransactionCommitter.Commit(scope, staging, proj, backup.BackupPath, baseline, diff, null);
                Assert.False(res.Ok);
                Assert.Equal("modified", res.FailedStep);
                Assert.Equal("A.gvt", res.FailedFile);
                Assert.False(string.IsNullOrWhiteSpace(res.Error));
                Assert.True(res.RolledBack);
                Assert.False(res.RollbackFailed);
                Assert.Equal("a-v1", File.ReadAllText(aPath));
                Assert.Equal("b-v1", File.ReadAllText(Path.Combine(proj, "B.gvt")));
                Assert.Equal(baseline.Fingerprint, TransactionRules.CaptureScope(scope, proj).Fingerprint);
                Assert.Empty(Directory.EnumerateFiles(proj, "*.tx-tmp-*", SearchOption.AllDirectories));
            }
            finally
            {
                File.SetAttributes(aPath, FileAttributes.Normal);
            }
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public void LongPath_ReturnsExplicitErrorsWithoutRawExceptions()
    {
        string root = TempRoot("long");
        try
        {
            // Project path too long / missing: scope resolution throws an explicit transaction error code.
            string longProject = Path.Combine(root, new string('p', 280), "Proj.hcp");
            var ex = Assert.Throws<TransactionException>(() => TransactionScopeRules.Resolve(longProject));
            Assert.False(string.IsNullOrWhiteSpace(ex.Code));
            Assert.Contains(ex.Code, new[] { TransactionCodes.InvalidProject, TransactionCodes.InvalidArgument, TransactionCodes.UnsupportedPath });

            // Output policy never throws for an over-long path; it returns a deterministic result.
            string proj = Path.Combine(root, "proj");
            Write(proj, "Main.hcp", "<hcp/>");
            string longOut = Path.Combine(root, new string('o', 280) + ".csv");
            HmiOutputCheck chk = HmiOutputPolicy.Check(longOut, proj, overwrite: false, allowInsideProject: false);
            Assert.True(chk.Ok, chk.Error);

            // Artifact write on an over-long path either succeeds (long paths enabled) or returns ARTIFACT_WRITE_FAILED.
            var store = new TransactionStore(Path.Combine(root, "tx"));
            ArtifactWriteResult w = ArtifactOutputs.WriteBytes(store, longOut, Encoding.UTF8.GetBytes("x"), overwrite: false);
            Assert.True(w.Ok || w.Code == TransactionCodes.ArtifactWriteFailed, w.Code + ": " + w.Error);
            if (!w.Ok) Assert.False(string.IsNullOrWhiteSpace(w.Error));
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public void StagingWorkspace_DeleteRoot_RemovesTreeWhenCurrentDirectoryIsInside()
    {
        string oldCwd = Directory.GetCurrentDirectory();
        string dir = StagingWorkspace.CreateRoot();
        try
        {
            string sub = Path.Combine(dir, "project");
            Directory.CreateDirectory(sub);
            File.WriteAllText(Path.Combine(sub, "a.txt"), "x");
            Directory.SetCurrentDirectory(sub);
            StagingWorkspace.DeleteRoot(dir);
            Assert.False(Directory.Exists(dir));
        }
        finally
        {
            try { Directory.SetCurrentDirectory(oldCwd); } catch { }
            StagingWorkspace.DeleteRoot(dir);
        }
    }

    [Fact]
    public void WriteLock_ConcurrentThreads_OnlyOneAcquires()
    {
        string root = TempRoot("lockrace");
        try
        {
            string locksDir = Path.Combine(root, "locks");
            string proj = Path.Combine(root, "proj");
            Directory.CreateDirectory(proj);
            const int threads = 8;
            using var barrier = new Barrier(threads);
            var acquired = new List<ProjectWriteLock>();
            var errors = new List<string>();
            var ths = new List<Thread>();
            for (int i = 0; i < threads; i++)
            {
                string owner = "t" + i;
                var th = new Thread(() =>
                {
                    barrier.SignalAndWait();
                    ProjectWriteLock? l = ProjectWriteLock.TryAcquire(locksDir, proj, owner, out string? err);
                    lock (acquired)
                    {
                        if (l != null) acquired.Add(l);
                        else if (!string.IsNullOrEmpty(err)) errors.Add(err!);
                    }
                });
                th.IsBackground = true;
                th.Start();
                ths.Add(th);
            }
            foreach (var th in ths) th.Join(15000);
            Assert.Single(acquired);
            Assert.NotEmpty(errors);
            Assert.True(errors.All(e => e.Contains("PROJECT_LOCKED")));

            acquired[0].Dispose();
            ProjectWriteLock? second = ProjectWriteLock.TryAcquire(locksDir, proj, "after", out _);
            Assert.NotNull(second);
            second!.Dispose();
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public void Classify_AllowsNativeCrossRefMetadata_ButStillFlagsTempAndLogLeftovers()
    {
        var diff = new FileDiff();
        foreach (string native in new[]
                 {
                     "ElemBitComm.gdtx", "ElemUseInfo.esi", "ReAllocVarsInfo.vi",
                     "varsinfo.foid", "varid.vid", "SYS_ETHERCAT.ecgvt", "VarList.gdt"
                 })
            diff.Modified.Add(new FileChange(native, "modified", 1, 1, "a", "b"));
        diff.Added.Add(new FileChange("staging.tmp", "added", null, 1, null, "x"));
        diff.Added.Add(new FileChange("worker.log", "added", null, 1, null, "y"));
        diff.Added.Add(new FileChange("Main.gvt.bak", "added", null, 1, null, "z"));

        var cls = TransactionRules.Classify(diff, WriteToolCatalog.SourceGlobs, WriteToolCatalog.ArtifactGlobs);

        Assert.Equal(7, cls.SourceChanged.Count);
        Assert.Contains(cls.SourceChanged, c => c.RelativePath == "ElemBitComm.gdtx");
        Assert.Contains(cls.SourceChanged, c => c.RelativePath == "ElemUseInfo.esi");
        Assert.Equal(3, cls.Unexpected.Count);
        Assert.True(cls.HasUnexpected);
    }

    // §4.5/§4.14 follow-up: a .hcpp build pre-backup must carry the archive + "<stem>_project/" scope
    // and record the scope root as ProjectDir, so restore_backup resolves the same scope root from the
    // same projectPath and the rebuilt archive / work dir can be restored through the normal path.
    [Fact]
    public void HcppScopeBackup_RoundTripsBuildPreBackup_AcrossArchiveAndWorkDir()
    {
        string root = TempRoot("hcpp_scope");
        string backups = TempRoot("hcpp_scope_bk");
        try
        {
            Write(root, "X.hcpp", "OLD-ARCHIVE");
            Write(root, "X_project/MAIN.ST", "old main");
            Write(root, "X_project/OLD.ST", "old only");
            Write(root, "unrelated.txt", "keep");
            Write(root, "Other/sub.txt", "skip");

            var scope = TransactionScopeRules.Resolve(Path.Combine(root, "X.hcpp"));
            Assert.Equal("hcpp", scope.Kind);
            Assert.Equal(ProjectPaths.Normalize(root), ProjectPaths.Normalize(scope.RootDir));

            BackupManifest manifest = ProjectBackupStore.CreateScope(backups, scope, "pre-build-overwrite", "build_project");
            Assert.Equal(ProjectPaths.Normalize(root), manifest.ProjectDir);
            Assert.Equal(
                new[] { "X.hcpp", "X_project/MAIN.ST", "X_project/OLD.ST" },
                manifest.Files.Select(f => f.RelativePath).OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToArray());

            // Rebuilt target: archive rewritten, work dir replaced.
            Write(root, "X.hcpp", "NEW-ARCHIVE-BYTES");
            Write(root, "X_project/MAIN.ST", "new main");
            Write(root, "X_project/NEW.ST", "new only");
            File.Delete(Path.Combine(root, "X_project/OLD.ST"));

            BuildOverwriteDiff diff = BuildOverwriteRules.CompareWithManifest(manifest, Path.Combine(root, "X_project"), "X_project/");
            Assert.Equal(new[] { "NEW.ST" }, diff.Created.ToArray());
            Assert.Equal(new[] { "MAIN.ST" }, diff.Modified.ToArray());
            Assert.Equal(new[] { "OLD.ST" }, diff.Removed.ToArray());

            (string dir, BackupManifest verified) = ProjectBackupStore.FindAndVerify(backups, manifest.BackupId);
            Assert.Equal(manifest.BackupId, verified.BackupId);
            DirectorySnapshot before = TransactionRules.CaptureScope(scope, scope.RootDir);
            ProjectBackupStore.RestoreInto(dir, verified, scope.RootDir, before);

            Assert.Equal("OLD-ARCHIVE", File.ReadAllText(Path.Combine(root, "X.hcpp")));
            Assert.Equal("old main", File.ReadAllText(Path.Combine(root, "X_project/MAIN.ST")));
            Assert.True(File.Exists(Path.Combine(root, "X_project/OLD.ST")));
            Assert.False(File.Exists(Path.Combine(root, "X_project/NEW.ST")));
            Assert.Equal("keep", File.ReadAllText(Path.Combine(root, "unrelated.txt")));
            Assert.Equal("skip", File.ReadAllText(Path.Combine(root, "Other/sub.txt")));
            Assert.Equal(verified.ProjectFingerprint, TransactionRules.CaptureScope(scope, scope.RootDir).Fingerprint);
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { }
            try { Directory.Delete(backups, true); } catch { }
        }
    }

    // Review follow-up: real AutoShop native project files (.data/.svt/.eipgvt/.qmt/.mon/.tr/
    // .cfg/.idx/.crs/.prg) are project domain, while temp/log/backup leftovers stay unexpected.
    [Fact]
    public void Classify_AllowsNativeProjectDataFiles_ButRejectsTempLogAndBackupLeftovers()
    {
        var diff = new FileDiff();
        foreach (string native in new[]
                 {
                     "EIP.data", "etherCat.data", "trace.tr", "MAIN.mon", "PortConfig.cfg",
                     "H530QUICKMONTABLE.qmt", "SYS_EIP.eIPgvt", "_SYS_INFO.svt", "ILIndex.idx",
                     "CrossTable.crs", "Output.prg", "project/EIP.data"
                 })
            diff.Added.Add(new FileChange(native, "added", null, 1, null, "x"));
        foreach (string bad in new[] { "EtherCat.tmp", "il_log.log", "EIP.datBAK", "x.bak", "tool.exe" })
            diff.Added.Add(new FileChange(bad, "added", null, 1, null, "y"));

        var cls = TransactionRules.Classify(diff, WriteToolCatalog.SourceGlobs, WriteToolCatalog.ArtifactGlobs);

        Assert.Equal(12, cls.SourceChanged.Count);
        Assert.Contains(cls.SourceChanged, c => c.RelativePath == "SYS_EIP.eIPgvt");
        Assert.Contains(cls.SourceChanged, c => c.RelativePath == "_SYS_INFO.svt");
        Assert.Equal(5, cls.Unexpected.Count);
        Assert.Contains(cls.Unexpected, c => c.RelativePath == "EtherCat.tmp");
        Assert.Contains(cls.Unexpected, c => c.RelativePath == "il_log.log");
        Assert.Contains(cls.Unexpected, c => c.RelativePath == "EIP.datBAK");
    }

    // verify/review "source read-only" check must notice an mtime-only touch while the content
    // fingerprint stays identical (docs and task book §2.5 promise hash/list/mtime invariance).
    [Fact]
    public void SameSourceState_DetectsMtimeOnlyTouch_WhileFingerprintStaysContentOnly()
    {
        string root = TempRoot("mtime");
        try
        {
            Write(root, "MAIN.ST", "x := 1;");
            DirectorySnapshot before = ProjectSnapshotRules.CaptureDirectory(root);
            string file = Path.Combine(root, "MAIN.ST");
            var touched = File.GetLastWriteTimeUtc(file).AddSeconds(5);
            File.SetLastWriteTimeUtc(file, touched);
            DirectorySnapshot afterTouch = ProjectSnapshotRules.CaptureDirectory(root);

            Assert.True(ProjectSnapshotRules.SameSourceState(before, before));
            Assert.Equal(before.Fingerprint, afterTouch.Fingerprint);
            Assert.False(ProjectSnapshotRules.SameSourceState(before, afterTouch));

            // Restoring the exact timestamp brings the state back; content change is still detected.
            File.SetLastWriteTimeUtc(file, before.Files["MAIN.ST"].LastWriteTicksUtc > 0
                ? new DateTime(before.Files["MAIN.ST"].LastWriteTicksUtc, DateTimeKind.Utc) : touched);
            Assert.True(ProjectSnapshotRules.SameSourceState(before, ProjectSnapshotRules.CaptureDirectory(root)));
            File.WriteAllText(file, "x := 2;", new UTF8Encoding(false));
            Assert.False(ProjectSnapshotRules.SameSourceState(before, ProjectSnapshotRules.CaptureDirectory(root)));
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    // .hcpp scope: the source holds only the archive; a staged tool run leaves "<stem>_project/" behind.
    // DropTransientHcppWorkDir must drop that work dir when the archive was repacked, and
    // EnsureStagedHcp must unpack the archive under the scope prefix and hand back the .hcp path
    // (so ProjectDir is the directory holding the .hcp, not the copy root).
    [Fact]
    public void HcppStaging_DropsTransientWorkDir_AndLocatesStagedProjectDirUnderPrefix()
    {
        string root = TempRoot("hcpp_stage");
        string srcProj = Path.Combine(root, "srcproj");
        try
        {
            Write(srcProj, "X.hcp", "<Project/>");
            Write(srcProj, "MAIN.ST", "x := 1;");
            string scopeRoot = Path.Combine(root, "scope");
            Directory.CreateDirectory(scopeRoot);
            string archive = Path.Combine(scopeRoot, "X.hcpp");
            HcppContainer.Pack(srcProj, archive);

            var scope = TransactionScopeRules.Resolve(archive);
            Assert.Equal("hcpp", scope.Kind);
            DirectorySnapshot baseline = TransactionRules.CaptureScope(scope, scope.RootDir);
            Assert.Single(baseline.Files);
            Assert.True(baseline.Files.ContainsKey("X.hcpp"));

            // Simulated staging: repacked archive (different content) + the transient work dir left
            // by the engine.
            string staging = Path.Combine(root, "staging");
            Directory.CreateDirectory(staging);
            Write(srcProj, "MAIN.ST", "x := 2;");
            HcppContainer.Pack(srcProj, Path.Combine(staging, "X.hcpp"));
            Write(staging, "X_project/X.hcp", "<Project/>");
            Write(staging, "X_project/MAIN.ST", "x := 2;");
            Write(staging, "X_project/EIP.data", "d");

            TransactionRules.DropTransientHcppWorkDir(scope, staging, baseline);
            Assert.False(Directory.Exists(Path.Combine(staging, "X_project")));
            Assert.Single(Directory.EnumerateFiles(staging, "*", SearchOption.AllDirectories));

            string hcp = TransactionRules.EnsureStagedHcp(scope, staging);
            Assert.True(File.Exists(hcp));
            Assert.Equal("X_project", Path.GetFileName(Path.GetDirectoryName(hcp)));
            Assert.True(File.Exists(Path.Combine(staging, "X_project", "X.hcp")));

            // If the archive was NOT repacked, the work dir must be kept (real changes still visible).
            string staging2 = Path.Combine(root, "staging2");
            Directory.CreateDirectory(staging2);
            File.Copy(archive, Path.Combine(staging2, "X.hcpp"));
            Write(staging2, "X_project/MAIN.ST", "x := 3;");
            TransactionRules.DropTransientHcppWorkDir(scope, staging2, baseline);
            Assert.True(Directory.Exists(Path.Combine(staging2, "X_project")));
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    // Lock identity resolves junctions: an alias and the real directory share one lock.
    [Fact]
    public void WriteLock_AliasAndRealPath_ShareSameLockKey()
    {
        string root = TempRoot("lock_alias");
        try
        {
            string proj = Path.Combine(root, "real_proj");
            Directory.CreateDirectory(proj);
            string alias = Path.Combine(root, "alias_proj");
            if (!TryCreateJunction(alias, proj)) return; // environment cannot create junctions
            string locks = Path.Combine(root, "locks");

            Assert.Equal(ProjectWriteLock.LockKey(proj), ProjectWriteLock.LockKey(alias));
            using ProjectWriteLock? held = ProjectWriteLock.TryAcquire(locks, proj, "t1", out _);
            Assert.NotNull(held);
            ProjectWriteLock? viaAlias = ProjectWriteLock.TryAcquire(locks, alias, "t2", out string? err);
            Assert.Null(viaAlias);
            Assert.Contains("PROJECT_LOCKED", err ?? "");
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }

    [Fact]
    public void FindAndVerify_RejectsDotAndDotDotBackupIds()
    {
        string root = TempRoot("bkid");
        try
        {
            foreach (string bad in new[] { ".", "..", "../x", "" })
            {
                TransactionException ex = Assert.Throws<TransactionException>(() => ProjectBackupStore.FindAndVerify(root, bad));
                Assert.Equal(TransactionCodes.BackupNotFound, ex.Code);
            }
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }
}
