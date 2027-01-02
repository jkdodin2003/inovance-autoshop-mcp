using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using InovanceAutoshop.Worker;
using Xunit;

namespace InovanceAutoshop.Tests;

public class HmiVariableExportUnitTests
{
    [Fact]
    public void FolderTxtParser_ExtractsOnlyTargetVarFolderTablesInOrder()
    {
        const string folderTxt =
            "AutoShop\r\n\t2\r\nPROG\r\nROOT\r\n\tFOLDER\tPOU_A\r\n\t\tFILE\tSBR_001.ST\r\n" +
            "VAR\r\nROOT\r\n\tSTRUROOT\t结构体\r\n\t\tFILE\tST_Demo.stru\r\n\tENUMROOT\t枚举\r\n" +
            "\tFILE\tVarList.gdt\r\n\tFILE\tH_RootOnly.gvt\r\n" +
            "\tFOLDER\tFU001内部变量\r\n\t\tFILE\tEN_枚举.gvt\r\n\t\tFILE\tG_内部变量.gvt\r\n" +
            "\tFOLDER\tFU002触摸屏变量\r\n\t\tFILE\tH_IO.gvt\r\n\t\tFILE\tH_手动.gvt\r\n\t\tFILE\tH_PID温控.gvt\r\n\t\tFILE\tNotATable.txt\r\n" +
            "\tFOLDER\tFU003空文件夹\r\n" +
            "FB\r\nROOT\r\n\tFILE\tFB_Demo.FB\r\n";

        Dictionary<string, List<string>> map = HmiVariableExportRules.ParseFolderTxtVarFoldersText(folderTxt, out bool sawVar);

        Assert.True(sawVar);
        Assert.Equal(new[] { "FU001内部变量", "FU002触摸屏变量", "FU003空文件夹" }, map.Keys.ToArray());
        Assert.Equal(new[] { "H_IO", "H_手动", "H_PID温控" }, map["FU002触摸屏变量"].ToArray());
        Assert.Equal(new[] { "EN_枚举", "G_内部变量" }, map["FU001内部变量"].ToArray());
        Assert.Empty(map["FU003空文件夹"]);
        // Root-level tables and PROG/FB entries must not leak into any folder.
        Assert.DoesNotContain(map.Values.SelectMany(v => v), t => t is "H_RootOnly" or "VarList" or "SBR_001" or "FB_Demo");
    }

    [Fact]
    public void SelectFolderTables_DefaultsToAllTables_AndOptionalPrefixFilters()
    {
        string[] tables = { "H_TouchVar", "G_InternalVar", "EN_枚举", "MainVar", "h_LowerCase" };
        Assert.Equal(tables, HmiVariableExportRules.SelectFolderTables(tables));
        Assert.Equal(tables, HmiVariableExportRules.SelectFolderTables(tables, ""));
        Assert.Equal(tables, HmiVariableExportRules.SelectFolderTables(tables, "   "));
        Assert.Equal(new[] { "H_TouchVar", "h_LowerCase" }, HmiVariableExportRules.SelectFolderTables(tables, "H_"));
        Assert.Equal(new[] { "H_TouchVar", "h_LowerCase" }, HmiVariableExportRules.SelectFolderTables(tables, "h_"));
        Assert.Equal(new[] { "G_InternalVar" }, HmiVariableExportRules.SelectFolderTables(tables, "G_"));
        Assert.Empty(HmiVariableExportRules.SelectFolderTables(tables, "NoSuchPrefix"));
    }

    [Fact]
    public void FolderTxtOrderedVarTables_FollowsNativeRootThenFolderOrderAndDeduplicates()
    {
        const string folderTxt =
            "AutoShop\r\n\t2\r\nPROG\r\nROOT\r\n\tFILE\tMAIN.LD\r\nVAR\r\nROOT\r\n" +
            "\tFILE\tRootA.gvt\r\n\tFILE\tMainVar.gvt\r\n\tFOLDER\tF1\r\n\t\tFILE\tH_One.gvt\r\n\t\tFILE\tG_Two.gvt\r\n" +
            "\tFOLDER\tF2\r\n\t\tFILE\tG_Two.gvt\r\n\t\tFILE\tScreenVar.gvt\r\n\tFILE\tNotVar.txt\r\nFB\r\n\tFILE\tFB_Demo.FB\r\n";
        List<string> tables = HmiVariableExportRules.ParseFolderTxtOrderedVarTablesText(folderTxt, out bool sawVar);
        Assert.True(sawVar);
        Assert.Equal(new[] { "RootA", "MainVar", "H_One", "G_Two", "ScreenVar" }, tables);
    }

    [Fact]
    public void FolderTxtParser_MissingVarSectionReturnsEmpty()
    {
        var map = HmiVariableExportRules.ParseFolderTxtVarFoldersText("AutoShop\r\nPROG\r\nROOT\r\n\tFOLDER\tX\r\n\t\tFILE\tA.gvt\r\n", out bool sawVar);
        Assert.False(sawVar);
        Assert.Empty(map);
    }

