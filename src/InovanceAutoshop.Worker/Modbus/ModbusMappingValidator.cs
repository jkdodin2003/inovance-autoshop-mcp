using System.Collections.Generic;
using System.Linq;

namespace InovanceAutoshop.Worker.Modbus;

/// <summary>
/// Read-only review rules for parsed Modbus mappings. Only direct D/M operands are
/// resolved; everything else is reported as unresolved rather than guessed.
/// </summary>
public static class ModbusMappingValidator
{
    private static readonly HashSet<int> WriteFunctions = [5, 6, 15, 16];

    /// <summary>
    /// Fills the direct-operand local ranges (and keeps unresolved operands null).
    /// </summary>
    public static List<ModbusConnectionSnapshot> ResolveDirectOperands(
        IReadOnlyList<ModbusConnectionSnapshot> connections)
    {
        var result = new List<ModbusConnectionSnapshot>(connections.Count);
        foreach (var conn in connections)
        {
            var resolved = new List<ModbusMappingRecord>(conn.Mappings.Count);
            foreach (var row in conn.Mappings)
            {
                var range = ModbusAddressParser.TryParseLocalRange(row.LocalStart);
                resolved.Add(row with { LocalRange = range });
            }

            result.Add(conn with { Mappings = resolved });
        }
        return result;
    }

    /// <summary>Validates the 1-based connection ordinal filter against the parsed connection count.</summary>
    public static void ValidateConnectionOrdinal(int? connectionFilter, int connectionCount)
    {
        if (connectionFilter.HasValue && (connectionFilter.Value < 1 || connectionFilter.Value > connectionCount))
        {
            throw new ToolErrorException(ModbusErrorCodes.InvalidArgument,
                $"E_MODBUS_INVALID_ARGUMENT: connection {connectionFilter.Value} is out of range (1..{connectionCount}).");
        }
    }

    /// <summary>Builds the finding list for the resolved connection list.</summary>
    public static List<ModbusFinding> Validate(
        IReadOnlyList<ModbusConnectionSnapshot> connections,
        int? minCycleMs)
    {
        var findings = new List<ModbusFinding>();

        FindDuplicateEndpoints(connections, findings);
        FindDuplicateConnectionIds(connections, findings);

        foreach (var conn in connections)
        {
            if (!ModbusAddressParser.IsResolvedEnableControl(conn.EnableControl))
            {
                findings.Add(new ModbusFinding(
                    "unresolved_enable", "warning", conn.Ordinal, null, conn.EnableControl,
                    $"Connection enable control '{conn.EnableControl}' is not a direct M bit or empty; symbol binding was not resolved.",
                    new Dictionary<string, object> { ["connection"] = conn.Ordinal, ["enableControl"] = conn.EnableControl }));
            }

            foreach (var row in conn.Mappings)
            {
                ValidateRow(conn, row, minCycleMs, findings);
            }
        }

        FindLocalOverlaps(connections, findings);
        FindRemoteWriteOverlaps(connections, findings);
        return findings;
    }

