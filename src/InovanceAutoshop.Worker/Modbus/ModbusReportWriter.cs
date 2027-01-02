using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using InovanceAutoshop.Worker;

namespace InovanceAutoshop.Worker.Modbus;

/// <summary>Output-path validation and CSV/report serialization for Modbus review results.</summary>
public sealed record ModbusOutputCheck(bool Ok, string Code, string? Error, string FullPath, bool Exists);

public static class ModbusReportWriter
{
    public static readonly IReadOnlyList<string> ReviewColumns =
    [
        "record_kind", "config_sha256", "connection", "connection_name", "ip", "port", "timeout_ms",
        "enable_control", "enable_status", "connection_sha256", "mapping_count", "row", "mapping_name",
        "record_sha256", "station", "function_code", "direction", "length", "remote_start", "remote_end", "remote_unit",
        "local_start", "local_area", "local_first", "local_last", "local_unit", "local_status",
        "local_symbol", "local_type", "local_symbol_file", "local_address_raw", "array_index",
        "polling_mode", "polling_condition", "cycle_ms", "trigger_status", "trigger_symbol_file", "retries"
    ];

    private static readonly HashSet<int> WriteFunctions = [5, 6, 15, 16];

    /// <summary>
    /// Validates the review CSV output path. Unlike HmiOutputPolicy this tool never allows
    /// an inside-project output: the CSV must live outside the original source project.
    /// </summary>
    public static ModbusOutputCheck ValidateOutputPath(string? outputPath, string sourceRoot, bool overwrite)
    {
        string trimmed = (outputPath ?? "").Trim();
        if (trimmed.Length == 0)
        {
            return new ModbusOutputCheck(false, ModbusErrorCodes.InvalidArgument,
                "E_MODBUS_INVALID_ARGUMENT: outputPath is required.", "", false);
        }
        if (trimmed.StartsWith(@"\\?\") || trimmed.StartsWith(@"\\.\") || trimmed.StartsWith(@"\\") || trimmed.StartsWith("//"))
        {
            return new ModbusOutputCheck(false, ModbusErrorCodes.UnsupportedPath,
                $"E_MODBUS_UNSUPPORTED_PATH: UNC/device output paths are not supported: {trimmed}", trimmed, false);
        }
        foreach (char c in trimmed)
        {
            if (c is '\0' or '<' or '>' or '"' or '|' or '?' or '*')
            {
                return new ModbusOutputCheck(false, ModbusErrorCodes.InvalidArgument,
                    $"E_MODBUS_INVALID_ARGUMENT: outputPath contains invalid path characters: {trimmed}", trimmed, false);
            }
        }

        string full;
        try { full = Path.GetFullPath(trimmed); }
        catch (Exception ex)
        {
            return new ModbusOutputCheck(false, ModbusErrorCodes.InvalidArgument,
                $"E_MODBUS_INVALID_ARGUMENT: outputPath is not a valid path ({ex.Message}).", trimmed, false);
        }

        if (!string.Equals(Path.GetExtension(full), ".csv", StringComparison.OrdinalIgnoreCase))
        {
            return new ModbusOutputCheck(false, ModbusErrorCodes.InvalidArgument,
                $"E_MODBUS_INVALID_ARGUMENT: outputPath must have a .csv extension: {full}", full, false);
        }

        if (Directory.Exists(full))
        {
            return new ModbusOutputCheck(false, ModbusErrorCodes.OutputExists,
                $"E_MODBUS_OUTPUT_EXISTS: outputPath is an existing directory: {full}", full, true);
        }

        bool inside = !string.IsNullOrWhiteSpace(sourceRoot) &&
            (ProjectPaths.IsInside(full, sourceRoot) || PathEscapeRules.ResolvesInside(full, sourceRoot));
        if (inside)
        {
            return new ModbusOutputCheck(false, ModbusErrorCodes.OutputInsideSource,
                $"E_MODBUS_OUTPUT_INSIDE_SOURCE: outputPath must be outside the source project directory ({sourceRoot}): {full}", full, false);
        }

        bool exists = File.Exists(full);
        if (exists && !overwrite)
        {
            return new ModbusOutputCheck(false, ModbusErrorCodes.OutputExists,
                $"E_MODBUS_OUTPUT_EXISTS: output file already exists: {full}. Pass overwrite=true to replace it.", full, true);
        }

        return new ModbusOutputCheck(true, "OK", null, full, exists);
    }

    /// <summary>Writes the review CSV (UTF-8 BOM, RFC4180 quoting, formula-injection escape).</summary>
    public static (string OutputSha256, int ConnectionRows, int DataRows) WriteReviewCsv(
        string fullPath,
        ModbusBaseline baseline,
        IReadOnlyList<ModbusConnectionSnapshot> connections,
        IReadOnlySet<string>? locals = null)
    {
        // No filter and an empty filter mean the same thing: write every mapping row.
        // Passing a non-null empty set here would match nothing and silently drop all mapping rows.
        if (locals is { Count: 0 }) locals = null;

        var lines = new List<string> { Join(ReviewColumns.Select(EscapeCsvCell)) };
        int connectionRows = 0;
        int dataRows = 0;

        foreach (var conn in connections)
        {
            lines.Add(Join(BuildConnectionRow(baseline, conn)));
            connectionRows++;
            foreach (var row in conn.Mappings)
            {
                bool match = locals is null || locals.Any(k =>
                    string.Equals(k.Trim(), row.LocalStart.Trim(), StringComparison.OrdinalIgnoreCase));
                if (!match) continue;
                lines.Add(Join(BuildMappingRow(baseline, conn, row)));
                dataRows++;
            }
        }

        string? directory = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrWhiteSpace(directory)) Directory.CreateDirectory(directory);

        byte[] bom = [0xEF, 0xBB, 0xBF];
        byte[] body = Encoding.UTF8.GetBytes(string.Join("\r\n", lines) + "\r\n");
        using (var fs = File.Open(fullPath, FileMode.Create, FileAccess.Write))
        {
            fs.Write(bom, 0, bom.Length);
            fs.Write(body, 0, body.Length);
        }

        string sha;
        using (var sha256 = SHA256.Create())
        {
            using var stream = File.OpenRead(fullPath);
            sha = Convert.ToHexString(sha256.ComputeHash(stream)).ToLowerInvariant();
        }
        return (sha, connectionRows, dataRows);
    }

    /// <summary>
    /// Stable review summary hash over baseline and the complete unresolved connection/mapping list.
    /// Computed before any connection/local filtering so a changed operand or remote span shifts the digest.
    /// </summary>
    public static string ComputeReviewSha256(ModbusBaseline baseline, IReadOnlyList<ModbusConnectionSnapshot> connections)
    {
        var summary = new
        {
            schema = 1,
            kind = "modbus_tcp_review",
            project = baseline.Project,
            configPath = baseline.ConfigPath,
            hcpSha256 = baseline.HcpSha256,
            configSha256 = baseline.ConfigSha256,
            connections = connections.Select(c => new
            {
                c.Ordinal,
                c.Name,
                c.Ip,
                c.Port,
                c.TimeoutMs,
                c.EnableControl,
                c.ConnectionSha256,
                c.OriginalMappingCount,
                mappings = c.Mappings.Select(m => new
                {
                    m.Row,
                    m.Name,
                    m.Station,
                    m.TriggerMode,
                    m.FunctionCode,
                    m.FunctionSelector,
                    m.Condition,
                    m.RemoteStart,
                    m.Length,
                    m.LocalStart,
                    localArea = m.LocalRange?.Area,
                    localFirst = m.LocalRange?.Start,
                    localLast = m.LocalRange?.End,
                    localUnit = m.LocalRange?.Unit,
                    m.Retries,
                    m.RecordSha256
                })
            })
        };

        byte[] json = JsonSerializer.SerializeToUtf8Bytes(summary, new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            WriteIndented = false
        });
        return Convert.ToHexString(SHA256.HashData(json)).ToLowerInvariant();
    }

