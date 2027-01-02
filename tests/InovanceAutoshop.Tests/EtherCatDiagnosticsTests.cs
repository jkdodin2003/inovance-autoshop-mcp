using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using InovanceAutoshop.Worker;
using InovanceAutoshop.Worker.EtherCat;
using Xunit;

namespace InovanceAutoshop.Tests;

/// <summary>
/// Read-only diagnostic tests for the EtherCAT/ESI/PDO feature. All binaries are synthetic TLV frames and
/// inline XML built in the test; no real project, snapshot or customer sample is read or referenced.
/// </summary>
public class EtherCatDiagnosticsTests
{
    private const uint Version = 0x5B;
    private const uint Vendor = 0x00100000;
    private const uint Product = 0x000C012B;
    private const uint Revision = 0x00010000;

    // ---------- Archive reader: master / station layout ----------

    [Fact]
    public void Parse_ZeroStationArchive_Succeeds()
    {
        byte[] raw = new ArchiveBuilder().Master(0, Version, 2000).Trailer(0).Build();

        var parsed = new EtherCatArchiveReader(raw).Parse();

        Assert.Equal(2000, parsed.Master.CycleUs);
        Assert.Equal(0, parsed.Master.StationCountRaw);
        Assert.Equal(0, parsed.Master.BoundAxisCountRaw);
        Assert.True(parsed.Master.CrcValid == true);
        Assert.Empty(parsed.Stations);
        Assert.Empty(parsed.PdoEntries);
    }

    [Fact]
    public void Parse_SingleStation_ParsesIdentityLittleEndian()
    {
        byte[] raw = new ArchiveBuilder()
            .Master(1, Version, 2000)
            .Station(1, Vendor, Product, Revision)
            .Trailer(1)
            .Build();

        var parsed = new EtherCatArchiveReader(raw).Parse();

        var station = Assert.Single(parsed.Stations);
        Assert.Equal(1, parsed.Master.StationCountRaw);
        Assert.Equal(1, parsed.Master.BoundAxisCountRaw);
        Assert.Equal(1, station.Station);
        Assert.Equal(0, station.StationIndexRaw);
        Assert.Equal(Vendor, station.VendorId);
        Assert.Equal(Product, station.ProductCode);
        Assert.Equal(Revision, station.Revision);
        Assert.True(station.OrderValid);
        Assert.True(station.CountMatch);
    }

    [Fact]
    public void Parse_UnsupportedHeaderVersion_ThrowsFormatUnsupported()
    {
        byte[] raw = new ArchiveBuilder().Master(0, 0x33, 2000).Trailer(0).Build();

        var ex = Assert.Throws<EtherCatFormatException>(() => new EtherCatArchiveReader(raw).Parse());
        Assert.Equal(EtherCatErrorCodes.FormatUnsupported, ex.Code);
    }

    [Fact]
    public void Parse_TruncatedHeader_ThrowsStationLayout()
    {
        var raw = new byte[] { 0x01, 0x10, 0x27, 0x00 };

        var ex = Assert.Throws<EtherCatFormatException>(() => new EtherCatArchiveReader(raw).Parse());
        Assert.Equal(EtherCatErrorCodes.StationLayout, ex.Code);
    }

    [Fact]
    public void Parse_RecordOverrun_ThrowsStationLayout()
    {
        var raw = new List<byte>();
        raw.AddRange(BitConverter.GetBytes(0x00271001u));
        raw.AddRange(BitConverter.GetBytes(100));
        raw.AddRange(new byte[4]);

        var ex = Assert.Throws<EtherCatFormatException>(() => new EtherCatArchiveReader(raw.ToArray()).Parse());
        Assert.Equal(EtherCatErrorCodes.StationLayout, ex.Code);
    }

    [Fact]
    public void Parse_StationOrderMismatch_ThrowsStationLayout()
    {
        byte[] raw = new ArchiveBuilder()
            .Master(1, Version, 2000)
            .Station(1, Vendor, Product, Revision, indexRaw: 99)
            .Trailer(1)
            .Build();

        var ex = Assert.Throws<EtherCatFormatException>(() => new EtherCatArchiveReader(raw).Parse());
        Assert.Equal(EtherCatErrorCodes.StationLayout, ex.Code);
    }