    private static void ValidateRow(
        ModbusConnectionSnapshot conn,
        ModbusMappingRecord row,
        int? minCycleMs,
        List<ModbusFinding> findings)
    {
        if (row.FunctionCode is null)
        {
            findings.Add(new ModbusFinding(
                "function_code_unmapped", "warning", conn.Ordinal, row.Row, row.LocalStart,
                $"Function selector {row.FunctionSelector} does not map to a known wire Modbus function code.",
                new Dictionary<string, object> { ["connection"] = conn.Ordinal, ["row"] = row.Row, ["selector"] = row.FunctionSelector }));
        }
        else if (ModbusTcpConfigReader.LengthLimits.TryGetValue(row.FunctionCode.Value, out int max) && row.Length > max)
        {
            findings.Add(new ModbusFinding(
                "invalid_length", "error", conn.Ordinal, row.Row, row.LocalStart,
                $"Length {row.Length} exceeds the maximum {max} for function code {row.FunctionCode.Value}.",
                new Dictionary<string, object> { ["connection"] = conn.Ordinal, ["row"] = row.Row, ["functionCode"] = row.FunctionCode.Value, ["length"] = row.Length, ["maxLength"] = max }));
        }

        if (row.LocalRange is null)
        {
            findings.Add(new ModbusFinding(
                "unresolved_local_range", "warning", conn.Ordinal, row.Row, row.LocalStart,
                $"Local operand '{row.LocalStart}' could not be resolved to a direct D/M range; symbol/struct/array binding is not verified.",
                new Dictionary<string, object> { ["connection"] = conn.Ordinal, ["row"] = row.Row, ["localStart"] = row.LocalStart }));
        }

        if (row.TriggerMode == 1)
        {
            if (!ModbusAddressParser.IsResolvedTriggerOperand(row.Condition))
            {
                findings.Add(new ModbusFinding(
                    "unresolved_trigger", "warning", conn.Ordinal, row.Row, row.Condition,
                    $"Trigger condition '{row.Condition}' is not a direct M bit or D bit event operand.",
                    new Dictionary<string, object> { ["connection"] = conn.Ordinal, ["row"] = row.Row, ["condition"] = row.Condition }));
            }
        }
        else
        {
            if (!ModbusAddressParser.TryParseCycleMs(row.Condition, out int cycleMs))
            {
                findings.Add(new ModbusFinding(
                    "unresolved_polling_period", "warning", conn.Ordinal, row.Row, row.Condition,
                    $"Cyclic polling condition '{row.Condition}' is not a plain millisecond period.",
                    new Dictionary<string, object> { ["connection"] = conn.Ordinal, ["row"] = row.Row, ["condition"] = row.Condition }));
            }
            else if (conn.Port != 0 && minCycleMs.HasValue && cycleMs < minCycleMs.Value)
            {
                findings.Add(new ModbusFinding(
                    "cycle_below_review_limit", "warning", conn.Ordinal, row.Row, row.Condition,
                    $"Polling cycle {cycleMs} ms is below the review limit of {minCycleMs.Value} ms.",
                    new Dictionary<string, object> { ["connection"] = conn.Ordinal, ["row"] = row.Row, ["cycleMs"] = cycleMs, ["minCycleMs"] = minCycleMs.Value }));
            }
        }
    }

    private static void FindDuplicateEndpoints(
        IReadOnlyList<ModbusConnectionSnapshot> connections,
        List<ModbusFinding> findings)
    {
        var groups = connections
            .Where(c => c.Port != 0)
            .GroupBy(c => (c.Ip, c.Port))
            .Where(g => g.Count() > 1);
        foreach (var group in groups)
        {
            var names = group.Select(c => c.Name).Distinct().ToList();
            findings.Add(new ModbusFinding(
                "duplicate_endpoint", "error", null, null, null,
                $"Duplicate endpoint {group.Key.Ip}:{group.Key.Port} used by connections {string.Join(", ", group.Select(c => c.Ordinal))}.",
                new Dictionary<string, object>
                {
                    ["names"] = names.ToArray(), ["ip"] = group.Key.Ip, ["port"] = group.Key.Port,
                    ["connections"] = group.Select(c => c.Ordinal).ToArray()
                }));
        }
    }

    private static void FindDuplicateConnectionIds(
        IReadOnlyList<ModbusConnectionSnapshot> connections,
        List<ModbusFinding> findings)
    {
        var groups = connections
            .Where(c => c.Port != 0 && c.NativeTail.Count > 0)
            .GroupBy(c => c.NativeTail[0])
            .Where(g => g.Count() > 1);
        foreach (var group in groups)
        {
            findings.Add(new ModbusFinding(
                "duplicate_connection_id", "error", null, null, null,
                $"Internal connection id {group.Key} is shared by connections {string.Join(", ", group.Select(c => c.Ordinal))}; reopening or compiling may collapse entries.",
                new Dictionary<string, object>
                {
                    ["nativeId"] = group.Key,
                    ["connections"] = group.Select(c => c.Ordinal).ToArray()
                }));
        }
    }