    [Fact]
    public void FolderTxtParser_HandlesRootSubHeadingWithoutClosingVarSection()
    {
        // Real folder.txt layout has a bare ROOT line directly under VAR (not a new section).
        const string text = "AutoShop\r\n\t2\r\nPROG\r\nROOT\r\n\tFOLDER\tX\r\nVAR\r\nROOT\r\n\tFILE\tRoot.gvt\r\n\tFOLDER\tFU002屏幕\r\n\t\tFILE\tA.gvt\r\n\t\tFILE\tB.gvt\r\nFB\r\n";
        var map = HmiVariableExportRules.ParseFolderTxtVarFoldersText(text, out bool saw);
        Assert.True(saw);
        Assert.Single(map);
        Assert.Equal(new[] { "A", "B" }, map["FU002屏幕"].ToArray());
    }

    [Theory]
    [InlineData("BOOL", "BOOL", 1, true)]
    [InlineData("BOOL[300]", "BOOL", 300, true)]
    [InlineData("ST_气缸[50]", "ST_气缸", 50, true)]
    [InlineData("STRING<18>", "STRING<18>", 1, true)]
    [InlineData("INT[2,3]", "INT", 6, true)]
    [InlineData("INT[2][3]", "INT", 6, true)]
    [InlineData("INT[0]", "INT[0]", 1, false)]
    public void TypeSpecParser_HandlesNativeArrays(string type, string baseType, int len, bool valid)
    {
        HmiTypeSpec spec = HmiVariableExportRules.ParseTypeSpec(type);
        Assert.Equal(valid, spec.Valid);
        Assert.Equal(baseType, spec.BaseType);
        Assert.Equal(len, spec.ArrayLen);
    }

    [Fact]
    public void MultiDimensionalArrayIndex_IsRowMajor()
    {
        int[] dims = { 10, 20 };
        Assert.Equal("[0,0]", HmiVariableExportRules.FormatArrayIndex(0, dims));
        Assert.Equal("[0,19]", HmiVariableExportRules.FormatArrayIndex(19, dims));
        Assert.Equal("[1,0]", HmiVariableExportRules.FormatArrayIndex(20, dims));
        Assert.Equal("[9,19]", HmiVariableExportRules.FormatArrayIndex(199, dims));
        Assert.Equal("[2]", HmiVariableExportRules.FormatArrayIndex(2, new[] { 300 }));
    }

    [Theory]
    [InlineData("BOOL", "Bool", "1")]
    [InlineData("BIT", "Bool", "1")]
    [InlineData("BYTE", "UInt8", "1")]
    [InlineData("INT", "Int16", "2")]
    [InlineData("DINT", "Int32", "4")]
    [InlineData("REAL", "Float", "4")]
    [InlineData("STRING<20>", "String", "20")]
    [InlineData("STRING<18>", "String", "18")]
    [InlineData("WSTRING<8>", "WString", "8")]
    public void PrimitiveTypeMap_MatchesEasyMonitorColumns(string plcType, string easyType, string length)
    {
        var mapped = HmiVariableExportRules.MapPrimitiveToEasyMonitor(plcType, 0);
        Assert.NotNull(mapped);
        Assert.Equal(easyType, mapped!.Value.EasyType);
        Assert.Equal(length, mapped.Value.Length);
    }

    [Fact]
    public void AddressFormat_MatchesSevenDigitHexStyle()
    {
        Assert.Equal("UB 220150A", HmiVariableExportRules.MakeAddress(true, 0x220150A));
        Assert.Equal("UW 0603E80", HmiVariableExportRules.MakeAddress(false, 0x0603E80));
        HmiCsvRow row = HmiVariableExportRules.MakeRow("X_Coil[2]", "Bool", "1", 0x2201BB2, "BOOL", "电机过载NC");
        Assert.Equal("UB 2201BB2", row.Address);
        Assert.Equal("UW 0603E80", HmiVariableExportRules.MakeRow("fSpeed", "Float", "4", 0x0603E80, "REAL", "").Address);
        Assert.Equal("UW 2250E70", HmiVariableExportRules.MakeRow("vByte", "UInt8", "1", 0x2250E70, "BYTE", "").Address);
        Assert.Equal("UB 22503B6", HmiVariableExportRules.MakeRow("vBit", "Bool", "1", 0x22503B6, "BIT", "").Address);
    }

    [Fact]
    public void ArrayInitComments_ParseValueCommentPairsAndCompression()
    {
        const string init = "[, \x07停止NC, OFF\x07启动按钮, 2(), \x07料多光眼, ON\x07带逗号,值]";
        List<string> comments = HmiVariableExportRules.ParseArrayInitComments(init);
        Assert.Equal(new[] { "", "停止NC", "启动按钮", "", "", "料多光眼", "带逗号,值" }, comments.ToArray());
        Assert.Empty(HmiVariableExportRules.ParseArrayInitComments(""));
        Assert.Empty(HmiVariableExportRules.ParseArrayInitComments("OFF"));
        Assert.Empty(HmiVariableExportRules.ParseArrayInitComments("[]"));
    }