    [Fact]
    public void Parse_BoundAxisCountDiffersFromStationCount_StillParsesAllStations()
    {
        // 0x19000002 is the runtime slave-bound axis count, not the physical station count.
        byte[] raw = new ArchiveBuilder()
            .Master(2, Version, 2000)
            .Station(1, Vendor, Product, Revision)
            .Station(2, Vendor + 1, Product + 1, Revision + 1)
            .Trailer(1)
            .Build();

        var parsed = new EtherCatArchiveReader(raw).Parse();

        Assert.Equal(2, parsed.Master.StationCountRaw);
        Assert.Equal(1, parsed.Master.BoundAxisCountRaw);
        Assert.Equal(2, parsed.Stations.Count);
        Assert.Equal(new[] { 1, 2 }, parsed.Stations.Select(s => s.Station).ToArray());
    }

    [Fact]
    public void Parse_CrcMismatch_MarksArchiveCrcInvalid()
    {
        byte[] raw = new ArchiveBuilder().Master(0, Version, 2000).Trailer(0).Build(validCrc: false);

        var parsed = new EtherCatArchiveReader(raw).Parse();

        Assert.False(parsed.Master.CrcValid == true);
    }

    // ---------- Archive reader: PDO entry ----------

    [Fact]
    public void Parse_PdoEntry_ValidatesAndKeepsStationUnresolved()
    {
        byte[] raw = new ArchiveBuilder()
            .Master(0, Version, 2000)
            .Trailer(0)
            .PdoEntry(0x30000102, 1, "Statusword", 0x6041, 0, 16, "_IQ1_5", "UINT16")
            .Build();

        var parsed = new EtherCatArchiveReader(raw).Parse();

        var entry = Assert.Single(parsed.PdoEntries);
        Assert.Equal("RxPDO", entry.Direction);
        Assert.Equal(0x6041, entry.Index);
        Assert.Equal(0, entry.SubIndex);
        Assert.Equal(16, entry.BitLength);
        Assert.Equal("UINT16", entry.WireType);
        Assert.Equal("Statusword", entry.Label);
        Assert.Equal("_IQ1_5", entry.GeneratedVariable);
        Assert.Null(entry.StationIndex);
    }

    [Fact]
    public void Parse_PdoEntryWithoutAlias_IsDiscarded()
    {
        byte[] raw = new ArchiveBuilder()
            .Master(0, Version, 2000)
            .Trailer(0)
            .PdoEntry(0x30000202, 1, "Controlword", 0x6040, 0, 16, "", "UINT16")
            .Build();

        var parsed = new EtherCatArchiveReader(raw).Parse();

        Assert.Empty(parsed.PdoEntries);
    }

    [Fact]
    public void Parse_MultipleTxPdoEntries_AllLocatedByOffsetScanner()
    {
        byte[] raw = new ArchiveBuilder()
            .Master(0, Version, 2000)
            .Trailer(0)
            .PdoEntry(0x30000202, 1, "Controlword", 0x6040, 0, 16, "_TX1", "UINT16")
            .PdoEntry(0x30000202, 1, "Statusword", 0x6041, 0, 16, "_TX2", "UINT16")
            .Build();

        var parsed = new EtherCatArchiveReader(raw).Parse();

        Assert.Equal(2, parsed.PdoEntries.Count);
        Assert.Equal(0x6040, parsed.PdoEntries[0].Index);
        Assert.Equal(0x6041, parsed.PdoEntries[1].Index);
        Assert.True(parsed.PdoEntries[0].RecordOffset < parsed.PdoEntries[1].RecordOffset);
    }

