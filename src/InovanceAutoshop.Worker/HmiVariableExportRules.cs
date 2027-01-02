using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace InovanceAutoshop.Worker;

public sealed record HmiTypeSpec(string BaseType, int[] Dimensions, bool Valid)
{
    public bool IsArray => Dimensions.Length > 0;
    public int ArrayLen
    {
        get
        {
            if (Dimensions.Length == 0) return 1;
            long p = 1;
            foreach (int d in Dimensions) p *= d;
            return p > int.MaxValue ? int.MaxValue : (int)p;
        }
    }
}

public sealed record HmiCsvRow(string Name, string DataType, string Length, string Address, string Comment);

// Pure, managed rules for AutoShop's native "导出为HMI变量" CSV format (protocol-specific header).
// Kept free of native interop so they can be unit-tested without AutoShop installed.
public static class HmiVariableExportRules
{
    public const string HeaderType = "#变量导出文件（汇川）";
    public const string ColumnRow = "名称,连接,数据类型,长度,数组计数,地址,采集周期,采集模式,上限,下限,初始值,注释,变量组Id";

    public static readonly string[] ColumnDocLines =
    {
        "#列A:名称",
        "#列B:连接（如果为空，则是内部连接）",
        "#列C:数据类型（取决于连接，有以下几种类型：Int16 、UInt16、Int32、UInt32、Float、Double、Bool、String、WString、DateTime，类型区分大小写。）",
        "#列D:长度",
        "#列E:数组计数",
        "#列F:地址（取决于连接，寄存器名和数字之间的空格不能缺少。）",
        "#列G:采集周期",
        "#列H:采集模式（=根据命令1=循环使用（默认值）2=循环连续）",
        "#列I:上限",
        "#列J:下限",
        "#列K:初始值（初始值类型取决于变量数据类型）",
        "#列L:注释",
        "#列M:变量组Id"
    };

    public static HmiTypeSpec ParseTypeSpec(string? typeStr)
    {
        string t = (typeStr ?? "").Trim();
        if (t.Length == 0) return new HmiTypeSpec(t, Array.Empty<int>(), false);
        var dims = new List<int>();
        int end = t.Length;
        while (end > 0 && t[end - 1] == ']')
        {
            int open = t.LastIndexOf('[', end - 1);
            if (open < 0) return new HmiTypeSpec(typeStr ?? t, Array.Empty<int>(), false);
            string inner = t.Substring(open + 1, end - open - 2);
            var parts = inner.Split(',');
            var cur = new List<int>(parts.Length);
            foreach (string part in parts)
            {
                if (!int.TryParse(part.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int d) || d < 1)
                    return new HmiTypeSpec(typeStr ?? t, Array.Empty<int>(), false);
                cur.Add(d);
            }
            if (cur.Count == 0) return new HmiTypeSpec(typeStr ?? t, Array.Empty<int>(), false);
            dims.InsertRange(0, cur);
            if (dims.Count > 8) return new HmiTypeSpec(typeStr ?? t, Array.Empty<int>(), false);
            end = open;
        }
        string baseType = t.Substring(0, end).Trim();
        if (baseType.Length == 0 || baseType.Contains('[') || baseType.Contains(']'))
            return new HmiTypeSpec(typeStr ?? t, Array.Empty<int>(), false);
        long total = 1;
        foreach (int d in dims)
        {
            total *= d;
            if (total > 10_000_000) return new HmiTypeSpec(typeStr ?? t, Array.Empty<int>(), false);
        }
        return new HmiTypeSpec(baseType, dims.ToArray(), true);
    }

    // Formats the bracket suffix for a flat row-major element index of a (possibly multi-dimensional) array.
    // e.g. dims [10,20], flat 21 -> "[1,1]"; single dimension [300], flat 2 -> "[2]".
    public static string FormatArrayIndex(int flatIndex, int[] dimensions)
    {
        if (dimensions.Length == 0) return "";
        if (dimensions.Length == 1) return "[" + flatIndex.ToString(CultureInfo.InvariantCulture) + "]";
        var idx = new int[dimensions.Length];
        int rem = flatIndex;
        for (int i = dimensions.Length - 1; i >= 0; i--)
        {
            int d = dimensions[i];
            idx[i] = rem % d;
            rem /= d;
        }
        return "[" + string.Join(",", idx) + "]";
    }

