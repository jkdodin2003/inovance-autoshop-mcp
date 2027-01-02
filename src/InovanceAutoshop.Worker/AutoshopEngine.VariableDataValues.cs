using System.Text;
using System.Text.Json;

namespace InovanceAutoshop.Worker;

public sealed partial class AutoshopEngine
{
    private sealed class VariableDataCsvLine
    {
        public string Text { get; set; } = "";
        public string Ending { get; set; } = "";
    }

    private sealed class VariableDataCsvDocument
    {
        public required string TableName { get; init; }
        public required string CsvPath { get; init; }
        public required byte[] OriginalBytes { get; init; }
        public required bool HasBom { get; init; }
        public required List<VariableDataCsvLine> Lines { get; init; }
        public int CheckPosition { get; set; } = -1;
        public Dictionary<string, int> RowIndexByName { get; } = new(StringComparer.Ordinal);
    }

    private static readonly HashSet<string> VariableDataCsvMetaRows = new(StringComparer.OrdinalIgnoreCase)
    {
        "vertion", "checkposition", "FullName", "_var_begin"
    };

    private object HandleReadVariableDataValues(JsonElement args)
    {
        string projectPath = RequireStr(args, "projectPath");
        string tableName = NormalizeVariableTableName(RequireStr(args, "tableName"));

        ProjectWorkspaceContext ws = HcppContainer.ResolveWorkspace(projectPath, isCreate: false);
        VariableDataCsvDocument doc = LoadVariableDataCsv(ws.ProjectDir, tableName);

        List<string>? requestedNames = null;
        if (args.TryGetProperty("names", out JsonElement namesElem) && namesElem.ValueKind != JsonValueKind.Null)
        {
            if (namesElem.ValueKind != JsonValueKind.Array)
                throw new ArgumentException("'names' must be an array of variable names.");
            requestedNames = namesElem.EnumerateArray().Select(e => e.GetString() ?? "").ToList();
            foreach (string n in requestedNames)
            {
                if (string.IsNullOrWhiteSpace(n))
                    throw new ArgumentException("'names' cannot contain an empty variable name.");
                if (!doc.RowIndexByName.ContainsKey(n))
                    throw new InvalidOperationException($"Variable '{n}' was not found in table '{tableName}' ({doc.CsvPath}).");
            }
        }

        var rows = new List<object>();
        if (requestedNames != null)
        {
            foreach (string name in requestedNames)
                rows.Add(BuildVariableDataRow(doc, name, doc.RowIndexByName[name]));
        }
        else
        {
            foreach (var kv in doc.RowIndexByName.OrderBy(k => k.Value))
                rows.Add(BuildVariableDataRow(doc, kv.Key, kv.Value));
        }

        return new
        {
            ok = true,
            tableName,
            csvPath = doc.CsvPath,
            checkPosition = doc.CheckPosition,
            count = rows.Count,
            items = rows
        };
    }

    private object HandleUpsertVariableDataValues(JsonElement args)
    {
        string projectPath = RequireStr(args, "projectPath");
        string tableName = NormalizeVariableTableName(RequireStr(args, "tableName"));
        bool? packOverride = GetNullableBool(args, "packHcpp");
        if (!args.TryGetProperty("items", out JsonElement itemsElem) || itemsElem.ValueKind != JsonValueKind.Array)
            throw new ArgumentException("'items' array is required.");

        ProjectWorkspaceContext ws = HcppContainer.ResolveWorkspace(projectPath, isCreate: false, packHcppOverride: packOverride);
        VariableDataCsvDocument doc = LoadVariableDataCsv(ws.ProjectDir, tableName);

        var targets = new List<(string Name, int RowIndex, Dictionary<int, string> Values)>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (JsonElement item in itemsElem.EnumerateArray())
        {
            string name = RequireStr(item, "name");
            if (!seen.Add(name))
                throw new ArgumentException($"Variable '{name}' appears more than once in 'items'.");
            if (!doc.RowIndexByName.TryGetValue(name, out int rowIndex))
                throw new InvalidOperationException($"Variable '{name}' was not found in table '{tableName}' ({doc.CsvPath}).");

            var values = new Dictionary<int, string>();
            for (int col = 1; col <= 4; col++)
            {
                string prop = "value" + col;
                if (!item.TryGetProperty(prop, out JsonElement valueElem))
                    continue;
                string value = valueElem.ValueKind switch
                {
                    JsonValueKind.Null => "",
                    JsonValueKind.String => valueElem.GetString() ?? "",
                    JsonValueKind.Number => valueElem.GetRawText(),
                    JsonValueKind.True => "ON",
                    JsonValueKind.False => "OFF",
                    _ => throw new ArgumentException($"'{prop}' for variable '{name}' must be a string, number, boolean, or null.")
                };
                if (value.IndexOfAny(['\t', '\r', '\n']) >= 0)
                    throw new ArgumentException($"'{prop}' for variable '{name}' contains a tab or newline.");
                values[col] = value;
            }
            if (values.Count == 0)
                throw new ArgumentException($"Variable '{name}' must specify at least one of value1, value2, value3, value4.");

            targets.Add((name, rowIndex, values));
        }

