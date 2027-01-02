using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using InovanceAutoshop.Worker;
using InovanceAutoshop.Worker.Modbus;
using Xunit;

namespace InovanceAutoshop.Tests;

public class ModbusMappingTests
{
    private static readonly byte[] RowClass =
    [
        0xFF, 0xFF, 0x03, 0x00, 0x11, 0x00,
        0x43, 0x4D, 0x6F, 0x64, 0x62, 0x75, 0x73, 0x43, 0x6F, 0x6E, 0x66, 0x69,
        0x67, 0x49, 0x74, 0x65, 0x6D
    ];
    private static readonly byte[] RowReference = [0x01, 0x80];

    private static void Text(List<byte> b, string s)
    {
        byte[] t = Encoding.UTF8.GetBytes(s);
        b.Add((byte)t.Length);
        b.AddRange(t);
    }

    private static void U32(List<byte> b, int v) => b.AddRange(BitConverter.GetBytes(v));
    private static void U16(List<byte> b, int v) => b.AddRange(BitConverter.GetBytes((ushort)v));

    private static void AddRow(List<byte> b, bool firstRow, string name, int station, int trigger, int selector,
        string condition, int remote, int length, string local, int[] tail)
    {
        b.AddRange(firstRow ? RowClass : RowReference);
        Text(b, name);
        U32(b, station);
        U32(b, trigger);
        U32(b, selector);
        Text(b, condition);
        U32(b, remote);
        U32(b, length);
        Text(b, local);
        foreach (int t in tail) U32(b, t);
    }

    private static void AddConnection(List<byte> b, int rowCount, int ip, int port, int timeout, string enable,
        string name, int[] connTail, List<byte> rows)
    {
        U16(b, rowCount);
        b.AddRange(rows);
        U32(b, ip);
        U16(b, port);
        U16(b, timeout);
        Text(b, enable);
        Text(b, name);
        foreach (int t in connTail) U32(b, t);
    }

    private static List<byte> BuildConfig(int connectionCount)
    {
        var b = new List<byte>();
        U32(b, unchecked((int)ModbusTcpConfigReader.ArchiveVersion));
        U32(b, connectionCount);
        return b;
    }

    [Fact]
    public void Parse_EmptyConfig_ReturnsNoConnections()
    {
        byte[] raw = [0x03, 0x53, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00];
        var connections = ModbusTcpConfigReader.Parse(raw);
        Assert.Empty(connections);
    }

    [Fact]
    public void Parse_SingleConnectionMultipleRows_FieldsMatch()
    {
        var rows = new List<byte>();
        AddRow(rows, true, "slave", 3, 0, 2, "1000", 0, 1, "D200", [1, 1, 255, 0]);
        AddRow(rows, false, "slave2", 4, 1, 1, "M12", 100, 16, "M20", [2, 1, 255, 0]);

        var config = BuildConfig(1);
        AddConnection(config, 2, unchecked((int)0x0A000001), 502, 1500, "", "PLC1", [7, 0], rows);

        var connections = ModbusTcpConfigReader.Parse(config.ToArray());
        Assert.Single(connections);
        var conn = connections[0];
        Assert.Equal("10.0.0.1", conn.Ip);
        Assert.Equal(502, conn.Port);
        Assert.Equal(1500, conn.TimeoutMs);
        Assert.Equal("PLC1", conn.Name);
        Assert.Equal(7, conn.NativeTail[0]);
        Assert.Equal(2, conn.Mappings.Count);

        var first = conn.Mappings[0];
        Assert.Equal("slave", first.Name);
        Assert.Equal(3, first.Station);
        Assert.Equal(0, first.TriggerMode);
        Assert.Equal(2, first.FunctionSelector);
        Assert.Equal(1, first.FunctionCode);
        Assert.Equal(1, first.Length);
        Assert.Equal("D200", first.LocalStart);
        Assert.Equal(1, first.Retries);
        Assert.NotEmpty(first.RecordSha256);

        var second = conn.Mappings[1];
        Assert.Equal(16, second.Length);
        Assert.Equal(16, second.FunctionCode);
        Assert.Equal("M12", second.Condition);
    }

