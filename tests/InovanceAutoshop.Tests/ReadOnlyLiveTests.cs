using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using InovanceAutoshop.Worker.EtherCat;
using InovanceAutoshop.Worker.Modbus;
using Xunit;

namespace InovanceAutoshop.Tests;

/// <summary>
/// Gated live tests for the read-only diagnostic tools (LD-A ladder structure, Modbus TCP read/review,
/// EtherCAT diagnostics). Every test is skipped unless its environment variable points at a real
/// project copy; tests invoke the built Release MCP exe through <c>cli &lt;tool&gt; @args.json</c>.
/// All tests capture a SHA256/Length/LastWrite fingerprint of the source tree before and after the
/// calls and require zero changes, so they double as read-only / no-write-back regression checks.
/// Environment variables:
///   AUTOSHOP_LD_STRUCTURE_E2E_PROJECT  + AUTOSHOP_LD_STRUCTURE_E2E_POUS   (comma-separated LD SBR POUs)
///   AUTOSHOP_LD_STRUCTURE_E2E_PROJECT  + AUTOSHOP_LD_STRUCTURE_E2E_FBPOUS (comma-separated LD FB/FC POUs)
///   AUTOSHOP_MODBUS_E2E_PROJECT        (+ optional AUTOSHOP_MODBUS_E2E_HCPP)
///   AUTOSHOP_ETHERCAT_E2E_PROJECT
/// </summary>
public class ReadOnlyLiveTests
{
    private const string ProjectEnv = "AUTOSHOP_LD_STRUCTURE_E2E_PROJECT";

    // ------------------------------------------------------------ LD-A: multi POU batch

