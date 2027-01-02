using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Collections.Generic;
using System.Linq;
using InovanceAutoshop.Worker;
using InovanceAutoshop.Worker.LadderStructure;
using Xunit;

namespace InovanceAutoshop.Tests;

public class LadderStructureTests
{
    private static LdRawStb SampleStb(int conn = 0, int elem = 1) => new(
        Caption: "EXECUTE_0",
        Found: true,
        Conn: conn,
        Elem: elem,
        VtRva: "0x1234",
        Type: 17,
        X: 20,
        Y: 8,
        Width: 40,
        Height: 12,
        WidthFloatBits: 0x42200000,
        HeightFloatBits: 0x41400000,
        WidthFloat: 40f,
        HeightFloat: 12f,
        CodeLen: 37,
        CodeSha256: "stb-code-sha",
        CodeHead: "LD K1; OUT Y0",
        Signature: "sig|full",
        DataSignature: "sig|data");

    private static LdRawElement El(int conn, int elem, int type, int y = 0, int height = 2, string text = "X0") =>
        new(conn, elem, "0xABCD", type, X: 10, Y: y, Width: 6, Height: height, Text: text, Caption: "");

    // ------------------------------------------------------------- classification

    [Theory]
    [InlineData(1, 0, "MAIN.LD", "LD", "MAIN", true, null)]
    [InlineData(1, 2, "INT_10MS.LD", "LD", "INT", true, null)]
    [InlineData(1, 1, "SBR_CALC.LD", "LD", "SBR", true, null)]
    [InlineData(45, 7, "FB_Axis.FB", "LD", "FB", true, null)]
    [InlineData(46, 8, "FC_Scale.FC", "LD", "FC", true, null)]
    [InlineData(80, 1, "SubA.ST", "ST", "SBR", false, LadderStructureErrorCodes.NotLadder)]
    [InlineData(80, 2, "INT_TICK.ST", "ST", "INT", false, LadderStructureErrorCodes.NotLadder)]
    [InlineData(81, 7, "FB_Step.FB", "ST", "FB", false, LadderStructureErrorCodes.NotLadder)]
    [InlineData(82, 8, "FC_Lin.FC", "ST", "FC", false, LadderStructureErrorCodes.NotLadder)]
    [InlineData(1, 0, "MAIN.ST", "LD", "MAIN", false, LadderStructureErrorCodes.NotLadder)]
    [InlineData(1, 1, "sbr_lower.ld", "LD", "SBR", true, null)]
    [InlineData(1, 0, "SBR_WrongExt.FB", "LD", "MAIN", false, LadderStructureErrorCodes.NotLadder)]
    [InlineData(45, 0, "FB_Axis.st", "LD", "FB", false, LadderStructureErrorCodes.NotLadder)]
    [InlineData(46, 0, "FC_Scale.fb", "LD", "FC", false, LadderStructureErrorCodes.NotLadder)]
    [InlineData(80, 0, "MAIN.ST", "ST", "SBR", false, LadderStructureErrorCodes.NotLadder)]
    [InlineData(99, 0, "X.LD", "UNKNOWN", "UNKNOWN", false, LadderStructureErrorCodes.NotLadder)]
    public void Classify_MapsFileTypeProgTypeExtension(
        int fileType, int progType, string fileName, string language, string kind, bool isLadder, string? errorCode)
    {
        var c = LdPouClassifier.Classify(fileType, progType, fileName);
        Assert.Equal(language, c.Language);
        Assert.Equal(kind, c.Kind);
        Assert.Equal(isLadder, c.IsLadder);
        Assert.Equal(errorCode, c.ErrorCode);
    }