    public static bool IsEasyMonitorPrimitive(string baseType)
    {
        string u = baseType.ToUpperInvariant();
        if (u.StartsWith("STRING", StringComparison.Ordinal) || u.StartsWith("WSTRING", StringComparison.Ordinal))
            return true;
        return u is "BOOL" or "BIT" or "BYTE" or "INT" or "UINT" or "WORD" or "DINT" or "UDINT" or "DWORD" or "REAL" or "LREAL" or "TIME";
    }

    // EasyMonitor column C (数据类型) + column D (长度) for a primitive base type.
    public static (string EasyType, string Length)? MapPrimitiveToEasyMonitor(string baseType, int scalarBitLen)
    {
        string u = baseType.ToUpperInvariant();
        Match sm = Regex.Match(u, @"^(W?STRING)\s*<(\d+)>$");
        if (sm.Success)
        {
            bool wide = sm.Groups[1].Value.StartsWith("W", StringComparison.Ordinal);
            string n = int.Parse(sm.Groups[2].Value, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture);
            return (wide ? "WString" : "String", n);
        }
        if (u is "STRING" or "WSTRING")
        {
            int chars = scalarBitLen > 0 ? scalarBitLen / (u == "WSTRING" ? 16 : 8) : 128;
            if (chars <= 0) chars = 128;
            return (u == "WSTRING" ? "WString" : "String", chars.ToString(CultureInfo.InvariantCulture));
        }
        return u switch
        {
            "BOOL" or "BIT" => ("Bool", "1"),
            "BYTE" => ("UInt8", "1"),
            "INT" => ("Int16", "2"),
            "UINT" or "WORD" => ("UInt16", "2"),
            "DINT" => ("Int32", "4"),
            "UDINT" or "DWORD" => ("UInt32", "4"),
            "REAL" => ("Float", "4"),
            "LREAL" => ("Double", "8"),
            _ => null
        };
    }

    // EasyMonitor address column uses "UB|UW " + 7 uppercase hex digits; 0x10000000 and above
    // would overflow the 7-digit width, so reject instead of silently emitting 8 digits.
    public const uint MaxBitAddress = 0x0FFFFFFFu;

    public static bool IsBitAddressInRange(uint bitAddr) => bitAddr <= MaxBitAddress;

    public static string MakeAddress(bool isBool, uint bitAddr)
    {
        if (!IsBitAddressInRange(bitAddr))
            throw new ArgumentOutOfRangeException(nameof(bitAddr), bitAddr,
                $"Bit address 0x{bitAddr:X} exceeds the 7-hex-digit EasyMonitor limit 0x{MaxBitAddress:X}.");
        return (isBool ? "UB " : "UW ") + bitAddr.ToString("X7", CultureInfo.InvariantCulture);
    }

    public readonly record struct HmiBitRange(string Label, uint Addr, long Bits);

    // Finds the first overlapping pair among bit ranges (sorted by start address). Returns a
    // diagnostic message, or null when every range is disjoint.
    public static string? FindFirstBitRangeOverlap(IEnumerable<HmiBitRange> ranges)
    {
        var sorted = ranges.Where(r => r.Bits > 0).OrderBy(r => r.Addr).ToList();
        for (int i = 1; i < sorted.Count; i++)
        {
            HmiBitRange prev = sorted[i - 1];
            HmiBitRange cur = sorted[i];
            long prevEnd = (long)prev.Addr + prev.Bits;
            if (cur.Addr < prevEnd)
                return $"Bit address overlap: {prev.Label} [0x{prev.Addr:X}..0x{prevEnd:X}) overlaps {cur.Label} [0x{cur.Addr:X}..0x{(long)cur.Addr + cur.Bits:X}).";
        }
        return null;
    }