    [Fact]
    public void Parse_MultipleConnections_PreservesOrder()
    {
        var rows1 = new List<byte>();
        AddRow(rows1, true, "a", 1, 0, 2, "1000", 0, 1, "D10", [1, 1, 255, 0]);
        var rows2 = new List<byte>();
        AddRow(rows2, false, "b", 2, 0, 2, "2000", 0, 1, "D20", [1, 1, 255, 0]);

        var config = BuildConfig(2);
        AddConnection(config, 1, 0x0A000001, 502, 1500, "", "A", [1, 0], rows1);
        AddConnection(config, 1, 0x0A000002, 503, 1500, "", "B", [2, 0], rows2);

        var connections = ModbusTcpConfigReader.Parse(config.ToArray());
        Assert.Equal(2, connections.Count);
        Assert.Equal("A", connections[0].Name);
        Assert.Equal("B", connections[1].Name);
    }

    [Fact]
    public void Parse_WrongVersion_ThrowsFormatUnsupported()
    {
        var b = new List<byte> { 0x02, 0x53, 0x00, 0x00 };
        U32(b, 0);
        var ex = Assert.Throws<ModbusFormatException>(() => ModbusTcpConfigReader.Parse(b.ToArray()));
        Assert.Equal(ModbusErrorCodes.FormatUnsupported, ex.Code);
    }

    [Fact]
    public void Parse_WrongRowMarker_ThrowsFormatUnsupported()
    {
        var rows = new List<byte> { 0x99, 0x99 };
        AddRow(rows, false, "x", 1, 0, 2, "1000", 0, 1, "D10", [1, 1, 255, 0]);
        var config = BuildConfig(1);
        AddConnection(config, 1, 0x0A000001, 502, 1500, "", "A", [1, 0], rows);

        var ex = Assert.Throws<ModbusFormatException>(() => ModbusTcpConfigReader.Parse(config.ToArray()));
        Assert.Equal(ModbusErrorCodes.FormatUnsupported, ex.Code);
    }

    [Fact]
    public void Parse_TruncatedField_ThrowsFormatTruncated()
    {
        var rows = new List<byte>();
        AddRow(rows, true, "x", 1, 0, 2, "1000", 0, 1, "D10", [1, 1, 255, 0]);
        var config = BuildConfig(1);
        AddConnection(config, 1, 0x0A000001, 502, 1500, "", "A", [1, 0], rows);
        byte[] raw = config.ToArray()[..^4]; // cut tail bytes

        var ex = Assert.Throws<ModbusFormatException>(() => ModbusTcpConfigReader.Parse(raw));
        Assert.Equal(ModbusErrorCodes.FormatTruncated, ex.Code);
    }

    [Fact]
    public void Parse_TrailingBytes_ThrowsTrailingBytes()
    {
        var config = BuildConfig(0);
        config.Add(0x00);
        var ex = Assert.Throws<ModbusFormatException>(() => ModbusTcpConfigReader.Parse(config.ToArray()));
        Assert.Equal(ModbusErrorCodes.TrailingBytes, ex.Code);
    }

    [Fact]
    public void Parse_StationOutOfRange_ThrowsValueOutOfRange()
    {
        var rows = new List<byte>();
        AddRow(rows, true, "x", 256, 0, 2, "1000", 0, 1, "D10", [1, 1, 255, 0]);
        var config = BuildConfig(1);
        AddConnection(config, 1, 0x0A000001, 502, 1500, "", "A", [1, 0], rows);

        var ex = Assert.Throws<ModbusFormatException>(() => ModbusTcpConfigReader.Parse(config.ToArray()));
        Assert.Equal(ModbusErrorCodes.ValueOutOfRange, ex.Code);
    }

    [Fact]
    public void Parse_InvalidRemoteSpan_ThrowsRemoteSpanInvalid()
    {
        var rows = new List<byte>();
        AddRow(rows, true, "x", 1, 0, 2, "1000", 65535, 2, "D10", [1, 1, 255, 0]);
        var config = BuildConfig(1);
        AddConnection(config, 1, 0x0A000001, 502, 1500, "", "A", [1, 0], rows);

        var ex = Assert.Throws<ModbusFormatException>(() => ModbusTcpConfigReader.Parse(config.ToArray()));
        Assert.Equal(ModbusErrorCodes.RemoteSpanInvalid, ex.Code);
    }