    [Fact]
    public void ApplyNativeEditType_StWrapperDowngradesLdFbFc_ToNotLadder()
    {
        var ldFb = LdPouClassifier.Classify(45, 7, "FB_Axis.FB");
        var ldFc = LdPouClassifier.Classify(46, 8, "FC_Scale.FC");

        var stFb = LdPouClassifier.ApplyNativeEditType(ldFb, 1);
        Assert.Equal("ST", stFb.Language);
        Assert.Equal("FB", stFb.Kind);
        Assert.False(stFb.IsLadder);
        Assert.Equal(LadderStructureErrorCodes.NotLadder, stFb.ErrorCode);

        var stFc = LdPouClassifier.ApplyNativeEditType(ldFc, 1);
        Assert.Equal("ST", stFc.Language);
        Assert.Equal("FC", stFc.Kind);
        Assert.False(stFc.IsLadder);
        Assert.Equal(LadderStructureErrorCodes.NotLadder, stFc.ErrorCode);

        // editType 0 means LD: the HCP-derived classification must stay unchanged.
        Assert.Equal(ldFb, LdPouClassifier.ApplyNativeEditType(ldFb, 0));
        Assert.Equal(ldFc, LdPouClassifier.ApplyNativeEditType(ldFc, 0));

        // Non-FB/FC records are never touched by the FB/FC wrapper editType rule.
        var sbrLd = LdPouClassifier.Classify(1, 1, "SBR_X.LD");
        Assert.Equal(sbrLd, LdPouClassifier.ApplyNativeEditType(sbrLd, 1));
    }

    // ------------------------------------------------------------- STB field preservation

    [Fact]
    public void MapStbs_PreservesSignatureAndDataSignature_Always()
    {
        var raw = new List<LdRawStb> { SampleStb() };

        var rawOn = LdStructureMapper.MapStbs(raw, includeRaw: true);
        var rawOff = LdStructureMapper.MapStbs(raw, includeRaw: false);

        foreach (var dto in new[] { rawOn[0], rawOff[0] })
        {
            Assert.Equal("sig|full", dto.Signature);
            Assert.Equal("sig|data", dto.DataSignature);
            Assert.Equal(37, dto.CodeLen);
            Assert.Equal("stb-code-sha", dto.CodeSha256);
            Assert.Equal(20, dto.X);
            Assert.Equal(8, dto.Y);
            Assert.Equal(40, dto.Width);
            Assert.Equal(12, dto.Height);
            Assert.Equal(0x42200000, dto.WidthFloatBits);
            Assert.Equal(0x41400000, dto.HeightFloatBits);
            Assert.Equal(40f, dto.WidthFloat);
            Assert.Equal(12f, dto.HeightFloat);
            Assert.Equal(17, dto.Type);
            Assert.Equal("0x1234", dto.VtRva);
        }

        Assert.Equal("LD K1; OUT Y0", rawOn[0].CodeHead);
        Assert.Null(rawOff[0].CodeHead); // includeRawElements=false hides code head only
    }

    // ------------------------------------------------------------- element kind

    [Theory]
    [InlineData(17, "stb")]
    [InlineData(5, "instance")]
    [InlineData(10, "compare")]
    [InlineData(99, "unknown")]
    public void MapElements_KindAndWarning(int type, string kind)
    {
        var elements = new List<LdRawElement> { El(0, 0, type) };
        var mapped = LdStructureMapper.MapElements(elements, includeRaw: true);
        Assert.Single(mapped);
        Assert.Equal(kind, mapped[0].Kind);
        if (kind == "unknown")
            Assert.Contains("element_type_unclassified", mapped[0].Warning);
        else
            Assert.Null(mapped[0].Warning);
    }

    [Fact]
    public void MapElements_UnknownWarning_IsGeneric_WhenRawHidden()
    {
        var elements = new List<LdRawElement> { El(0, 0, 99) };
        var mapped = LdStructureMapper.MapElements(elements, includeRaw: false);
        Assert.Equal("unknown", mapped[0].Kind);
        Assert.Equal("element_type_unclassified", mapped[0].Warning);
    }

    // ------------------------------------------------------------- connectors