    [SkippableFact]
    public void Live_ReadLadderStructure_MultiPou_GatedByEnvVars()
    {
        string? project = Env(ProjectEnv);
        string? pousRaw = Env("AUTOSHOP_LD_STRUCTURE_E2E_POUS");
        Skip.If(string.IsNullOrWhiteSpace(project) || string.IsNullOrWhiteSpace(pousRaw),
            $"Live LD multi-POU E2E not configured: set {ProjectEnv} and AUTOSHOP_LD_STRUCTURE_E2E_POUS.");

        string[] requested = SplitList(pousRaw);
        Skip.If(requested.Length == 0, "AUTOSHOP_LD_STRUCTURE_E2E_POUS contains no POU names.");

        var before = CaptureTree(project!);
        List<string> changed = new();
        try
        {
            using JsonDocument doc = RunOk("autoshop_read_ladder_structure", new
            {
                projectPath = project,
                pouNames = requested,
                includeRawElements = false
            });

            JsonElement root = doc.RootElement;
            Assert.True(root.GetProperty("ok").GetBoolean());
            Assert.True(root.GetProperty("read_only").GetBoolean());
            Assert.Equal("ok", root.GetProperty("status").GetString());
            Assert.True(root.GetProperty("nativeWorkspaceIsolated").GetBoolean());
            string isolation = root.GetProperty("workspaceIsolation").GetString() ?? "";
            Assert.Contains(isolation, new[] { "temp_clone", "hcpp_snapshot" });
            Assert.Equal(JsonValueKind.Object, root.GetProperty("environment").ValueKind);
            Assert.Equal(JsonValueKind.Array, root.GetProperty("findings").ValueKind);
            Assert.NotEmpty(root.GetProperty("unverified").EnumerateArray());
            Assert.False(string.IsNullOrWhiteSpace(root.GetProperty("isolationNote").GetString()));

            JsonElement summary = root.GetProperty("summary");
            JsonElement.ArrayEnumerator pouEnum = root.GetProperty("pous").EnumerateArray();
            var pous = pouEnum.ToList();

            Assert.Equal(requested.Length, summary.GetProperty("pouCount").GetInt32());
            Assert.Equal(requested.Length, pous.Count);
            Assert.Equal(0, summary.GetProperty("errorCount").GetInt32());
            Assert.Equal(0, summary.GetProperty("notFoundCount").GetInt32());
            Assert.Equal(0, summary.GetProperty("notLadderCount").GetInt32());

            // Every requested POU must be resolved (by caption, file name or file stem) and appear once.
            foreach (string req in requested)
            {
                Assert.Contains(pous, p => MatchesRequested(p.GetProperty("identity"), req));
            }

            int okCount = 0, emptyCount = 0, elementCount = 0, connectorCountSum = 0, stbCount = 0;
            foreach (JsonElement p in pous)
            {
                string status = p.GetProperty("status").GetString() ?? "";
                // summary aggregates every POU (an empty POU may still report a native connector count).
                elementCount += p.GetProperty("elements").GetArrayLength();
                connectorCountSum += p.GetProperty("connectorCount").GetInt32();
                stbCount += p.GetProperty("stbs").GetArrayLength();
                if (status == "ok")
                {
                    okCount++;
                    JsonElement elements = p.GetProperty("elements");
                    JsonElement connectors = p.GetProperty("connectors");
                    Assert.True(elements.GetArrayLength() > 0, "ok POU must expose elements");
                    Assert.True(connectors.GetArrayLength() > 0, "ok POU must expose connector members");
                    Assert.True(p.GetProperty("connectorCount").GetInt32() > 0);
                    Assert.Equal("ok", p.GetProperty("il").GetProperty("status").GetString());
                    Assert.True(p.GetProperty("il").GetProperty("length").GetInt32() > 0);

                    // Network numbers are never native facts: every inferred cluster stays uncertain/low.
                    foreach (JsonElement cluster in p.GetProperty("networkClusters").EnumerateArray())
                    {
                        Assert.Equal("unavailable", cluster.GetProperty("ordinalSource").GetString());
                        Assert.True(cluster.GetProperty("uncertain").GetBoolean());
                        Assert.Equal("low", cluster.GetProperty("confidence").GetString());
                        Assert.Equal(JsonValueKind.Null, cluster.GetProperty("ordinal").ValueKind);
                    }
                }
                else if (status == "empty")
                {
                    emptyCount++;
                    Assert.Equal("E_LADDER_EMPTY_POU", p.GetProperty("errorCode").GetString());
                    Assert.Equal(0, p.GetProperty("elements").GetArrayLength());
                }
                else
                {
                    Assert.Fail($"Unexpected POU status '{status}' for {p.GetProperty("identity").GetProperty("name").GetString()}.");
                }
            }

            Assert.True(okCount >= 1, "at least one LD SBR POU must be readable");
            Assert.Equal(okCount, summary.GetProperty("okCount").GetInt32());
            Assert.Equal(emptyCount, summary.GetProperty("emptyCount").GetInt32());
            Assert.Equal(elementCount, summary.GetProperty("elementCount").GetInt32());
            Assert.Equal(connectorCountSum, summary.GetProperty("connectorCount").GetInt32());
            Assert.Equal(stbCount, summary.GetProperty("stbCount").GetInt32());
            Assert.True(elementCount > 0 && connectorCountSum > 0);

            // includeRawElements=false must not change POU statuses/counts (only raw detail fields).
            Assert.Equal(requested.Length, pous.Count);
        }
        finally
        {
            changed = DiffTrees(before, CaptureTree(project!));
        }
        Assert.True(changed.Count == 0,
            "read_ladder_structure changed the source tree: " + string.Join("; ", changed.Take(10)));
    }

    // ------------------------------------------------------------ LD-A: LD FB/FC embedded LD support