        if (targets.Count == 0)
            throw new ArgumentException("'items' array cannot be empty.");

        var resultItems = new List<object>();
        var expectedValues = new List<(string Name, int RowIndex, string[] Values)>();
        foreach (var target in targets)
        {
            VariableDataCsvLine line = doc.Lines[target.RowIndex];
            string[] parts = line.Text.Split('\t');
            if (parts.Length < 5)
                throw new InvalidDataException($"Malformed variable row for '{target.Name}' in '{doc.CsvPath}' (expected at least 5 tab-separated fields).");

            string[] before = [parts[1], parts[2], parts[3], parts[4]];
            string[] after = (string[])before.Clone();
            foreach (var kv in target.Values)
                after[kv.Key - 1] = kv.Value;
            for (int i = 0; i < 4; i++)
                parts[i + 1] = after[i];
            line.Text = string.Join("\t", parts);

            resultItems.Add(new
            {
                name = target.Name,
                lineNumber = target.RowIndex + 1,
                before = new { value1 = before[0], value2 = before[1], value3 = before[2], value4 = before[3] },
                after = new { value1 = after[0], value2 = after[1], value3 = after[2], value4 = after[3] }
            });
            expectedValues.Add((target.Name, target.RowIndex, after));
        }

        byte[] newBytes = SerializeVariableDataCsv(doc);
        string dir = Path.GetDirectoryName(doc.CsvPath)!;
        string tmpPath = Path.Combine(dir, "." + Path.GetFileName(doc.CsvPath) + ".tmp_" + Guid.NewGuid().ToString("N"));
        bool writeAttempted = false;
        bool writeSucceeded = false;
        try
        {
            writeAttempted = true;
            File.WriteAllBytes(tmpPath, newBytes);
            File.Move(tmpPath, doc.CsvPath, overwrite: true);
            writeSucceeded = true;

            byte[] verifyBytes = File.ReadAllBytes(doc.CsvPath);
            if (!verifyBytes.AsSpan().SequenceEqual(newBytes))
                throw new IOException($"Read-back verification failed for '{doc.CsvPath}' (file bytes differ after write).");

            VariableDataCsvDocument verifyDoc = LoadVariableDataCsv(ws.ProjectDir, tableName);
            foreach (var exp in expectedValues)
            {
                string[] parts = verifyDoc.Lines[exp.RowIndex].Text.Split('\t');
                if (parts.Length < 5 ||
                    parts[1] != exp.Values[0] || parts[2] != exp.Values[1] ||
                    parts[3] != exp.Values[2] || parts[4] != exp.Values[3])
                    throw new IOException($"Read-back verification failed for variable '{exp.Name}' in '{doc.CsvPath}'.");
            }

            HcppPackSummary? packed;
            try
            {
                packed = ws.CommitIfNeeded();
            }
            catch
            {
                File.WriteAllBytes(doc.CsvPath, doc.OriginalBytes);
                writeSucceeded = false;
                throw;
            }

            return new
            {
                ok = true,
                tableName,
                csvPath = doc.CsvPath,
                checkPosition = doc.CheckPosition,
                updatedCount = resultItems.Count,
                readBackVerified = true,
                hcppPath = packed?.HcppPath,
                hcppSize = packed?.FileSize,
                items = resultItems
            };
        }
        catch
        {
            if (writeAttempted && writeSucceeded)
            {
                try { File.WriteAllBytes(doc.CsvPath, doc.OriginalBytes); } catch { }
            }
            throw;
        }
        finally
        {
            try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
        }
    }