    [Fact]
    public void MapConnectors_GroupMembership_OnlyClusterModel()
    {
        var elements = new List<LdRawElement>
        {
            El(0, 0, 5), El(0, 1, 5), El(2, 0, 10)
        };
        var connectors = LdStructureMapper.MapConnectors(elements, nativeConnectorCount: 3);
        Assert.Equal(2, connectors.Count);

        var c0 = connectors.Single(c => c.ConnectorId == 0);
        Assert.Equal(new[] { "c0e0", "c0e1" }, c0.MemberElementIds);
        Assert.Equal(2, c0.ObservedMemberCount);
        Assert.Equal("cluster_membership_only", c0.EndpointModel);
        Assert.Contains("left/right_connection_pins_not_parsed", c0.UnsupportedNotes);

        var c2 = connectors.Single(c => c.ConnectorId == 2);
        Assert.Equal(new[] { "c2e0" }, c2.MemberElementIds);
    }

    [Fact]
    public void MapConnectors_ReportsEmptyConnector_WhenNativeCountExceedsGroups()
    {
        var elements = new List<LdRawElement>
        {
            El(0, 0, 5), El(2, 0, 10)
        };
        var connectors = LdStructureMapper.MapConnectors(elements, nativeConnectorCount: 3);
        Assert.Equal(2, connectors.Count);
        Assert.All(connectors, c => Assert.Contains("empty_connector_has_no_member_group", c.UnsupportedNotes));
    }

    // ------------------------------------------------------------- clusters (no native ordinal)

    [Fact]
    public void Cluster_SingleConnector_ReportsUncertain_LowConfidence_WithoutOrdinal()
    {
        var elements = new List<LdRawElement> { El(0, 0, 5), El(0, 1, 5, y: 1) };
        var clusters = LdStructureMapper.Cluster(elements);

        var cluster = Assert.Single(clusters);
        Assert.StartsWith("inferred-", cluster.ClusterId);
        Assert.Null(cluster.Ordinal);
        Assert.Equal("unavailable", cluster.OrdinalSource);
        Assert.Equal("connector-membership+y-overlap", cluster.InferenceBasis);
        Assert.Equal("low", cluster.Confidence);
        Assert.True(cluster.Uncertain);
        Assert.Equal(new[] { "0" }, cluster.MemberConnectors);
        Assert.Equal(new[] { "c0e0", "c0e1" }, cluster.MemberElementIds);
        Assert.Contains("native_network_ordinal_unavailable", cluster.AmbiguityReasons);
    }

    [Fact]
    public void Cluster_OverlappingY_MergesConnectors_StillLowConfidence()
    {
        var elements = new List<LdRawElement>
        {
            El(0, 0, 5, y: 0, height: 2),
            El(1, 0, 5, y: 1, height: 2)
        };
        var clusters = LdStructureMapper.Cluster(elements);

        var cluster = Assert.Single(clusters);
        Assert.Equal(new[] { "0", "1" }, cluster.MemberConnectors);
        Assert.Equal("low", cluster.Confidence);
        Assert.Contains("connector_groups_overlap_y", cluster.AmbiguityReasons);
        Assert.True(cluster.Uncertain);
    }

    [Fact]
    public void Cluster_NonOverlappingY_KeepsSeparateClusters_NonSequentialIds()
    {
        var elements = new List<LdRawElement>
        {
            El(0, 0, 5, y: 0, height: 2),
            El(1, 0, 5, y: 10, height: 2)
        };
        var clusters = LdStructureMapper.Cluster(elements);
        Assert.Equal(2, clusters.Count);
        Assert.All(clusters, c => Assert.StartsWith("inferred-", c.ClusterId));
        Assert.NotEqual(clusters[0].ClusterId, clusters[1].ClusterId);
    }

    [Fact]
    public void Cluster_StableAcrossRepeatedCalls()
    {
        var elements = new List<LdRawElement>
        {
            El(2, 0, 5, y: 10), El(0, 0, 5, y: 0), El(0, 1, 10, y: 1)
        };
        var first = LdStructureMapper.Cluster(elements).Select(c => c.ClusterId + string.Join(",", c.MemberElementIds)).ToList();
        var second = LdStructureMapper.Cluster(elements).Select(c => c.ClusterId + string.Join(",", c.MemberElementIds)).ToList();
        Assert.Equal(first, second);
    }