    [SkippableFact]
    public void Live_ReadLadderStructure_LdFbFc_ReadsEmbeddedLd_GatedByEnvVars()
    {
        string? project = Env(ProjectEnv);
        string? pousRaw = Env("AUTOSHOP_LD_STRUCTURE_E2E_FBPOUS");
        Skip.If(string.IsNullOrWhiteSpace(project) || string.IsNullOrWhiteSpace(pousRaw),
            $"Live LD FB/FC E2E not configured: set {ProjectEnv} and AUTOSHOP_LD_STRUCTURE_E2E_FBPOUS.");

        string[] requested = SplitList(pousRaw);
        Skip.If(requested.Length == 0, "AUTOSHOP_LD_STRUCTURE_E2E_FBPOUS contains no POU names.");

        var before = CaptureTree(project!);
        List<string> changed = new();
        try
        {
            using JsonDocument doc = RunOk("autoshop_read_ladder_structure", new
            {
                projectPath = project,
                pouNames = requested,
                includeRawElements = false
            });
            JsonElement root = doc.RootElement;

            // LD FB/FC (.FB/.FC, HCP FileType 45/46) are CH530UDTypeData envelopes: the tool must
            // resolve the embedded CLDData through LoadFB/LoadFC (editType == 0) rather than raw BaseDataOpen.
            Assert.True(root.GetProperty("ok").GetBoolean());
            Assert.True(root.GetProperty("read_only").GetBoolean());
            Assert.Equal("ok", root.GetProperty("status").GetString());

            JsonElement summary = root.GetProperty("summary");
            var pous = root.GetProperty("pous").EnumerateArray().ToList();
            Assert.Equal(requested.Length, summary.GetProperty("pouCount").GetInt32());
            Assert.Equal(requested.Length, pous.Count);
            Assert.Equal(0, summary.GetProperty("errorCount").GetInt32());
            Assert.Equal(0, summary.GetProperty("notFoundCount").GetInt32());
            Assert.Equal(0, summary.GetProperty("notLadderCount").GetInt32());

            foreach (string req in requested)
            {
                Assert.Contains(pous, p => MatchesRequested(p.GetProperty("identity"), req));
            }

            int okCount = 0, emptyCount = 0;
            foreach (JsonElement p in pous)
            {
                string status = p.GetProperty("status").GetString() ?? "";
                if (status == "ok")
                {
                    okCount++;
                    Assert.True(p.GetProperty("elements").GetArrayLength() > 0, "ok FB/FC must expose elements");
                    Assert.True(p.GetProperty("connectorCount").GetInt32() > 0);
                    Assert.Equal("ok", p.GetProperty("il").GetProperty("status").GetString());
                    Assert.True(p.GetProperty("il").GetProperty("length").GetInt32() > 0);
                }
                else if (status == "empty")
                {
                    emptyCount++;
                    Assert.Equal("E_LADDER_EMPTY_POU", p.GetProperty("errorCode").GetString());
                    Assert.Equal(0, p.GetProperty("elements").GetArrayLength());
                }
                else
                {
                    Assert.Fail($"Unexpected FB/FC POU status '{status}' for {p.GetProperty("identity").GetProperty("name").GetString()}.");
                }
            }

            Assert.True(okCount >= 1, "at least one LD FB/FC POU must be readable");
            Assert.Equal(okCount, summary.GetProperty("okCount").GetInt32());
            Assert.Equal(emptyCount, summary.GetProperty("emptyCount").GetInt32());
        }
        finally
        {
            changed = DiffTrees(before, CaptureTree(project!));
        }
        Assert.True(changed.Count == 0,
            "read_ladder_structure changed the source tree: " + string.Join("; ", changed.Take(10)));
    }

    // ------------------------------------------------------------ Modbus read / review