    [Fact]
    public void BuildCsvText_ProducesNativeEasyMonitorStructure()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var rows = new List<HmiCsvRow>
        {
            HmiVariableExportRules.MakeRow("X_Coil[0]", "Bool", "1", 0x2201BB0, "BOOL", ""),
            HmiVariableExportRules.MakeRow("fSpeed", "Float", "4", 0x0603E80, "REAL", "速度,上限"),
            HmiVariableExportRules.MakeRow("SName", "String", "18", 0x0616B60, "STRING<18>", "含\"引号\"和\x06控制符"),
            HmiVariableExportRules.MakeRow("iMode", "Int16", "2", 0x22165C0, "INT", "")
        };
        var guid = Guid.Parse("A5CC6E50-DE15-432E-AE66-941BBFDB1449");
        var ts = new DateTime(2026, 12, 24, 9, 1, 10);
        string csv = HmiVariableExportRules.BuildCsvText(rows, ts, guid);

        Assert.StartsWith("#变量导出文件（汇川）\r\n#2026-12-24 09:01:10\r\n#AutoShop:EasyMonitor{A5CC6E50-DE15-432E-AE66-941BBFDB1449}\r\n", csv);
        string[] lines = csv.Split("\r\n");
        Assert.Equal("", lines[^1]); // trailing CRLF
        Assert.Equal("", lines[16]); // blank line after column docs
        Assert.Equal("名称,连接,数据类型,长度,数组计数,地址,采集周期,采集模式,上限,下限,初始值,注释,变量组Id", lines[17]);
        Assert.Equal(19 + rows.Count, lines.Length); // 18 header lines + rows + trailing empty
        Assert.Equal("#列A:名称", lines[3]);
        Assert.Equal("#列M:变量组Id", lines[15]);

        byte[] bytes = Encoding.GetEncoding(936, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback).GetBytes(csv);
        Assert.False(bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF); // no BOM
        Assert.Equal(csv.Count(c => c == '\n'), csv.Count(c => c == '\r')); // every LF is part of CRLF
        Assert.DoesNotContain("\n", csv.Replace("\r\n", ""));

        string[] data = lines.Skip(18).Take(rows.Count).ToArray();
        Assert.Equal("\"X_Coil[0]\",,\"Bool\",\"1\",\"1\",\"UB 2201BB0\",\"100ms\",\"1\",,,,\"\",\"1\"", data[0]);
        Assert.Equal("\"fSpeed\",,\"Float\",\"4\",\"1\",\"UW 0603E80\",\"100ms\",\"1\",,,,\"速度,上限\",\"1\"", data[1]);
        Assert.Equal("\"SName\",,\"String\",\"18\",\"1\",\"UW 0616B60\",\"100ms\",\"1\",,,,\"含\"\"引号\"\"和\x06控制符\",\"1\"", data[2]);
        Assert.Equal("\"iMode\",,\"Int16\",\"2\",\"1\",\"UW 22165C0\",\"100ms\",\"1\",,,,\"\",\"1\"", data[3]);