    private static List<byte> OneRowConfig(byte[] namePayload)
    {
        var rows = new List<byte>();
        rows.AddRange(RowClass);
        rows.AddRange(namePayload);
        U32(rows, 1);
        U32(rows, 0);
        U32(rows, 2);
        Text(rows, "1000");
        U32(rows, 0);
        U32(rows, 1);
        Text(rows, "D10");
        foreach (int t in new[] { 1, 1, 255, 0 }) U32(rows, t);
        var config = BuildConfig(1);
        AddConnection(config, 1, 0x0A000001, 502, 1500, "", "A", [1, 0], rows);
        return config;
    }

    [Fact]
    public void Parse_CStringLength255_ThrowsFormatUnsupported()
    {
        var ex = Assert.Throws<ModbusFormatException>(() =>
            ModbusTcpConfigReader.Parse(OneRowConfig([255]).ToArray()));
        Assert.Equal(ModbusErrorCodes.FormatUnsupported, ex.Code);
    }

    [Fact]
    public void Parse_InvalidUtf8_ThrowsTextEncoding()
    {
        var ex = Assert.Throws<ModbusFormatException>(() =>
            ModbusTcpConfigReader.Parse(OneRowConfig([1, 0xFF]).ToArray()));
        Assert.Equal(ModbusErrorCodes.TextEncoding, ex.Code);
    }

    [Fact]
    public void Parse_ControlCharacter_ThrowsTextControlChar()
    {
        var ex = Assert.Throws<ModbusFormatException>(() =>
            ModbusTcpConfigReader.Parse(OneRowConfig([1, 0x01]).ToArray()));
        Assert.Equal(ModbusErrorCodes.TextControlChar, ex.Code);
    }

    [Theory]
    [InlineData("D200", "D", 3200, 3215)]
    [InlineData("D200.3", "D", 3203, 3203)]
    [InlineData("M20", "M", 20, 20)]
    public void AddressParser_ResolvesDirectOperands(string operand, string area, long start, long end)
    {
        var range = ModbusAddressParser.TryParseLocalRange(operand);
        Assert.NotNull(range);
        Assert.Equal(area, range!.Area);
        Assert.Equal(start, range.Start);
        Assert.Equal(end, range.End);
    }

    [Fact]
    public void AddressParser_SymbolAndArray_Unresolved()
    {
        Assert.Null(ModbusAddressParser.TryParseLocalRange("ai通讯频率[0]"));
        Assert.Null(ModbusAddressParser.TryParseLocalRange("Struct.Member"));
        Assert.Null(ModbusAddressParser.TryParseLocalRange(""));
    }

    private static List<ModbusConnectionSnapshot> Resolved(List<byte> config)
    {
        var parsed = ModbusTcpConfigReader.Parse(config.ToArray());
        return ModbusMappingValidator.ResolveDirectOperands(parsed);
    }

    [Fact]
    public void Validator_DuplicateEndpoint_Flagged()
    {
        var rows1 = new List<byte>();
        AddRow(rows1, true, "a", 1, 0, 2, "1000", 0, 1, "D10", [1, 1, 255, 0]);
        var rows2 = new List<byte>();
        AddRow(rows2, false, "b", 1, 0, 2, "1000", 0, 1, "D11", [2, 1, 255, 0]);
        var config = BuildConfig(2);
        AddConnection(config, 1, 0x0A000001, 502, 1500, "", "PLC", [1, 0], rows1);
        AddConnection(config, 1, 0x0A000001, 502, 1500, "", "PLC", [2, 0], rows2);

        var findings = ModbusMappingValidator.Validate(Resolved(config), null);
        Assert.Contains(findings, f => f.Code == "duplicate_endpoint");
    }

    [Fact]
    public void Validator_DuplicateConnectionId_Flagged()
    {
        var rows1 = new List<byte>();
        AddRow(rows1, true, "a", 1, 0, 2, "1000", 0, 1, "D10", [1, 1, 255, 0]);
        var rows2 = new List<byte>();
        AddRow(rows2, false, "b", 1, 0, 2, "1000", 0, 1, "D11", [1, 1, 255, 0]);
        var config = BuildConfig(2);
        AddConnection(config, 1, 0x0A000001, 502, 1500, "", "A", [9, 0], rows1);
        AddConnection(config, 1, 0x0A000002, 503, 1500, "", "B", [9, 0], rows2);

        var findings = ModbusMappingValidator.Validate(Resolved(config), null);
        Assert.Contains(findings, f => f.Code == "duplicate_connection_id");
    }