    private static void FindLocalOverlaps(
        IReadOnlyList<ModbusConnectionSnapshot> connections,
        List<ModbusFinding> findings)
    {
        var rows = connections
            .SelectMany(c => c.Mappings.Where(m => m.LocalRange is not null)
                .Select(m => (c.Ordinal, m, Range: m.LocalRange!)))
            .GroupBy(x => x.Range.Area);

        foreach (var area in rows)
        {
            var ordered = area.OrderBy(x => x.Range.Start).ToList();
            var members = new List<(int Ordinal, int Row, long Start, long End)>();
            long lastEnd = -1;
            foreach (var entry in ordered)
            {
                if (entry.Range.Start > lastEnd && members.Count > 1)
                {
                    EmitLocalOverlap(area.Key, members, findings);
                    members.Clear();
                }
                members.Add((entry.Ordinal, entry.m.Row, entry.Range.Start, entry.Range.End));
                lastEnd = System.Math.Max(lastEnd, entry.Range.End);
            }
            if (members.Count > 1) EmitLocalOverlap(area.Key, members, findings);
        }
    }

    private static void EmitLocalOverlap(
        string area,
        List<(int Ordinal, int Row, long Start, long End)> members,
        List<ModbusFinding> findings)
    {
        findings.Add(new ModbusFinding(
            "local_range_overlap", "error", members[0].Ordinal, members[0].Row, null,
            $"Local {area} bit ranges overlap between mappings: {string.Join(", ", members.Select(m => $"connection {m.Ordinal} row {m.Row} [{m.Start}..{m.End}]"))}.",
            new Dictionary<string, object>
            {
                ["area"] = area,
                ["members"] = members.Select(m => new { connection = m.Ordinal, row = m.Row, start = m.Start, end = m.End }).ToArray()
            }));
    }

    private static void FindRemoteWriteOverlaps(
        IReadOnlyList<ModbusConnectionSnapshot> connections,
        List<ModbusFinding> findings)
    {
        var writes = connections
            .SelectMany(c => c.Mappings.Where(m => c.Port != 0 && m.FunctionCode is not null && WriteFunctions.Contains(m.FunctionCode.Value))
                .Select(m => (c, m, Unit: ModbusTcpConfigReader.BitFunctions.Contains(m.FunctionCode!.Value) ? "coil" : "holding_register")))
            .GroupBy(x => (x.c.Ip, x.c.Port, x.m.Station, x.Unit));

        foreach (var group in writes)
        {
            var ordered = group.OrderBy(x => x.m.RemoteStart).ToList();
            var members = new List<(int Ordinal, int Row, long Start, long End, string Unit)>();
            long lastEnd = -1;
            foreach (var entry in ordered)
            {
                long end = entry.m.RemoteStart + entry.m.Length - 1;
                if (entry.m.RemoteStart > lastEnd && members.Count > 1)
                {
                    EmitRemoteOverlap(group.Key, members, findings);
                    members.Clear();
                }
                members.Add((entry.c.Ordinal, entry.m.Row, entry.m.RemoteStart, end, entry.Unit));
                lastEnd = System.Math.Max(lastEnd, end);
            }
            if (members.Count > 1) EmitRemoteOverlap(group.Key, members, findings);
        }
    }

    private static void EmitRemoteOverlap(
        (string Ip, int Port, int Station, string Unit) key,
        List<(int Ordinal, int Row, long Start, long End, string Unit)> members,
        List<ModbusFinding> findings)
    {
        findings.Add(new ModbusFinding(
            "remote_write_overlap", "error", members[0].Ordinal, members[0].Row, null,
            $"Remote {key.Unit} write ranges overlap on {key.Ip}:{key.Port} station {key.Station}: {string.Join(", ", members.Select(m => $"connection {m.Ordinal} row {m.Row} [{m.Start}..{m.End}]"))}.",
            new Dictionary<string, object>
            {
                ["ip"] = key.Ip, ["port"] = key.Port, ["station"] = key.Station, ["unit"] = key.Unit,
                ["members"] = members.Select(m => new { connection = m.Ordinal, row = m.Row, start = m.Start, end = m.End }).ToArray()
            }));
    }
}