        foreach (string line in data)
        {
            List<string> cols = ParseCsvLine(line);
            Assert.Equal(13, cols.Count);
            Assert.Equal("", cols[1]);
            Assert.Equal("1", cols[4]);
            Assert.Equal("100ms", cols[6]);
            Assert.Equal("1", cols[7]);
            Assert.Equal("", cols[8]);
            Assert.Equal("", cols[9]);
            Assert.Equal("", cols[10]);
            Assert.Equal("1", cols[12]);
            Assert.Matches(@"^(UB|UW) [0-9A-F]{7}$", cols[5]);
            Assert.Equal(cols[2] == "Bool", cols[5].StartsWith("UB ", StringComparison.Ordinal));
        }
    }

    [SkippableFact]
    public void CsvText_WhenComparedWithOptionalOldNativeSample_HasSameStructuralSignature()
    {
        string? oldPath = Environment.GetEnvironmentVariable("AUTOSHOP_HMI_OLD_SAMPLE");
        string? newPath = Environment.GetEnvironmentVariable("AUTOSHOP_HMI_NEW_EXPORT");
        if (string.IsNullOrWhiteSpace(oldPath) || string.IsNullOrWhiteSpace(newPath) ||
            !File.Exists(oldPath) || !File.Exists(newPath))
            Skip.If(true, "Set AUTOSHOP_HMI_OLD_SAMPLE and AUTOSHOP_HMI_NEW_EXPORT to exported CSV files to run this comparison.");

        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        Encoding gbk = Encoding.GetEncoding(936, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
        foreach (string path in new[] { oldPath, newPath })
        {
            byte[] raw = File.ReadAllBytes(path);
            Assert.False(raw.Length >= 3 && raw[0] == 0xEF && raw[1] == 0xBB && raw[2] == 0xBF);
            Assert.True(raw.Length >= 2 && raw[^2] == (byte)'\r' && raw[^1] == (byte)'\n');
            string text = gbk.GetString(raw);
            Assert.DoesNotContain("\n", text.Replace("\r\n", ""));
            string[] lines = text.Split("\r\n");
            Assert.Equal("#变量导出文件（汇川）", lines[0]);
            Assert.Matches(@"^#\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}$", lines[1]);
            Assert.Matches(@"^#AutoShop:EasyMonitor\{[0-9A-F-]{36}\}$", lines[2]);
            Assert.Equal("", lines[16]);
            Assert.Equal("名称,连接,数据类型,长度,数组计数,地址,采集周期,采集模式,上限,下限,初始值,注释,变量组Id", lines[17]);
            for (int i = 18; i < lines.Length - 1; i++)
            {
                string line = lines[i];
                Assert.True(line.Length > 0);
                List<string> cols = ParseCsvLine(line);
                Assert.Equal(13, cols.Count);
                Assert.Equal("", cols[1]);
                Assert.Equal("1", cols[4]);
                Assert.Equal("100ms", cols[6]);
                Assert.Equal("1", cols[7]);
                Assert.Equal("", cols[8]);
                Assert.Equal("", cols[9]);
                Assert.Equal("", cols[10]);
                Assert.Equal("1", cols[12]);
                Assert.Matches(@"^(UB|UW) [0-9A-F]{7}$", cols[5]);
                Assert.Equal(cols[2] == "Bool", cols[5].StartsWith("UB ", StringComparison.Ordinal));
                // Quote style: name/type/length/arraycount/address/comment/group are quoted, fixed columns are bare.
                Assert.StartsWith("\"", line);
                Assert.Contains("\",\"", line);
                Assert.Contains("\",\"100ms\",\"1\",,,,\"", line);
                Assert.EndsWith("\",\"1\"", line);
                Assert.Matches(@"^(Bool|Int16|UInt16|Int32|UInt32|Float|Double|String|WString|DateTime)$", cols[2]);
            }
        }
    }

    [Fact]
    public void EscapeCsvQuoted_FoldsCrLfAndDoublesQuotes_SoRecordLayoutStaysOneRowPerElement()
    {
        Assert.Equal("a b", HmiVariableExportRules.EscapeCsvQuoted("a\r\nb"));
        Assert.Equal("a b", HmiVariableExportRules.EscapeCsvQuoted("a\nb"));
        Assert.Equal("a b", HmiVariableExportRules.EscapeCsvQuoted("a\rb"));
        Assert.Equal("say \"\"hi\"\"", HmiVariableExportRules.EscapeCsvQuoted("say \"hi\""));
        Assert.Equal("", HmiVariableExportRules.EscapeCsvQuoted(null));
    }

    [Fact]
    public void BuildCsvText_WithCommentContainingCrLf_DoesNotAddLinesOrColumns()
    {
        var rows = new[]
        {
            new HmiCsvRow("V[0]", "Int16", "2", "UW 0000010", "line1\r\nline2"),
            new HmiCsvRow("V[1]", "Int16", "2", "UW 0000020", "ok")
        };
        string csv = HmiVariableExportRules.BuildCsvText(rows, new DateTime(2026, 1, 2, 3, 4, 5), Guid.Parse("11111111-2222-3333-4444-555555555555"));
        Assert.DoesNotContain("\n", csv.Replace("\r\n", ""));
        string[] lines = csv.Split("\r\n");
        Assert.Equal(18 + 2 + 1, lines.Length); // header block + 2 rows + trailing empty after final CRLF
        Assert.Contains("line1 line2", lines[18]);
        List<string> cols = ParseCsvLine(lines[18]);
        Assert.Equal(13, cols.Count);
        Assert.Equal("line1 line2", cols[11]);
    }

    [Fact]
    public void OutputPolicy_EnforcesOutsideDefaultAllowedArtifactGlobsAndSourceOverwriteBan()
    {
        string root = Path.Combine(Path.GetTempPath(), "hmi_policy_" + Guid.NewGuid().ToString("N"));
        string src = Path.Combine(root, "proj");
        Directory.CreateDirectory(src);
        try
        {
            File.WriteAllText(Path.Combine(src, "folder.txt"), "x");
            File.WriteAllText(Path.Combine(src, "main.hcp"), "x");
            string outsideNew = Path.Combine(root, "out.csv");
            string outsideExisting = Path.Combine(root, "exists.csv");
            File.WriteAllText(outsideExisting, "old");

            // Invalid / unsupported inputs.
            Assert.Equal(HmiOutputPolicy.CodeInvalidArgument, HmiOutputPolicy.Check("", src, false, false).Code);
            Assert.Equal(HmiOutputPolicy.CodeInvalidArgument, HmiOutputPolicy.Check("   ", src, false, false).Code);
            Assert.Equal(HmiOutputPolicy.CodeInvalidArgument, HmiOutputPolicy.Check(Path.Combine(root, "a|b.csv"), src, false, false).Code);
            Assert.Equal(HmiOutputPolicy.CodeInvalidArgument, HmiOutputPolicy.Check(Path.Combine(root, "a*.csv"), src, false, false).Code);
            Assert.Equal(HmiOutputPolicy.CodeUnsupportedPath, HmiOutputPolicy.Check(@"\\server\share\out.csv", src, false, false).Code);

            // Outside the project: allowed by default, existing target requires overwrite.
            var okNew = HmiOutputPolicy.Check(outsideNew, src, false, false);
            Assert.True(okNew.Ok);
            Assert.False(okNew.InsideSource);
            Assert.False(okNew.OverwritesExisting);
            Assert.Equal(Path.GetFullPath(outsideNew), okNew.FullPath);
            var exNo = HmiOutputPolicy.Check(outsideExisting, src, false, false);
            Assert.Equal(HmiOutputPolicy.CodeOutputExists, exNo.Code);
            var exYes = HmiOutputPolicy.Check(outsideExisting, src, true, false);
            Assert.True(exYes.Ok);
            Assert.False(exYes.InsideSource);
            Assert.True(exYes.OverwritesExisting);
            // ".." escaping the project is outside, not inside.
            var dotdot = HmiOutputPolicy.Check(Path.Combine(src, "..", "out2.csv"), src, false, false);
            Assert.True(dotdot.Ok);
            Assert.False(dotdot.InsideSource);
            // Existing directory target is rejected.
            Assert.Equal(HmiOutputPolicy.CodeOutputExists, HmiOutputPolicy.Check(root, src, true, true).Code);

            // Inside the project: denied by default; allowed only with opt-in + allowed artifact glob.
            string inExports = Path.Combine(src, "exports", "hmi.csv");
            var inDefault = HmiOutputPolicy.Check(inExports, src, false, false);
            Assert.Equal(HmiOutputPolicy.CodeOutputInsideSource, inDefault.Code);
            Assert.True(inDefault.InsideSource);
            var inOptIn = HmiOutputPolicy.Check(inExports, src, false, true);
            Assert.True(inOptIn.Ok);
            Assert.True(inOptIn.InsideSource);
            Assert.False(inOptIn.OverwritesExisting);
            var inNested = HmiOutputPolicy.Check(Path.Combine(src, "hmi_exports", "a", "b.csv"), src, true, true);
            Assert.True(inNested.Ok);
            var inOther = HmiOutputPolicy.Check(Path.Combine(src, "notes", "hmi.csv"), src, true, true);
            Assert.Equal(HmiOutputPolicy.CodeOutputInsideSource, inOther.Code);
            var inRoot = HmiOutputPolicy.Check(Path.Combine(src, "hmi.csv"), src, true, true);
            Assert.Equal(HmiOutputPolicy.CodeOutputInsideSource, inRoot.Code);

            // Existing non-artifact project files are never overwritable (even with overwrite+opt-in).
            var protectFolder = HmiOutputPolicy.Check(Path.Combine(src, "folder.txt"), src, true, true);
            Assert.Equal(HmiOutputPolicy.CodeSourceOverwriteForbidden, protectFolder.Code);
            var protectHcp = HmiOutputPolicy.Check(Path.Combine(src, "main.hcp"), src, true, true);
            Assert.Equal(HmiOutputPolicy.CodeSourceOverwriteForbidden, protectHcp.Code);
            var protectCsv = HmiOutputPolicy.Check(Path.Combine(src, "exports.csv"), src, true, true);
            Assert.Equal(HmiOutputPolicy.CodeOutputInsideSource, protectCsv.Code);

            // Existing artifact inside: OUTPUT_EXISTS without overwrite, opt-in overwrite allowed.
            Directory.CreateDirectory(Path.Combine(src, "exports"));
            File.WriteAllText(inExports, "old");
            var artNo = HmiOutputPolicy.Check(inExports, src, false, true);
            Assert.Equal(HmiOutputPolicy.CodeOutputExists, artNo.Code);
            var artYes = HmiOutputPolicy.Check(inExports, src, true, true);
            Assert.True(artYes.Ok);
            Assert.True(artYes.InsideSource);
            Assert.True(artYes.OverwritesExisting);
            // Existing artifact inside without opt-in is still refused (opt-in is required even to overwrite it).
            var artNoOptIn = HmiOutputPolicy.Check(inExports, src, true, false);
            Assert.Equal(HmiOutputPolicy.CodeOutputInsideSource, artNoOptIn.Code);

            // Glob matching basics.
            Assert.True(HmiOutputPolicy.GlobMatch("exports/*.csv", @"exports\a.csv"));
            Assert.False(HmiOutputPolicy.GlobMatch("exports/*.csv", "exports/sub/a.csv"));
            Assert.True(HmiOutputPolicy.GlobMatch("exports/**/*.csv", "exports/sub/a.csv"));
            Assert.False(HmiOutputPolicy.GlobMatch("exports/*.csv", "exports/a.txt"));
        }
        finally
        {
            try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch { }
        }
    }

    internal static List<string> ParseCsvLine(string line)
    {
        var cols = new List<string>();
        var sb = new StringBuilder();
        bool inQuotes = false;
        for (int i = 0; i < line.Length; i++)
        {
            char c = line[i];
            if (inQuotes)
            {
                if (c == '"')
                {
                    if (i + 1 < line.Length && line[i + 1] == '"') { sb.Append('"'); i++; }
                    else inQuotes = false;
                }
                else sb.Append(c);
            }
            else if (c == '"') inQuotes = true;
            else if (c == ',') { cols.Add(sb.ToString()); sb.Clear(); }
            else sb.Append(c);
        }
        cols.Add(sb.ToString());
        return cols;
    }
}