    // ------------------------------------------------------------- POU status / empty / failed

    [Fact]
    public void MapPou_EmptySnapshot_StatusEmpty_WithEmptyCode()
    {
        var raw = new LdRawSnapshot(
            ConnectorCount: 0, IlLength: "0", IlSha256: "",
            VtCounts: new Dictionary<string, int>(), TwoDBlocks: 0, CompareContacts: 0,
            Elements: new List<LdRawElement>(), Stbs: new List<LdRawStb>(), Overlaps: new List<LdRawOverlap>());

        var identity = new LdPouIdentity("MAIN", "MAIN.LD", "LD", "MAIN", 1, 0, 0, null);
        var pou = LdStructureMapper.MapPou(identity, "file-sha", new LdIlInfo("ok", 3, "il-sha"), raw, false,
            new List<string>(), new List<string>(), null, null);

        Assert.Equal("empty", pou.Status);
        Assert.Equal(LadderStructureErrorCodes.EmptyPou, pou.ErrorCode);
        Assert.Equal(0, pou.ConnectorCount);
        Assert.Empty(pou.Elements);
        Assert.Empty(pou.Connectors);
        Assert.Empty(pou.Stbs);
        Assert.Empty(pou.NetworkClusters);
        Assert.Equal("file-sha", pou.FileSha256);
        Assert.Equal("il-sha", pou.Il.Sha256);
    }

    [Fact]
    public void MapPou_NullSnapshot_NotFoundStatus_KeepsErrorCode_EmptyResult()
    {
        var identity = new LdPouIdentity("MISSING", "MISSING.LD", "UNKNOWN", "UNKNOWN", 0, 0, 0, null);
        var pou = LdStructureMapper.MapPou(identity, null, new LdIlInfo("unavailable", null, null), null, false,
            new List<string> { "not found" }, new List<string>(), LadderStructureErrorCodes.PouNotFound, "missing");

        Assert.Equal("not_found", pou.Status);
        Assert.Equal(LadderStructureErrorCodes.PouNotFound, pou.ErrorCode);
        Assert.Equal(0, pou.ConnectorCount);
        Assert.Empty(pou.Elements);
        Assert.Empty(pou.Stbs);
        Assert.Equal("unavailable", pou.Il.Status);
    }

    [Fact]
    public void MapPou_NullSnapshot_NotLadderStatus()
    {
        var identity = new LdPouIdentity("SubA", "SubA.ST", "ST", "SBR", 80, 1, 1, null);
        var pou = LdStructureMapper.MapPou(identity, null, new LdIlInfo("unavailable", null, null), null, false,
            new List<string>(), new List<string>(), LadderStructureErrorCodes.NotLadder, "not ladder");

        Assert.Equal("not_ladder", pou.Status);
        Assert.Equal(LadderStructureErrorCodes.NotLadder, pou.ErrorCode);
    }

    [Fact]
    public void MapPou_NullSnapshot_OtherError_IsFailed()
    {
        var identity = new LdPouIdentity("X", "X.LD", "LD", "SBR", 1, 1, 1, null);
        var pou = LdStructureMapper.MapPou(identity, null, new LdIlInfo("unavailable", null, null), null, false,
            new List<string>(), new List<string>(), LadderStructureErrorCodes.OpenFailed, "open failed");

        Assert.Equal("failed", pou.Status);
        Assert.Equal(LadderStructureErrorCodes.OpenFailed, pou.ErrorCode);
    }