    [SkippableFact]
    public void Live_ModbusReadAndReview_GatedByEnvVars()
    {
        string? project = Env("AUTOSHOP_MODBUS_E2E_PROJECT");
        Skip.If(string.IsNullOrWhiteSpace(project),
            "Live Modbus E2E not configured: set AUTOSHOP_MODBUS_E2E_PROJECT (project directory or .hcpp).");

        string sourceDir = Directory.Exists(project!) ? Path.GetFullPath(project!) : Path.GetDirectoryName(Path.GetFullPath(project!))!;
        string tempOutDir = Path.Combine(Path.GetTempPath(), "mcp_modbus_review_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempOutDir);
        var before = CaptureTree(project!);
        List<string> changed = new();
        try
        {
            // ---- read (no filter) ----
            using JsonDocument readDoc = RunOk("autoshop_read_modbus_mappings", new { projectPath = project });
            JsonElement read = readDoc.RootElement;
            Assert.True(read.GetProperty("ok").GetBoolean());
            Assert.Equal("modbus_tcp_read", read.GetProperty("status").GetString());
            Assert.True(read.GetProperty("read_only").GetBoolean());
            Assert.False(string.IsNullOrWhiteSpace(read.GetProperty("Baseline").GetProperty("ConfigSha256").GetString()));

            var connections = read.GetProperty("connections").EnumerateArray().ToList();
            Assert.True(connections.Count >= 1, "project must contain at least one Modbus connection");
            int totalMappings = 0;
            foreach (JsonElement c in connections)
            {
                Assert.True(c.GetProperty("Ordinal").GetInt32() >= 1);
                var mappings = c.GetProperty("Mappings").EnumerateArray().ToList();
                Assert.Equal(c.GetProperty("OriginalMappingCount").GetInt32(), mappings.Count);
                Assert.False(string.IsNullOrWhiteSpace(c.GetProperty("ConnectionSha256").GetString()));
                foreach (JsonElement m in mappings)
                {
                    Assert.Equal(JsonValueKind.String, m.GetProperty("LocalStart").ValueKind);
                    Assert.False(string.IsNullOrWhiteSpace(m.GetProperty("RecordSha256").GetString()));
                }
                totalMappings += mappings.Count;
            }
            int findingsCount = read.GetProperty("findings").GetArrayLength();
            Assert.True(totalMappings >= 1);
            Assert.Equal(JsonValueKind.Array, read.GetProperty("warnings").ValueKind);

            // optional container-mode read must expose the same connection/mapping/finding counts
            string? hcpp = Env("AUTOSHOP_MODBUS_E2E_HCPP");
            if (!string.IsNullOrWhiteSpace(hcpp))
            {
                using JsonDocument readHcppDoc = RunOk("autoshop_read_modbus_mappings", new { projectPath = hcpp });
                JsonElement readHcpp = readHcppDoc.RootElement;
                Assert.True(readHcpp.GetProperty("ok").GetBoolean());
                Assert.Equal("modbus_tcp_read", readHcpp.GetProperty("status").GetString());
                var hcppConns = readHcpp.GetProperty("connections").EnumerateArray().ToList();
                Assert.Equal(connections.Count, hcppConns.Count);
                Assert.Equal(totalMappings, hcppConns.Sum(c => c.GetProperty("Mappings").GetArrayLength()));
                Assert.Equal(findingsCount, readHcpp.GetProperty("findings").GetArrayLength());
                Assert.Equal(read.GetProperty("Baseline").GetProperty("ConfigSha256").GetString(),
                    readHcpp.GetProperty("Baseline").GetProperty("ConfigSha256").GetString());
            }

            // ---- review without locals: all mapping rows must be written ----
            string outAll = Path.Combine(tempOutDir, "review_all.csv");
            Assert.False(IsInside(outAll, sourceDir));
            using JsonDocument reviewDoc = RunOk("autoshop_review_modbus_mappings", new
            {
                projectPath = project,
                outputPath = outAll,
                overwrite = true,
                minCycleMs = 100
            });
            JsonElement review = reviewDoc.RootElement;
            Assert.True(review.GetProperty("ok").GetBoolean());
            Assert.Equal("modbus_tcp_review", review.GetProperty("status").GetString());
            Assert.True(review.GetProperty("read_only").GetBoolean());
            Assert.Equal(connections.Count, review.GetProperty("connectionRows").GetInt32());
            Assert.Equal(totalMappings, review.GetProperty("dataRows").GetInt32());
            Assert.Equal(findingsCount, review.GetProperty("findings").GetArrayLength());
            int findingCountsSum = review.GetProperty("findingCounts").EnumerateObject().Sum(p => p.Value.GetInt32());
            Assert.Equal(findingsCount, findingCountsSum);
            string reviewSha = review.GetProperty("reviewSha256").GetString() ?? "";
            Assert.False(string.IsNullOrWhiteSpace(reviewSha));

            byte[] csvRaw = File.ReadAllBytes(outAll);
            Assert.Equal([0xEF, 0xBB, 0xBF], csvRaw[..3]);
            Assert.Equal(review.GetProperty("outputSha256").GetString()!.ToLowerInvariant(), Sha256Hex(csvRaw));
            var rows = ParseCsv(Encoding.UTF8.GetString(csvRaw[3..]));
            Assert.Equal(1 + connections.Count + totalMappings, rows.Count);
            Assert.All(rows, r => Assert.Equal(ModbusReportWriter.ReviewColumns.Count, r.Count));
            Assert.Equal(ModbusReportWriter.ReviewColumns, rows[0]);
            Assert.Equal(connections.Count, rows.Count(r => r[0] == "connection"));
            Assert.Equal(totalMappings, rows.Count(r => r[0] == "mapping")); // includes header? header cell is record_kind
            // verify per-row kinds sequence: exactly one connection row before each connection's mapping rows
            int connSeen = 0;
            for (int i = 1; i < rows.Count; i++)
            {
                if (rows[i][0] == "connection") connSeen++;
                else Assert.Equal("mapping", rows[i][0]);
            }
            Assert.Equal(connections.Count, connSeen);

            // ---- review with one locals filter: dataRows == matched count, findings/reviewSha unchanged ----
            string? local = connections
                .SelectMany(c => c.GetProperty("Mappings").EnumerateArray())
                .Select(m => m.GetProperty("LocalStart").GetString()?.Trim())
                .FirstOrDefault(s => !string.IsNullOrEmpty(s));
            if (!string.IsNullOrWhiteSpace(local))
            {
                int expectedMatches = connections
                    .SelectMany(c => c.GetProperty("Mappings").EnumerateArray())
                    .Count(m => string.Equals(m.GetProperty("LocalStart").GetString()?.Trim(), local, StringComparison.OrdinalIgnoreCase));

                using JsonDocument filteredReadDoc = RunOk("autoshop_read_modbus_mappings", new { projectPath = project, locals = new[] { local } });
                Assert.Equal(expectedMatches,
                    filteredReadDoc.RootElement.GetProperty("connections").EnumerateArray()
                        .Sum(c => c.GetProperty("Mappings").GetArrayLength()));
                Assert.Equal(findingsCount, filteredReadDoc.RootElement.GetProperty("findings").GetArrayLength());

                string outFiltered = Path.Combine(tempOutDir, "review_filtered.csv");
                using JsonDocument filteredReviewDoc = RunOk("autoshop_review_modbus_mappings", new
                {
                    projectPath = project,
                    outputPath = outFiltered,
                    overwrite = true,
                    minCycleMs = 100,
                    locals = new[] { local }
                });
                JsonElement filteredReview = filteredReviewDoc.RootElement;
                Assert.Equal(connections.Count, filteredReview.GetProperty("connectionRows").GetInt32());
                Assert.Equal(expectedMatches, filteredReview.GetProperty("dataRows").GetInt32());
                Assert.Equal(findingsCount, filteredReview.GetProperty("findings").GetArrayLength());
                Assert.Equal(reviewSha, filteredReview.GetProperty("reviewSha256").GetString());
                var filteredRows = ParseCsv(Encoding.UTF8.GetString(File.ReadAllBytes(outFiltered)[3..]));
                Assert.Equal(1 + connections.Count + expectedMatches, filteredRows.Count);
            }

            // ---- output inside the source project must be rejected without creating the file ----
            string insidePath = Path.Combine(sourceDir, "mcp_inside_review_should_not_exist.csv");
            Skip.If(File.Exists(insidePath), "stray file already exists in source project; refusing to test inside-source rejection on it.");
            var (insideExit, insideOut, insideErr) = McpTestHost.RunCliTool("autoshop_review_modbus_mappings", new
            {
                projectPath = project,
                outputPath = insidePath,
                overwrite = true
            });
            Assert.True(insideExit == 1, $"expected exit 1, got {insideExit}. stderr: {insideErr}");
            using (JsonDocument errDoc = JsonDocument.Parse(insideOut))
            {
                Assert.False(errDoc.RootElement.GetProperty("ok").GetBoolean());
                Assert.Equal(ModbusErrorCodes.OutputInsideSource, errDoc.RootElement.GetProperty("code").GetString());
            }
            Assert.False(File.Exists(insidePath), "inside-source output must not be written");
        }
        finally
        {
            try { Directory.Delete(tempOutDir, recursive: true); } catch { }
            changed = DiffTrees(before, CaptureTree(project!));
        }
        Assert.True(changed.Count == 0,
            "Modbus read/review changed the source tree: " + string.Join("; ", changed.Take(10)));
    }

    // ------------------------------------------------------------ EtherCAT diagnostics + ESI catalog

    [SkippableFact]
    public void Live_DiagnoseEtherCat_GatedByEnvVars()
    {
        string? project = Env("AUTOSHOP_ETHERCAT_E2E_PROJECT");
        Skip.If(string.IsNullOrWhiteSpace(project),
            "Live EtherCAT E2E not configured: set AUTOSHOP_ETHERCAT_E2E_PROJECT (project directory or .hcpp).");

        string tempEsiDir = Path.Combine(Path.GetTempPath(), "mcp_esi_" + Guid.NewGuid().ToString("N"));
        var before = CaptureTree(project!);
        List<string> changed = new();
        try
        {
            using JsonDocument doc = RunOk("autoshop_diagnose_ethercat", new { projectPath = project });
            JsonElement root = doc.RootElement;
            Assert.True(root.GetProperty("ok").GetBoolean());
            Assert.Equal("ethercat_diagnostic", root.GetProperty("status").GetString());
            Assert.True(root.GetProperty("read_only").GetBoolean());
            Assert.True(root.GetProperty("baseline").GetProperty("hcpSha256").GetString()!.Length > 0);
            Assert.Equal(JsonValueKind.Array, root.GetProperty("files").ValueKind);
            Assert.Equal(2, root.GetProperty("hcpRegistrations").GetArrayLength());
            Assert.Equal(JsonValueKind.Array, root.GetProperty("unverified").ValueKind);
            Assert.True(root.GetProperty("unverified").GetArrayLength() >= 5);
            Assert.Equal(JsonValueKind.String, root.GetProperty("pdo").GetProperty("parseStatus").ValueKind);
            Assert.Equal(JsonValueKind.Array, root.GetProperty("pdo").GetProperty("entries").ValueKind);
            Assert.Equal(JsonValueKind.Array, root.GetProperty("generatedTable").GetProperty("Hints").ValueKind);

            JsonElement master = root.GetProperty("master");
            Assert.Equal(JsonValueKind.Object, master.ValueKind);
            Assert.True(master.GetProperty("HeaderValid").GetBoolean());
            Assert.True(master.GetProperty("CrcValid").GetBoolean());
            Assert.True(master.GetProperty("SchemaVersion").GetInt32() > 0);
            Assert.True(master.GetProperty("CycleUs").GetInt32() > 0);
            Assert.True(master.GetProperty("ArchiveSizeBytes").GetInt32() > 0);
            int stationCountRaw = master.GetProperty("StationCountRaw").GetInt32();

            var stations = root.GetProperty("stations").EnumerateArray().ToList();
            Assert.True(stations.Count >= 1, "archive must contain at least one station");
            Assert.Equal(stationCountRaw, stations.Count);
            var stationIds = new HashSet<int>();
            foreach (JsonElement s in stations)
            {
                Assert.True(s.GetProperty("OrderValid").GetBoolean());
                Assert.True(s.GetProperty("CountMatch").GetBoolean());
                Assert.True(stationIds.Add(s.GetProperty("Station").GetInt32()));
            }

            var axes = root.GetProperty("axes").EnumerateArray().ToList();
            foreach (JsonElement a in axes)
            {
                string binding = a.GetProperty("BindingStatus").GetString() ?? "";
                Assert.Contains(binding, new[] { "unresolved", "unbound" });
                if (binding == "unresolved")
                    Assert.False(string.IsNullOrWhiteSpace(a.GetProperty("BindingNote").GetString()));
            }

            var findings = root.GetProperty("findings").EnumerateArray().ToList();
            foreach (JsonElement f in findings)
            {
                Assert.False(string.IsNullOrWhiteSpace(f.GetProperty("Code").GetString()));
                Assert.Contains(f.GetProperty("Severity").GetString(), new[] { "error", "warning", "info" });
            }
            int axisBindingFindings = findings.Count(f =>
                f.GetProperty("Code").GetString() == EtherCatErrorCodes.AxisBindingUnverified);
            Assert.Equal(axes.Count(a => a.GetProperty("BindingStatus").GetString() == "unresolved"), axisBindingFindings);

            // Without esiDirs: no catalog is scanned and every match stays not_checked.
            Assert.False(root.GetProperty("esiCatalog").GetProperty("catalogChecked").GetBoolean());
            Assert.Equal(0, root.GetProperty("esiCatalog").GetProperty("deviceCount").GetInt32());
            var esiMatches = root.GetProperty("esiMatches").EnumerateArray().ToList();
            Assert.Equal(stations.Count, esiMatches.Count);
            Assert.All(esiMatches, m => Assert.Equal("not_checked", m.GetProperty("EsiStatus").GetString()));

            Assert.Equal(JsonValueKind.Array, root.GetProperty("slaveNames").ValueKind);

            // With esiDirs pointing at a synthetic ESI generated from the first live station's identity:
            // the catalog is checked and that identity matches exactly.
            JsonElement first = stations[0];
            long vendor = first.GetProperty("VendorId").GetInt64();
            long product = first.GetProperty("ProductCode").GetInt64();
            long revision = first.GetProperty("Revision").GetInt64();
            Directory.CreateDirectory(tempEsiDir);
            string xml =
                "<?xml version=\"1.0\" encoding=\"UTF-16\"?>" +
                "<EtherCATInfo>" +
                $"<Vendor><Id>#x{vendor:X8}</Id></Vendor>" +
                "<Descriptions><Devices>" +
                $"<Device><Type ProductCode=\"#x{product:X8}\" RevisionNo=\"#x{revision:X8}\">LiveTest</Type><Name>LiveTestDevice</Name></Device>" +
                "</Devices></Descriptions>" +
                "</EtherCATInfo>";
            File.WriteAllText(Path.Combine(tempEsiDir, "live-identity.xml"), xml, Encoding.Unicode);

            using JsonDocument esiDoc = RunOk("autoshop_diagnose_ethercat", new
            {
                projectPath = project,
                esiDirs = new[] { tempEsiDir }
            });
            JsonElement esiRoot = esiDoc.RootElement;
            Assert.True(esiRoot.GetProperty("ok").GetBoolean());
            Assert.True(esiRoot.GetProperty("esiCatalog").GetProperty("catalogChecked").GetBoolean());
            Assert.Equal(1, esiRoot.GetProperty("esiCatalog").GetProperty("deviceCount").GetInt32());
            var esiMatches2 = esiRoot.GetProperty("esiMatches").EnumerateArray().ToList();
            Assert.Equal(stations.Count, esiMatches2.Count);
            JsonElement firstMatch = esiMatches2[0];
            Assert.Equal(first.GetProperty("Station").GetInt32(), firstMatch.GetProperty("Station").GetInt32());
            Assert.Equal("exact_esi_present", firstMatch.GetProperty("EsiStatus").GetString());
            Assert.Equal(1, firstMatch.GetProperty("Matches").GetArrayLength());
            foreach (JsonElement m in esiMatches2)
            {
                string status = m.GetProperty("EsiStatus").GetString() ?? "";
                Assert.True(status is "exact_esi_present" or "esi_missing",
                    $"unexpected ESI status '{status}' with a single synthetic device");
            }
        }
        finally
        {
            try { Directory.Delete(tempEsiDir, recursive: true); } catch { }
            changed = DiffTrees(before, CaptureTree(project!));
        }
        Assert.True(changed.Count == 0,
            "diagnose_ethercat changed the source tree: " + string.Join("; ", changed.Take(10)));
    }

    // ------------------------------------------------------------ helpers

    private static JsonDocument RunOk(string toolName, object args, int timeoutMs = 180_000)
    {
        var (exit, stdout, stderr) = McpTestHost.RunCliTool(toolName, args, timeoutMs);
        Assert.True(exit == 0, $"{toolName} exited {exit}\nstderr: {stderr}\nstdout: {Trim(stdout, 2000)}");
        return JsonDocument.Parse(stdout);
    }

    private static string Trim(string s, int max) => s.Length <= max ? s : s[..max] + "…";

    private static string? Env(string name)
    {
        string? v = Environment.GetEnvironmentVariable(name);
        return string.IsNullOrWhiteSpace(v) ? null : v.Trim();
    }

    private static string[] SplitList(string raw) =>
        raw.Split(new[] { ',', ';', '，' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(s => s.Trim())
            .Where(s => s.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .ToArray();

    private static bool MatchesRequested(JsonElement identity, string requested)
    {
        string name = identity.GetProperty("name").GetString() ?? "";
        string fileName = identity.GetProperty("fileName").GetString() ?? "";
        string stem = Path.GetFileNameWithoutExtension(fileName);
        return string.Equals(name, requested, StringComparison.OrdinalIgnoreCase)
            || string.Equals(fileName, requested, StringComparison.OrdinalIgnoreCase)
            || string.Equals(stem, requested, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsInside(string path, string root)
    {
        string full = Path.GetFullPath(path);
        string rootFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)) + Path.DirectorySeparatorChar;
        return full.StartsWith(rootFull, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>SHA256 + length + mtime fingerprint for every file under the project path's directory.</summary>
    private static SortedDictionary<string, string> CaptureTree(string projectPath)
    {
        string full = Path.GetFullPath(projectPath);
        string root = Directory.Exists(full) ? full : Path.GetDirectoryName(full)!;
        var map = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (string file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
                     .OrderBy(f => f, StringComparer.Ordinal))
        {
            var fi = new FileInfo(file);
            string rel = Path.GetRelativePath(root, file);
            map[rel] = $"{fi.Length}|{fi.LastWriteTimeUtc.Ticks}|{Sha256Hex(File.ReadAllBytes(file))}";
        }
        return map;
    }

    private static List<string> DiffTrees(IReadOnlyDictionary<string, string> before, IReadOnlyDictionary<string, string> after)
    {
        var diff = new List<string>();
        foreach (var kv in before)
        {
            if (!after.TryGetValue(kv.Key, out string? now)) diff.Add("removed:" + kv.Key);
            else if (!string.Equals(kv.Value, now, StringComparison.Ordinal)) diff.Add("changed:" + kv.Key);
        }
        foreach (string key in after.Keys)
        {
            if (!before.ContainsKey(key)) diff.Add("added:" + key);
        }
        return diff;
    }

    private static string Sha256Hex(byte[] raw) => Convert.ToHexString(SHA256.HashData(raw)).ToLowerInvariant();

    /// <summary>Minimal RFC4180 reader for the review CSV (tolerates quoted cells and embedded newlines).</summary>
    private static List<List<string>> ParseCsv(string text)
    {
        var rows = new List<List<string>>();
        var row = new List<string>();
        var cell = new StringBuilder();
        bool inQuotes = false;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (inQuotes)
            {
                if (c == '"')
                {
                    if (i + 1 < text.Length && text[i + 1] == '"') { cell.Append('"'); i++; }
                    else inQuotes = false;
                }
                else cell.Append(c);
            }
            else if (c == '"') inQuotes = true;
            else if (c == ',') { row.Add(cell.ToString()); cell.Clear(); }
            else if (c == '\r' && i + 1 < text.Length && text[i + 1] == '\n')
            {
                row.Add(cell.ToString()); cell.Clear(); rows.Add(row); row = new List<string>(); i++;
            }
            else if (c == '\n') { row.Add(cell.ToString()); cell.Clear(); rows.Add(row); row = new List<string>(); }
            else cell.Append(c);
        }
        if (cell.Length > 0 || row.Count > 0) { row.Add(cell.ToString()); rows.Add(row); }
        return rows;
    }
}