    [Fact]
    public void Parse_PdoBlockGarbage_KeepsStationIdentityAndFlagsLayoutUnobserved()
    {
        ArchiveBuilder builder = new ArchiveBuilder()
            .Master(1, Version, 2000)
            .Station(1, Vendor, Product, Revision)
            .Trailer(1)
            .PdoBlockPrefix();
        builder.AppendRaw(new byte[] { 0x77, 0x77, 0x77, 0x77, 0x01, 0x00, 0x00, 0x00 });
        byte[] raw = builder.Build();

        var parsed = new EtherCatArchiveReader(raw).Parse();

        var station = Assert.Single(parsed.Stations);
        Assert.Equal(Vendor, station.VendorId);
        Assert.Equal("layout_unobserved", parsed.PdoParseStatus);
        Assert.Empty(parsed.PdoEntries);
        Assert.NotNull(parsed.PdoIssue);
        Assert.Equal(EtherCatErrorCodes.StationLayout, parsed.PdoIssue!.Code);
    }

    [Fact]
    public void Parse_RealPdoBlockFlagOne_IsAcceptedWithoutLayoutIssue()
    {
        // Native AutoShop blocks store 0x20000102 = 1; the synthetic prefix previously used 0.
        byte[] raw = new ArchiveBuilder()
            .Master(1, Version, 2000)
            .Station(1, Vendor, Product, Revision)
            .Trailer(1)
            .PdoBlockEmpty(0, 1)
            .AxisTableEmpty()
            .Build();

        var parsed = new EtherCatArchiveReader(raw).Parse();

        Assert.Single(parsed.Stations);
        Assert.Null(parsed.PdoIssue);
        Assert.Empty(parsed.PdoEntries);
    }

    [Fact]
    public void Parse_NoPdoPrefix_ReportsStationBlocksAbsent()
    {
        byte[] raw = new ArchiveBuilder()
            .Master(1, Version, 2000)
            .Station(1, Vendor, Product, Revision)
            .Trailer(1)
            .Build();

        var parsed = new EtherCatArchiveReader(raw).Parse();

        Assert.Single(parsed.Stations);
        Assert.Equal("station_blocks_absent", parsed.PdoParseStatus);
        Assert.Empty(parsed.PdoEntries);
        Assert.Null(parsed.PdoIssue);
    }

    // ---------- Service: fallback, ecgvt, axis binding ----------