    private static string NormalizeVariableTableName(string rawTableName)
    {
        string name = (rawTableName ?? "").Trim();
        if (name.EndsWith(".csv", StringComparison.OrdinalIgnoreCase))
            name = name[..^4];
        if (string.IsNullOrWhiteSpace(name))
            throw new ArgumentException("Variable table name cannot be empty.");
        if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            name.Contains('/') || name.Contains('\\') || name.Contains("..") ||
            !string.Equals(Path.GetFileName(name), name, StringComparison.Ordinal))
            throw new ArgumentException($"Invalid variable table name '{rawTableName}'.");
        return name;
    }

    private static VariableDataCsvDocument LoadVariableDataCsv(string projectDir, string tableName)
    {
        string csvPath = Path.Combine(projectDir, tableName + ".csv");
        if (!File.Exists(csvPath))
        {
            string[] available = Directory.EnumerateFiles(projectDir, "*.csv", SearchOption.TopDirectoryOnly)
                .Select(Path.GetFileNameWithoutExtension)
                .Where(n => !string.IsNullOrWhiteSpace(n))
                .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
                .ToArray()!;
            throw new FileNotFoundException(
                $"Internal variable-table cache '{tableName}.csv' was not found in '{projectDir}'. " +
                $"Available CSV tables: {string.Join(", ", available)}", csvPath);
        }

        byte[] raw = File.ReadAllBytes(csvPath);
        if (raw.Length < 2 || raw[0] != 0xFF || raw[1] != 0xFE)
            throw new InvalidDataException($"Unsupported encoding in '{csvPath}': expected UTF-16LE with BOM (AutoShop internal variable-table cache).");

        string body = Encoding.Unicode.GetString(raw, 2, raw.Length - 2);
        var lines = new List<VariableDataCsvLine>();
        int pos = 0;
        while (pos < body.Length)
        {
            int nl = body.IndexOf('\n', pos);
            if (nl < 0)
            {
                lines.Add(new VariableDataCsvLine { Text = body[pos..], Ending = "" });
                break;
            }
            if (nl > pos && body[nl - 1] == '\r')
            {
                lines.Add(new VariableDataCsvLine { Text = body[pos..(nl - 1)], Ending = "\r\n" });
            }
            else
            {
                lines.Add(new VariableDataCsvLine { Text = body[pos..nl], Ending = "\n" });
            }
            pos = nl + 1;
        }
        if (body.EndsWith('\n'))
            lines.Add(new VariableDataCsvLine { Text = "", Ending = "" });

        var doc = new VariableDataCsvDocument
        {
            TableName = tableName,
            CsvPath = csvPath,
            OriginalBytes = raw,
            HasBom = true,
            Lines = lines
        };

        bool sawHeader = false;
        for (int i = 0; i < lines.Count; i++)
        {
            string text = lines[i].Text;
            if (text.StartsWith("checkposition\t", StringComparison.OrdinalIgnoreCase))
            {
                if (int.TryParse(text["checkposition\t".Length..].Trim(), out int cp))
                    doc.CheckPosition = cp;
                continue;
            }
            if (text.StartsWith("FullName\t", StringComparison.OrdinalIgnoreCase))
            {
                string[] header = text.Split('\t');
                if (header.Length < 5 ||
                    !string.Equals(header[1], "Vaule1", StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(header[2], "value2", StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(header[3], "value3", StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(header[4], "value4", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException($"Unsupported variable-table cache header in '{csvPath}'.");
                sawHeader = true;
                continue;
            }

            string[] parts = text.Split('\t');
            if (parts.Length < 5 || string.IsNullOrEmpty(parts[0]) || VariableDataCsvMetaRows.Contains(parts[0]))
                continue;
            if (doc.RowIndexByName.ContainsKey(parts[0]))
                throw new InvalidDataException($"Duplicate variable row '{parts[0]}' in '{csvPath}'.");
            doc.RowIndexByName[parts[0]] = i;
        }

        if (!sawHeader)
            throw new InvalidDataException($"Missing 'FullName' header in '{csvPath}'.");
        return doc;
    }

    private static byte[] SerializeVariableDataCsv(VariableDataCsvDocument doc)
    {
        var sb = new StringBuilder(doc.OriginalBytes.Length / 2 + 64);
        foreach (VariableDataCsvLine line in doc.Lines)
        {
            sb.Append(line.Text);
            sb.Append(line.Ending);
        }
        byte[] bodyBytes = Encoding.Unicode.GetBytes(sb.ToString());
        byte[] output = new byte[bodyBytes.Length + (doc.HasBom ? 2 : 0)];
        int offset = 0;
        if (doc.HasBom)
        {
            output[0] = 0xFF;
            output[1] = 0xFE;
            offset = 2;
        }
        Buffer.BlockCopy(bodyBytes, 0, output, offset, bodyBytes.Length);
        return output;
    }

    private static object BuildVariableDataRow(VariableDataCsvDocument doc, string name, int lineIndex)
    {
        string[] parts = doc.Lines[lineIndex].Text.Split('\t');
        return new
        {
            name,
            lineNumber = lineIndex + 1,
            value1 = parts.Length > 1 ? parts[1] : "",
            value2 = parts.Length > 2 ? parts[2] : "",
            value3 = parts.Length > 3 ? parts[3] : "",
            value4 = parts.Length > 4 ? parts[4] : ""
        };
    }
}