    private static List<string> BuildConnectionRow(ModbusBaseline baseline, ModbusConnectionSnapshot conn)
    {
        var row = new List<string>(ReviewColumns.Count)
        {
            "connection", baseline.ConfigSha256, conn.Ordinal.ToString(CultureInfo.InvariantCulture), conn.Name,
            conn.Ip, conn.Port.ToString(CultureInfo.InvariantCulture), conn.TimeoutMs.ToString(CultureInfo.InvariantCulture),
            conn.EnableControl, ResolveEnableStatus(conn), conn.ConnectionSha256,
            conn.OriginalMappingCount.ToString(CultureInfo.InvariantCulture)
        };
        // Pad the unmapped trailing columns so every connection row matches ReviewColumns.Count
        // (previously 37 cells vs 38 header columns; caught by the row-width contract test).
        while (row.Count < ReviewColumns.Count) row.Add("");
        return row;
    }

    /// <summary>
    /// enable_status for the no-symbol-binding milestone: port 0 not_configured; empty control unconditional;
    /// direct M bit device; any other named control unresolved.
    /// </summary>
    internal static string ResolveEnableStatus(ModbusConnectionSnapshot conn)
    {
        if (conn.Port == 0) return "not_configured";
        if (string.IsNullOrWhiteSpace(conn.EnableControl)) return "unconditional";
        return ModbusAddressParser.IsResolvedEnableControl(conn.EnableControl) ? "device" : "unresolved";
    }