    [Fact]
    public void Validator_LocalRangeOverlap_Flagged()
    {
        var rows = new List<byte>();
        AddRow(rows, true, "a", 1, 0, 2, "1000", 0, 1, "D200", [1, 1, 255, 0]);
        AddRow(rows, false, "b", 1, 0, 2, "1000", 0, 1, "D200.3", [1, 1, 255, 0]);
        var config = BuildConfig(1);
        AddConnection(config, 2, 0x0A000001, 502, 1500, "", "A", [1, 0], rows);

        var findings = ModbusMappingValidator.Validate(Resolved(config), null);
        Assert.Contains(findings, f => f.Code == "local_range_overlap" && f.Severity == "error");
    }

    [Fact]
    public void Validator_RemoteWriteOverlap_Flagged()
    {
        // selector 1 -> wire code 16 (holding-register write)
        var rows = new List<byte>();
        AddRow(rows, true, "a", 1, 0, 1, "1000", 100, 10, "D10", [1, 1, 255, 0]);
        AddRow(rows, false, "b", 1, 0, 1, "1000", 105, 10, "D11", [1, 1, 255, 0]);
        var config = BuildConfig(1);
        AddConnection(config, 2, 0x0A000001, 502, 1500, "", "A", [1, 0], rows);

        var findings = ModbusMappingValidator.Validate(Resolved(config), null);
        Assert.Contains(findings, f => f.Code == "remote_write_overlap" && f.Severity == "error");
    }

    [Fact]
    public void Validator_UnresolvedLocalAndTrigger_Reported()
    {
        var rows = new List<byte>();
        AddRow(rows, true, "a", 1, 1, 2, "ai通讯频率[0]", 0, 1, "Struct.Member", [1, 1, 255, 0]);
        var config = BuildConfig(1);
        AddConnection(config, 1, 0x0A000001, 502, 1500, "", "A", [1, 0], rows);

        var findings = ModbusMappingValidator.Validate(Resolved(config), null);
        Assert.Contains(findings, f => f.Code == "unresolved_local_range");
        Assert.Contains(findings, f => f.Code == "unresolved_trigger");
    }

    [Fact]
    public void Validator_CycleBelowLimit_Flagged_And_AboveLimit_Clean()
    {
        var rows = new List<byte>();
        AddRow(rows, true, "slow", 1, 0, 2, "20", 0, 1, "D10", [1, 1, 255, 0]);
        AddRow(rows, false, "ok", 1, 0, 2, "500", 0, 1, "D11", [1, 1, 255, 0]);
        var config = BuildConfig(1);
        AddConnection(config, 2, 0x0A000001, 502, 1500, "", "A", [1, 0], rows);

        var findings = ModbusMappingValidator.Validate(Resolved(config), 100);
        Assert.Contains(findings, f => f.Code == "cycle_below_review_limit" && f.Row == 1);
        Assert.DoesNotContain(findings, f => f.Code == "cycle_below_review_limit" && f.Row == 2);
    }