    [Fact]
    public void MapPou_UnknownElement_RecordedAsFinding_NotGuessedContactCoil()
    {
        var raw = new LdRawSnapshot(
            ConnectorCount: 1, IlLength: "0", IlSha256: "",
            VtCounts: new Dictionary<string, int> { ["0xABCD"] = 1 }, TwoDBlocks: 0, CompareContacts: 0,
            Elements: new List<LdRawElement> { El(0, 0, 99) },
            Stbs: new List<LdRawStb>(), Overlaps: new List<LdRawOverlap>());

        var identity = new LdPouIdentity("SBR_X", "SBR_X.LD", "LD", "SBR", 1, 1, 1, null);
        var pou = LdStructureMapper.MapPou(identity, "sha", new LdIlInfo("ok", 0, ""), raw, false,
            new List<string>(), new List<string>(), null, null);

        Assert.Equal("ok", pou.Status);
        Assert.Equal("unknown", pou.Elements.Single().Kind);
        Assert.Equal(1, pou.VtCounts["0xABCD"]);
        Assert.Equal(1, pou.ConnectorCount);
    }

    // ------------------------------------------------------------- camelCase JSON contract

    [Fact]
    public void SerializePou_UsesCamelCaseKeys_WithoutPascalKeys()
    {
        var raw = new LdRawSnapshot(
            ConnectorCount: 3, IlLength: "3", IlSha256: "il",
            VtCounts: new Dictionary<string, int> { ["0xABCD"] = 1 }, TwoDBlocks: 0, CompareContacts: 0,
            Elements: new List<LdRawElement> { El(0, 0, 5) },
            Stbs: new List<LdRawStb> { SampleStb() },
            Overlaps: new List<LdRawOverlap>());

        var identity = new LdPouIdentity("MAIN", "MAIN.LD", "LD", "MAIN", 1, 0, 0, null);
        var pou = LdStructureMapper.MapPou(identity, "file-sha", new LdIlInfo("ok", 3, "il-sha"), raw, true,
            new List<string>(), new List<string>(), null, null);

        string json = JsonSerializer.Serialize(pou, LdStructureJson.Options);

        Assert.Contains("\"identity\":{\"name\":\"MAIN\"", json);
        Assert.Contains("\"connectorCount\":3", json);
        Assert.Contains("\"dataSignature\":\"sig|data\"", json);
        Assert.Contains("\"ordinalSource\":\"unavailable\"", json);
        Assert.Contains("\"networkClusters\":[", json);

        Assert.DoesNotContain("\"Identity\"", json);
        Assert.DoesNotContain("\"ConnectorCount\"", json);
        Assert.DoesNotContain("\"DataSignature\"", json);
        Assert.DoesNotContain("\"NetworkClusters\"", json);
        Assert.DoesNotContain("\"Stbs\"", json);
    }

    [Fact]
    public void Summary_ClassifiesStatuses_AndCountsErrorsOnly()
    {
        LdPouResult NullSnapshotPou(string status, string? errorCode) => LdStructureMapper.MapPou(
            new LdPouIdentity(status, status + ".LD", "LD", "SBR", 1, 1, 1, null),
            null, new LdIlInfo("unavailable", null, null), null, false,
            new List<string>(), new List<string>(), errorCode, status);

        var okSnapshot = new LdRawSnapshot(
            ConnectorCount: 2, IlLength: "0", IlSha256: "",
            VtCounts: new Dictionary<string, int>(), TwoDBlocks: 0, CompareContacts: 0,
            Elements: new List<LdRawElement> { El(0, 0, 5) },
            Stbs: new List<LdRawStb>(), Overlaps: new List<LdRawOverlap>());
        var okPou = LdStructureMapper.MapPou(
            new LdPouIdentity("OK", "OK.LD", "LD", "SBR", 1, 1, 1, null),
            null, new LdIlInfo("ok", 0, ""), okSnapshot, false,
            new List<string>(), new List<string>(), null, null);

        var emptySnapshot = new LdRawSnapshot(
            ConnectorCount: 0, IlLength: "0", IlSha256: "",
            VtCounts: new Dictionary<string, int>(), TwoDBlocks: 0, CompareContacts: 0,
            Elements: new List<LdRawElement>(), Stbs: new List<LdRawStb>(), Overlaps: new List<LdRawOverlap>());
        var emptyPou = LdStructureMapper.MapPou(
            new LdPouIdentity("EMPTY", "EMPTY.LD", "LD", "SBR", 1, 1, 1, null),
            null, new LdIlInfo("unavailable", null, null), emptySnapshot, false,
            new List<string>(), new List<string>(), null, null);

        var pous = new List<LdPouResult>
        {
            okPou,
            emptyPou,
            NullSnapshotPou("not_ladder", LadderStructureErrorCodes.NotLadder),
            NullSnapshotPou("not_found", LadderStructureErrorCodes.PouNotFound),
            NullSnapshotPou("failed", LadderStructureErrorCodes.OpenFailed)
        };

        var summary = LdStructureSummary.Compute(pous);
        Assert.Equal(5, summary.PouCount);
        Assert.Equal(1, summary.OkCount);
        Assert.Equal(1, summary.EmptyCount);
        Assert.Equal(1, summary.NotLadderCount);
        Assert.Equal(1, summary.NotFoundCount);
        Assert.Equal(1, summary.ErrorCount); // failed only; empty/not_ladder/not_found are not errors
        Assert.Equal(2, summary.ConnectorCount);
    }

