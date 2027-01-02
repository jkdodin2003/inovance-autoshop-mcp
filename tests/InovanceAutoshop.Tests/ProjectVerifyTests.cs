using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using InovanceAutoshop.Worker;
using Xunit;

namespace InovanceAutoshop.Tests;

// ============================================================================
// Pure managed tests for P0-A rules (no AutoShop / native worker required).
// All fixtures are generated in temp directories with anonymous names.
// ============================================================================

public class ProjectVerifyPureTests
{
    private static string NewTempDir(string tag)
    {
        string dir = Path.Combine(Path.GetTempPath(), "p0a-test-" + tag + "-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    // ---------------- path rules ----------------

    [Fact]
    public void PathRules_NormalizeAndInside_HandleChineseSpacesCaseAndTraversal()
    {
        string baseDir = Path.Combine(Path.GetTempPath(), "p0a 中文 目录 " + Guid.NewGuid().ToString("N"));
        string normalized = ProjectPaths.Normalize(baseDir);
        Assert.Equal(normalized, ProjectPaths.Normalize(baseDir + "\\"));
        Assert.Equal(normalized, ProjectPaths.Normalize("  " + baseDir + "  "));
        // Normalize preserves the on-disk casing; containment/comparison is case-insensitive.
        Assert.Equal(normalized, ProjectPaths.Normalize(baseDir.ToUpperInvariant()), ignoreCase: true);

        Assert.True(ProjectPaths.IsInside(Path.Combine(baseDir, "sub", "a.txt"), baseDir));
        Assert.True(ProjectPaths.IsInside(baseDir, baseDir));
        Assert.False(ProjectPaths.IsInside(baseDir + "2", baseDir));
        Assert.False(ProjectPaths.IsInside(Path.Combine(baseDir, "..", "elsewhere"), baseDir));
        // ".." traversal that normalizes back inside the directory is still inside.
        Assert.True(ProjectPaths.IsInside(Path.Combine(baseDir, "sub", "..", "a.txt"), baseDir));
        // Case-insensitive containment on Windows.
        Assert.True(ProjectPaths.IsInside(Path.Combine(baseDir.ToUpperInvariant(), "OUT.JSON"), baseDir.ToLowerInvariant()));
    }

    [Fact]
    public void PathRules_ValidateProjectPath_DistinguishesKindsAndErrors()
    {
        string root = NewTempDir("paths");
        try
        {
            string projDir = Path.Combine(root, "中文 工程 目录");
            Directory.CreateDirectory(projDir);
            File.WriteAllText(Path.Combine(projDir, "Demo.hcp"), "dummy");
            string hcpPath = Path.Combine(projDir, "Demo.hcp");
            string hcppPath = Path.Combine(root, "Demo.hcpp");
            File.WriteAllText(hcppPath, "PPCH");
            string noHcpDir = Path.Combine(root, "empty-dir");
            Directory.CreateDirectory(noHcpDir);
            string txtFile = Path.Combine(root, "notes.txt");
            File.WriteAllText(txtFile, "x");

            var dirResult = ProjectPaths.ValidateProjectPath(projDir);
            Assert.True(dirResult.Ok);
            Assert.Equal("directory", dirResult.Kind);
            Assert.Equal(ProjectPaths.Normalize(projDir), dirResult.ProjectDir);
            Assert.Equal(ProjectPaths.Normalize(hcpPath), dirResult.HcpPath);

            var hcpResult = ProjectPaths.ValidateProjectPath(hcpPath);
            Assert.True(hcpResult.Ok);
            Assert.Equal("hcp", hcpResult.Kind);

            var hcppResult = ProjectPaths.ValidateProjectPath(hcppPath);
            Assert.True(hcppResult.Ok);
            Assert.Equal("hcpp", hcppResult.Kind);
            Assert.Equal(ProjectPaths.Normalize(root), hcppResult.ProjectDir);

            var missingProject = ProjectPaths.ValidateProjectPath(Path.Combine(root, "does-not-exist"));
            Assert.False(missingProject.Ok);
            Assert.Equal(ProjectToolCodes.InvalidProject, missingProject.Code);

            var missingBaseline = ProjectPaths.ValidateProjectPath(Path.Combine(root, "does-not-exist"), isBaseline: true);
            Assert.False(missingBaseline.Ok);
            Assert.Equal(ProjectToolCodes.BaselineNotFound, missingBaseline.Code);

            var noHcp = ProjectPaths.ValidateProjectPath(noHcpDir);
            Assert.False(noHcp.Ok);
            Assert.Equal(ProjectToolCodes.InvalidProject, noHcp.Code);

            var txt = ProjectPaths.ValidateProjectPath(txtFile);
            Assert.False(txt.Ok);
            Assert.Equal(ProjectToolCodes.InvalidProject, txt.Code);

            var unc = ProjectPaths.ValidateProjectPath(@"\\server\share\proj");
            Assert.False(unc.Ok);
            Assert.Equal(ProjectToolCodes.UnsupportedPath, unc.Code);

            var device = ProjectPaths.ValidateProjectPath(@"\\?\C:\proj");
            Assert.False(device.Ok);
            Assert.Equal(ProjectToolCodes.UnsupportedPath, device.Code);

            var blank = ProjectPaths.ValidateProjectPath("   ");
            Assert.False(blank.Ok);
            Assert.Equal(ProjectToolCodes.InvalidProject, blank.Code);

            var invalidChars = ProjectPaths.ValidateProjectPath(Path.Combine(root, "bad<name"));
            Assert.False(invalidChars.Ok);
            Assert.Equal(ProjectToolCodes.InvalidProject, invalidChars.Code);

            // Relative path resolves to the same normalized full path (when temp dir is on a different
            // Windows drive from CWD, fall back to the read-only synthetic fixture on the repo drive).
            string relTarget = projDir;
            string rel = Path.GetRelativePath(Directory.GetCurrentDirectory(), relTarget);
            if (Path.IsPathRooted(rel))
            {
                relTarget = Path.Combine(McpTestHost.RepoRoot, "tests", "fixtures", "hmi_synthetic", "project");
                rel = Path.GetRelativePath(Directory.GetCurrentDirectory(), relTarget);
            }
            Assert.False(Path.IsPathRooted(rel));
            var relResult = ProjectPaths.ValidateProjectPath(rel);
            Assert.True(relResult.Ok);
            Assert.Equal(ProjectPaths.Normalize(relTarget), relResult.FullPath);
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void PathRules_CheckOutputPath_BlocksInsideSourceBaselineAndExistingOutput()
    {
        string root = NewTempDir("out");
        try
        {
            string srcDir = Path.Combine(root, "source proj");
            string baseDir = Path.Combine(root, "baseline proj");
            Directory.CreateDirectory(srcDir);
            Directory.CreateDirectory(baseDir);
            File.WriteAllText(Path.Combine(srcDir, "a.hcp"), "x");

            // Inside source (including case/trailing-separator variants).
            var inside = ProjectPaths.CheckOutputPath(Path.Combine(srcDir, "report.json"), srcDir, baseDir, false);
            Assert.False(inside.Ok);
            Assert.Equal(ProjectToolCodes.OutputInsideSource, inside.Code);
            var insideUpper = ProjectPaths.CheckOutputPath(Path.Combine(srcDir.ToUpperInvariant(), "REPORT.JSON"), srcDir, baseDir, false);
            Assert.False(insideUpper.Ok);
            Assert.Equal(ProjectToolCodes.OutputInsideSource, insideUpper.Code);
            var insideTrailing = ProjectPaths.CheckOutputPath("  " + Path.Combine(srcDir, "sub", "r.html") + "  ", srcDir, baseDir, false);
            Assert.False(insideTrailing.Ok);
            Assert.Equal(ProjectToolCodes.OutputInsideSource, insideTrailing.Code);

            // Inside baseline.
            var insideBase = ProjectPaths.CheckOutputPath(Path.Combine(baseDir, "r.json"), srcDir, baseDir, false);
            Assert.False(insideBase.Ok);
            Assert.Equal(ProjectToolCodes.OutputInsideSource, insideBase.Code);

            // Existing file outside + overwrite=false -> OUTPUT_EXISTS; overwrite=true -> OK.
            string existing = Path.Combine(root, "report.json");
            File.WriteAllText(existing, "old");
            var exists = ProjectPaths.CheckOutputPath(existing, srcDir, baseDir, false);
            Assert.False(exists.Ok);
            Assert.Equal(ProjectToolCodes.OutputExists, exists.Code);
            var overwrite = ProjectPaths.CheckOutputPath(existing, srcDir, baseDir, true);
            Assert.True(overwrite.Ok);

            // Sibling directory whose name starts with the source directory name is NOT inside.
            string sibling = Path.Combine(root, "source proj 2", "report.json");
            var siblingCheck = ProjectPaths.CheckOutputPath(sibling, srcDir, baseDir, false);
            Assert.True(siblingCheck.Ok);

            // UNC output rejected.
            var unc = ProjectPaths.CheckOutputPath(@"\\server\share\r.json", srcDir, baseDir, false);
            Assert.False(unc.Ok);
            Assert.Equal(ProjectToolCodes.UnsupportedPath, unc.Code);

            // No output path -> OK with empty full path.
            var none = ProjectPaths.CheckOutputPath(null, srcDir, baseDir, false);
            Assert.True(none.Ok);
            Assert.Equal("", none.FullPath);
        }
        finally { Directory.Delete(root, true); }
    }

    // ---------------- snapshots / raw diff ----------------

    [Fact]
    public void Snapshot_CoversAllFilesAndDetectsAddedRemovedModified()
    {
        string root = NewTempDir("snap");
        try
        {
            File.WriteAllText(Path.Combine(root, "Demo.hcp"), "hcp");
            File.WriteAllText(Path.Combine(root, "notes.log"), "log");
            File.WriteAllText(Path.Combine(root, "中文 文件.xyz"), "cn");
            Directory.CreateDirectory(Path.Combine(root, "sub"));
            File.WriteAllText(Path.Combine(root, "sub", "deep.dat"), "deep");

            DirectorySnapshot before = ProjectSnapshotRules.CaptureDirectory(root);
            Assert.Equal(4, before.Files.Count);
            Assert.Contains("notes.log", before.Files.Keys);
            Assert.Contains("中文 文件.xyz", before.Files.Keys);
            Assert.Contains("sub/deep.dat", before.Files.Keys);
            string fpBefore = before.Fingerprint;
            Assert.False(string.IsNullOrEmpty(fpBefore));

            // Capture is read-only: a second capture yields the same fingerprint and mtimes.
            DirectorySnapshot again = ProjectSnapshotRules.CaptureDirectory(root);
            Assert.Equal(fpBefore, again.Fingerprint);
            foreach (var kv in before.Files)
                Assert.Equal(kv.Value.LastWriteTicksUtc, again.Files[kv.Key].LastWriteTicksUtc);

            // Mutate: modify one, add one, remove one.
            File.WriteAllText(Path.Combine(root, "notes.log"), "log changed");
            File.WriteAllText(Path.Combine(root, "extra.tmp"), "new");
            File.Delete(Path.Combine(root, "sub", "deep.dat"));

            DirectorySnapshot after = ProjectSnapshotRules.CaptureDirectory(root);
            FileDiff diff = ProjectSnapshotRules.Diff(before, after);
            Assert.True(diff.HasChanges);
            Assert.Single(diff.Added);
            Assert.Equal("extra.tmp", diff.Added[0].RelativePath);
            Assert.Single(diff.Removed);
            Assert.Equal("sub/deep.dat", diff.Removed[0].RelativePath);
            Assert.Single(diff.Modified);
            Assert.Equal("notes.log", diff.Modified[0].RelativePath);
            Assert.NotEqual(diff.Modified[0].BeforeSha256, diff.Modified[0].AfterSha256);
            Assert.Equal(2, diff.UnchangedCount);
            Assert.NotEqual(fpBefore, after.Fingerprint);

            // Identical snapshots -> no changes.
            FileDiff same = ProjectSnapshotRules.Diff(before, ProjectSnapshotRules.CaptureDirectory(root));
            Assert.True(same.HasChanges); // root was mutated above, so still differs
            FileDiff identical = ProjectSnapshotRules.Diff(after, after);
            Assert.False(identical.HasChanges);
        }
        finally { Directory.Delete(root, true); }
    }

    // ---------------- semantic diff ----------------

    private static ProjectModel MakeModel()
    {
        var model = new ProjectModel
        {
            ProjectName = "AnonProj",
            Architecture = "H530",
            GcmModal = "H5U",
            HardwareFile = "H5U.dll",
            Description = "unit test fixture",
            CapabilitySteps = 200000,
            MaxMcid = 1,
            EtherCatCycleUs = 2000,
            Gl20ModuleCount = 1,
            FolderTxtFound = true,
            FolderTxtHasVarSection = true,
            ConfigIni = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["Comm_Param/ip"] = "192.168.1.88",
                ["Comm_Param/Type"] = "4"
            },
            FolderMap = new Dictionary<string, List<string>>(StringComparer.Ordinal)
            {
                ["FU001内部变量"] = new List<string> { "G_Internal" },
                ["FU002触摸屏变量"] = new List<string> { "H_IO" }
            },
            GvtTablesOnDisk = new List<string> { "MainVar", "H_IO", "G_Internal" },
            HcpGvtTables = new List<string> { "MainVar", "H_IO", "G_Internal" },
            Axes = new List<MotionAxisSpec>
            {
                new() { AxisId = 0, Name = "Axis_X", AxisType = "Pulse", PulseChannel = 0, PulsesPerRev = 10000, UnitsPerRev = 10.0, MaxVelocity = 500f, MaxAcceleration = 5000f }
            }
        };
        model.Pous.Add(new PouModel
        {
            Name = "MAIN", Kind = "MAIN", Language = "LD", FileName = "MAIN.LD", Body = "LD M8000\nOUT M0\nCALL SBR_MAIN"
        });
        model.Pous.Add(new PouModel
        {
            Name = "SBR_MAIN", Kind = "SBR", Language = "ST", FileName = "SBR_MAIN.ST",
            Body = "g_bStart := TRUE;\ng_rPos := g_rPos + 1.0;"
        });
        model.Pous.Add(new PouModel
        {
            Name = "FC_Scale", Kind = "FC", Language = "ST", FileName = "FC_Scale.FC", Body = "Scale := Raw;",
            Parameters = new List<ParamModel>
            {
                new() { Name = "Raw", Direction = "VAR_INPUT", DataType = "INT" },
                new() { Name = "Scale", Direction = "VAR_OUTPUT", DataType = "REAL" }
            }
        });
        model.Variables.Add(new VariableModel { Table = "MainVar", Name = "g_bStart", DataType = "BOOL", SoftElem = "X0", Comment = "start" });
        model.Variables.Add(new VariableModel { Table = "MainVar", Name = "g_rPos", DataType = "REAL", InitValue = "0.0" });
        model.Variables.Add(new VariableModel { Table = "H_IO", Name = "hmi_Start", DataType = "BOOL", SoftElem = "M100", Comment = "hmi start" });
        model.Structs.Add(new StructModel
        {
            Name = "ST_Recipe",
            Members = new List<StructMemberModel>
            {
                new() { Name = "rPos", DataType = "REAL", Comment = "pos" },
                new() { Name = "iCount", DataType = "INT" }
            }
        });
        model.Enums.Add(new EnumModel
        {
            Name = "E_State",
            Members = new List<EnumeratorModel>
            {
                new() { Name = "IDLE", Value = "0", Comment = "idle" },
                new() { Name = "RUN", Value = "10" }
            }
        });
        return model;
    }

    [Fact]
    public void SemanticDiff_IdenticalModelsHaveNoChanges()
    {
        SemanticSnapshot a = SemanticSnapshotBuilder.FromModel(MakeModel());
        SemanticSnapshot b = SemanticSnapshotBuilder.FromModel(MakeModel());
        Assert.NotEmpty(a.Items);
        Assert.Empty(SemanticDiffEngine.Compare(a, b));
    }

    [Fact]
    public void SemanticDiff_DetectsPouBodyVariableAddressStructMemberEnumAxisHardwareAndFolderChanges()
    {
        SemanticSnapshot baseline = SemanticSnapshotBuilder.FromModel(MakeModel());

        // 1. POU body
        var m1 = MakeModel();
        m1.Pous.First(p => p.Name == "SBR_MAIN").Body = "g_bStart := FALSE;\ng_rPos := g_rPos - 1.0;";
        var c1 = SemanticDiffEngine.Compare(baseline, SemanticSnapshotBuilder.FromModel(m1));
        Assert.Contains(c1, c => c.Scope == "pou" && c.Key == "SBR_MAIN" && c.ChangeType == "modified" && c.Changes.Any(f => f.Field == "body"));

        // 2. Variable address (softElem) change
        var m2 = MakeModel();
        m2.Variables.First(v => v.Name == "g_bStart").SoftElem = "X5";
        var c2 = SemanticDiffEngine.Compare(baseline, SemanticSnapshotBuilder.FromModel(m2));
        var varChange = Assert.Single(c2, c => c.Scope == "variables" && c.Key == "MainVar.g_bStart");
        Assert.Equal("modified", varChange.ChangeType);
        var softChange = Assert.Single(varChange.Changes, f => f.Field == "softElem");
        Assert.Equal("X0", softChange.Before);
        Assert.Equal("X5", softChange.After);

        // 3. Struct member change
        var m3 = MakeModel();
        m3.Structs[0].Members[0].DataType = "DINT";
        var c3 = SemanticDiffEngine.Compare(baseline, SemanticSnapshotBuilder.FromModel(m3));
        var structChange = Assert.Single(c3, c => c.Scope == "structs" && c.Key == "ST_Recipe.rPos");
        Assert.Equal("modified", structChange.ChangeType);
        Assert.Contains(structChange.Changes, f => f.Field == "dataType" && f.Before == "REAL" && f.After == "DINT");

        // 4. Axis parameter change
        var m4 = MakeModel();
        m4.Axes[0].MaxVelocity = 300f;
        var c4 = SemanticDiffEngine.Compare(baseline, SemanticSnapshotBuilder.FromModel(m4));
        var axisChange = Assert.Single(c4, c => c.Scope == "axes" && c.Key == "axis[0]");
        Assert.Contains(axisChange.Changes, f => f.Field == "maxVelocity" && f.Before == "500" && f.After == "300");

        // 5. Enum member change
        var m5 = MakeModel();
        m5.Enums[0].Members[1].Value = "20";
        var c5 = SemanticDiffEngine.Compare(baseline, SemanticSnapshotBuilder.FromModel(m5));
        Assert.Contains(c5, c => c.Scope == "enums" && c.Key == "E_State.RUN" && c.Changes.Any(f => f.Field == "value" && f.After == "20"));

        // 6. Hardware config change
        var m6 = MakeModel();
        m6.ConfigIni["Comm_Param/ip"] = "10.0.0.5";
        var c6 = SemanticDiffEngine.Compare(baseline, SemanticSnapshotBuilder.FromModel(m6));
        Assert.Contains(c6, c => c.Scope == "hardware" && c.Key == "config.ini/Comm_Param/ip" && c.Changes.Any(f => f.Field == "value" && f.After == "10.0.0.5"));

        // 7. Folder mapping change
        var m7 = MakeModel();
        m7.FolderMap["FU002触摸屏变量"].Add("H_Extra");
        var c7 = SemanticDiffEngine.Compare(baseline, SemanticSnapshotBuilder.FromModel(m7));
        Assert.Contains(c7, c => c.Scope == "folders" && c.Key == "folder/FU002触摸屏变量");
        Assert.Contains(c7, c => c.Scope == "folders" && c.Key == "gvt/H_Extra" && c.ChangeType == "added");

        // 8. Scope filter: only POU changes reported when scopes=[pou].
        var c8 = SemanticDiffEngine.Compare(baseline, SemanticSnapshotBuilder.FromModel(m1), new[] { "pou" });
        Assert.All(c8, c => Assert.Equal("pou", c.Scope));
        Assert.Single(c8);

        // 9. Added/removed variables.
        var m9 = MakeModel();
        m9.Variables.RemoveAll(v => v.Name == "hmi_Start");
        m9.Variables.Add(new VariableModel { Table = "MainVar", Name = "g_bNew", DataType = "BOOL" });
        var c9 = SemanticDiffEngine.Compare(baseline, SemanticSnapshotBuilder.FromModel(m9));
        Assert.Contains(c9, c => c.Key == "H_IO.hmi_Start" && c.ChangeType == "removed");
        Assert.Contains(c9, c => c.Key == "MainVar.g_bNew" && c.ChangeType == "added");
    }

    // A "gvt/<table>" entry with changeType=added is a REAL semantic change, not diff noise:
    // upsert_variables on a table the source project does not have yet makes AutoShop create
    // <table>.gvt on disk and register it in the .hcp. The semantic layer must report that new
    // table, and must stay silent when the table already exists on both sides.
    [Fact]
    public void SemanticDiff_NewVariableTableCreatedByUpsert_IsReportedAsAddedGvtTable()
    {
        ProjectModel before = MakeModel();
        before.GvtTablesOnDisk.Remove("MainVar");
        before.HcpGvtTables.Remove("MainVar");
        before.Variables.RemoveAll(v => v.Table == "MainVar");

        ProjectModel after = MakeModel(); // MainVar.gvt now on disk and in the .hcp
        after.Variables.Add(new VariableModel { Table = "MainVar", Name = "g_bProbe", DataType = "BOOL" });

        List<SemanticChange> changes = SemanticDiffEngine.Compare(
            SemanticSnapshotBuilder.FromModel(before), SemanticSnapshotBuilder.FromModel(after));
        SemanticChange gvt = Assert.Single(changes, c => c.Scope == "folders" && c.Key == "gvt/MainVar");
        Assert.Equal("gvtTable", gvt.Kind);
        Assert.Equal("added", gvt.ChangeType);
        Assert.Equal("true", gvt.After!["onDisk"]);
        Assert.Equal("true", gvt.After!["inHcp"]);
        Assert.Contains(changes, c => c.Scope == "variables" && c.Key == "MainVar.g_bProbe" && c.ChangeType == "added");

        // Existing table touched on both sides -> no gvt/<table> entry at all.
        ProjectModel same = MakeModel();
        same.Variables.Add(new VariableModel { Table = "MainVar", Name = "g_bProbe", DataType = "BOOL" });
        List<SemanticChange> noTableChange = SemanticDiffEngine.Compare(
            SemanticSnapshotBuilder.FromModel(MakeModel()), SemanticSnapshotBuilder.FromModel(same));
        Assert.DoesNotContain(noTableChange, c => c.Key.StartsWith("gvt/", StringComparison.Ordinal));
        Assert.Contains(noTableChange, c => c.Scope == "variables" && c.Key == "MainVar.g_bProbe" && c.ChangeType == "added");
    }

    [Fact]
    public void DiffResult_AssemblesUnifiedEnvelope_RawAndSemanticLayers_AndHtmlEscapes()
    {
        ProjectModel a = MakeModel();
        ProjectModel b = MakeModel();
        b.Pous.First(p => p.Name == "SBR_MAIN").Body = "g_bStart := FALSE; // <script>alert(1)</script>";
        b.Variables.First(v => v.Name == "g_bStart").SoftElem = "X7";

        string root = NewTempDir("diffres");
        try
        {
            DirectorySnapshot baseSnap = ProjectSnapshotRules.CaptureDirectory(root);
            File.WriteAllText(Path.Combine(root, "SBR_MAIN.ST"), "changed <script>alert(1)</script>");
            DirectorySnapshot projSnap = ProjectSnapshotRules.CaptureDirectory(root);

            var outcome = new DiffOutcome
            {
                ProjectPath = @"C:\tmp\proj",
                BaselinePath = @"C:\tmp\base",
                ProjectKind = "directory",
                BaselineKind = "directory",
                Scopes = ProjectScopes.All.ToList(),
                ProjectSnapshot = projSnap,
                BaselineSnapshot = baseSnap,
                Raw = ProjectSnapshotRules.Diff(baseSnap, projSnap),
                ProjectSemantic = SemanticSnapshotBuilder.FromModel(b),
                BaselineSemantic = SemanticSnapshotBuilder.FromModel(a),
                Semantic = SemanticDiffEngine.Compare(SemanticSnapshotBuilder.FromModel(a), SemanticSnapshotBuilder.FromModel(b)),
                Architecture = "H530",
                ReportPath = @"C:\tmp\out\diff.json"
            };

            JsonObject result = ProjectDiffRules.BuildResult(outcome);
            Assert.True(result["ok"]!.GetValue<bool>());
            Assert.Equal("OK", result["code"]!.GetValue<string>());
            Assert.Equal(@"C:\tmp\proj", result["projectPath"]!.GetValue<string>());
            Assert.Equal(@"C:\tmp\base", result["baselinePath"]!.GetValue<string>());
            Assert.NotNull(result["warnings"]);
            Assert.NotNull(result["evidence"]);
            Assert.Equal(@"C:\tmp\out\diff.json", result["reportPath"]!.GetValue<string>());
            Assert.True(result["summary"]!["hasDifferences"]!.GetValue<bool>());
            Assert.Equal(1, result["summary"]!["rawFilesAdded"]!.GetValue<int>());
            Assert.Equal(2, result["summary"]!["semanticChangesModified"]!.GetValue<int>());

            JsonArray rawAdded = result["rawFilesChanged"]!["added"]!.AsArray();
            Assert.Single(rawAdded);
            Assert.Equal("SBR_MAIN.ST", rawAdded[0]!["path"]!.GetValue<string>());
            Assert.False(string.IsNullOrEmpty(rawAdded[0]!["sha256"]!.GetValue<string>()));

            JsonArray semModified = result["semanticChanges"]!["modified"]!.AsArray();
            Assert.Equal(2, semModified.Count);
            JsonObject pouNode = semModified.Select(n => n!.AsObject()).First(o => o["scope"]!.GetValue<string>() == "pou");
            Assert.Equal("SBR_MAIN", pouNode["key"]!.GetValue<string>());
            Assert.Equal("body", pouNode["changes"]!.AsArray()[0]!["field"]!.GetValue<string>());
            JsonObject varNode = semModified.Select(n => n!.AsObject()).First(o => o["scope"]!.GetValue<string>() == "variables");
            Assert.Equal("softElem", varNode["changes"]!.AsArray()[0]!["field"]!.GetValue<string>());
            Assert.Equal("X0", varNode["changes"]!.AsArray()[0]!["before"]!.GetValue<string>());
            Assert.Equal("X7", varNode["changes"]!.AsArray()[0]!["after"]!.GetValue<string>());

            // HTML report escapes untrusted content.
            string html = ProjectReportHtml.Render("autoshop_diff_project report", result);
            Assert.Contains("Raw file changes", html);
            Assert.Contains("Semantic changes", html);
            Assert.DoesNotContain("<script>alert(1)</script>", html);
            Assert.Contains("&lt;script&gt;alert(1)&lt;/script&gt;", html);

            // Identical projects -> explicit "no differences" result with empty arrays.
            var noDiff = new DiffOutcome
            {
                ProjectPath = @"C:\tmp\proj",
                BaselinePath = @"C:\tmp\base",
                ProjectKind = "directory",
                BaselineKind = "directory",
                Scopes = ProjectScopes.All.ToList(),
                ProjectSnapshot = baseSnap,
                BaselineSnapshot = baseSnap,
                Raw = ProjectSnapshotRules.Diff(baseSnap, baseSnap),
                ProjectSemantic = SemanticSnapshotBuilder.FromModel(a),
                BaselineSemantic = SemanticSnapshotBuilder.FromModel(a),
                Semantic = SemanticDiffEngine.Compare(SemanticSnapshotBuilder.FromModel(a), SemanticSnapshotBuilder.FromModel(a))
            };
            JsonObject noDiffResult = ProjectDiffRules.BuildResult(noDiff);
            Assert.True(noDiffResult["ok"]!.GetValue<bool>());
            Assert.False(noDiffResult["summary"]!["hasDifferences"]!.GetValue<bool>());
            Assert.Empty(noDiffResult["rawFilesChanged"]!["added"]!.AsArray());
            Assert.Empty(noDiffResult["rawFilesChanged"]!["removed"]!.AsArray());
            Assert.Empty(noDiffResult["rawFilesChanged"]!["modified"]!.AsArray());
            Assert.Empty(noDiffResult["semanticChanges"]!["added"]!.AsArray());
            Assert.Empty(noDiffResult["semanticChanges"]!["removed"]!.AsArray());
            Assert.Empty(noDiffResult["semanticChanges"]!["modified"]!.AsArray());
            Assert.Null(noDiffResult["reportPath"]);

            // Error envelope.
            JsonObject err = ProjectDiffRules.ErrorResult(ProjectToolCodes.BaselineNotFound, @"C:\tmp\proj", "BASELINE_NOT_FOUND: x");
            Assert.False(err["ok"]!.GetValue<bool>());
            Assert.Equal("BASELINE_NOT_FOUND", err["code"]!.GetValue<string>());
            Assert.Equal(@"C:\tmp\proj", err["projectPath"]!.GetValue<string>());
        }
        finally { Directory.Delete(root, true); }
    }

    // ---------------- struct / soft element layout ----------------

    [Fact]
    public void SoftElemRules_ParseBitWordAndOctalAreas()
    {
        Assert.True(SoftElemRules.TryParse("X10", "BOOL", out var x));
        Assert.Equal("X", x.Area);
        Assert.Equal(8, x.Number); // octal 10 == decimal 8
        Assert.Equal(8, x.BitOffset);
        Assert.Equal(1, x.BitWidth);

        Assert.True(SoftElemRules.TryParse("Y0", "BOOL", out var y));
        Assert.Equal(0, y.BitOffset);

        Assert.True(SoftElemRules.TryParse("M100", "BOOL", out var m));
        Assert.Equal(100, m.BitOffset);

        Assert.True(SoftElemRules.TryParse("D100", "INT", out var dInt));
        Assert.Equal(1600, dInt.BitOffset);
        Assert.Equal(16, dInt.BitWidth);

        Assert.True(SoftElemRules.TryParse("D100", "DINT", out var dDint));
        Assert.Equal(32, dDint.BitWidth);

        Assert.False(SoftElemRules.TryParse("X8", "BOOL", out _)); // 8 is not octal
        Assert.False(SoftElemRules.TryParse("", "BOOL", out _));
        Assert.False(SoftElemRules.TryParse("ABC", "BOOL", out _));
    }

    [Fact]
    public void StructLayout_ExpandsMembersWithExpectedOffsets()
    {
        var model = MakeModel();
        model.Structs.Add(new StructModel
        {
            Name = "ST_Layout",
            Members = new List<StructMemberModel>
            {
                new() { Name = "b1", DataType = "BOOL" },
                new() { Name = "b2", DataType = "BOOL" },
                new() { Name = "i1", DataType = "INT" },
                new() { Name = "rArr", DataType = "REAL[2]" }
            }
        });
        var v = new VariableModel { Table = "MainVar", Name = "g_stL", DataType = "ST_Layout", SoftElem = "M0" };
        List<StructLayoutRules.Leaf> leaves = StructLayoutRules.ExpandVariable(model, v, out bool resolvable);
        Assert.True(resolvable);
        Assert.Equal(new[] { "g_stL.b1", "g_stL.b2", "g_stL.i1", "g_stL.rArr[0]", "g_stL.rArr[1]" }, leaves.Select(l => l.Path).ToArray());
        // BOOL b1/b2 pack into bits 0..1, INT i1 starts at the next 16-bit boundary (16),
        // REAL rArr[0]/[1] are 32 bits each starting at 32 -> 32 and 64.
        Assert.Equal(new[] { 0, 1, 16, 32, 64 }, leaves.Select(l => l.BitOffset).ToArray());
        Assert.Equal(new[] { 1, 1, 16, 32, 32 }, leaves.Select(l => l.BitWidth).ToArray());

        // Array of structs: element stride is the aligned struct size (2 bits BOOL + pad to 16,
        // INT = 16 bits, REAL[2] = 64 bits -> 96 bits, already 16-bit aligned).
        var arr = new VariableModel { Table = "MainVar", Name = "g_arrSt", DataType = "ST_Layout[2]", SoftElem = "D10" };
        List<StructLayoutRules.Leaf> arrLeaves = StructLayoutRules.ExpandVariable(model, arr, out bool resolvable2);
        Assert.True(resolvable2);
        Assert.Equal("g_arrSt[1].rArr[1]", arrLeaves.Last().Path);
        Assert.Equal(96 + 64, arrLeaves.Last().BitOffset); // relative to g_arrSt: second element at 96 + last REAL at 64
    }

    // ---------------- static review rules ----------------

    private static ProjectModel MakeReviewModel()
    {
        var model = MakeModel();
        model.Pous.Add(new PouModel
        {
            Name = "SBR_BAD", Kind = "SBR", Language = "ST", FileName = "SBR_BAD.ST",
            Body = string.Join("\n", new[]
            {
                "g_bStart := TRUE;",                              // line 1 ok
                "g_bMissing := TRUE;",                            // line 2 UNDEFINED_VARIABLE
                "g_stRecipe.noSuchMember := 1.0;",                // line 3 UNDEFINED_MEMBER
                "FB_Missing(Enable := TRUE);",                    // line 4 UNDEFINED_FB
                "FC_Scale(Wrong := 1);",                          // line 5 CALL_ARG_MISMATCH (unknown + missing Raw)
                "MC_MoveAbsolute(Axis := Axis_Nope, Execute := TRUE);", // line 6 AXIS_MISMATCH
                "MC_Power(Axis := 9, Enable := TRUE);"            // line 7 AXIS_OUT_OF_RANGE
            })
        });
        model.Pous.Add(new PouModel
        {
            Name = "MAIN2", Kind = "SBR", Language = "LD", FileName = "MAIN2.LD",
            Body = "LD X0\nOUT M0\nLD X1\nOUT M0\nSET M1\nRST M1"
        });
        model.Variables.Add(new VariableModel { Table = "MainVar", Name = "g_bStart", DataType = "BOOL", SoftElem = "X0" });
        model.Variables.Add(new VariableModel { Table = "MainVar", Name = "g_bDupA", DataType = "BOOL", SoftElem = "M50" });
        model.Variables.Add(new VariableModel { Table = "H_IO", Name = "g_bDupB", DataType = "BOOL", SoftElem = "M50" });
        model.Variables.Add(new VariableModel { Table = "MainVar", Name = "g_diWide", DataType = "DINT", SoftElem = "D200" });
        model.Variables.Add(new VariableModel { Table = "MainVar", Name = "g_iNarrow", DataType = "INT", SoftElem = "D201" });
        model.Variables.Add(new VariableModel { Table = "MainVar", Name = "g_stRecipe", DataType = "ST_Recipe" });
        model.Variables.Add(new VariableModel { Table = "MainVar", Name = "g_arDup", DataType = "INT[2]", SoftElem = "D300" });
        model.Variables.Add(new VariableModel { Table = "MainVar", Name = "g_iOver", DataType = "INT", SoftElem = "D301" });
        model.Structs.Add(new StructModel
        {
            Name = "ST_Dup",
            Members = new List<StructMemberModel>
            {
                new() { Name = "rX", DataType = "REAL" },
                new() { Name = "rX", DataType = "REAL" }
            }
        });
        model.Variables.Add(new VariableModel { Table = "MainVar", Name = "g_stDup", DataType = "ST_Dup", SoftElem = "D400" });

        model.FolderTxtFound = true;
        model.FolderMap = new Dictionary<string, List<string>>(StringComparer.Ordinal)
        {
            ["FU001内部变量"] = new List<string> { "G_Internal", "H_IO" },
            ["FU002触摸屏变量"] = new List<string> { "H_IO", "H_Missing", "G_Internal" }
        };
        model.GvtTablesOnDisk = new List<string> { "MainVar", "H_IO", "G_Internal" };
        model.HcpGvtTables = new List<string> { "MainVar", "H_IO" };
        return model;
    }

    [Fact]
    public void ReviewRules_DetectEveryMvpRuleFamily_WithLocatableEvidence()
    {
        List<ReviewFinding> findings = ProjectReviewRules.Analyze(MakeReviewModel());
        var byRule = findings.GroupBy(f => f.RuleId).ToDictionary(g => g.Key, g => g.ToList());

        foreach (string rule in new[]
        {
            ReviewRuleIds.MultiWrite, ReviewRuleIds.UndefinedVariable, ReviewRuleIds.UndefinedFb,
            ReviewRuleIds.UndefinedMember, ReviewRuleIds.CallArgMismatch, ReviewRuleIds.AxisMismatch,
            ReviewRuleIds.AxisOutOfRange, ReviewRuleIds.VarAddrDuplicate, ReviewRuleIds.VarAddrOverlap,
            ReviewRuleIds.FolderMismatch, ReviewRuleIds.ExpansionDuplicate,
            ReviewRuleIds.ExpansionAddrConflict
        })
        {
            Assert.True(byRule.ContainsKey(rule), $"Expected at least one finding for rule {rule}");
        }

        // Every finding carries ruleId, severity, location, snippet, message and (line or address).
        foreach (ReviewFinding f in findings)
        {
            Assert.False(string.IsNullOrWhiteSpace(f.RuleId));
            Assert.Contains(f.Severity, new[] { "error", "warning", "info" });
            Assert.False(string.IsNullOrWhiteSpace(f.Location));
            Assert.False(string.IsNullOrWhiteSpace(f.Message));
            // Locatable evidence: a source line, a soft-element address, or (for folder.txt mapping
            // findings, which have no single source line) the exact folder/table snippet.
            Assert.True(f.Line.HasValue || !string.IsNullOrEmpty(f.Address) || !string.IsNullOrWhiteSpace(f.Snippet),
                $"Finding {f.RuleId} has no line, address or snippet");
        }

        // MULTI_WRITE: duplicate OUT M0 at line 4 of MAIN2.LD, plus SET/RST M1 conflict.
        var multi = byRule[ReviewRuleIds.MultiWrite];
        Assert.Contains(multi, f => f.Location.Contains("MAIN2") && f.Line == 4 && f.Snippet == "OUT M0");
        Assert.Contains(multi, f => f.Address == "M1");

        // UNDEFINED_VARIABLE at SBR_BAD line 2.
        Assert.Contains(byRule[ReviewRuleIds.UndefinedVariable], f => f.Location.Contains("SBR_BAD") && f.Line == 2 && f.Message.Contains("g_bMissing"));

        // UNDEFINED_MEMBER at line 3.
        Assert.Contains(byRule[ReviewRuleIds.UndefinedMember], f => f.Line == 3 && f.Message.Contains("noSuchMember") && f.Message.Contains("ST_Recipe"));

        // UNDEFINED_FB at line 4.
        Assert.Contains(byRule[ReviewRuleIds.UndefinedFb], f => f.Line == 4 && f.Message.Contains("FB_Missing"));

        // CALL_ARG_MISMATCH: unknown parameter + missing required input.
        var callFindings = byRule[ReviewRuleIds.CallArgMismatch];
        Assert.Contains(callFindings, f => f.Line == 5 && f.Message.Contains("unknown parameter 'Wrong'"));
        Assert.Contains(callFindings, f => f.Line == 5 && f.Message.Contains("required VAR_INPUT parameter 'Raw'"));

        // AXIS_MISMATCH / AXIS_OUT_OF_RANGE.
        Assert.Contains(byRule[ReviewRuleIds.AxisMismatch], f => f.Line == 6 && f.Message.Contains("Axis_Nope"));
        Assert.Contains(byRule[ReviewRuleIds.AxisOutOfRange], f => f.Line == 7 && f.Message.Contains("Axis index 9"));

        // Address rules.
        Assert.Contains(byRule[ReviewRuleIds.VarAddrDuplicate], f => f.Address == "M50" && f.Message.Contains("g_bDupA") && f.Message.Contains("g_bDupB"));
        Assert.Contains(byRule[ReviewRuleIds.VarAddrOverlap], f => f.Message.Contains("g_diWide") && f.Message.Contains("g_iNarrow"));
        Assert.Contains(byRule[ReviewRuleIds.ExpansionAddrConflict], f => f.Message.Contains("g_arDup") && f.Message.Contains("g_iOver"));

        // Folder mapping only; no naming-convention warning for arbitrary table names in HMI folders.
        Assert.Contains(byRule[ReviewRuleIds.FolderMismatch], f => f.Message.Contains("H_Missing") && f.Message.Contains("does not exist"));
        Assert.Contains(byRule[ReviewRuleIds.FolderMismatch], f => f.Message.Contains("more than one folder"));
        Assert.DoesNotContain(findings, f => f.RuleId == "HMI_UNEXPECTED_TABLE");

        // Struct expansion duplicate member name.
        Assert.Contains(byRule[ReviewRuleIds.ExpansionDuplicate], f => f.Message.Contains("g_stDup.rX", StringComparison.OrdinalIgnoreCase));

        // No finding for the valid statement (line 1) of SBR_BAD.
        Assert.DoesNotContain(findings, f => f.Location.Contains("SBR_BAD") && f.Line == 1);
    }

    [Fact]
    public void ReviewRules_CanBeFilteredByRuleId_AndNeverModifyInput()
    {
        ProjectModel model = MakeReviewModel();
        string before = JsonSerializer.Serialize(SemanticSnapshotBuilder.FromModel(model).Items.Select(i => new { i.Scope, i.Key, i.Kind, i.Fields }));

        List<ReviewFinding> onlyMulti = ProjectReviewRules.Analyze(model, new[] { ReviewRuleIds.MultiWrite });
        Assert.NotEmpty(onlyMulti);
        Assert.All(onlyMulti, f => Assert.Equal(ReviewRuleIds.MultiWrite, f.RuleId));

        List<ReviewFinding> none = ProjectReviewRules.Analyze(model, new[] { "HMI_UNEXPECTED_TABLE" });
        Assert.Empty(none);

        string after = JsonSerializer.Serialize(SemanticSnapshotBuilder.FromModel(model).Items.Select(i => new { i.Scope, i.Key, i.Kind, i.Fields }));
        Assert.Equal(before, after); // analysis is read-only
    }

    [Fact]
    public void ReviewResult_HasUnifiedEnvelope_DisclaimerAndRuleCounts()
    {
        List<ReviewFinding> findings = ProjectReviewRules.Analyze(MakeReviewModel(), new[] { ReviewRuleIds.MultiWrite, ReviewRuleIds.AxisMismatch });
        var outcome = new ReviewOutcome
        {
            ProjectPath = @"C:\tmp\proj",
            Findings = findings,
            RulesEvaluated = new List<string> { ReviewRuleIds.MultiWrite, ReviewRuleIds.AxisMismatch },
            Evidence = new JsonObject { ["tool"] = "autoshop_review_project", ["toolVersion"] = ProjectToolCodes.ToolVersion },
            ReportPath = @"C:\tmp\review.html",
            Architecture = "H530"
        };
        JsonObject result = ProjectReviewReport.BuildResult(outcome);
        Assert.True(result["ok"]!.GetValue<bool>());
        Assert.Equal("OK", result["code"]!.GetValue<string>());
        Assert.Equal(@"C:\tmp\proj", result["projectPath"]!.GetValue<string>());
        Assert.NotNull(result["warnings"]);
        Assert.NotNull(result["evidence"]);
        Assert.Equal(@"C:\tmp\review.html", result["reportPath"]!.GetValue<string>());
        Assert.Equal(findings.Count, result["summary"]!["findingCount"]!.GetValue<int>());
        Assert.True(result["summary"]!["errorCount"]!.GetValue<int>() >= 1);
        Assert.False(result["summary"]!["autoFixApplied"]!.GetValue<bool>());
        Assert.False(result["summary"]!["projectModified"]!.GetValue<bool>());
        string disclaimer = result["summary"]!["staticReviewDisclaimer"]!.GetValue<string>();
        Assert.Contains("cannot replace", disclaimer, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("compilation", disclaimer, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("on-site", disclaimer, StringComparison.OrdinalIgnoreCase);

        JsonArray arr = result["findings"]!.AsArray();
        Assert.Equal(findings.Count, arr.Count);
        JsonObject first = arr[0]!.AsObject();
        Assert.True(first.ContainsKey("ruleId"));
        Assert.True(first.ContainsKey("severity"));
        Assert.True(first.ContainsKey("location"));
        Assert.True(first.ContainsKey("snippet"));
        Assert.True(first.ContainsKey("message"));

        string html = ProjectReportHtml.Render("autoshop_review_project report", result);
        Assert.Contains("Findings", html);
        Assert.Contains("MULTI_WRITE", html);
    }

    // ---------------- verify evaluation semantics ----------------

    private static CheckResult Passed(string id) => new() { Id = id, Required = true, Status = "passed" };
    private static CheckResult Failed(string id) => new() { Id = id, Required = true, Status = "failed", Reason = "boom" };
    private static CheckResult Skipped(string id, string reason) => new() { Id = id, Required = true, Status = "skipped", Reason = reason };

    [Fact]
    public void VerifyRules_SkippedRequiredCheck_NeverPasses()
    {
        var checks = new List<CheckResult> { Passed("readback.model"), Skipped("compile", "compile=false: native compilation was not executed.") };
        VerificationSummary summary = ProjectVerifyRules.Evaluate(checks);
        Assert.False(summary.Passed);
        Assert.Equal(new[] { "compile" }, summary.SkippedChecks.ToArray());
        Assert.Equal(1, summary.PassedCount);
        Assert.Equal(0, summary.FailedCount);

        var outcome = new VerifyOutcome
        {
            ProjectPath = @"C:\tmp\proj",
            Checks = checks,
            Compile = new JsonObject { ["status"] = "skipped", ["passed"] = false, ["reason"] = "compile=false" },
            Readback = new JsonObject { ["executed"] = true },
            Evidence = new JsonObject { ["tool"] = "autoshop_verify_project", ["toolVersion"] = ProjectToolCodes.ToolVersion },
            SourceUnchanged = true,
            Architecture = "H530"
        };
        JsonObject result = ProjectVerifyRules.BuildResult(outcome);
        Assert.False(result["ok"]!.GetValue<bool>());
        Assert.Equal(ProjectToolCodes.VerificationIncomplete, result["code"]!.GetValue<string>());
        Assert.False(result["verification"]!["passed"]!.GetValue<bool>());
        Assert.Equal("skipped", result["compile"]!["status"]!.GetValue<string>());
        Assert.False(result["compile"]!["passed"]!.GetValue<bool>());
        Assert.False(result["summary"]!["passed"]!.GetValue<bool>());
        Assert.Equal(1, result["summary"]!["skippedRequiredChecks"]!.GetValue<int>());
    }

    [Fact]
    public void VerifyRules_FailedCheck_FailsVerification_AndAllPassedSucceeds()
    {
        var failedChecks = new List<CheckResult> { Passed("readback.model"), Failed("compile") };
        var failedOutcome = new VerifyOutcome
        {
            ProjectPath = @"C:\tmp\proj",
            Checks = failedChecks,
            Compile = new JsonObject { ["status"] = "failed", ["passed"] = false, ["ok"] = false, ["errorCount"] = 3 },
            SourceUnchanged = true
        };
        JsonObject failedResult = ProjectVerifyRules.BuildResult(failedOutcome);
        Assert.False(failedResult["ok"]!.GetValue<bool>());
        Assert.Equal(ProjectToolCodes.VerificationFailed, failedResult["code"]!.GetValue<string>());
        Assert.False(failedResult["verification"]!["passed"]!.GetValue<bool>());
        Assert.Equal(3, failedResult["compile"]!["errorCount"]!.GetValue<int>());
        Assert.Contains("compile", failedResult["verification"]!["failedChecks"]!.AsArray().Select(n => n!.GetValue<string>()));

        var okChecks = new List<CheckResult> { Passed("readback.model"), Passed("compile"), Passed("source.readonly") };
        var okOutcome = new VerifyOutcome
        {
            ProjectPath = @"C:\tmp\proj",
            Checks = okChecks,
            Compile = new JsonObject { ["status"] = "passed", ["passed"] = true, ["ok"] = true, ["errorCount"] = 0 },
            SourceUnchanged = true,
            Architecture = "H530"
        };
        JsonObject okResult = ProjectVerifyRules.BuildResult(okOutcome);
        Assert.True(okResult["ok"]!.GetValue<bool>());
        Assert.Equal("OK", okResult["code"]!.GetValue<string>());
        Assert.True(okResult["verification"]!["passed"]!.GetValue<bool>());
        Assert.Equal(0, okResult["summary"]!["failedChecks"]!.GetValue<int>());
        Assert.Equal(0, okResult["summary"]!["skippedChecks"]!.GetValue<int>());
    }

    [Fact]
    public void VerifyRules_SourceMutationDuringRun_FailsVerification()
    {
        var checks = new List<CheckResult> { Passed("readback.model"), Passed("compile") };
        var outcome = new VerifyOutcome
        {
            ProjectPath = @"C:\tmp\proj",
            Checks = checks,
            SourceUnchanged = false,
            Compile = new JsonObject { ["status"] = "passed", ["passed"] = true, ["ok"] = true, ["errorCount"] = 0 }
        };
        JsonObject result = ProjectVerifyRules.BuildResult(outcome);
        Assert.False(result["ok"]!.GetValue<bool>());
        Assert.Equal(ProjectToolCodes.SourceModified, result["code"]!.GetValue<string>());
        Assert.False(result["verification"]!["passed"]!.GetValue<bool>());
        Assert.False(result["summary"]!["sourceUnchanged"]!.GetValue<bool>());
    }

    [Fact]
    public void VerifyRules_NonRequiredSkippedCheck_DoesNotFailVerification()
    {
        var checks = new List<CheckResult>
        {
            Passed("readback.model"),
            new CheckResult { Id = "baseline.diff", Required = false, Status = "skipped", Reason = "no baseline" }
        };
        VerificationSummary summary = ProjectVerifyRules.Evaluate(checks);
        Assert.True(summary.Passed);
        Assert.Empty(summary.SkippedChecks);
        Assert.Equal(1, summary.SkippedCount);
    }

    [Fact]
    public void Scopes_NormalizeDefaultsAndReportUnknown()
    {
        List<string> all = ProjectScopes.NormalizeScopes(null, out List<string> unknown1);
        Assert.Equal(ProjectScopes.All, all.ToArray());
        Assert.Empty(unknown1);

        List<string> subset = ProjectScopes.NormalizeScopes(new[] { "POU", "axes", "bogus", "axes" }, out List<string> unknown2);
        Assert.Equal(new[] { "pou", "axes" }, subset.ToArray());
        Assert.Equal(new[] { "bogus" }, unknown2.ToArray());
    }

    [Fact]
    public void AxisMismatch_IgnoresIndirectAxisExpressions_ButFlagsUnknownLiteralAxis()
    {
        ProjectModel model = MakeModel();
        model.Pous.Add(new PouModel
        {
            Name = "FB_AxisIndirect", Kind = "FB", Language = "ST", FileName = "FB_AxisIndirect.FB",
            Body = string.Join("\n", new[]
            {
                "MC_Power( Axis := IN_Fb.iAxisNo, Enable := TRUE );",
                "MC_Reset( Axis := _McAxis[IN_Fb.iIndex] );",
                "MC_Home( Axis := Axis_NotConfigured );"
            }),
            Parameters = new List<ParamModel>
            {
                new() { Name = "IN_Fb", Direction = "VAR_INPUT", DataType = "ST_AxisRef" }
            }
        });

        List<ReviewFinding> findings = ProjectReviewRules.Analyze(model,
            new[] { ReviewRuleIds.AxisMismatch, ReviewRuleIds.AxisOutOfRange });

        ReviewFinding only = Assert.Single(findings);
        Assert.Equal(ReviewRuleIds.AxisMismatch, only.RuleId);
        Assert.Contains("Axis_NotConfigured", only.Message);
    }
}

// ============================================================================
// Live end-to-end tests for diff_project / verify_project / review_project.
// Gated by AUTOSHOP_P0A_PROJECT: path to a COPY of an anonymized sample project
// (the test itself copies it again into a private temp dir; the given copy is
// never mutated). xUnit v2 has no runtime dynamic skip, so the skip decision is
// made at discovery time by LiveP0AFactAttribute: when the variable is not set the
// runner reports each live test as "Skipped" with the reason, so a missing
// environment can never masquerade as a pass.
// ============================================================================

/// <summary>
/// xUnit v2 reports a test as skipped (with reason) when <see cref="FactAttribute.Skip"/>
/// is set at discovery time. The live tests below need AUTOSHOP_P0A_PROJECT to point to
/// a COPY of an anonymized sample project; without it they are skipped explicitly.
/// </summary>
internal sealed class LiveP0AFactAttribute : FactAttribute
{
    public const string FixtureEnvVar = "AUTOSHOP_P0A_PROJECT";

    public LiveP0AFactAttribute()
    {
        string? fixture = Environment.GetEnvironmentVariable(FixtureEnvVar);
        if (string.IsNullOrWhiteSpace(fixture))
        {
            Skip = FixtureEnvVar + " is not set: live diff/verify/review tests need a path to a COPY of an anonymized AutoShop project "
                 + "(e.g. a copy of examples/h5u_multiaxis_pick_place/H5U_MultiAxis_PickPlace_project). Skipped explicitly.";
        }
        else if (!Directory.Exists(fixture) && !File.Exists(fixture))
        {
            Skip = FixtureEnvVar + "='" + fixture + "' does not exist. Skipped explicitly.";
        }
    }
}

public class ProjectVerifyLiveTests
{
    private static string RepoRoot => McpTestHost.RepoRoot;

    private static string McpExePath => McpTestHost.ResolveMcpExePath();

    private static (int ExitCode, string Stdout, string Stderr) RunCli(string toolName, object argsObj)
    {
        string? tmpArgFile = null;
        try
        {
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
            psi.ArgumentList.Add(toolName);
            tmpArgFile = Path.Combine(Path.GetTempPath(), "p0a_cli_arg_" + Guid.NewGuid().ToString("N") + ".json");
            File.WriteAllText(tmpArgFile, JsonSerializer.Serialize(argsObj), new UTF8Encoding(false));
            psi.ArgumentList.Add("@" + tmpArgFile);
            using Process p = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start inovance-autoshop-mcp.exe");
            string stdout = p.StandardOutput.ReadToEnd();
            string stderr = p.StandardError.ReadToEnd();
            p.WaitForExit(240_000);
            return (p.ExitCode, stdout, stderr);
        }
        finally
        {
            if (!string.IsNullOrEmpty(tmpArgFile) && File.Exists(tmpArgFile)) File.Delete(tmpArgFile);
        }
    }

    private static JsonObject RunJson(string toolName, object argsObj, int? expectedExit = null)
    {
        var (code, stdout, stderr) = RunCli(toolName, argsObj);
        if (expectedExit.HasValue)
            Assert.True(code == expectedExit.Value, $"{toolName} exit {code} != {expectedExit}\nstdout: {stdout}\nstderr: {stderr}");
        try
        {
            return JsonNode.Parse(stdout)!.AsObject();
        }
        catch (Exception ex)
        {
            throw new Xunit.Sdk.XunitException($"{toolName} did not return JSON ({ex.Message}):\n{stdout}\n{stderr}");
        }
    }

    private static string RequireFixtureProject()
    {
        string? fixture = Environment.GetEnvironmentVariable(LiveP0AFactAttribute.FixtureEnvVar);
        // Normally unreachable: LiveP0AFactAttribute already marks the test as Skipped at discovery time.
        if (string.IsNullOrWhiteSpace(fixture) || (!Directory.Exists(fixture) && !File.Exists(fixture)))
            throw new Xunit.Sdk.XunitException($"{LiveP0AFactAttribute.FixtureEnvVar}='{fixture}' is missing; the test should have been skipped at discovery time.");
        Assert.True(File.Exists(McpExePath), $"Build the solution first so '{McpExePath}' exists.");
        return fixture!;
    }

    private static string CopyDir(string srcDir, string dstDir)
    {
        Directory.CreateDirectory(dstDir);
        foreach (string file in Directory.EnumerateFiles(srcDir, "*", SearchOption.AllDirectories))
        {
            string rel = Path.GetRelativePath(srcDir, file);
            string target = Path.Combine(dstDir, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target, overwrite: true);
        }
        return dstDir;
    }

    private static Dictionary<string, string> FullSnapshot(string dir)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
        {
            string rel = Path.GetRelativePath(dir, file).Replace('\\', '/');
            using FileStream fs = File.OpenRead(file);
            string hash = Convert.ToHexString(SHA256.HashData(fs)).ToLowerInvariant();
            map[rel] = $"{new FileInfo(file).Length}|{hash}|{File.GetLastWriteTimeUtc(file).Ticks}";
        }
        return map;
    }

    private static void AssertSameSnapshot(Dictionary<string, string> before, Dictionary<string, string> after, string context)
    {
        Assert.Equal(before.Count, after.Count);
        foreach (var kv in before)
        {
            Assert.True(after.TryGetValue(kv.Key, out string? v), $"{context}: file '{kv.Key}' disappeared");
            Assert.Equal(kv.Value, v);
        }
    }

    private static List<JsonObject> SemanticChanges(JsonObject diff, string scope, string changeType)
    {
        var list = new List<JsonObject>();
        if (diff["semanticChanges"]?[changeType] is JsonArray arr)
        {
            foreach (JsonNode? n in arr)
            {
                JsonObject o = n!.AsObject();
                if (o["scope"]!.GetValue<string>() == scope) list.Add(o);
            }
        }
        return list;
    }

    [LiveP0AFact]
    public void LiveP0A_DiffDetectsPouVariableAxisChanges_AndProtectsSourceAndOutput()
    {
        string fixture = RequireFixtureProject();
        string tmpRoot = Path.Combine(Path.GetTempPath(), "p0a 中文 测试 " + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(tmpRoot);
            string src = CopyDir(fixture, Path.Combine(tmpRoot, "源 工程"));
            string mod = CopyDir(fixture, Path.Combine(tmpRoot, "mod 工程"));
            var srcBefore = FullSnapshot(src);

            // 1. Identical copies -> no differences (raw + semantic), source untouched.
            JsonObject same = RunJson("autoshop_diff_project", new { projectPath = src, baselinePath = Path.Combine(tmpRoot, "源 工程") }, 0);
            Assert.True(same["ok"]!.GetValue<bool>());
            Assert.Equal("OK", same["code"]!.GetValue<string>());
            Assert.False(same["summary"]!["hasDifferences"]!.GetValue<bool>());
            Assert.Equal(0, same["summary"]!["rawFileChangeCount"]!.GetValue<int>());
            Assert.Equal(0, same["summary"]!["semanticChangeCount"]!.GetValue<int>());
            Assert.Empty(same["rawFilesChanged"]!["modified"]!.AsArray());
            Assert.Empty(same["semanticChanges"]!["modified"]!.AsArray());
            AssertSameSnapshot(srcBefore, FullSnapshot(src), "identical diff");

            // 2. Mutate the mod copy through regular MCP write tools.
            // 2a. POU body: new ST subroutine.
            JsonObject addPou = RunJson("autoshop_upsert_st_pou", new
            {
                projectPath = mod, pouName = "SBR_P0A_PROBE", pouKind = "SBR",
                code = "g_p0aProbe := g_p0aProbe + 1.0;"
            });
            Assert.True(addPou["ok"]?.GetValue<bool>() ?? false, addPou.ToJsonString());

            // 2b. Variable add + variable address change on an existing mapped variable.
            JsonObject addVar = RunJson("autoshop_upsert_variables", new
            {
                projectPath = mod, tableName = "MainVar",
                variables = new object[] { new { name = "g_p0aProbe", dataType = "REAL", initValue = "0.0", comment = "p0a probe" } }
            });
            Assert.True(addVar["ok"]?.GetValue<bool>() ?? false, addVar.ToJsonString());

            JsonObject insp = RunJson("autoshop_inspect_project", new { projectPath = mod, includePouSource = false }, 0);
            JsonArray globals = insp["variables"]?["globals"]?.AsArray() ?? new JsonArray();
            JsonObject? mappedVar = globals.Select(g => g?.AsObject()).FirstOrDefault(g => !string.IsNullOrWhiteSpace(g?["softElem"]?.GetValue<string>()));
            Assert.NotNull(mappedVar);
            string mappedName = mappedVar!["name"]!.GetValue<string>();
            string mappedType = mappedVar["dataType"]!.GetValue<string>();
            string mappedTable = mappedVar["tableName"]!.GetValue<string>();
            string oldSoft = mappedVar["softElem"]!.GetValue<string>();
            string newSoft = "M900";
            JsonObject updVar = RunJson("autoshop_upsert_variables", new
            {
                projectPath = mod, tableName = mappedTable,
                variables = new object[] { new { name = mappedName, dataType = mappedType, softElem = newSoft, comment = mappedVar["comment"]?.GetValue<string>() ?? "" } }
            });
            Assert.True(updVar["ok"]?.GetValue<bool>() ?? false, updVar.ToJsonString());

            // 2c. Struct/enum member changes cannot be produced here: in this snapshot the native
            // write tools autoshop_upsert_structs / autoshop_upsert_enums crash the worker process
            // (pre-existing, unrelated to the read-only P0-A tools). Struct/enum semantic diff is
            // covered by ProjectVerifyPureTests.SemanticDiff_DetectsPouBodyVariableAddressStructMemberEnumAxisHardwareAndFolderChanges.
            // 2d. Axis parameter change.
            JsonArray axes = insp["hardware"]?["motionAxes"]?.AsArray() ?? new JsonArray();
            Assert.True(axes.Count > 0, "Fixture project must have at least one configured motion axis for the axis diff test.");
            JsonObject axis0 = axes[0]!.AsObject();
            string axisName = axis0["Name"]!.GetValue<string>();
            string axisType = axis0["AxisType"]!.GetValue<string>();
            JsonObject axRes = RunJson("autoshop_configure_motion_axes", new
            {
                projectPath = mod,
                axes = new object[] { new { axisId = 0, name = axisName, axisType, maxVelocity = 123.0 } }
            });
            Assert.True(axRes["ok"]?.GetValue<bool>() ?? false, axRes.ToJsonString());

            // 3. Diff mod vs baseline (original copy) -> detects all mutated families.
            string reportJson = Path.Combine(tmpRoot, "reports", "diff report.json");
            string reportHtml = Path.Combine(tmpRoot, "reports", "diff report.html");
            JsonObject diff = RunJson("autoshop_diff_project", new
            {
                projectPath = mod, baselinePath = src, outputPath = reportJson, format = "json", overwrite = false
            }, 0);
            Assert.True(diff["ok"]!.GetValue<bool>(), diff.ToJsonString());
            Assert.True(diff["summary"]!["hasDifferences"]!.GetValue<bool>());
            Assert.True(diff["summary"]!["rawFileChangeCount"]!.GetValue<int>() > 0);
            Assert.Equal(reportJson, diff["reportPath"]!.GetValue<string>());
            Assert.True(File.Exists(reportJson));
            Assert.Equal(ProjectToolCodes.ToolVersion, diff["evidence"]!["toolVersion"]!.GetValue<string>());

            List<JsonObject> pouChanges = SemanticChanges(diff, "pou", "added");
            Assert.Contains(pouChanges, c => c["key"]!.GetValue<string>() == "SBR_P0A_PROBE");
            List<JsonObject> varAdded = SemanticChanges(diff, "variables", "added");
            Assert.Contains(varAdded, c => c["key"]!.GetValue<string>() == "MainVar.g_p0aProbe");
            List<JsonObject> varModified = SemanticChanges(diff, "variables", "modified");
            JsonObject softChange = varModified.FirstOrDefault(c => c["key"]!.GetValue<string>() == $"{mappedTable}.{mappedName}")
                ?? throw new Xunit.Sdk.XunitException($"Expected modified variable {mappedTable}.{mappedName} in diff: {diff["semanticChanges"]}");
            Assert.Contains(softChange["changes"]!.AsArray(), ch => ch!["field"]!.GetValue<string>() == "softElem" && ch["after"]!.GetValue<string>() == newSoft);
            // Structs were not touched by the mutations above -> no struct semantic change.
            Assert.Empty(SemanticChanges(diff, "structs", "modified"));
            List<JsonObject> axisModified = SemanticChanges(diff, "axes", "modified");
            JsonObject axisChange = axisModified.FirstOrDefault(c => c["key"]!.GetValue<string>() == "axis[0]")
                ?? throw new Xunit.Sdk.XunitException("Expected modified axis[0] in diff");
            Assert.Contains(axisChange["changes"]!.AsArray(), ch => ch!["field"]!.GetValue<string>() == "maxVelocity" && ch["after"]!.GetValue<string>() == "123");

            // Raw layer lists real files (e.g. new POU file + modified .hcp / MainVar.gvt / EtherCat.dat).
            var rawPaths = diff["rawFilesChanged"]!["added"]!.AsArray().Select(n => n!["path"]!.GetValue<string>())
                .Concat(diff["rawFilesChanged"]!["modified"]!.AsArray().Select(n => n!["path"]!.GetValue<string>())).ToList();
            Assert.Contains(rawPaths, p => p.Contains("SBR_P0A_PROBE", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(rawPaths, p => p.EndsWith(".hcp", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(rawPaths, p => p.Contains("MainVar", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(rawPaths, p => p.Contains("EtherCat", StringComparison.OrdinalIgnoreCase));

            // 4. HTML report + overwrite protection + output inside source protection.
            JsonObject diffHtml = RunJson("autoshop_diff_project", new
            {
                projectPath = mod, baselinePath = src, outputPath = reportHtml, format = "html"
            }, 0);
            Assert.True(File.Exists(reportHtml));
            string htmlText = File.ReadAllText(reportHtml, Encoding.UTF8);
            Assert.Contains("Semantic changes", htmlText);
            Assert.Contains("SBR_P0A_PROBE", htmlText);

            var beforeBytes = File.ReadAllBytes(reportJson);
            JsonObject exists = RunJson("autoshop_diff_project", new
            {
                projectPath = mod, baselinePath = src, outputPath = reportJson, format = "json", overwrite = false
            });
            Assert.False(exists["ok"]!.GetValue<bool>());
            Assert.Equal("OUTPUT_EXISTS", exists["code"]!.GetValue<string>());
            Assert.Equal(beforeBytes, File.ReadAllBytes(reportJson));

            string insidePath = Path.Combine(src, "should-not-be-written.json");
            JsonObject inside = RunJson("autoshop_diff_project", new
            {
                projectPath = mod, baselinePath = src, outputPath = insidePath, overwrite = true
            });
            Assert.False(inside["ok"]!.GetValue<bool>());
            Assert.Equal("OUTPUT_INSIDE_SOURCE", inside["code"]!.GetValue<string>());
            Assert.False(File.Exists(insidePath));

            // 5. Explicit error codes: missing baseline / invalid project / invalid baseline.
            JsonObject noBase = RunJson("autoshop_diff_project", new { projectPath = src, baselinePath = Path.Combine(tmpRoot, "no-such-baseline") });
            Assert.False(noBase["ok"]!.GetValue<bool>());
            Assert.Equal("BASELINE_NOT_FOUND", noBase["code"]!.GetValue<string>());

            string notAProject = Path.Combine(tmpRoot, "plain.txt");
            File.WriteAllText(notAProject, "not a project");
            JsonObject badProject = RunJson("autoshop_diff_project", new { projectPath = notAProject, baselinePath = src });
            Assert.False(badProject["ok"]!.GetValue<bool>());
            Assert.Equal("INVALID_PROJECT", badProject["code"]!.GetValue<string>());

            // A baseline that exists but is not an AutoShop project is reported as BASELINE_NOT_FOUND.
            JsonObject badBaseline = RunJson("autoshop_diff_project", new { projectPath = src, baselinePath = notAProject });
            Assert.False(badBaseline["ok"]!.GetValue<bool>());
            Assert.Equal("BASELINE_NOT_FOUND", badBaseline["code"]!.GetValue<string>());

            JsonObject unc = RunJson("autoshop_diff_project", new { projectPath = @"\\server\share\proj", baselinePath = src });
            Assert.False(unc["ok"]!.GetValue<bool>());
            Assert.Equal("UNSUPPORTED_PATH", unc["code"]!.GetValue<string>());

            // 6. Baseline as .hcp and as packed .hcpp (pack the original copy outside both dirs).
            string packedHcpp = Path.Combine(tmpRoot, "baseline_packed.hcpp");
            JsonObject pack = RunJson("autoshop_pack_hcpp", new { projectPath = src, outputPath = packedHcpp });
            Assert.True(pack["ok"]?.GetValue<bool>() ?? false, pack.ToJsonString());
            string hcpFile = Directory.GetFiles(src, "*.hcp")[0];
            JsonObject diffHcp = RunJson("autoshop_diff_project", new { projectPath = mod, baselinePath = hcpFile, scopes = new[] { "pou", "variables" } }, 0);
            Assert.True(diffHcp["ok"]!.GetValue<bool>(), diffHcp.ToJsonString());
            Assert.True(diffHcp["summary"]!["hasDifferences"]!.GetValue<bool>());
            Assert.Contains(SemanticChanges(diffHcp, "pou", "added"), c => c["key"]!.GetValue<string>() == "SBR_P0A_PROBE");
            JsonObject diffHcpp = RunJson("autoshop_diff_project", new { projectPath = mod, baselinePath = packedHcpp, scopes = new[] { "pou" } }, 0);
            Assert.True(diffHcpp["ok"]!.GetValue<bool>(), diffHcpp.ToJsonString());
            Assert.Contains(SemanticChanges(diffHcpp, "pou", "added"), c => c["key"]!.GetValue<string>() == "SBR_P0A_PROBE");

            // 7. Source copy was never modified by any diff/pack call.
            AssertSameSnapshot(srcBefore, FullSnapshot(src), "diff/pack baseline");
        }
        finally
        {
            try { if (Directory.Exists(tmpRoot)) Directory.Delete(tmpRoot, true); } catch { }
        }
    }

    [LiveP0AFact]
    public void LiveP0A_VerifyPassesCleanProject_FailsBrokenAndMissingPouAndCompileError_AndNeverPassesWhenSkipped()
    {
        string fixture = RequireFixtureProject();
        string tmpRoot = Path.Combine(Path.GetTempPath(), "p0a verify 中文 " + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(tmpRoot);
            string src = CopyDir(fixture, Path.Combine(tmpRoot, "clean proj"));
            var srcBefore = FullSnapshot(src);

            // 1. Clean project: full verify (readback + compile on independent temp copies).
            JsonObject clean = RunJson("autoshop_verify_project", new { projectPath = src, compile = true, readback = true, strict = true });
            Assert.True(clean["ok"]?.GetValue<bool>() ?? false, clean.ToJsonString());
            Assert.Equal("OK", clean["code"]!.GetValue<string>());
            Assert.True(clean["verification"]!["passed"]!.GetValue<bool>());
            Assert.Equal("passed", clean["compile"]!["status"]!.GetValue<string>());
            Assert.True(clean["compile"]!["passed"]!.GetValue<bool>());
            Assert.True(clean["compile"]!["ok"]!.GetValue<bool>());
            Assert.Equal(0, clean["compile"]!["errorCount"]!.GetValue<int>());
            Assert.True(clean["summary"]!["sourceUnchanged"]!.GetValue<bool>());
            Assert.True(clean["evidence"]!["sourceUnchanged"]!.GetValue<bool>());
            Assert.True(clean["evidence"]!["tempDirCleaned"]!.GetValue<bool>());
            Assert.Equal(clean["evidence"]!["sourceFingerprintBefore"]!.GetValue<string>(), clean["evidence"]!["sourceFingerprintAfter"]!.GetValue<string>());
            Assert.True(clean["evidence"]!["fileCount"]!.GetValue<int>() > 0);
            var checkIds = clean["verification"]!["checks"]!.AsArray().Select(c => c!["id"]!.GetValue<string>()).ToList();
            Assert.Contains("readback.model", checkIds);
            Assert.Contains("readback.files", checkIds);
            Assert.Contains("readback.pous", checkIds);
            Assert.Contains("readback.variables", checkIds);
            Assert.Contains("readback.structs", checkIds);
            Assert.Contains("readback.enums", checkIds);
            Assert.Contains("readback.hardwareAxes", checkIds);
            Assert.Contains("readback.folders", checkIds);
            Assert.Contains("static.consistency", checkIds);
            Assert.Contains("compile", checkIds);
            Assert.Contains("source.readonly", checkIds);
            AssertSameSnapshot(srcBefore, FullSnapshot(src), "verify clean");

            // 2. compile=false -> compile.status=skipped and verification.passed MUST be false.
            JsonObject skipped = RunJson("autoshop_verify_project", new { projectPath = src, compile = false });
            Assert.False(skipped["ok"]!.GetValue<bool>());
            Assert.Equal("VERIFICATION_INCOMPLETE", skipped["code"]!.GetValue<string>());
            Assert.Equal("skipped", skipped["compile"]!["status"]!.GetValue<string>());
            Assert.False(skipped["compile"]!["passed"]!.GetValue<bool>());
            Assert.Contains("compile=false", skipped["compile"]!["reason"]!.GetValue<string>());
            Assert.False(skipped["verification"]!["passed"]!.GetValue<bool>());
            Assert.Contains("compile", skipped["verification"]!["skippedChecks"]!.AsArray().Select(n => n!.GetValue<string>()));

            // 3. readback=false -> readback checks skipped -> verification.passed MUST be false.
            JsonObject noReadback = RunJson("autoshop_verify_project", new { projectPath = src, compile = false, readback = false });
            Assert.False(noReadback["verification"]!["passed"]!.GetValue<bool>());
            Assert.False(noReadback["ok"]!.GetValue<bool>());

            // 4. Broken project: corrupt .hcp.
            string broken = CopyDir(fixture, Path.Combine(tmpRoot, "broken proj"));
            string brokenHcp = Directory.GetFiles(broken, "*.hcp")[0];
            File.WriteAllBytes(brokenHcp, Encoding.ASCII.GetBytes("this is not a valid encrypted hcp project"));
            var brokenBefore = FullSnapshot(broken);
            JsonObject brokenRes = RunJson("autoshop_verify_project", new { projectPath = broken, compile = true, readback = true });
            Assert.False(brokenRes["ok"]!.GetValue<bool>());
            Assert.Equal("VERIFICATION_FAILED", brokenRes["code"]!.GetValue<string>());
            Assert.False(brokenRes["verification"]!["passed"]!.GetValue<bool>());
            Assert.Contains("readback.model", brokenRes["verification"]!["failedChecks"]!.AsArray().Select(n => n!.GetValue<string>()));
            AssertSameSnapshot(brokenBefore, FullSnapshot(broken), "verify broken project");

            // 5. Missing POU file.
            string missing = CopyDir(fixture, Path.Combine(tmpRoot, "missing pou"));
            string? stFile = Directory.GetFiles(missing, "*.ST", SearchOption.TopDirectoryOnly).FirstOrDefault()
                            ?? Directory.GetFiles(missing, "*.LD", SearchOption.TopDirectoryOnly).FirstOrDefault();
            Assert.NotNull(stFile);
            string missingName = Path.GetFileName(stFile!);
            File.Delete(stFile!);
            JsonObject missingRes = RunJson("autoshop_verify_project", new { projectPath = missing, compile = false });
            Assert.False(missingRes["ok"]!.GetValue<bool>());
            Assert.Equal("VERIFICATION_FAILED", missingRes["code"]!.GetValue<string>());
            Assert.False(missingRes["verification"]!["passed"]!.GetValue<bool>());
            JsonObject filesCheck = missingRes["verification"]!["checks"]!.AsArray().Select(c => c!.AsObject()).First(c => c["id"]!.GetValue<string>() == "readback.files");
            Assert.Equal("failed", filesCheck["status"]!.GetValue<string>());
            Assert.Contains(missingName, filesCheck["details"]!["missingRequiredFiles"]!.AsArray().Select(n => n!.GetValue<string>()));
            JsonObject pouCheck = missingRes["verification"]!["checks"]!.AsArray().Select(c => c!.AsObject()).First(c => c["id"]!.GetValue<string>() == "readback.pous");
            Assert.Equal("failed", pouCheck["status"]!.GetValue<string>());
            Assert.Contains(missingName, missingRes.ToJsonString());

            // 6. Compile failure: write invalid ST into a fresh copy and verify with compile=true.
            string compileFail = CopyDir(fixture, Path.Combine(tmpRoot, "compile fail"));
            JsonObject badPou = RunJson("autoshop_upsert_st_pou", new
            {
                projectPath = compileFail, pouName = "SBR_P0A_BROKEN", pouKind = "SBR",
                code = "THIS IS NOT VALID ST CODE ;;; g_undefinedThing := ;"
            });
            Assert.True(badPou["ok"]?.GetValue<bool>() ?? false, badPou.ToJsonString());
            var compileFailBefore = FullSnapshot(compileFail);
            JsonObject cfRes = RunJson("autoshop_verify_project", new { projectPath = compileFail, compile = true, readback = true });
            Assert.False(cfRes["ok"]!.GetValue<bool>());
            Assert.Equal("VERIFICATION_FAILED", cfRes["code"]!.GetValue<string>());
            Assert.False(cfRes["verification"]!["passed"]!.GetValue<bool>());
            Assert.Equal("failed", cfRes["compile"]!["status"]!.GetValue<string>());
            Assert.False(cfRes["compile"]!["passed"]!.GetValue<bool>());
            Assert.True(cfRes["compile"]!["errorCount"]!.GetValue<int>() > 0);
            AssertSameSnapshot(compileFailBefore, FullSnapshot(compileFail), "verify compile failure");

            // 7. Verify against a baseline reports baselineDiff.
            JsonObject withBase = RunJson("autoshop_verify_project", new { projectPath = compileFail, baselinePath = src, compile = false });
            Assert.True(withBase.ContainsKey("baselineDiff"));
            Assert.True(withBase["baselineDiff"]!["hasDifferences"]!.GetValue<bool>());
            Assert.Contains(withBase["baselineDiff"]!["changes"]!.AsArray(), c => c!["scope"]!.GetValue<string>() == "pou" && c["key"]!.GetValue<string>() == "SBR_P0A_BROKEN");

            // 8. reportPath protections.
            string reportPath = Path.Combine(tmpRoot, "verify-report.html");
            JsonObject withReport = RunJson("autoshop_verify_project", new { projectPath = src, compile = false, reportPath, reportFormat = "html" });
            Assert.Equal(reportPath, withReport["reportPath"]!.GetValue<string>());
            Assert.True(File.Exists(reportPath));
            Assert.Contains("Verification checks", File.ReadAllText(reportPath, Encoding.UTF8));
            JsonObject reportExists = RunJson("autoshop_verify_project", new { projectPath = src, compile = false, reportPath });
            Assert.Equal("OUTPUT_EXISTS", reportExists["code"]!.GetValue<string>());
            JsonObject reportInside = RunJson("autoshop_verify_project", new { projectPath = src, compile = false, reportPath = Path.Combine(src, "r.json") });
            Assert.Equal("OUTPUT_INSIDE_SOURCE", reportInside["code"]!.GetValue<string>());

            AssertSameSnapshot(srcBefore, FullSnapshot(src), "verify all cases");
        }
        finally
        {
            try { if (Directory.Exists(tmpRoot)) Directory.Delete(tmpRoot, true); } catch { }
        }
    }

    [LiveP0AFact]
    public void LiveP0A_ReviewIsReadOnly_ReturnsLocatableFindingsAndDisclaimer()
    {
        string fixture = RequireFixtureProject();
        string tmpRoot = Path.Combine(Path.GetTempPath(), "p0a review 中文 " + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(tmpRoot);
            string src = CopyDir(fixture, Path.Combine(tmpRoot, "review proj"));
            var before = FullSnapshot(src);

            string reportPath = Path.Combine(tmpRoot, "review report.json");
            JsonObject review = RunJson("autoshop_review_project", new { projectPath = src, reportPath }, 0);
            Assert.True(review["ok"]!.GetValue<bool>(), review.ToJsonString());
            Assert.Equal("OK", review["code"]!.GetValue<string>());
            Assert.Equal(reportPath, review["reportPath"]!.GetValue<string>());
            Assert.True(File.Exists(reportPath));
            Assert.False(review["summary"]!["autoFixApplied"]!.GetValue<bool>());
            Assert.False(review["summary"]!["projectModified"]!.GetValue<bool>());
            Assert.True(review["evidence"]!["sourceUnchanged"]!.GetValue<bool>());
            string disclaimer = review["summary"]!["staticReviewDisclaimer"]!.GetValue<string>();
            Assert.Contains("cannot replace", disclaimer, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("on-site", disclaimer, StringComparison.OrdinalIgnoreCase);
            Assert.True(review["summary"]!["rulesEvaluated"]!.AsArray().Count >= 13);

            foreach (JsonNode? n in review["findings"]!.AsArray())
            {
                JsonObject f = n!.AsObject();
                Assert.False(string.IsNullOrWhiteSpace(f["ruleId"]?.GetValue<string>()));
                Assert.Contains(f["severity"]!.GetValue<string>(), new[] { "error", "warning", "info" });
                Assert.False(string.IsNullOrWhiteSpace(f["location"]?.GetValue<string>()));
                Assert.False(string.IsNullOrWhiteSpace(f["message"]?.GetValue<string>()));
                Assert.True(f.ContainsKey("snippet"));
            }

            // Rule filter.
            JsonObject filtered = RunJson("autoshop_review_project", new { projectPath = src, rules = new[] { "FOLDER_MISMATCH" } }, 0);
            Assert.All(filtered["findings"]!.AsArray(), n => Assert.Equal("FOLDER_MISMATCH", n!["ruleId"]!.GetValue<string>()));
            Assert.Equal(new[] { "FOLDER_MISMATCH" }, filtered["summary"]!["rulesEvaluated"]!.AsArray().Select(n => n!.GetValue<string>()).ToArray());

            // Unknown rule id -> warning, not a crash.
            JsonObject unknownRule = RunJson("autoshop_review_project", new { projectPath = src, rules = new[] { "NO_SUCH_RULE" } }, 0);
            Assert.True(unknownRule["ok"]!.GetValue<bool>());
            Assert.Contains(unknownRule["warnings"]!.AsArray(), w => w!.GetValue<string>().Contains("NO_SUCH_RULE"));

            // Output protections.
            JsonObject exists = RunJson("autoshop_review_project", new { projectPath = src, reportPath });
            Assert.Equal("OUTPUT_EXISTS", exists["code"]!.GetValue<string>());
            JsonObject inside = RunJson("autoshop_review_project", new { projectPath = src, reportPath = Path.Combine(src, "review.json") });
            Assert.Equal("OUTPUT_INSIDE_SOURCE", inside["code"]!.GetValue<string>());

            AssertSameSnapshot(before, FullSnapshot(src), "review read-only");
        }
        finally
        {
            try { if (Directory.Exists(tmpRoot)) Directory.Delete(tmpRoot, true); } catch { }
        }
    }
}