    // Native "导出为HMI变量" leaves the comment cell empty for every expanded element of a
    // primitive array member inside a struct (e.g. ST[0].afArray[1]); scalar struct members
    // keep the member comment. Verified against the AutoShop V4.12 native export baseline.
    public static string StructMemberComment(bool isArrayMember, string? memberComment) =>
        isArrayMember ? "" : (memberComment ?? "");

    public static HmiCsvRow MakeRow(string name, string easyType, string length, uint bitAddr, string baseType, string? comment)
    {
        bool isBool = baseType.Equals("BOOL", StringComparison.OrdinalIgnoreCase) || baseType.Equals("BIT", StringComparison.OrdinalIgnoreCase);
        return new HmiCsvRow(name, easyType, length, MakeAddress(isBool, bitAddr), comment ?? "");
    }

    // Parses AutoShop's array init-value text, e.g.
    //   [, \x07停止NC, OFF\x07启动按钮, 2(), \x07料多光眼]
    // Each comma+space separated entry is "value" or "value\x07comment"; "N()" means N empty entries.
    // The text omits trailing empty entries; callers treat missing indices as empty comments.
    public static List<string> ParseArrayInitComments(string? initVal)
    {
        var list = new List<string>();
        string s = (initVal ?? "").Trim();
        if (s.Length < 2 || s[0] != '[' || s[^1] != ']') return list;
        string inner = s.Substring(1, s.Length - 2);
        if (inner.Length == 0) return list;
        string[] parts = inner.Split(", ");
        foreach (string raw in parts)
        {
            Match m = Regex.Match(raw, @"^(\d+)\(\)$");
            if (m.Success)
            {
                int n = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
                for (int i = 0; i < n; i++) list.Add("");
                continue;
            }
            int sep = raw.IndexOf('\x07');
            list.Add(sep >= 0 ? raw.Substring(sep + 1) : "");
        }
        return list;
    }

    // Quotes are doubled per RFC 4180; CR/LF inside a field would break the one-record-per-line layout
    // of EasyMonitor's CSV reader, so they are folded to a single space.
    public static string EscapeCsvQuoted(string? s) =>
        (s ?? "").Replace("\r\n", " ").Replace('\r', ' ').Replace('\n', ' ').Replace("\"", "\"\"");

    // Parses folder.txt VAR section:
    //   VAR
    //   ROOT
    //       STRUROOT  结构体
    //           FILE    ST_xxx.stru
    //       ENUMROOT  枚举
    //       FILE      H_弹窗与脚本.gvt       (root-level table, not in a folder)
    //       FOLDER    FU002触摸屏变量
    //           FILE    H_IO.gvt
    //   FB
    // Returns FOLDER name -> ordered list of .gvt table names (without extension).
    public static Dictionary<string, List<string>> ParseFolderTxtVarFoldersText(string folderTxtText, out bool sawVarSection)
    {
        var result = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        sawVarSection = false;
        string[] lines = folderTxtText.TrimStart('\uFEFF').Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        bool inVar = false;
        string? currentFolder = null;
        foreach (string rawLine in lines)
        {
            string line = rawLine.TrimEnd();
            if (!inVar)
            {
                if (line.Trim() == "VAR") { inVar = true; sawVarSection = true; }
                continue;
            }
            if (line.Length == 0) continue;
            if (!line.StartsWith('\t') && !line.StartsWith(' '))
            {
                // Inside VAR, a bare ROOT line is just a sub-heading; another non-indented line starts the next section (FB/...).
                if (line.Trim() == "ROOT" || line.Trim() == "VAR") continue;
                break;
            }
            string[] parts = line.Split('\t', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0) continue;
            int depth = 0;
            foreach (char c in line) { if (c == '\t') depth++; else break; }
            string kind = parts[0].Trim();
            string value = parts.Length > 1 ? parts[1].Trim() : "";
            if (kind == "FOLDER" && depth == 1)
            {
                currentFolder = value;
                if (!result.ContainsKey(currentFolder)) result[currentFolder] = new List<string>();
            }
            else if (kind == "FILE" && depth >= 2 && currentFolder != null)
            {
                if (value.EndsWith(".gvt", StringComparison.OrdinalIgnoreCase))
                    result[currentFolder].Add(value[..^4]);
            }
            else if (depth == 1)
            {
                currentFolder = null; // root-level FILE or other directive ends folder scope
            }
        }
        return result;
    }