public class HmiVariableExportLiveTests
{
    private static string RepoRoot => McpTestHost.RepoRoot;

    private static string McpExePath => McpTestHost.ResolveMcpExePath();

    private static (int ExitCode, string Stdout, string Stderr) RunCli(string toolName, object? argsObj = null)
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
            if (argsObj != null)
            {
                tmpArgFile = Path.Combine(Path.GetTempPath(), "mcp_cli_arg_" + Guid.NewGuid().ToString("N") + ".json");
                File.WriteAllText(tmpArgFile, JsonSerializer.Serialize(argsObj), new UTF8Encoding(false));
                psi.ArgumentList.Add("@" + tmpArgFile);
            }
            using Process p = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start inovance-autoshop-mcp.exe");
            string stdout = p.StandardOutput.ReadToEnd();
            string stderr = p.StandardError.ReadToEnd();
            p.WaitForExit(180_000);
            return (p.ExitCode, stdout, stderr);
        }
        finally
        {
            if (!string.IsNullOrEmpty(tmpArgFile) && File.Exists(tmpArgFile)) File.Delete(tmpArgFile);
        }
    }

    [SkippableFact]
    public void ExportHmiVariables_OptionalLiveProject_IsScopedFormattedReadOnlyAndRegressesOldTool()
    {
        string? projectPath = Environment.GetEnvironmentVariable("AUTOSHOP_HMI_E2E_PROJECT");
        string? folderName = Environment.GetEnvironmentVariable("AUTOSHOP_HMI_E2E_FOLDER");
        if (string.IsNullOrWhiteSpace(projectPath) || string.IsNullOrWhiteSpace(folderName) || !File.Exists(projectPath) && !Directory.Exists(projectPath))
            Skip.If(true, "Set AUTOSHOP_HMI_E2E_PROJECT and AUTOSHOP_HMI_E2E_FOLDER to a local AutoShop H530 project to run the live export test.");

        Assert.True(File.Exists(McpExePath), $"Build solution first so '{McpExePath}' exists.");
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        string projectDir = Directory.Exists(projectPath) ? projectPath : Path.GetDirectoryName(projectPath)!;
        string outPath = Path.Combine(Path.GetTempPath(), "inovance_hmi_e2e_" + Guid.NewGuid().ToString("N") + ".csv");
        try
        {
            var before = SnapshotProject(projectDir);
            var args = new { projectPath, folderName, outputPath = outPath, overwrite = false };
            var (code, stdout, stderr) = RunCli("autoshop_export_hmi_variables", args);
            Assert.True(code == 0, $"CLI failed ({code}): {stdout}\n{stderr}");
            using var doc = JsonDocument.Parse(stdout);
            JsonElement root = doc.RootElement;
            Assert.True(root.GetProperty("ok").GetBoolean());
            Assert.Equal("easymonitor_csv", root.GetProperty("format").GetString());
            Assert.Equal("GBK", root.GetProperty("encoding").GetString());
            Assert.True(root.GetProperty("rowCount").GetInt32() > 0);
            string[] warnings = root.GetProperty("warnings").EnumerateArray().Select(e => e.GetString()!).ToArray();
            // Only the documented constant-defaults note may be emitted; any address/type/struct warning is a failure here.
            Assert.All(warnings, w => Assert.StartsWith("FIXED_DEFAULTS:", w));
            JsonElement addrSync = root.GetProperty("addressSync");
            Assert.Equal("auto", addrSync.GetProperty("mode").GetString());
            Assert.True(addrSync.GetProperty("compileOk").GetBoolean());
            Assert.False(string.IsNullOrWhiteSpace(addrSync.GetProperty("fingerprint").GetString()));
            string[] tablesUsed = root.GetProperty("tablesUsed").EnumerateArray().Select(e => e.GetString()!).ToArray();
            Assert.NotEmpty(tablesUsed);
            Assert.Equal(tablesUsed.Length, tablesUsed.Distinct(StringComparer.OrdinalIgnoreCase).Count());

            // Scope must exactly match folder.txt VAR section for the requested folder.
            var folderMap = HmiVariableExportRules.ParseFolderTxtVarFoldersFile(projectDir, out bool sawVar);
            Assert.True(sawVar);
            Assert.True(folderMap.ContainsKey(folderName), $"Folder '{folderName}' missing in fixture folder.txt");
            Assert.Equal(folderMap[folderName].ToArray(), tablesUsed);
            foreach (string t in tablesUsed)
                Assert.True(File.Exists(Path.Combine(projectDir, t + ".gvt")), $"Table {t}.gvt missing");
            int sumRows = root.GetProperty("tableRowCounts").EnumerateArray().Sum(e => e.GetProperty("rowCount").GetInt32());
            Assert.Equal(root.GetProperty("rowCount").GetInt32(), sumRows);

            // File format + returned hash.
            byte[] raw = File.ReadAllBytes(outPath);
            Assert.False(raw.Length >= 3 && raw[0] == 0xEF && raw[1] == 0xBB && raw[2] == 0xBF);
            Assert.True(raw[^2] == (byte)'\r' && raw[^1] == (byte)'\n');
            string sha = Convert.ToHexString(SHA256.HashData(raw)).ToLowerInvariant();
            Assert.Equal(sha, root.GetProperty("sha256").GetString());
            Assert.Equal(raw.Length, root.GetProperty("byteLength").GetInt32());
            string text = Encoding.GetEncoding(936, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback).GetString(raw);
            Assert.DoesNotContain("\n", text.Replace("\r\n", ""));
            string[] lines = text.Split("\r\n");
            Assert.Equal("#变量导出文件（汇川）", lines[0]);
            Assert.Matches(@"^#\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}$", lines[1]);
            Assert.Matches(@"^#AutoShop:EasyMonitor\{[0-9A-F-]{36}\}$", lines[2]);
            Assert.Equal("名称,连接,数据类型,长度,数组计数,地址,采集周期,采集模式,上限,下限,初始值,注释,变量组Id", lines[17]);
            Assert.Equal(18 + sumRows, lines.Length - 1); // trailing empty from final CRLF
            var names = new HashSet<string>(StringComparer.Ordinal);
            var bitOwner = new Dictionary<ulong, string>();
            for (int i = 18; i < lines.Length - 1; i++)
            {
                List<string> cols = HmiVariableExportUnitTests.ParseCsvLine(lines[i]);
                Assert.Equal(13, cols.Count);
                Assert.True(names.Add(cols[0]), $"Duplicate leaf name: {cols[0]}");
                Assert.Equal("", cols[1]);
                Assert.Equal("1", cols[4]);
                Assert.Equal("", cols[8]);
                Assert.Equal("", cols[9]);
                Assert.Equal("", cols[10]);
                Assert.Equal("100ms", cols[6]);
                Assert.Equal("1", cols[7]);
                Assert.Equal("1", cols[12]);
                Assert.Matches(@"^(UB|UW) [0-9A-F]{7}$", cols[5]);
                Assert.Equal(cols[2] == "Bool", cols[5].StartsWith("UB ", StringComparison.Ordinal));
                Assert.Matches(@"^(Bool|Int16|UInt16|Int32|UInt32|Float|Double|String|WString|DateTime)$", cols[2]);
                ulong bitAddr = Convert.ToUInt64(cols[5].Substring(3), 16);
                int bits = cols[2] switch { "Bool" => 1, "Int16" or "UInt16" => 16, "Int32" or "UInt32" or "Float" => 32, "Double" => 64, _ => int.Parse(cols[3]) * 8 };
                for (int b = 0; b < bits; b++)
                {
                    ulong bit = bitAddr + (ulong)b;
                    Assert.False(bitOwner.ContainsKey(bit), $"Address overlap at bit 0x{bit:X} between {bitOwner.GetValueOrDefault(bit)} and {cols[0]}");
                    bitOwner[bit] = cols[0];
                }
            }

            // Read-only: no source file content or mtime changes.
            var after = SnapshotProject(projectDir);
            Assert.Equal(before.Count, after.Count);
            foreach (var kv in before)
                Assert.Equal(kv.Value, after[kv.Key]);

            // Existing output + overwrite=false -> explicit OUTPUT_EXISTS, file untouched.
            byte[] firstBytes = File.ReadAllBytes(outPath);
            var (code2, stdout2, _) = RunCli("autoshop_export_hmi_variables", args);
            using var doc2 = JsonDocument.Parse(stdout2);
            Assert.False(doc2.RootElement.GetProperty("ok").GetBoolean());
            Assert.Equal("OUTPUT_EXISTS", doc2.RootElement.GetProperty("code").GetString());
            Assert.Equal(firstBytes, File.ReadAllBytes(outPath));
            Assert.True(code2 != 0 || doc2.RootElement.TryGetProperty("code", out _));

            // Regression: existing autoshop_export_hmi_tags still works, returns ok, and is read-only by default:
            // the legacy tool now runs its native session in a throwaway temp copy and leaves the project untouched.
            string regCopy = Path.Combine(Path.GetTempPath(), "inovance_hmi_reg_" + Guid.NewGuid().ToString("N"));
            string regDir = Path.Combine(regCopy, "proj");
            CopyDirectory(projectDir, regDir);
            try
            {
                string regProj = Directory.GetFiles(regDir, "*.hcp", SearchOption.TopDirectoryOnly).FirstOrDefault() ?? regDir;
                var regBefore = SnapshotProject(regDir);
                var (code3, stdout3, stderr3) = RunCli("autoshop_export_hmi_tags", new { projectPath = regProj, format = "json" });
                Assert.True(code3 == 0, $"export_hmi_tags failed ({code3}): {stdout3}\n{stderr3}");
                using var doc3 = JsonDocument.Parse(stdout3);
                Assert.True(doc3.RootElement.GetProperty("ok").GetBoolean());
                Assert.True(doc3.RootElement.GetProperty("isolated").GetBoolean());
                Assert.False(doc3.RootElement.GetProperty("writeBack").GetBoolean());
                Assert.False(doc3.RootElement.GetProperty("sourceModified").GetBoolean());
                Assert.Equal(0, doc3.RootElement.GetProperty("modifiedFiles").GetArrayLength());
                var regAfter = SnapshotProject(regDir);
                Assert.Equal(regBefore.Count, regAfter.Count);
                foreach (var kv in regBefore)
                    Assert.Equal(kv.Value, regAfter[kv.Key]);

                // Output-path policy on the disposable copy (task book §3.4).
                string insideOut = Path.Combine(regDir, "exports", "e2e.csv");
                var insideDenied = RunCli("autoshop_export_hmi_variables", new { projectPath = regProj, folderName, outputPath = insideOut });
                using (var dInside = JsonDocument.Parse(insideDenied.Stdout))
                {
                    Assert.False(dInside.RootElement.GetProperty("ok").GetBoolean());
                    Assert.Equal("OUTPUT_INSIDE_SOURCE", dInside.RootElement.GetProperty("code").GetString());
                }
                Assert.False(Directory.Exists(Path.Combine(regDir, "exports")));

                var overwriteSource = RunCli("autoshop_export_hmi_variables", new { projectPath = regProj, folderName, outputPath = Path.Combine(regDir, "folder.txt"), overwrite = true, allowInsideProject = true });
                using (var dForbid = JsonDocument.Parse(overwriteSource.Stdout))
                {
                    Assert.False(dForbid.RootElement.GetProperty("ok").GetBoolean());
                    Assert.Equal("SOURCE_FILE_OVERWRITE_FORBIDDEN", dForbid.RootElement.GetProperty("code").GetString());
                }
                Assert.Equal(regBefore["folder.txt"], SnapshotProject(regDir)["folder.txt"]);

                var allowed = RunCli("autoshop_export_hmi_variables", new { projectPath = regProj, folderName, outputPath = insideOut, allowInsideProject = true, addressSync = "never" });
                Assert.True(allowed.ExitCode == 0, $"allowed export failed: {allowed.Stdout}\n{allowed.Stderr}");
                using (var dAllowed = JsonDocument.Parse(allowed.Stdout))
                {
                    Assert.True(dAllowed.RootElement.GetProperty("ok").GetBoolean());
                    Assert.True(dAllowed.RootElement.GetProperty("allowInsideProject").GetBoolean());
                    Assert.False(dAllowed.RootElement.GetProperty("overwritten").GetBoolean());
                }
                Assert.True(File.Exists(insideOut));
                byte[] firstInsideBytes = File.ReadAllBytes(insideOut);
                string firstInsideSha = Convert.ToHexString(SHA256.HashData(firstInsideBytes)).ToLowerInvariant();

                // Existing artifact inside + overwrite=true (opt-in still required) -> backed up first, then replaced.
                var overwriteArtifact = RunCli("autoshop_export_hmi_variables", new { projectPath = regProj, folderName, outputPath = insideOut, overwrite = true, allowInsideProject = true, addressSync = "never" });
                Assert.True(overwriteArtifact.ExitCode == 0, $"overwrite export failed: {overwriteArtifact.Stdout}\n{overwriteArtifact.Stderr}");
                string? backupPath = null;
                using (var dOver = JsonDocument.Parse(overwriteArtifact.Stdout))
                {
                    Assert.True(dOver.RootElement.GetProperty("ok").GetBoolean());
                    Assert.True(dOver.RootElement.GetProperty("overwritten").GetBoolean());
                    Assert.Equal(firstInsideSha, dOver.RootElement.GetProperty("sha256Before").GetString());
                    backupPath = dOver.RootElement.GetProperty("targetBackupPath").GetString();
                    Assert.False(string.IsNullOrWhiteSpace(backupPath));
                    Assert.True(File.Exists(backupPath));
                    Assert.Equal(firstInsideBytes, File.ReadAllBytes(backupPath!));
                }
                try { if (!string.IsNullOrEmpty(backupPath) && File.Exists(backupPath)) File.Delete(backupPath); } catch { }
            }
            finally
            {
                try { if (Directory.Exists(regCopy)) Directory.Delete(regCopy, true); } catch { }
            }
        }
        finally
        {
            try { if (File.Exists(outPath)) File.Delete(outPath); } catch { }
        }
    }

    // Full-directory snapshot: every file (no extension filter), content hash + mtime + size.
    private static Dictionary<string, string> SnapshotProject(string projectDir)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string file in Directory.EnumerateFiles(projectDir, "*", SearchOption.AllDirectories))
        {
            string rel = Path.GetRelativePath(projectDir, file);
            using FileStream fs = File.OpenRead(file);
            string hash = Convert.ToHexString(SHA256.HashData(fs));
            map[rel] = hash + "@" + File.GetLastWriteTimeUtc(file).Ticks + "@" + fs.Length;
        }
        return map;
    }

    private static void CopyDirectory(string srcDir, string dstDir)
    {
        Directory.CreateDirectory(dstDir);
        foreach (string file in Directory.EnumerateFiles(srcDir, "*", SearchOption.AllDirectories))
        {
            string rel = Path.GetRelativePath(srcDir, file);
            string target = Path.Combine(dstDir, rel);
            string? parent = Path.GetDirectoryName(target);
            if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
            File.Copy(file, target, overwrite: true);
        }
    }
}