    // ------------------------------------------------------------- POU name matching

    [Theory]
    [InlineData("SBR_CALC", "SBR_CALC.LD", "sbr_calc", true)]
    [InlineData("SBR_CALC", "SBR_CALC.LD", "SBR_CALC", true)]
    [InlineData("SBR_CALC", "SBR_CALC.LD", "SBR_CALC.LD", true)]
    [InlineData("FB_Axis", "FB_Axis.FB", "fb_axis", true)]
    [InlineData("FB_Axis", "FB_Axis.FB", "FB_Other", false)]
    [InlineData("", "MAIN.LD", "MAIN", true)]
    [InlineData("MAIN", "", "MAIN", true)]
    public void Matcher_MatchesCaptionFileNameStem(string caption, string fileName, string requested, bool expected)
    {
        Assert.Equal(expected, LdPouMatcher.Matches(caption, fileName, requested));
    }

    // ------------------------------------------------------------- isolated runner constants

    [Fact]
    public void Runner_Constants_AndTimeoutResolution_MatchContract()
    {
        Assert.Equal("__read_ladder_structure_raw", IsolatedLdStructureRunner.RawActionName);
        Assert.Equal("read_ladder_structure", IsolatedLdStructureRunner.ToolActionName);
        Assert.Equal("AUTOSHOP_LD_STRUCTURE_TIMEOUT_MS", IsolatedLdStructureRunner.TimeoutEnvVar);
        Assert.Equal(180_000, IsolatedLdStructureRunner.DefaultTimeoutMs);
        Assert.Equal(180_000, IsolatedLdStructureRunner.ResolveTimeoutMs());
        Assert.Equal(12_345, IsolatedLdStructureRunner.ResolveTimeoutMs(12_345));
        Assert.Equal(180_000, IsolatedLdStructureRunner.ResolveTimeoutMs(0));
        Assert.Equal(180_000, IsolatedLdStructureRunner.ResolveTimeoutMs(-1));
        Assert.NotEqual(IsolatedConversionRunner.RawActionName, IsolatedLdStructureRunner.RawActionName);
    }

    // ------------------------------------------------------------- temp workspace cleanup (pure managed)