    /// <summary>
    /// Parses all .gvt tables under the VAR section in native tree/folder.txt order: root-level tables
    /// in declaration order, then each folder's tables in declaration order, deduplicated case-insensitively.
    /// </summary>
    public static List<string> ParseFolderTxtOrderedVarTablesText(string text, out bool sawVar)
    {
        sawVar = false;
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool inVar = false;
        foreach (string rawLine in text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'))
        {
            if (!inVar)
            {
                if (rawLine.Trim() == "VAR") { inVar = true; sawVar = true; }
                continue;
            }
            if (rawLine.Length == 0) continue;
            if (!rawLine.StartsWith('\t') && !rawLine.StartsWith(' '))
            {
                if (rawLine.Trim() == "ROOT" || rawLine.Trim() == "VAR") continue;
                break;
            }
            int depth = 0;
            foreach (char c in rawLine) { if (c == '\t') depth++; else break; }
            string[] parts = rawLine.Split('\t', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2) continue;
            string kind = parts[0].Trim();
            string value = parts[1].Trim();
            if (kind == "FILE" && depth >= 1 && value.EndsWith(".gvt", StringComparison.OrdinalIgnoreCase))
            {
                string name = value[..^4];
                if (!string.IsNullOrWhiteSpace(name) && seen.Add(name)) result.Add(name);
            }
        }
        return result;
    }

    /// <summary>
    /// Selects the tables to export from a folder.txt VAR folder mapping.
    /// With an empty prefix all .gvt tables in the folder are returned (no naming convention is assumed);
    /// when a prefix is supplied, only table names starting with it (case-insensitive) are returned.
    /// </summary>
    public static List<string> SelectFolderTables(IEnumerable<string> folderTables, string? tablePrefix = null)
    {
        string prefix = (tablePrefix ?? "").Trim();
        if (prefix.Length == 0) return folderTables.ToList();
        return folderTables.Where(t => t.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).ToList();
    }

    public static List<string> ParseFolderTxtOrderedVarTablesFile(string projectDir, out bool found)
    {
        found = false;
        string path = Path.Combine(projectDir, "folder.txt");
        if (!File.Exists(path)) return new List<string>();
        try
        {
            string text = Encoding.UTF8.GetString(File.ReadAllBytes(path));
            return ParseFolderTxtOrderedVarTablesText(text, out found);
        }
        catch
        {
            return new List<string>();
        }
    }

    public static Dictionary<string, List<string>> ParseFolderTxtVarFoldersFile(string projectDir, out bool found)
    {
        found = false;
        string path = Path.Combine(projectDir, "folder.txt");
        if (!File.Exists(path)) return new Dictionary<string, List<string>>(StringComparer.Ordinal);
        try
        {
            byte[] raw = File.ReadAllBytes(path);
            string text = Encoding.UTF8.GetString(raw);
            var map = ParseFolderTxtVarFoldersText(text, out bool sawVar);
            found = sawVar;
            return map;
        }
        catch
        {
            return new Dictionary<string, List<string>>(StringComparer.Ordinal);
        }
    }

    /// <summary>
    /// Selects AutoShop's protocol token in the native CSV line 3 header. Native AutoShop exports
    /// H5U-series projects as <c>#AutoShop:H5uTcpMonitor{GUID}</c> and Easy/H6U-series projects as
    /// <c>#AutoShop:EasyMonitor{GUID}</c>; InoTouchPad matches this token against the configured
    /// project connection during import, so a wrong token leaves the "选择设备" list empty and
    /// blocks the import.
    /// </summary>
    public static string ResolveProtocolName(XDocument hcpDoc)
    {
        string modal = hcpDoc.Root?.Element("GCMModal")?.Value?.Trim() ?? "";
        string hardware = hcpDoc.Root?.Element("HardwareFile")?.Value?.Trim() ?? "";
        if (modal.StartsWith("H5U", StringComparison.OrdinalIgnoreCase) ||
            hardware.StartsWith("H5U", StringComparison.OrdinalIgnoreCase))
            return "H5uTcpMonitor";
        return "EasyMonitor";
    }

    public static string BuildCsvText(IEnumerable<HmiCsvRow> rows, DateTime timestamp, Guid guid, string protocolName = "EasyMonitor")
    {
        if (string.IsNullOrWhiteSpace(protocolName)) protocolName = "EasyMonitor";
        var sb = new StringBuilder(1024);
        sb.Append(HeaderType).Append("\r\n");
        sb.Append('#').Append(timestamp.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)).Append("\r\n");
        sb.Append("#AutoShop:").Append(protocolName).Append('{').Append(guid.ToString().ToUpperInvariant()).Append("}\r\n");
        foreach (string line in ColumnDocLines) sb.Append(line).Append("\r\n");
        sb.Append("\r\n");
        sb.Append(ColumnRow).Append("\r\n");
        foreach (HmiCsvRow r in rows)
        {
            sb.Append('"').Append(EscapeCsvQuoted(r.Name)).Append('"').Append(',');
            sb.Append(','); // 连接 (internal connection -> empty)
            sb.Append('"').Append(EscapeCsvQuoted(r.DataType)).Append('"').Append(',');
            sb.Append('"').Append(EscapeCsvQuoted(r.Length)).Append('"').Append(',');
            sb.Append("\"1\","); // 数组计数 (elements are already expanded)
            sb.Append('"').Append(EscapeCsvQuoted(r.Address)).Append('"').Append(',');
            sb.Append("\"100ms\",\"1\","); // 采集周期, 采集模式
            sb.Append(",,,"); // 上限, 下限, 初始值
            sb.Append('"').Append(EscapeCsvQuoted(r.Comment)).Append('"').Append(',');
            sb.Append("\"1\"\r\n"); // 变量组Id
        }
        return sb.ToString();
    }