    [Fact]
    public void Diagnose_EmptyProject_ReportsFallbackAndUnsupportedSections()
    {
        string dir = UniqueDir();
        try
        {
            JsonElement root = Diagnose(dir, null);

            Assert.Equal("ethercat_diagnostic", root.GetProperty("status").GetString());
            Assert.True(root.GetProperty("read_only").GetBoolean());
            Assert.Equal(JsonValueKind.Null, root.GetProperty("master").ValueKind);
            Assert.Empty(root.GetProperty("stations").EnumerateArray());
            Assert.Empty(root.GetProperty("axes").EnumerateArray());
            Assert.Equal("not_found", root.GetProperty("generatedTable").GetProperty("Status").GetString());
            Assert.NotEmpty(root.GetProperty("findings").EnumerateArray());
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Diagnose_Ecgvt_ReportsUnsupportedBinaryLayoutWithoutThrowing()
    {
        string dir = UniqueDir();
        try
        {
            File.WriteAllBytes(Path.Combine(dir, "SYS_ETHERCAT.ecgvt"), Encoding.ASCII.GetBytes("StatusWord0123 SpeedWord4567"));

            JsonElement root = Diagnose(dir, null);

            var generated = root.GetProperty("generatedTable");
            Assert.True(generated.GetProperty("Exists").GetBoolean());
            Assert.Equal("unsupported_binary_layout", generated.GetProperty("Status").GetString());
            Assert.NotEmpty(generated.GetProperty("Hints").EnumerateArray());
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Theory]
    [InlineData(1, "unresolved")]
    [InlineData(5, "unresolved")]
    [InlineData(-1, "unbound")]
    public void Diagnose_AxisBinding_FollowsStationIdConservatively(int stationId, string expectedStatus)
    {
        string dir = UniqueDir();
        try
        {
            byte[] raw = new ArchiveBuilder()
                .Master(1, Version, 2000)
                .Station(1, Vendor, Product, Revision)
                .Trailer(stationId < 0 ? 0 : 1)
                .AxisTable(stationId, "Axis_0")
                .Build();
            File.WriteAllBytes(Path.Combine(dir, "EtherCat.dat"), raw);

            JsonElement root = Diagnose(dir, null);

            var axis = Assert.Single(root.GetProperty("axes").EnumerateArray());
            Assert.Equal(expectedStatus, axis.GetProperty("BindingStatus").GetString());
            Assert.Equal(stationId, axis.GetProperty("SlaveStationId").GetInt32());

            if (stationId >= 0)
            {
                string? bindingNote = axis.GetProperty("BindingNote").GetString();
                Assert.NotNull(bindingNote);
                Assert.NotEmpty(bindingNote);
                Assert.Contains(root.GetProperty("findings").EnumerateArray(),
                    f => f.GetProperty("Code").GetString() == EtherCatErrorCodes.AxisBindingUnverified);
            }
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Diagnose_PdoLayoutFailure_KeepsStationAndAddsWarningFinding()
    {
        string dir = UniqueDir();
        try
        {
            ArchiveBuilder builder = new ArchiveBuilder()
                .Master(1, Version, 2000)
                .Station(1, Vendor, Product, Revision)
                .Trailer(0)
                .PdoBlockPrefix();
            builder.AppendRaw(new byte[] { 0x77, 0x77, 0x77, 0x77, 0x01, 0x00, 0x00, 0x00 });
            File.WriteAllBytes(Path.Combine(dir, "EtherCat.dat"), builder.Build());

            JsonElement root = Diagnose(dir, null);

            Assert.Single(root.GetProperty("stations").EnumerateArray());
            Assert.Equal("layout_unobserved", root.GetProperty("pdo").GetProperty("parseStatus").GetString());
            Assert.Contains(root.GetProperty("findings").EnumerateArray(),
                f => f.GetProperty("Code").GetString() == EtherCatErrorCodes.PdoLayoutUnobserved);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Diagnose_TwoStationsOneAxis_CountsAndFindingsAreConsistent()
    {
        string dir = UniqueDir();
        try
        {
            byte[] raw = new ArchiveBuilder()
                .Master(2, Version, 4000)
                .Station(1, Vendor, Product, Revision)
                .Station(2, Vendor + 1, Product + 1, Revision + 1)
                .Trailer(1)
                .AxisTable(1, "Axis_0")
                .Build();
            File.WriteAllBytes(Path.Combine(dir, "EtherCat.dat"), raw);

            JsonElement root = Diagnose(dir, null);

            Assert.Equal(2, root.GetProperty("master").GetProperty("StationCountRaw").GetInt32());
            Assert.Equal(1, root.GetProperty("master").GetProperty("BoundAxisCountRaw").GetInt32());
            Assert.Equal(4000, root.GetProperty("master").GetProperty("CycleUs").GetInt32());

            var stations = root.GetProperty("stations").EnumerateArray().ToList();
            Assert.Equal(2, stations.Count);
            Assert.Equal(new[] { 1, 2 }, stations.Select(s => s.GetProperty("Station").GetInt32()).ToArray());

            var axes = root.GetProperty("axes").EnumerateArray().ToList();
            JsonElement axis = Assert.Single(axes);
            Assert.Equal("unresolved", axis.GetProperty("BindingStatus").GetString());
            Assert.Contains("matches the parsed station table", axis.GetProperty("BindingNote").GetString());

            var esiMatches = root.GetProperty("esiMatches").EnumerateArray().ToList();
            Assert.Equal(stations.Count, esiMatches.Count);
            Assert.All(esiMatches, m => Assert.Equal("not_checked", m.GetProperty("EsiStatus").GetString()));
            Assert.False(root.GetProperty("esiCatalog").GetProperty("catalogChecked").GetBoolean());
            Assert.Equal("not_found", root.GetProperty("generatedTable").GetProperty("Status").GetString());

            var findings = root.GetProperty("findings").EnumerateArray().ToList();
            Assert.Equal(axes.Count, findings.Count(f => f.GetProperty("Code").GetString() == EtherCatErrorCodes.AxisBindingUnverified));
            Assert.DoesNotContain(findings, f => f.GetProperty("Code").GetString() == EtherCatErrorCodes.AxisLayout);
            Assert.DoesNotContain(findings, f => f.GetProperty("Code").GetString() == EtherCatErrorCodes.GeneratedTableUnsupported);
            Assert.All(findings, f => Assert.Contains(f.GetProperty("Severity").GetString(), new[] { "error", "warning", "info" }));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Diagnose_BoundAxisCountMismatch_AddsAxisLayoutWarning()
    {
        string dir = UniqueDir();
        try
        {
            byte[] raw = new ArchiveBuilder()
                .Master(1, Version, 2000)
                .Station(1, Vendor, Product, Revision)
                .Trailer(0)
                .AxisTable(1, "Axis_0")
                .Build();
            File.WriteAllBytes(Path.Combine(dir, "EtherCat.dat"), raw);

            JsonElement root = Diagnose(dir, null);

            Assert.Equal(1, root.GetProperty("master").GetProperty("StationCountRaw").GetInt32());
            Assert.Equal(0, root.GetProperty("master").GetProperty("BoundAxisCountRaw").GetInt32());
            Assert.Single(root.GetProperty("stations").EnumerateArray());
            Assert.Contains(root.GetProperty("findings").EnumerateArray(), f =>
                f.GetProperty("Code").GetString() == EtherCatErrorCodes.AxisLayout &&
                f.GetProperty("Severity").GetString() == "warning" &&
                f.GetProperty("Evidence").GetString() == "trailer_bound_axis_count=0 axis_table_bound_axis_count=1");
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Diagnose_ZeroStationsWithUnboundAxis_ParsesMasterAndAxis()
    {
        string dir = UniqueDir();
        try
        {
            byte[] raw = new ArchiveBuilder()
                .Master(0, Version, 2000)
                .Trailer(0)
                .AxisTable(-1, "Axis_0")
                .Build();
            File.WriteAllBytes(Path.Combine(dir, "EtherCat.dat"), raw);

            JsonElement root = Diagnose(dir, null);

            Assert.Equal(0, root.GetProperty("master").GetProperty("StationCountRaw").GetInt32());
            Assert.Equal(0, root.GetProperty("master").GetProperty("BoundAxisCountRaw").GetInt32());
            Assert.Empty(root.GetProperty("stations").EnumerateArray());
            JsonElement axis = Assert.Single(root.GetProperty("axes").EnumerateArray());
            Assert.Equal("unbound", axis.GetProperty("BindingStatus").GetString());
            Assert.DoesNotContain(root.GetProperty("findings").EnumerateArray(),
                f => f.GetProperty("Code").GetString() == EtherCatErrorCodes.AxisLayout);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    // ---------- Service: HCP registration ----------

    [Fact]
    public void Diagnose_HcpRegisteredRecord_IsReportedRegistered()
    {
        string dir = UniqueDir();
        try
        {
            WriteHcp(dir, (36, "EtherCat.dat"), (52, "SYS_ETHERCAT.ecgvt"));
            File.WriteAllBytes(Path.Combine(dir, "EtherCat.dat"), new ArchiveBuilder().Master(0, Version, 2000).Trailer(0).Build());

            JsonElement root = Diagnose(Path.Combine(dir, "proj.hcp"), null);

            var registrations = root.GetProperty("hcpRegistrations").EnumerateArray().ToList();
            var dat = Assert.Single(registrations, r => r.GetProperty("FileName").GetString() == "EtherCat.dat");
            Assert.Equal("registered", dat.GetProperty("RegistrationState").GetString());
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Diagnose_HcpMissingRecord_IsReportedMissing()
    {
        string dir = UniqueDir();
        try
        {
            WriteHcp(dir);
            JsonElement root = Diagnose(Path.Combine(dir, "proj.hcp"), null);

            var dat = root.GetProperty("hcpRegistrations")
                .EnumerateArray()
                .First(r => r.GetProperty("FileName").GetString() == "EtherCat.dat");
            Assert.Equal("missing_record", dat.GetProperty("RegistrationState").GetString());
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Diagnose_HcpTypeMismatch_IsReportedTypeMismatch()
    {
        string dir = UniqueDir();
        try
        {
            WriteHcp(dir, (52, "EtherCat.dat"));
            JsonElement root = Diagnose(Path.Combine(dir, "proj.hcp"), null);

            var dat = root.GetProperty("hcpRegistrations")
                .EnumerateArray()
                .First(r => r.GetProperty("FileName").GetString() == "EtherCat.dat");
            Assert.Equal("type_mismatch", dat.GetProperty("RegistrationState").GetString());
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void Diagnose_HcpDuplicateRecord_IsReportedWithWarning()
    {
        string dir = UniqueDir();
        try
        {
            WriteHcp(dir, (36, "EtherCat.dat"), (36, "EtherCat.dat"));
            JsonElement root = Diagnose(Path.Combine(dir, "proj.hcp"), null);

            var dat = root.GetProperty("hcpRegistrations")
                .EnumerateArray()
                .First(r => r.GetProperty("FileName").GetString() == "EtherCat.dat");
            Assert.Equal(2, dat.GetProperty("RecordCount").GetInt32());
            Assert.Contains(root.GetProperty("findings").EnumerateArray(),
                f => f.GetProperty("Code").GetString() == EtherCatErrorCodes.HcpRegistration);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    // ---------- ESI catalog ----------

    [Fact]
    public void EsiCatalog_ExactMatch_IsExactPresent()
    {
        string dir = UniqueDir();
        try
        {
            WriteEsi(dir, "sv660.xml", Vendor, Product, Revision, "SV660", "Servo");

            var catalog = LoadCatalog(dir, out _);
            var match = Assert.Single(Match(catalog, Vendor, Product, Revision));

            Assert.Equal("exact_esi_present", match.EsiStatus);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void EsiCatalog_MissingProduct_IsMissing()
    {
        string dir = UniqueDir();
        try
        {
            WriteEsi(dir, "sv660.xml", Vendor, Product, Revision, "SV660", "Servo");

            var catalog = LoadCatalog(dir, out _);
            var match = Assert.Single(Match(catalog, Vendor, 0x999999, Revision));

            Assert.Equal("esi_missing", match.EsiStatus);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void EsiCatalog_RevisionMismatch_ListsOtherRevisions()
    {
        string dir = UniqueDir();
        try
        {
            WriteEsi(dir, "sv660-a.xml", Vendor, Product, 0x00020000, "SV660-A", "Servo");

            var catalog = LoadCatalog(dir, out _);
            var match = Assert.Single(Match(catalog, Vendor, Product, Revision));

            Assert.Equal("esi_revision_mismatch", match.EsiStatus);
            Assert.Single(match.OtherRevisions);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void EsiCatalog_SameIdentityTwoFiles_IsAmbiguous()
    {
        string dir = UniqueDir();
        try
        {
            WriteEsi(dir, "a.xml", Vendor, Product, Revision, "SV660", "Servo");
            WriteEsi(dir, "b.xml", Vendor, Product, Revision, "SV660-Secondary", "Servo");

            var catalog = LoadCatalog(dir, out _);
            Assert.Equal(2, catalog.Count);
            var match = Assert.Single(Match(catalog, Vendor, Product, Revision));

            Assert.Equal("ambiguous_esi", match.EsiStatus);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void EsiCatalog_NonEsiXml_IsSkippedSilently()
    {
        string dir = UniqueDir();
        try
        {
            File.WriteAllText(Path.Combine(dir, "system.xml"), "<root><a/></root>");

            var catalog = LoadCatalog(dir, out var unrecognized);
            Assert.Empty(catalog);
            Assert.Empty(unrecognized);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void EsiCatalog_BrokenXml_IsUnrecognized()
    {
        string dir = UniqueDir();
        try
        {
            File.WriteAllText(Path.Combine(dir, "broken.xml"), "<EtherCATInfo><Vendor><Id>#x00100000</Id></Vendor>");

            var catalog = LoadCatalog(dir, out var unrecognized);
            Assert.Empty(catalog);
            Assert.NotEmpty(unrecognized);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void EsiCatalog_MissingIdentity_IsUnrecognized()
    {
        string dir = UniqueDir();
        try
        {
            WriteEsi(dir, "no-id.xml", 0, Product, Revision, "SV660", "Servo", vendorId: "");

            var catalog = LoadCatalog(dir, out var unrecognized);
            Assert.Empty(catalog);
            Assert.NotEmpty(unrecognized);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    // ---------- Helpers ----------

    private static JsonElement Diagnose(string projectPath, List<string>? esiDirs)
    {
        object result = EtherCatDiagnosticService.Diagnose(projectPath, esiDirs ?? new List<string>());
        return JsonSerializer.SerializeToElement(result);
    }

    private static IReadOnlyList<EsiDeviceInfo> LoadCatalog(string dir, out IReadOnlyList<string> unrecognized)
    {
        var findings = new List<EtherCatFinding>();
        return EsiCatalog.Load(new[] { dir }, findings, out unrecognized);
    }

    private static IReadOnlyList<EsiMatchInfo> Match(
        IReadOnlyList<EsiDeviceInfo> catalog, long vendor, long product, long revision)
    {
        var stations = new List<EtherCatStationInfo>
        {
            new(1, 0, vendor, product, revision, 0, true, true)
        };
        return EsiCatalog.Match(stations, catalog, false);
    }

    private static string UniqueDir()
    {
        string dir = Path.Combine(Path.GetTempPath(), "inovance_ethercat_test_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void WriteHcp(string dir, params (int fileType, string fileName)[] records)
    {
        Directory.CreateDirectory(dir);
        var sb = new StringBuilder();
        sb.Append("<root>");
        foreach (var rec in records)
        {
            sb.Append($"<file><FileType>{rec.fileType}</FileType><ProgType>3</ProgType><Caption></Caption><Alias>{rec.fileName}</Alias><FileName>{rec.fileName}</FileName><POUID>-1</POUID></file>");
        }
        sb.Append("</root>");
        File.WriteAllBytes(Path.Combine(dir, "proj.hcp"), HcpProjectXml.EncryptHcpXml(sb.ToString()));
    }

    private static void WriteEsi(
        string dir, string fileName, long vendor, long product, long revision, string name, string type, string? vendorId = null)
    {
        Directory.CreateDirectory(dir);
        string vendorText = vendorId ?? $"#x{vendor:X8}";
        string xml =
            "<?xml version=\"1.0\" encoding=\"UTF-16\"?>" +
            "<EtherCATInfo>" +
            $"<Vendor><Id>{vendorText}</Id></Vendor>" +
            "<Descriptions><Devices>" +
            $"<Device><Type ProductCode=\"#x{product:X8}\" RevisionNo=\"#x{revision:X8}\">{type}</Type><Name>{name}</Name></Device>" +
            "</Devices></Descriptions>" +
            "</EtherCATInfo>";
        File.WriteAllText(Path.Combine(dir, fileName), xml, Encoding.Unicode);
    }

    private sealed class ArchiveBuilder
    {
        private readonly List<byte> _b = new();

        public ArchiveBuilder Master(int stationCount, uint version, int cycleUs)
        {
            Frame(0x00271001, BitConverter.GetBytes(version));
            int[] sizes = [1, 4, 4, 1, 1, 1, 4, 4, 1, 1, 4, 1, 1];
            byte[][] values =
            [
                new byte[1],
                BitConverter.GetBytes(cycleUs),
                new byte[4],
                new byte[1],
                new byte[1],
                new byte[1] { 1 },
                BitConverter.GetBytes(0x10000000u),
                BitConverter.GetBytes(0x20000000u),
                new byte[1] { (byte)stationCount },
                new byte[1],
                BitConverter.GetBytes(version),
                new byte[1],
                new byte[1]
            ];
            for (int i = 0; i < sizes.Length; i++)
            {
                Frame(0x10000001u + (uint)i, values[i]);
            }
            return this;
        }

        public ArchiveBuilder Station(int station, uint vendor, uint product, uint revision, ushort? indexRaw = null)
        {
            uint stationBase = 0x10000000u + ((uint)station << 19);
            Frame(stationBase + 1, new byte[1]);
            Frame(stationBase + 2, BitConverter.GetBytes(indexRaw ?? (ushort)(station - 1)));
            Frame(stationBase + 15, BitConverter.GetBytes(vendor));
            Frame(stationBase + 16, BitConverter.GetBytes(product));
            Frame(stationBase + 17, BitConverter.GetBytes(revision));
            return this;
        }

        public ArchiveBuilder Trailer(int count)
        {
            Frame(0x19000002, BitConverter.GetBytes((ushort)count));
            return this;
        }

        public ArchiveBuilder AxisTable(int stationId, string name)
        {
            Frame(0x70000000, BitConverter.GetBytes(1));
            Frame(0x80000000, new byte[4]);
            Frame(0x80000101, BitConverter.GetBytes(stationId));
            Frame(0x80000108, BitConverter.GetBytes(1));
            Frame(0x80000129, Encoding.UTF8.GetBytes(name));
            return this;
        }

        public ArchiveBuilder PdoEntry(uint firstTag, int flag, string label, int index, int subIndex, int bits, string alias, string wireType)
        {
            byte[][] fields =
            [
                BitConverter.GetBytes(flag),
                Encoding.UTF8.GetBytes(label),
                BitConverter.GetBytes(index),
                BitConverter.GetBytes(subIndex),
                BitConverter.GetBytes(bits),
                new byte[4],
                new byte[4],
                Encoding.UTF8.GetBytes(alias),
                Encoding.UTF8.GetBytes(wireType),
                new byte[4]
            ];
            for (int i = 0; i < fields.Length; i++)
            {
                Frame(firstTag + (uint)i, fields[i]);
            }
            return this;
        }

        public ArchiveBuilder PdoBlockPrefix()
        {
            _b.AddRange(BitConverter.GetBytes(0x20000000u));
            _b.AddRange(BitConverter.GetBytes(4u));
            _b.AddRange(new byte[4]);
            _b.AddRange(BitConverter.GetBytes(0x20000101u));
            return this;
        }

        public ArchiveBuilder PdoBlockEmpty(int index, uint blockFlag)
        {
            Frame(0x20000000, new byte[4]);
            Frame(0x20000101, BitConverter.GetBytes(unchecked((uint)-index)));
            Frame(0x20000102, BitConverter.GetBytes(blockFlag));
            Frame(0x20000103, BitConverter.GetBytes((uint)index));
            Frame(0x9100010D, new byte[4]);
            return this;
        }

        public ArchiveBuilder AxisTableEmpty()
        {
            Frame(0x70000000, BitConverter.GetBytes(0));
            return this;
        }

        public ArchiveBuilder AppendRaw(byte[] raw)
        {
            _b.AddRange(raw);
            return this;
        }

        public byte[] Build(bool validCrc = true)
        {
            byte[] body = _b.ToArray();
            uint crc = HcppContainer.ComputeCrc32(body);
            if (!validCrc) crc ^= 0xFFFFFFFFu;
            var all = new List<byte>(body);
            all.AddRange(BitConverter.GetBytes(crc));
            return all.ToArray();
        }

        private void Frame(uint tag, byte[] value)
        {
            _b.AddRange(BitConverter.GetBytes(tag));
            _b.AddRange(BitConverter.GetBytes(value.Length));
            _b.AddRange(value);
        }
    }
}