    [Fact]
    public void TempRoot_Cleanup_DeletesExisting_ToleratesMissingPath()
    {
        string root = Path.Combine(Path.GetTempPath(), "ld_struct_cleanup_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, "sub"));
        File.WriteAllText(Path.Combine(root, "sub", "marker.tmp"), "x");

        Assert.True(LdWorkspaceTemp.TryDeleteTempRoot(root, out var warning1));
        Assert.Null(warning1);
        Assert.False(Directory.Exists(root));

        // Deleting a non-existent path must not throw and must report no warning.
        Assert.True(LdWorkspaceTemp.TryDeleteTempRoot(root, out var warning2));
        Assert.Null(warning2);

        // Null / whitespace root is a no-op.
        Assert.True(LdWorkspaceTemp.TryDeleteTempRoot(null, out var warning3));
        Assert.Null(warning3);
    }

    // ------------------------------------------------------------- live E2E (gated, skipped by default)

    [SkippableFact]
    public void Live_ReadLadderStructure_GatedByEnvVars()
    {
        string? project = Environment.GetEnvironmentVariable("AUTOSHOP_LD_STRUCTURE_E2E_PROJECT");
        string? pou = Environment.GetEnvironmentVariable("AUTOSHOP_LD_STRUCTURE_E2E_POU");
        Skip.If(string.IsNullOrWhiteSpace(project) || string.IsNullOrWhiteSpace(pou),
            "Live LD structure E2E not configured: set AUTOSHOP_LD_STRUCTURE_E2E_PROJECT and AUTOSHOP_LD_STRUCTURE_E2E_POU.");

        string exe = McpTestHost.ResolveMcpExePath();
        Skip.IfNot(File.Exists(exe), "Release MCP exe not built; build the solution first.");

        string? tmpArg = null;
        try
        {
            tmpArg = Path.Combine(Path.GetTempPath(), "mcp_ld_struct_" + Guid.NewGuid().ToString("N") + ".json");
            File.WriteAllText(tmpArg, JsonSerializer.Serialize(new
            {
                projectPath = project,
                pouNames = new[] { pou },
                includeRawElements = true
            }), new UTF8Encoding(false));

            var psi = new ProcessStartInfo
            {
                FileName = exe,
                WorkingDirectory = McpTestHost.RepoRoot,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };
            psi.ArgumentList.Add("cli");
            psi.ArgumentList.Add("autoshop_read_ladder_structure");
            psi.ArgumentList.Add("@" + tmpArg);

            using var p = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start MCP exe.");
            string stdout = p.StandardOutput.ReadToEnd();
            string stderr = p.StandardError.ReadToEnd();
            p.WaitForExit(120_000);
            Assert.Equal(0, p.ExitCode);

            using var doc = JsonDocument.Parse(stdout);
            var root = doc.RootElement;
            Assert.True(root.GetProperty("ok").GetBoolean(), stderr);
            Assert.True(root.GetProperty("read_only").GetBoolean());
            Assert.Equal("ok", root.GetProperty("status").GetString());
            Assert.Equal(0, root.GetProperty("summary").GetProperty("errorCount").GetInt32());

            var pous = root.GetProperty("pous");
            Assert.True(pous.GetArrayLength() >= 1);
            var target = pous.EnumerateArray().FirstOrDefault(p =>
                p.GetProperty("identity").GetProperty("name").GetString() == pou ||
                p.GetProperty("identity").GetProperty("fileName").GetString() == pou);
            Assert.NotEqual(default, target);

            // Every network cluster is an uncertain inference; no native ordinal is exposed.
            foreach (var cluster in target.GetProperty("networkClusters").EnumerateArray())
            {
                Assert.Equal("unavailable", cluster.GetProperty("ordinalSource").GetString());
                Assert.True(cluster.GetProperty("uncertain").GetBoolean());
                Assert.Equal("low", cluster.GetProperty("confidence").GetString());
                Assert.Equal(JsonValueKind.Null, cluster.GetProperty("ordinal").ValueKind);
            }
        }
        finally
        {
            if (!string.IsNullOrEmpty(tmpArg) && File.Exists(tmpArg)) File.Delete(tmpArg);
        }
    }

    [Fact]
    public void ParentMerge_StatusSummaryAndIsolationNote_FollowContract()
    {
        // top-level status/ok matrix: isolation fatal or child not ok => failed; any failed POU => partial.
        Assert.Equal("failed", LdStructureParentMerge.ResolveTopStatus(isolationFatal: true, childOk: true, errorCount: 0));
        Assert.False(LdStructureParentMerge.ResolveTopOk(isolationFatal: true, childOk: true, errorCount: 0));
        Assert.Equal("failed", LdStructureParentMerge.ResolveTopStatus(isolationFatal: false, childOk: false, errorCount: 0));
        Assert.False(LdStructureParentMerge.ResolveTopOk(isolationFatal: false, childOk: false, errorCount: 0));
        Assert.Equal("partial", LdStructureParentMerge.ResolveTopStatus(isolationFatal: false, childOk: true, errorCount: 1));
        Assert.False(LdStructureParentMerge.ResolveTopOk(isolationFatal: false, childOk: true, errorCount: 1));
        Assert.Equal("ok", LdStructureParentMerge.ResolveTopStatus(isolationFatal: false, childOk: true, errorCount: 0));
        Assert.True(LdStructureParentMerge.ResolveTopOk(isolationFatal: false, childOk: true, errorCount: 0));

        // summary node: camelCase keys only, all nine counts carried through unchanged.
        var summary = new LdStructureSummary(
            PouCount: 4, OkCount: 1, EmptyCount: 1, NotLadderCount: 0, NotFoundCount: 1,
            ErrorCount: 1, ElementCount: 12, ConnectorCount: 7, StbCount: 2);
        JsonObject node = LdStructureParentMerge.BuildSummaryNode(summary);
        Assert.Equal(4, node["pouCount"]!.GetValue<int>());
        Assert.Equal(1, node["okCount"]!.GetValue<int>());
        Assert.Equal(1, node["emptyCount"]!.GetValue<int>());
        Assert.Equal(0, node["notLadderCount"]!.GetValue<int>());
        Assert.Equal(1, node["notFoundCount"]!.GetValue<int>());
        Assert.Equal(1, node["errorCount"]!.GetValue<int>());
        Assert.Equal(12, node["elementCount"]!.GetValue<int>());
        Assert.Equal(7, node["connectorCount"]!.GetValue<int>());
        Assert.Equal(2, node["stbCount"]!.GetValue<int>());
        Assert.Equal(9, node.Count);
        string json = node.ToJsonString();
        Assert.DoesNotContain("\"PouCount\"", json);

        // isolation note follows the workspace mode branch.
        string cloneNote = LdStructureParentMerge.BuildIsolationNote("temp_clone");
        string snapshotNote = LdStructureParentMerge.BuildIsolationNote("hcpp_snapshot");
        Assert.NotEqual(cloneNote, snapshotNote);
        Assert.Contains("临时副本", cloneNote);
        Assert.Contains("只读快照", snapshotNote);
        Assert.Contains("源目录前后哈希对比", cloneNote);
        Assert.Contains("源目录前后哈希对比", snapshotNote);
    }

    [Fact]
    public void DetachChildNode_ClonesChildSummaryNodes_SoParentCanAttachThem()
    {
        var child = new JsonObject
        {
            ["environment"] = new JsonObject { ["os"] = "Windows" },
            ["findings"] = new JsonArray(new JsonObject { ["code"] = "F1" }),
            ["unverified"] = new JsonArray("logic_semantics_not_verified")
        };

        var environment = LdStructureParentMerge.DetachChildNode(child, "environment");
        var findings = LdStructureParentMerge.DetachChildNode(child, "findings");
        var unverified = LdStructureParentMerge.DetachChildNode(child, "unverified");

        // Regression: attaching a node still owned by childResult throws "The node already has a parent."
        var parent = new JsonObject
        {
            ["environment"] = environment,
            ["findings"] = findings,
            ["unverified"] = unverified
        };

        Assert.Equal("Windows", parent["environment"]!["os"]!.GetValue<string>());
        Assert.Single((JsonArray)parent["findings"]!);
        Assert.Single((JsonArray)parent["unverified"]!);

        // Clones stay isolated from the child result in both directions.
        ((JsonArray)parent["findings"]!).Add(new JsonObject { ["code"] = "parent-only" });
        Assert.Single((JsonArray)child["findings"]!);
        Assert.NotNull(child["findings"]!.Parent);
        Assert.Null(LdStructureParentMerge.DetachChildNode(child, "missing"));
    }
}