    [Fact]
    public void Csv_WritesBomHeaderRowsAndEscapesFormula()
    {
        var rows = new List<byte>();
        AddRow(rows, true, "=SUM(A1)", 1, 0, 2, "1000", 0, 1, "D10", [1, 1, 255, 0]);
        var config = BuildConfig(1);
        AddConnection(config, 1, 0x0A000001, 502, 1500, "", "A", [1, 0], rows);
        var connections = Resolved(config);

        string root = Path.Combine(Path.GetTempPath(), "modbus_csv_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        string outPath = Path.Combine(root, "review.csv");
        var baseline = new ModbusBaseline("proj", outPath, "hcp", "cfg", new Dictionary<string, string>());

        var (sha, connectionRows, dataRows) = ModbusReportWriter.WriteReviewCsv(outPath, baseline, connections);
        byte[] raw = File.ReadAllBytes(outPath);
        Assert.Equal([0xEF, 0xBB, 0xBF], raw[..3]);
        string text = Encoding.UTF8.GetString(raw[3..]);
        string[] lines = text.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(ModbusReportWriter.ReviewColumns.Count, lines[0].Split(',').Length);
        Assert.Equal(1, connectionRows); // one connection record
        Assert.Equal(1, dataRows); // one mapping record only
        Assert.Contains("'=SUM(A1)", text);
        Assert.NotEmpty(sha);
    }

    [Fact]
    public void OutputPath_InsideSource_Rejected()
    {
        string root = Path.Combine(Path.GetTempPath(), "modbus_src_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        string inside = Path.Combine(root, "reports", "review.csv");

        var check = ModbusReportWriter.ValidateOutputPath(inside, root, overwrite: false);
        Assert.False(check.Ok);
        Assert.Equal(ModbusErrorCodes.OutputInsideSource, check.Code);
    }

    [Fact]
    public void OutputPath_ExistingWithoutOverwrite_Rejected_OverwriteSucceeds()
    {
        string sourceRoot = Path.Combine(Path.GetTempPath(), "modbus_src_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(sourceRoot);
        string outside = Path.Combine(Path.GetTempPath(), "modbus_out_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(outside);
        string outPath = Path.Combine(outside, "review.csv");
        File.WriteAllText(outPath, "old");

        var blocked = ModbusReportWriter.ValidateOutputPath(outPath, sourceRoot, overwrite: false);
        Assert.False(blocked.Ok);
        Assert.Equal(ModbusErrorCodes.OutputExists, blocked.Code);

        var allowed = ModbusReportWriter.ValidateOutputPath(outPath, sourceRoot, overwrite: true);
        Assert.True(allowed.Ok);
        Assert.True(allowed.Exists);
    }

    [Fact]
    public void OutputPath_NonCsv_Rejected()
    {
        string outPath = Path.Combine(Path.GetTempPath(), "review.txt");
        var check = ModbusReportWriter.ValidateOutputPath(outPath, Path.GetTempPath(), overwrite: true);
        Assert.False(check.Ok);
        Assert.Equal(ModbusErrorCodes.InvalidArgument, check.Code);
    }

    [Fact]
    public void Endpoint_Duplicate_OnlyIpPortNonZero()
    {
        var rows1 = new List<byte>();
        AddRow(rows1, true, "a", 1, 0, 2, "1000", 0, 1, "D10", [1, 1, 255, 0]);
        var rows2 = new List<byte>();
        AddRow(rows2, false, "b", 1, 0, 2, "1000", 0, 1, "D11", [1, 1, 255, 0]);
        var config = BuildConfig(2);
        AddConnection(config, 1, 0x0A000001, 502, 1500, "", "NameA", [1, 0], rows1);
        AddConnection(config, 1, 0x0A000001, 502, 1500, "", "NameB", [2, 0], rows2);

        var findings = ModbusMappingValidator.Validate(Resolved(config), null);
        Assert.Contains(findings, f => f.Code == "duplicate_endpoint");
    }

    [Fact]
    public void Endpoint_SameNameDifferentIpOrPort_NotDuplicate()
    {
        var rows1 = new List<byte>();
        AddRow(rows1, true, "a", 1, 0, 2, "1000", 0, 1, "D10", [1, 1, 255, 0]);
        var rows2 = new List<byte>();
        AddRow(rows2, false, "b", 1, 0, 2, "1000", 0, 1, "D11", [1, 1, 255, 0]);
        var rows3 = new List<byte>();
        AddRow(rows3, false, "c", 1, 0, 2, "1000", 0, 1, "D12", [1, 1, 255, 0]);
        var config = BuildConfig(3);
        AddConnection(config, 1, 0x0A000001, 502, 1500, "", "NameA", [1, 0], rows1);
        AddConnection(config, 1, 0x0A000002, 502, 1500, "", "NameA", [2, 0], rows2);
        AddConnection(config, 1, 0x0A000001, 503, 1500, "", "NameB", [3, 0], rows3);

        var findings = ModbusMappingValidator.Validate(Resolved(config), null);
        Assert.DoesNotContain(findings, f => f.Code == "duplicate_endpoint");
    }

    [Fact]
    public void Endpoint_Port0_Ignored()
    {
        var rows1 = new List<byte>();
        AddRow(rows1, true, "a", 1, 0, 2, "1000", 0, 1, "D10", [1, 1, 255, 0]);
        var rows2 = new List<byte>();
        AddRow(rows2, false, "b", 1, 0, 2, "1000", 0, 1, "D11", [1, 1, 255, 0]);
        var config = BuildConfig(2);
        AddConnection(config, 1, 0x0A000001, 0, 1500, "", "A", [1, 0], rows1);
        AddConnection(config, 1, 0x0A000001, 0, 1500, "", "B", [2, 0], rows2);

        var findings = ModbusMappingValidator.Validate(Resolved(config), null);
        Assert.DoesNotContain(findings, f => f.Code == "duplicate_endpoint");
    }

    [Fact]
    public void Locals_ExactMatch_KeepsConnectionRowAndRawCount()
    {
        var rows = new List<byte>();
        AddRow(rows, true, "a", 1, 0, 2, "1000", 0, 1, "D100", [1, 1, 255, 0]);
        AddRow(rows, false, "b", 1, 0, 2, "1000", 0, 1, "D1000", [1, 1, 255, 0]);
        var config = BuildConfig(1);
        AddConnection(config, 2, 0x0A000001, 502, 1500, "", "A", [1, 0], rows);
        var connections = Resolved(config);

        string root = Path.Combine(Path.GetTempPath(), "modbus_locals_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        string outPath = Path.Combine(root, "review.csv");
        var baseline = new ModbusBaseline("proj", outPath, "hcp", "cfg", new Dictionary<string, string>());
        var keys = new HashSet<string> { "D100" };

        var (_, connectionRows, dataRows) = ModbusReportWriter.WriteReviewCsv(outPath, baseline, connections, keys);
        string text = Encoding.UTF8.GetString(File.ReadAllBytes(outPath)[3..]);
        string[] lines = text.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);

        Assert.Equal(1, connectionRows);
        Assert.Equal(1, dataRows); // D1000 must not match the D100 filter
        string[] connectionCells = lines[1].Split(',');
        Assert.Equal("2", connectionCells[10]); // raw mapping count unchanged by filter
    }

    [Fact]
    public void WriteReviewCsv_MultiConnection_NoFilterAndFiltered_RowContract()
    {
        var rows1 = new List<byte>();
        AddRow(rows1, true, "a1", 1, 0, 2, "1000", 0, 1, "D100", [1, 1, 255, 0]);
        AddRow(rows1, false, "a2", 1, 0, 2, "1000", 0, 1, "D1000", [1, 1, 255, 0]);
        var rows2 = new List<byte>();
        AddRow(rows2, false, "b1", 2, 0, 2, "1000", 0, 1, "D100", [1, 1, 255, 0]);
        var config = BuildConfig(2);
        AddConnection(config, 2, 0x0A000001, 502, 1500, "", "A", [1, 0], rows1);
        AddConnection(config, 1, 0x0A000002, 502, 1500, "", "B", [2, 0], rows2);
        var connections = Resolved(config);

        string root = Path.Combine(Path.GetTempPath(), "modbus_contract_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var baseline = new ModbusBaseline("proj", "hcp", "hcp", "cfg", new Dictionary<string, string>());

        // No filter: every mapping row across every connection, each row has the full column count.
        string outAll = Path.Combine(root, "all.csv");
        var (_, connAll, dataAll) = ModbusReportWriter.WriteReviewCsv(outAll, baseline, connections);
        Assert.Equal(2, connAll);
        Assert.Equal(3, dataAll);
        string[] linesAll = Encoding.UTF8.GetString(File.ReadAllBytes(outAll)[3..])
            .Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(1 + connAll + dataAll, linesAll.Length);
        Assert.All(linesAll, l => Assert.Equal(ModbusReportWriter.ReviewColumns.Count, l.Split(',').Length));
        Assert.Equal(connAll, linesAll.Count(l => l.StartsWith("connection,", StringComparison.Ordinal)));
        Assert.Equal(dataAll, linesAll.Count(l => l.StartsWith("mapping,", StringComparison.Ordinal)));

        // Filter with lowercase/padded operand: only matching mapping rows, connection rows stay.
        string outFiltered = Path.Combine(root, "filtered.csv");
        var (_, connFiltered, dataFiltered) = ModbusReportWriter.WriteReviewCsv(
            outFiltered, baseline, connections, new HashSet<string> { " d100 " });
        Assert.Equal(2, connFiltered);
        Assert.Equal(2, dataFiltered);
        string[] linesFiltered = Encoding.UTF8.GetString(File.ReadAllBytes(outFiltered)[3..])
            .Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(1 + connFiltered + dataFiltered, linesFiltered.Length);

        // Unmatched operand: connection rows are still written, zero mapping rows.
        string outNone = Path.Combine(root, "none.csv");
        var (_, connNone, dataNone) = ModbusReportWriter.WriteReviewCsv(
            outNone, baseline, connections, new HashSet<string> { "D9999" });
        Assert.Equal(2, connNone);
        Assert.Equal(0, dataNone);
        string[] linesNone = Encoding.UTF8.GetString(File.ReadAllBytes(outNone)[3..])
            .Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(1 + connNone + dataNone, linesNone.Length);
    }

    [Fact]
    public void WriteReviewCsv_EmptyLocalsSet_TreatedAsNoFilter_WritesAllMappingRows()
    {
        var rows = new List<byte>();
        AddRow(rows, true, "a", 1, 0, 2, "1000", 0, 1, "D100", [1, 1, 255, 0]);
        AddRow(rows, false, "b", 1, 0, 2, "1000", 0, 1, "D1000", [1, 1, 255, 0]);
        var config = BuildConfig(1);
        AddConnection(config, 2, 0x0A000001, 502, 1500, "", "A", [1, 0], rows);
        var connections = Resolved(config);

        string root = Path.Combine(Path.GetTempPath(), "modbus_locals_empty_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        string outPath = Path.Combine(root, "review.csv");
        var baseline = new ModbusBaseline("proj", outPath, "hcp", "cfg", new Dictionary<string, string>());

        // Caller omitted `locals`: the handler forwards an empty (non-null) set. It must not filter everything out.
        var (_, connectionRows, dataRows) = ModbusReportWriter.WriteReviewCsv(
            outPath, baseline, connections, new HashSet<string>());

        string text = Encoding.UTF8.GetString(File.ReadAllBytes(outPath)[3..]);
        string[] lines = text.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(1, connectionRows);
        Assert.Equal(2, dataRows);
        Assert.Equal(4, lines.Length); // header + connection row + 2 mapping rows
    }

    [Fact]
    public void EmptyCycle_NoUnresolved_AndBelowLimitOnTcp()
    {
        var rows = new List<byte>();
        AddRow(rows, true, "a", 1, 0, 2, "", 0, 1, "D10", [1, 1, 255, 0]);
        var config = BuildConfig(1);
        AddConnection(config, 1, 0x0A000001, 502, 1500, "", "A", [1, 0], rows);

        var findings = ModbusMappingValidator.Validate(Resolved(config), 1);
        Assert.DoesNotContain(findings, f => f.Code == "unresolved_polling_period");
        Assert.Contains(findings, f => f.Code == "cycle_below_review_limit" && f.Row == 1);
    }

    [Fact]
    public void Port0_NoCycleBelowAndNoRemoteWrite()
    {
        // selector 1 -> wire code 16 (holding-register write)
        var rows = new List<byte>();
        AddRow(rows, true, "a", 1, 0, 1, "20", 100, 10, "D10", [1, 1, 255, 0]);
        var config = BuildConfig(1);
        AddConnection(config, 1, 0x0A000001, 0, 1500, "", "A", [1, 0], rows);

        var findings = ModbusMappingValidator.Validate(Resolved(config), 1);
        Assert.DoesNotContain(findings, f => f.Code == "cycle_below_review_limit");
        Assert.DoesNotContain(findings, f => f.Code == "remote_write_overlap");
    }

    [Fact]
    public void EnableStatus_Tiers()
    {
        ModbusConnectionSnapshot Snapshot(int port, string enable) => new(
            1, "A", "10.0.0.1", port, 1500, enable, null, "hash", [1, 0], 0, []);

        Assert.Equal("not_configured", ModbusReportWriter.ResolveEnableStatus(Snapshot(0, "")));
        Assert.Equal("unconditional", ModbusReportWriter.ResolveEnableStatus(Snapshot(502, "")));
        Assert.Equal("device", ModbusReportWriter.ResolveEnableStatus(Snapshot(502, "M10")));
        Assert.Equal("unresolved", ModbusReportWriter.ResolveEnableStatus(Snapshot(502, "Symbol")));
    }

    [Fact]
    public void FunctionCode_TwoDigitFormat()
    {
        var rows = new List<byte>();
        AddRow(rows, true, "a", 1, 0, 1, "1000", 0, 1, "D10", [1, 1, 255, 0]);
        var config = BuildConfig(1);
        AddConnection(config, 1, 0x0A000001, 502, 1500, "", "A", [1, 0], rows);
        var connections = Resolved(config);

        string root = Path.Combine(Path.GetTempPath(), "modbus_fc_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        string outPath = Path.Combine(root, "review.csv");
        var baseline = new ModbusBaseline("proj", outPath, "hcp", "cfg", new Dictionary<string, string>());
        ModbusReportWriter.WriteReviewCsv(outPath, baseline, connections);

        string text = Encoding.UTF8.GetString(File.ReadAllBytes(outPath)[3..]);
        string[] lines = text.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal("16", lines[2].Split(',')[15]);
    }

    [Fact]
    public void Formula_EscapesLeadingSpace()
    {
        var rows = new List<byte>();
        AddRow(rows, true, " +1", 1, 0, 2, "1000", 0, 1, "D10", [1, 1, 255, 0]);
        var config = BuildConfig(1);
        AddConnection(config, 1, 0x0A000001, 502, 1500, "", "A", [1, 0], rows);
        var connections = Resolved(config);

        string root = Path.Combine(Path.GetTempPath(), "modbus_fx_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        string outPath = Path.Combine(root, "review.csv");
        var baseline = new ModbusBaseline("proj", outPath, "hcp", "cfg", new Dictionary<string, string>());
        ModbusReportWriter.WriteReviewCsv(outPath, baseline, connections);

        string text = Encoding.UTF8.GetString(File.ReadAllBytes(outPath)[3..]);
        Assert.Contains("' +1", text);
    }

    [Fact]
    public void ReviewSha_ChangesOnOperandOrRemote_UnchangedByFilter()
    {
        var rowsA = new List<byte>();
        AddRow(rowsA, true, "a", 1, 0, 2, "1000", 0, 1, "D10", [1, 1, 255, 0]);
        var configA = BuildConfig(1);
        AddConnection(configA, 1, 0x0A000001, 502, 1500, "", "A", [1, 0], rowsA);

        var rowsLocal = new List<byte>();
        AddRow(rowsLocal, true, "a", 1, 0, 2, "1000", 0, 1, "D11", [1, 1, 255, 0]);
        var configLocal = BuildConfig(1);
        AddConnection(configLocal, 1, 0x0A000001, 502, 1500, "", "A", [1, 0], rowsLocal);

        var rowsRemote = new List<byte>();
        AddRow(rowsRemote, true, "a", 1, 0, 2, "1000", 10, 1, "D10", [1, 1, 255, 0]);
        var configRemote = BuildConfig(1);
        AddConnection(configRemote, 1, 0x0A000001, 502, 1500, "", "A", [1, 0], rowsRemote);

        var baseline = new ModbusBaseline("proj", "cfg", "hcp", "cfg", new Dictionary<string, string>());
        var shaA = ModbusReportWriter.ComputeReviewSha256(baseline, Resolved(configA));
        var shaLocal = ModbusReportWriter.ComputeReviewSha256(baseline, Resolved(configLocal));
        var shaRemote = ModbusReportWriter.ComputeReviewSha256(baseline, Resolved(configRemote));

        Assert.NotEqual(shaA, shaLocal);
        Assert.NotEqual(shaA, shaRemote);
        Assert.Equal(shaA, ModbusReportWriter.ComputeReviewSha256(baseline, Resolved(configA)));
    }

    [Fact]
    public void RecordHash_ExcludesMarker()
    {
        var rows = new List<byte>();
        AddRow(rows, true, "x", 1, 0, 2, "1000", 0, 1, "D10", [1, 1, 255, 0]);
        var config = BuildConfig(1);
        AddConnection(config, 1, 0x0A000001, 502, 1500, "", "A", [1, 0], rows);

        var connections = ModbusTcpConfigReader.Parse(config.ToArray());
        var row = connections[0].Mappings[0];

        // Header 8B + connection count 2B + 23B marker; the record starts after the marker.
        Assert.Equal(8 + 2 + RowClass.Length, row.RecordOffset);

        var expected = new List<byte>();
        Text(expected, "x");
        U32(expected, 1);
        U32(expected, 0);
        U32(expected, 2);
        Text(expected, "1000");
        U32(expected, 0);
        U32(expected, 1);
        Text(expected, "D10");
        foreach (int t in new[] { 1, 1, 255, 0 }) U32(expected, t);
        Assert.Equal(ModbusTcpConfigReader.Sha256Hex(expected.ToArray()), row.RecordSha256);
    }

    [Fact]
    public void ConnectionOrdinal_OutOfRange_Throws()
    {
        var ex = Assert.Throws<ToolErrorException>(() => ModbusMappingValidator.ValidateConnectionOrdinal(3, 2));
        Assert.Equal(ModbusErrorCodes.InvalidArgument, ex.Code);
    }
}