    /// <summary>
    /// Validates a raw variable-table entry before expansion. A null entry pointer or an empty/whitespace-only
    /// variable name must abort the whole export instead of being silently skipped (a skipped variable would
    /// silently drop HMI-visible variables).
    /// </summary>
    public static (string Code, string Message)? ValidateTableEntry(string tableName, int index, bool pointerPresent, string? name)
    {
        if (!pointerPresent)
            return ("TABLE_ENTRY_INVALID", $"Variable table '{tableName}' entry #{index} returned a null pointer; entries cannot be trusted and export was aborted.");
        if (string.IsNullOrWhiteSpace(name))
            return ("TABLE_ENTRY_INVALID", $"Variable table '{tableName}' entry #{index} has an empty or whitespace-only variable name; export was aborted.");
        return null;
    }

    /// <summary>
    /// Validates a calculated leaf bit address against the EasyMonitor 7-hex-digit limit and its owning variable's
    /// declared bit-range end. Returns false and a stable FatalIssues code when the address cannot be trusted.
    /// </summary>
    public static bool TryValidateLeafAddress(string table, string name, ulong rawAddr, ulong ownerEndExclusive,
        out uint addr, out string code, out string message)
    {
        if (rawAddr > MaxBitAddress)
        {
            code = "ADDR_OUT_OF_RANGE";
            message = $"Bit address 0x{rawAddr:X} for {table}.{name} exceeds the 7-hex-digit EasyMonitor limit 0x{MaxBitAddress:X}.";
            addr = 0;
            return false;
        }
        if (rawAddr >= ownerEndExclusive)
        {
            code = "ADDR_LAYOUT_OUT_OF_RANGE";
            message = $"Computed leaf address 0x{rawAddr:X} for {table}.{name} lies outside its declared variable bit range end 0x{ownerEndExclusive:X}.";
            addr = 0;
            return false;
        }
        addr = (uint)rawAddr;
        code = "";
        message = "";
        return true;
    }
}

public sealed record HmiOutputCheck(bool Ok, string Code, string? Error, string FullPath, bool InsideSource, bool OverwritesExisting);