    private static List<string> BuildMappingRow(
        ModbusBaseline baseline,
        ModbusConnectionSnapshot conn,
        ModbusMappingRecord row)
    {
        bool write = row.FunctionCode is not null && WriteFunctions.Contains(row.FunctionCode.Value);
        string direction = write ? "write" : "read";
        string remoteUnit = row.FunctionCode is not null && ModbusTcpConfigReader.BitFunctions.Contains(row.FunctionCode.Value)
            ? "bit" : "register";
        string localStatus = row.LocalRange is not null ? "device" : "unresolved";
        string pollingMode = row.TriggerMode == 0 ? "cyclic" : "triggered";
        string cycleMs = "";
        string triggerStatus = "";
        if (row.TriggerMode == 0 && ModbusAddressParser.TryParseCycleMs(row.Condition, out int cycle))
        {
            cycleMs = cycle.ToString(CultureInfo.InvariantCulture);
        }
        else if (row.TriggerMode == 1)
        {
            triggerStatus = ModbusAddressParser.IsResolvedTriggerOperand(row.Condition) ? "resolved" : "unresolved";
        }

        return
        [
            "mapping", baseline.ConfigSha256, conn.Ordinal.ToString(CultureInfo.InvariantCulture), conn.Name,
            conn.Ip, conn.Port.ToString(CultureInfo.InvariantCulture), conn.TimeoutMs.ToString(CultureInfo.InvariantCulture),
            conn.EnableControl, ResolveEnableStatus(conn), conn.ConnectionSha256, conn.OriginalMappingCount.ToString(CultureInfo.InvariantCulture),
            row.Row.ToString(CultureInfo.InvariantCulture), row.Name, row.RecordSha256,
            row.Station.ToString(CultureInfo.InvariantCulture),
            row.FunctionCode?.ToString("00", CultureInfo.InvariantCulture) ?? "",
            direction, row.Length.ToString(CultureInfo.InvariantCulture),
            row.RemoteStart.ToString(CultureInfo.InvariantCulture),
            (row.RemoteStart + row.Length - 1).ToString(CultureInfo.InvariantCulture), remoteUnit,
            row.LocalStart, row.LocalRange?.Area ?? "",
            row.LocalRange?.Start.ToString(CultureInfo.InvariantCulture) ?? "",
            row.LocalRange?.End.ToString(CultureInfo.InvariantCulture) ?? "",
            row.LocalRange?.Unit ?? "", localStatus,
            row.LocalSymbol ?? "", "", "", "", "",
            pollingMode, row.Condition, cycleMs, triggerStatus, "",
            row.Retries.ToString(CultureInfo.InvariantCulture)
        ];
    }

    private static string Join(IEnumerable<string> cells) =>
        string.Join(",", cells.Select(EscapeCsvCell));

    internal static string EscapeCsvCell(string cell)
    {
        if (string.IsNullOrEmpty(cell)) return "";
        string value = cell;
        char first = value[0];
        bool leadingControl = first is '\t' or '\r' or '\n';
        string stripped = value.TrimStart();
        bool leadingFormula = !leadingControl && stripped.Length > 0 &&
            stripped[0] is '=' or '+' or '-' or '@';
        if (leadingControl || leadingFormula)
        {
            value = "'" + value;
        }
        if (value.Contains(',') || value.Contains('"') || value.Contains('\r') || value.Contains('\n'))
        {
            value = "\"" + value.Replace("\"", "\"\"") + "\"";
        }
        return value;
    }
}