// Output-path policy for artifact-output tools (P0 task book §3.4).
//  - Outputs default to OUTSIDE the source project directory (OUTPUT_INSIDE_SOURCE otherwise).
//  - Inside-project output is only allowed with allowInsideProject=true AND a path matching AllowedArtifactGlobs,
//    and never over an existing non-artifact project file (SOURCE_FILE_OVERWRITE_FORBIDDEN).
//  - Existing target with overwrite=false returns OUTPUT_EXISTS; overwrite=true reports OverwritesExisting so the
//    caller can back the target up first.
public static class HmiOutputPolicy
{
    public const string CodeOk = "OK";
    public const string CodeOutputInsideSource = "OUTPUT_INSIDE_SOURCE";
    public const string CodeSourceOverwriteForbidden = "SOURCE_FILE_OVERWRITE_FORBIDDEN";
    public const string CodeOutputExists = "OUTPUT_EXISTS";
    public const string CodeUnsupportedPath = "UNSUPPORTED_PATH";
    public const string CodeInvalidArgument = "INVALID_ARGUMENT";

    public static readonly string[] AllowedArtifactGlobs =
    {
        "exports/*.csv", "exports/**/*.csv",
        "hmi_exports/*.csv", "hmi_exports/**/*.csv",
        "reports/*.csv", "reports/**/*.csv"
    };

    public static HmiOutputCheck Check(string? rawOutput, string? sourceDir, bool overwrite, bool allowInsideProject)
    {
        string trimmed = (rawOutput ?? "").Trim();
        if (trimmed.Length == 0)
            return new HmiOutputCheck(false, CodeInvalidArgument, "INVALID_ARGUMENT: outputPath is required.", "", false, false);
        if (trimmed.StartsWith(@"\\?\") || trimmed.StartsWith(@"\\.\") || trimmed.StartsWith(@"\\") || trimmed.StartsWith("//"))
            return new HmiOutputCheck(false, CodeUnsupportedPath, $"UNSUPPORTED_PATH: UNC/device output paths are not supported: {trimmed}", trimmed, false, false);
        foreach (char c in trimmed)
        {
            if (c == '\0' || c is '<' or '>' or '"' or '|' or '?' or '*')
                return new HmiOutputCheck(false, CodeInvalidArgument, $"INVALID_ARGUMENT: outputPath contains invalid path characters: {trimmed}", trimmed, false, false);
        }
        string full;
        try { full = Path.GetFullPath(trimmed); }
        catch (Exception ex)
        {
            return new HmiOutputCheck(false, CodeInvalidArgument, $"INVALID_ARGUMENT: outputPath is not a valid path ({ex.Message}): {trimmed}", trimmed, false, false);
        }
        string root = Path.GetPathRoot(full) ?? "";
        if (full.Length > root.Length)
            full = full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (Directory.Exists(full))
            return new HmiOutputCheck(false, CodeOutputExists, $"OUTPUT_EXISTS: outputPath is an existing directory: {full}", full, false, false);

        string src = "";
        if (!string.IsNullOrWhiteSpace(sourceDir))
        {
            src = Path.GetFullPath(sourceDir!.Trim());
            if (src.Length > root.Length)
                src = src.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        string? realFull = PathEscapeRules.TryRealPath(full);
        if (realFull == null)
            return new HmiOutputCheck(false, CodeInvalidArgument, $"INVALID_ARGUMENT: outputPath could not be resolved safely (link/junction loop or unreadable path): {full}", full, false, false);
        bool inside = src.Length > 0 && IsInside(full, src);
        if (!inside && src.Length > 0 && PathEscapeRules.ResolvesInside(full, src))
            return new HmiOutputCheck(false, CodeOutputInsideSource, $"OUTPUT_INSIDE_SOURCE: outputPath resolves inside the source project directory via a link/junction ({realFull}): {full}", full, true, false);
        if (inside)
        {
            string rel = Path.GetRelativePath(src, full).Replace('\\', '/');
            if (TraversesLinkBelow(src, full))
                return new HmiOutputCheck(false, CodeOutputInsideSource, $"OUTPUT_INSIDE_SOURCE: outputPath traverses a link/junction inside the project directory: {full}", full, true, false);
            bool matchesGlob = false;
            foreach (string g in AllowedArtifactGlobs)
                if (GlobMatch(g, rel)) { matchesGlob = true; break; }
            if (File.Exists(full))
            {
                if (!matchesGlob)
                    return new HmiOutputCheck(false, CodeSourceOverwriteForbidden, $"SOURCE_FILE_OVERWRITE_FORBIDDEN: '{full}' is an existing project file and cannot be overwritten.", full, true, false);
                if (!allowInsideProject)
                    return new HmiOutputCheck(false, CodeOutputInsideSource, $"OUTPUT_INSIDE_SOURCE: outputPath must be outside the source project directory ({src}): {full}. Pass allowInsideProject=true only for declared artifact paths.", full, true, false);
                if (!overwrite)
                    return new HmiOutputCheck(false, CodeOutputExists, $"OUTPUT_EXISTS: output file already exists: {full}. Pass overwrite=true to replace it.", full, true, false);
                return new HmiOutputCheck(true, CodeOk, null, full, true, true);
            }
            if (!allowInsideProject)
                return new HmiOutputCheck(false, CodeOutputInsideSource, $"OUTPUT_INSIDE_SOURCE: outputPath must be outside the source project directory ({src}): {full}. Pass allowInsideProject=true only for declared artifact paths.", full, true, false);
            if (!matchesGlob)
                return new HmiOutputCheck(false, CodeOutputInsideSource, $"OUTPUT_INSIDE_SOURCE: '{rel}' is inside the project but does not match an allowed artifact pattern ({string.Join(", ", AllowedArtifactGlobs)}).", full, true, false);
            return new HmiOutputCheck(true, CodeOk, null, full, true, false);
        }
        if (File.Exists(full))
        {
            if (!overwrite)
                return new HmiOutputCheck(false, CodeOutputExists, $"OUTPUT_EXISTS: output file already exists: {full}. Pass overwrite=true to replace it.", full, false, false);
            return new HmiOutputCheck(true, CodeOk, null, full, false, true);
        }
        return new HmiOutputCheck(true, CodeOk, null, full, false, false);
    }

    private static bool IsInside(string candidate, string directory)
    {
        if (candidate.Equals(directory, StringComparison.OrdinalIgnoreCase)) return true;
        string prefix = directory.EndsWith(Path.DirectorySeparatorChar) ? directory : directory + Path.DirectorySeparatorChar;
        return candidate.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    // Reject targets whose path passes through a reparse point (junction / symlink) below the project root.
    private static bool TraversesLinkBelow(string projectDir, string fullPath)
    {
        try
        {
            string dir = Path.GetDirectoryName(fullPath) ?? projectDir;
            string rel = Path.GetRelativePath(projectDir, dir);
            if (string.IsNullOrEmpty(rel) || rel == ".") return false;
            string cur = projectDir;
            foreach (string part in rel.Split(new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar }, StringSplitOptions.RemoveEmptyEntries))
            {
                if (part == "..") return true;
                cur = Path.Combine(cur, part);
                if (!Directory.Exists(cur)) break;
                var di = new DirectoryInfo(cur);
                if ((di.Attributes & FileAttributes.ReparsePoint) != 0) return true;
            }
            return false;
        }
        catch { return true; }
    }

    public static bool GlobMatch(string glob, string relPath)
    {
        var sb = new StringBuilder("^");
        for (int i = 0; i < glob.Length; i++)
        {
            char c = glob[i];
            if (c == '*')
            {
                if (i + 1 < glob.Length && glob[i + 1] == '*') { sb.Append(".*"); i++; }
                else sb.Append("[^/]*");
            }
            else if (c == '?') sb.Append("[^/]");
            else sb.Append(Regex.Escape(c.ToString()));
        }
        sb.Append('$');
        return Regex.IsMatch(relPath.Replace('\\', '/'), sb.ToString(), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }
}
