using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using InovanceAutoshop.Worker;
using Xunit;

namespace InovanceAutoshop.Tests;

// 完备性测试（方案 27 的 U/E 系列离线部分 + 原生基线逐行对照门禁）。
// 设计口径：任何无法确认/无法映射的变量都必须 fail-closed（报错），不允许静默跳过。
// 本文件不依赖 AutoShop 安装即可运行；只有带 AUTOSHOP_HMI_NATIVE_CSV/AUTOSHOP_HMI_OWN_CSV 的基线测试需要真实 CSV。
public class HmiVariableExportCompletenessTests
{
    // ---------------- 本地 CSV 解析（用于断言输出契约） ----------------
    private static List<string> ParseCsvLine(string line)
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

    private static List<string[]> ParseDataRows(byte[] raw)
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        string text = Encoding.GetEncoding(936, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback).GetString(raw);
        string[] lines = text.Split("\r\n");
        Assert.Equal(HmiVariableExportRules.ColumnRow, lines[17]);
        var rows = new List<string[]>();
        for (int i = 18; i < lines.Length - 1; i++)
            rows.Add(ParseCsvLine(lines[i]).ToArray());
        return rows;
    }

    // ================= U01 类型规格解析矩阵 =================
    [Theory]
    [InlineData("BOOL", "BOOL", new int[0], 1)]
    [InlineData("INT", "INT", new int[0], 1)]
    [InlineData("UINT", "UINT", new int[0], 1)]
    [InlineData("WORD", "WORD", new int[0], 1)]
    [InlineData("DINT", "DINT", new int[0], 1)]
    [InlineData("UDINT", "UDINT", new int[0], 1)]
    [InlineData("DWORD", "DWORD", new int[0], 1)]
    [InlineData("REAL", "REAL", new int[0], 1)]
    [InlineData("LREAL", "LREAL", new int[0], 1)]
    [InlineData("TIME", "TIME", new int[0], 1)]
    [InlineData("STRING", "STRING", new int[0], 1)]
    [InlineData("WSTRING", "WSTRING", new int[0], 1)]
    [InlineData("STRING<1>", "STRING<1>", new int[0], 1)]
    [InlineData("STRING<255>", "STRING<255>", new int[0], 1)]
    [InlineData("WSTRING<128>", "WSTRING<128>", new int[0], 1)]
    [InlineData("BOOL[300]", "BOOL", new[] { 300 }, 300)]
    [InlineData("STRING<18>[40]", "STRING<18>", new[] { 40 }, 40)]
    [InlineData("INT[2,3]", "INT", new[] { 2, 3 }, 6)]
    [InlineData("INT[2][3]", "INT", new[] { 2, 3 }, 6)]
    [InlineData("INT[2,3,4]", "INT", new[] { 2, 3, 4 }, 24)]
    [InlineData(" ST_Demo[50] ", "ST_Demo", new[] { 50 }, 50)]
    public void TypeSpec_ValidForms_AreParsedWithExactDimensions(string text, string baseType, int[] dims, int len)
    {
        HmiTypeSpec spec = HmiVariableExportRules.ParseTypeSpec(text);
        Assert.True(spec.Valid);
        Assert.Equal(baseType, spec.BaseType);
        Assert.Equal(dims, spec.Dimensions);
        Assert.Equal(len, spec.ArrayLen);
        Assert.Equal(dims.Length > 0, spec.IsArray);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("[10]")]
    [InlineData("INT[")]
    [InlineData("INT]")]
    [InlineData("INT[]")]
    [InlineData("INT[0]")]
    [InlineData("INT[-1]")]
    [InlineData("INT[+2]")]
    [InlineData("INT[1.5]")]
    [InlineData("INT[abc]")]
    [InlineData("INT[2,]")]
    [InlineData("INT[,2]")]
    [InlineData("INT[2]x")]
    [InlineData("INT[[2]]")]
    [InlineData("INT[2]]")]
    [InlineData("INT[1][1][1][1][1][1][1][1][1]")]
    [InlineData("INT[10000][1001]")]
    public void TypeSpec_InvalidForms_AreRejectedNotGuessed(string? text)
    {
        HmiTypeSpec spec = HmiVariableExportRules.ParseTypeSpec(text);
        Assert.False(spec.Valid);
        Assert.Empty(spec.Dimensions);
    }

    [Fact]
    public void TypeSpec_ArrayLenSaturatesAtIntMax_ButParserRejectsOver10M()
    {
        HmiTypeSpec huge = new("INT", new[] { 100000, 100000 }, true);
        Assert.Equal(int.MaxValue, huge.ArrayLen);
        HmiTypeSpec rejected = HmiVariableExportRules.ParseTypeSpec("INT[100000][100000]");
        Assert.False(rejected.Valid);
    }

    // ================= U02 数组索引/ID 展开格式 =================
    [Fact]
    public void FormatArrayIndex_MultiDimensional_RowMajorFullSweep()
    {
        int[] dims = { 2, 3, 4 };
        var seen = new HashSet<string>();
        for (int flat = 0; flat < 24; flat++)
        {
            string idx = HmiVariableExportRules.FormatArrayIndex(flat, dims);
            Assert.Matches(@"^\[\d,\d,\d\]$", idx);
            Assert.True(seen.Add(idx), "duplicate index " + idx);
            int a = flat / 12, b = flat / 4 % 3, c = flat % 4;
            Assert.Equal($"[{a},{b},{c}]", idx);
        }
        Assert.Equal(24, seen.Count);
        Assert.Equal("", HmiVariableExportRules.FormatArrayIndex(0, Array.Empty<int>()));
    }

    // ================= U03 EasyMonitor 类型/长度映射全矩阵 =================
    [Theory]
    [InlineData("BOOL", "Bool", "1")]
    [InlineData("bool", "Bool", "1")]
    [InlineData("INT", "Int16", "2")]
    [InlineData("UINT", "UInt16", "2")]
    [InlineData("WORD", "UInt16", "2")]
    [InlineData("DINT", "Int32", "4")]
    [InlineData("UDINT", "UInt32", "4")]
    [InlineData("DWORD", "UInt32", "4")]
    [InlineData("REAL", "Float", "4")]
    [InlineData("LREAL", "Double", "8")]
    [InlineData("STRING<1>", "String", "1")]
    [InlineData("STRING<18>", "String", "18")]
    [InlineData("STRING<255>", "String", "255")]
    [InlineData("string<20>", "String", "20")]
    [InlineData("WSTRING<1>", "WString", "1")]
    [InlineData("WSTRING<8>", "WString", "8")]
    public void PrimitiveMap_FullSupportedMatrix(string plc, string easy, string len)
    {
        var m = HmiVariableExportRules.MapPrimitiveToEasyMonitor(plc, 0);
        Assert.NotNull(m);
        Assert.Equal(easy, m!.Value.EasyType);
        Assert.Equal(len, m.Value.Length);
    }

    [Theory]
    [InlineData("STRING", 0, "String", "128")]
    [InlineData("STRING", -1, "String", "128")]
    [InlineData("STRING", 144, "String", "18")]
    [InlineData("STRING", 160, "String", "20")]
    [InlineData("WSTRING", 0, "WString", "128")]
    [InlineData("WSTRING", 128, "WString", "8")]
    [InlineData("WSTRING", 64, "WString", "4")]
    public void PrimitiveMap_BareStringUsesNativeBitLengthOr128Fallback(string plc, int bits, string easy, string len)
    {
        var m = HmiVariableExportRules.MapPrimitiveToEasyMonitor(plc, bits);
        Assert.NotNull(m);
        Assert.Equal(easy, m!.Value.EasyType);
        Assert.Equal(len, m.Value.Length);
    }

    [Theory]
    [InlineData("BOOL")]
    [InlineData("INT")]
    [InlineData("UINT")]
    [InlineData("WORD")]
    [InlineData("DINT")]
    [InlineData("UDINT")]
    [InlineData("DWORD")]
    [InlineData("REAL")]
    [InlineData("LREAL")]
    [InlineData("TIME")]
    [InlineData("STRING")]
    [InlineData("WSTRING")]
    [InlineData("STRING<18>")]
    [InlineData("WSTRING<8>")]
    public void IsEasyMonitorPrimitive_RecognizesDeclaredPrimitiveSet(string t) =>
        Assert.True(HmiVariableExportRules.IsEasyMonitorPrimitive(t));

    [Theory]
    [InlineData("POINTER")]
    [InlineData("ST_气缸")]
    [InlineData("_sMC_CAM_NODE")]
    [InlineData("DATE_AND_TIME")]
    [InlineData("")]
    public void IsEasyMonitorPrimitive_RejectsNonPrimitiveNames(string t) =>
        Assert.False(HmiVariableExportRules.IsEasyMonitorPrimitive(t));

    // 修复 HMI-D02：TIME 被 IsEasyMonitorPrimitive 认作原生基础类型但 EasyMonitor 映射不存在；
    // 引擎对任何无法映射的基础类型/成员类型/未知结构体/加载失败均已改为 FatalIssues（fail-closed），不再 warning+skip。
    [Fact]
    public void DefectD02_TimeUnmappedPrimitive_MustFailClosedNotBeSkipped()
    {
        Assert.True(HmiVariableExportRules.IsEasyMonitorPrimitive("TIME"));
        Assert.Null(HmiVariableExportRules.MapPrimitiveToEasyMonitor("TIME", 0));
    }

    // 修复 HMI-D03：结构体内基础类型数组成员展开出的每个元素，原生注释列为空；标量成员保留成员注释。
    [Fact]
    public void DefectD03_StructPrimitiveArrayMemberComment_IsEmpty_ScalarMemberKeepsComment()
    {
        Assert.Equal("", HmiVariableExportRules.StructMemberComment(isArrayMember: true, "对中用户坐标X"));
        Assert.Equal("对中用户坐标X", HmiVariableExportRules.StructMemberComment(isArrayMember: false, "对中用户坐标X"));
        Assert.Equal("", HmiVariableExportRules.StructMemberComment(isArrayMember: false, null));
    }

    // ================= U04 地址格式/位地址展开 =================
    [Theory]
    [InlineData(true, 0x0000000u, "UB 0000000")]
    [InlineData(true, 0x2201BB0u, "UB 2201BB0")]
    [InlineData(false, 0x0603E80u, "UW 0603E80")]
    [InlineData(false, 0x0FFFFFFFu, "UW FFFFFFF")]
    public void MakeAddress_FormattingContract(bool isBool, uint addr, string expected) =>
        Assert.Equal(expected, HmiVariableExportRules.MakeAddress(isBool, addr));

    // 修复 HMI-D05：地址列固定 7 位十六进制；>=0x10000000 不再静默输出 8 位，而是在规则层拒绝并由导出层转 FatalIssues。
    [Fact]
    public void DefectD05_AddressAboveSevenHexDigits_MustThrowNotEmitEightDigits()
    {
        Assert.True(HmiVariableExportRules.IsBitAddressInRange(0x0FFFFFFFu));
        Assert.False(HmiVariableExportRules.IsBitAddressInRange(0x10000000u));
        Assert.Throws<ArgumentOutOfRangeException>(() => HmiVariableExportRules.MakeAddress(false, 0x10000000u));
        Assert.Throws<ArgumentOutOfRangeException>(() => HmiVariableExportRules.MakeAddress(true, 0x10000000u));
    }

    // 修复 HMI-D04：逐叶地址范围重叠校验（含结构体成员）与边界/范围校验。
    [Fact]
    public void D04_LeafBitRangeOverlap_IsDetected()
    {
        var ranges = new[]
        {
            new HmiVariableExportRules.HmiBitRange("T.S[0].a", 0x1000, 16),
            new HmiVariableExportRules.HmiBitRange("T.S[0].b", 0x1010, 16),
            new HmiVariableExportRules.HmiBitRange("T.S[1].a", 0x1018, 16), // overlaps b at 0x1010..0x1020
        };
        string? overlap = HmiVariableExportRules.FindFirstBitRangeOverlap(ranges);
        Assert.NotNull(overlap);
        Assert.Contains("T.S[0].b", overlap);
        Assert.Contains("T.S[1].a", overlap);
        Assert.Null(HmiVariableExportRules.FindFirstBitRangeOverlap(new[]
        {
            new HmiVariableExportRules.HmiBitRange("T.S[0].a", 0x1000, 16),
            new HmiVariableExportRules.HmiBitRange("T.S[0].b", 0x1010, 16),
        }));
    }

    [Fact]
    public void MakeRow_BoolUsesBitPrefix_OthersUseWordPrefix()
    {
        HmiCsvRow b = HmiVariableExportRules.MakeRow("b", "Bool", "1", 0x10, "BOOL", null);
        Assert.Equal("UB 0000010", b.Address);
        Assert.Equal("", b.Comment);
        HmiCsvRow w = HmiVariableExportRules.MakeRow("i", "Int16", "2", 0x10, "INT", "c");
        Assert.Equal("UW 0000010", w.Address);
        HmiCsvRow f = HmiVariableExportRules.MakeRow("f", "Float", "4", 0x20, "REAL", "c");
        Assert.Equal("UW 0000020", f.Address);
        // 小写 baseType 仍走 Bool 判断（大小写不敏感）。
        Assert.Equal("UB 0000010", HmiVariableExportRules.MakeRow("b2", "Bool", "1", 0x10, "bool", "").Address);
    }

    // ================= U05 数组初始化注释解析 =================
    [Theory]
    [InlineData("", new string[0])]
    [InlineData("OFF", new string[0])]
    [InlineData("[]", new string[0])]
    [InlineData("[ ]", new[] { "" })] // 单个空格不是空串：当前解析为一个空注释项（调用方按缺省空处理）
    [InlineData("[, \u0007停止NC]", new[] { "", "停止NC" })]
    [InlineData("[, \u0007停止NC, OFF\u0007启动按钮, 2(), \u0007料多光眼]", new[] { "", "停止NC", "启动按钮", "", "", "料多光眼" })]
    [InlineData("[ON, OFF, 3()]", new[] { "", "", "", "", "" })]
    [InlineData("[0()]", new string[0])]
    [InlineData("[\u0007只有注释]", new[] { "只有注释" })]
    [InlineData("[1\u0007a\u0007b]", new[] { "a\u0007b" })]
    [InlineData("[  \u0007头部空格,  5()]", new[] { "头部空格", "" })] // " 5()" 带前导空格，不匹配 ^(\d+)\(\)$，按普通空值处理
    public void ArrayInitComments_CoverAllDocumentedShapes(string init, string[] expected)
    {
        Assert.Equal(expected, HmiVariableExportRules.ParseArrayInitComments(init).ToArray());
    }

    [Fact]
    public void ArrayInitComments_UnbracketedOrTruncatedTextYieldsEmpty()
    {
        Assert.Empty(HmiVariableExportRules.ParseArrayInitComments(null));
        Assert.Empty(HmiVariableExportRules.ParseArrayInitComments("[a"));
        Assert.Empty(HmiVariableExportRules.ParseArrayInitComments("a]"));
    }

    // ================= U06 CSV 转义与整文件契约 =================
    [Theory]
    [InlineData(null, "")]
    [InlineData("", "")]
    [InlineData("abc", "abc")]
    [InlineData("a\"b", "a\"\"b")]
    [InlineData("a\r\nb", "a b")]
    [InlineData("a\rb", "a b")]
    [InlineData("a\nb", "a b")]
    [InlineData("a\r\n\r\nb", "a  b")]
    [InlineData("\"\"", "\"\"\"\"")]
    [InlineData("中文,注释", "中文,注释")]
    public void EscapeCsvQuoted_EsFoldedAndQuotesDoubled(string? input, string expected) =>
        Assert.Equal(expected, HmiVariableExportRules.EscapeCsvQuoted(input));

    [Fact]
    public void BuildCsvText_EmptyRowsStillEmitsCompleteHeader()
    {
        var guid = Guid.Parse("2fa87e72-5e8f-4f8c-a44b-ef87544035d0");
        string text = HmiVariableExportRules.BuildCsvText(Array.Empty<HmiCsvRow>(), new DateTime(2027, 1, 1, 12, 34, 56), guid);
        Assert.StartsWith("#变量导出文件（汇川）\r\n#2027-01-01 12:34:56\r\n#AutoShop:EasyMonitor{2FA87E72-5E8F-4F8C-A44B-EF87544035D0}\r\n", text);
        Assert.Equal(4 + HmiVariableExportRules.ColumnDocLines.Length + 2, text.Split("\r\n").Length); // trailing empty
        Assert.DoesNotContain("\n", text.Replace("\r\n", ""));
        Assert.EndsWith(HmiVariableExportRules.ColumnRow + "\r\n", text);
    }

    [Theory]
    [InlineData("H5U", "H5U.dll", "H5uTcpMonitor")]
    [InlineData("H5U-A8", "H5U-A8.dll", "H5uTcpMonitor")]
    [InlineData("H5U", "", "H5uTcpMonitor")]
    [InlineData("", "H5U.dll", "H5uTcpMonitor")]
    [InlineData("H6U", "H6U.dll", "EasyMonitor")]
    [InlineData("H6UA8", "H6UA8.dll", "EasyMonitor")]
    [InlineData("E321-40", "E321-40.dll", "EasyMonitor")]
    public void ResolveProtocolName_MatchesNativeH5uVsEasyProtocolHeader(string modal, string hardware, string expected)
    {
        var doc = XDocument.Parse($"<project><GCMModal>{modal}</GCMModal><HardwareFile>{hardware}</HardwareFile></project>");
        Assert.Equal(expected, HmiVariableExportRules.ResolveProtocolName(doc));
    }

    [Fact]
    public void BuildCsvText_H5UProtocolToken_WritesH5uTcpMonitorLine3()
    {
        var guid = Guid.Parse("2fa87e72-5e8f-4f8c-a44b-ef87544035d0");
        string text = HmiVariableExportRules.BuildCsvText(Array.Empty<HmiCsvRow>(), new DateTime(2027, 1, 1, 12, 34, 56), guid, "H5uTcpMonitor");
        Assert.StartsWith("#变量导出文件（汇川）\r\n#2027-01-01 12:34:56\r\n#AutoShop:H5uTcpMonitor{2FA87E72-5E8F-4F8C-A44B-EF87544035D0}\r\n", text);
    }

    [Fact]
    public void BuildCsvText_RowsHave13Columns_ExactFixedColumnsAndEscaping()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var rows = new[]
        {
            HmiVariableExportRules.MakeRow("a\"b", "Bool", "1", 0x2201BB0, "BOOL", "x,y\r\nz"),
            HmiVariableExportRules.MakeRow("中文", "Int16", "2", 0x22165C0, "INT", "")
        };
        string text = HmiVariableExportRules.BuildCsvText(rows, new DateTime(2027, 1, 1), Guid.Empty);
        string[] lines = text.Split("\r\n");
        var r0 = ParseCsvLine(lines[18]);
        Assert.Equal(13, r0.Count);
        Assert.Equal(new[] { "a\"b", "", "Bool", "1", "1", "UB 2201BB0", "100ms", "1", "", "", "", "x,y z", "1" }, r0.ToArray());
        var r1 = ParseCsvLine(lines[19]);
        Assert.Equal(13, r1.Count);
        Assert.Equal("中文", r1[0]);
        Assert.Equal("UW 22165C0", r1[5]);
        Assert.Equal("", r1[11]);
        // GBK 严格编码可无损往返且无 BOM。
        byte[] gbk = Encoding.GetEncoding(936, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback).GetBytes(text);
        Assert.False(gbk.Length >= 3 && gbk[0] == 0xEF && gbk[1] == 0xBB && gbk[2] == 0xBF);
        Assert.Equal(text, Encoding.GetEncoding(936).GetString(gbk));
    }

    [Fact]
    public void BuildCsvText_GbkNonRepresentableCharacters_ThrowUnderStrictGbk_AndEngineAbortsInsteadOfLossyFallback()
    {
        // 纯 BuildCsvText 不做编码；字符如 emoji 在严格 GBK 下会抛 EncoderFallbackException。
        // 引擎捕获该异常后返回 CSV_ENCODING_LOSS 并拒绝写文件（不再降级为 '?' + 警告），见 P0/P1 live 用例。
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        string text = HmiVariableExportRules.BuildCsvText(new[] { HmiVariableExportRules.MakeRow("A😀", "Bool", "1", 0, "BOOL", "") }, new DateTime(2027, 1, 1), Guid.Empty);
        Encoding strict = Encoding.GetEncoding(936, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
        Assert.Throws<EncoderFallbackException>(() => strict.GetBytes(text));
    }

    [Fact]
    public void BuildCsvText_OneRecordPerRow_EvenWithControlCharsInComment()
    {
        string text = HmiVariableExportRules.BuildCsvText(new[]
        {
            HmiVariableExportRules.MakeRow("v", "String", "18", 0x10, "STRING<18>", "含\x06控制符和\"引号\"\r\n换行")
        }, new DateTime(2027, 1, 1), Guid.Empty);
        string[] lines = text.Split("\r\n");
        Assert.Equal(20, lines.Length); // 3 文件头+13 列说明+空行+表头+1 数据行+尾部空
        Assert.Equal(13, ParseCsvLine(lines[18]).Count);
    }

    // ================= U07 folder.txt 作用域解析边界 =================
    [Fact]
    public void FolderParser_LfOnly_Bom_CrOnly_AndUppercaseExtension()
    {
        string text = "\uFEFFAutoShop\nVAR\nROOT\n\tFOLDER\tF1\n\t\tFILE\tA.GVT\n\t\tFILE\tB.gvt\n";
        var m1 = HmiVariableExportRules.ParseFolderTxtVarFoldersText(text, out bool saw1);
        Assert.True(saw1);
        Assert.Equal(new[] { "A", "B" }, m1["F1"].ToArray());

        string cr = "AutoShop\rVAR\rROOT\r\tFOLDER\tF2\r\t\tFILE\tC.gvt\rFB\r";
        var m2 = HmiVariableExportRules.ParseFolderTxtVarFoldersText(cr, out bool saw2);
        Assert.True(saw2);
        Assert.Equal(new[] { "C" }, m2["F2"].ToArray());
    }

    [Fact]
    public void FolderParser_StopsAtNextSection_AndRootFileNeverLeaks()
    {
        const string text = "VAR\nROOT\n\tFILE\tRoot.gvt\n\tFOLDER\tF\n\t\tFILE\tA.gvt\n\t\tFILE\tX.txt\nFB\n\tFOLDER\tNotVar\n\t\tFILE\tB.gvt\n";
        var m = HmiVariableExportRules.ParseFolderTxtVarFoldersText(text, out bool saw);
        Assert.True(saw);
        Assert.Single(m);
        Assert.Equal(new[] { "A" }, m["F"].ToArray());
    }

    [Fact]
    public void FolderParser_FolderBeforeAnyFile_AndNestedIndentIgnored()
    {
        const string text = "VAR\n\tFOLDER\tEmpty\n\tFOLDER\tF\n\t\tFOLDER\tSub\n\t\t\tFILE\tNested.gvt\n\t\tFILE\tDirect.gvt\n";
        var m = HmiVariableExportRules.ParseFolderTxtVarFoldersText(text, out bool saw);
        Assert.True(saw);
        Assert.Empty(m["Empty"]);
        Assert.Equal(new[] { "Nested", "Direct" }, m["F"].ToArray());
    }

    [Fact]
    public void FolderParser_EmptyOrNullSafety()
    {
        var m = HmiVariableExportRules.ParseFolderTxtVarFoldersText("", out bool saw);
        Assert.False(saw);
        Assert.Empty(m);
        var m2 = HmiVariableExportRules.ParseFolderTxtVarFoldersFile(Path.Combine(Path.GetTempPath(), "nonexistent_" + Guid.NewGuid().ToString("N")), out bool found);
        Assert.False(found);
        Assert.Empty(m2);
    }

    // ================= U08 输出路径策略 =================
    [Fact]
    public void OutputPolicy_RejectsEmptyUncDeviceAndInvalidChars()
    {
        string src = Path.Combine(Path.GetTempPath(), "hmi_src_" + Guid.NewGuid().ToString("N"));
        Assert.Equal(HmiOutputPolicy.CodeInvalidArgument, HmiOutputPolicy.Check("", src, false, false).Code);
        Assert.Equal(HmiOutputPolicy.CodeInvalidArgument, HmiOutputPolicy.Check("   ", src, false, false).Code);
        Assert.Equal(HmiOutputPolicy.CodeUnsupportedPath, HmiOutputPolicy.Check(@"\\server\share\a.csv", src, false, false).Code);
        Assert.Equal(HmiOutputPolicy.CodeUnsupportedPath, HmiOutputPolicy.Check(@"\\?\C:\a.csv", src, false, false).Code);
        Assert.Equal(HmiOutputPolicy.CodeUnsupportedPath, HmiOutputPolicy.Check(@"\\.\C:\a.csv", src, false, false).Code);
        Assert.Equal(HmiOutputPolicy.CodeUnsupportedPath, HmiOutputPolicy.Check("//server/share/a.csv", src, false, false).Code);
        foreach (char c in "<>\"|?*")
        {
            string p = Path.Combine(Path.GetTempPath(), "bad" + c + ".csv");
            Assert.Equal(HmiOutputPolicy.CodeInvalidArgument, HmiOutputPolicy.Check(p, src, false, false).Code);
        }
    }

    [Fact]
    public void OutputPolicy_OutsideSource_OverwriteSemantics()
    {
        string src = Path.Combine(Path.GetTempPath(), "hmi_src_" + Guid.NewGuid().ToString("N"));
        string dir = Path.Combine(Path.GetTempPath(), "hmi_out_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string target = Path.Combine(dir, "out.csv");
            HmiOutputCheck c1 = HmiOutputPolicy.Check(target, src, false, false);
            Assert.True(c1.Ok);
            Assert.False(c1.InsideSource);
            Assert.False(c1.OverwritesExisting);

            File.WriteAllText(target, "x");
            HmiOutputCheck c2 = HmiOutputPolicy.Check(target, src, false, false);
            Assert.False(c2.Ok);
            Assert.Equal(HmiOutputPolicy.CodeOutputExists, c2.Code);

            HmiOutputCheck c3 = HmiOutputPolicy.Check(target, src, true, false);
            Assert.True(c3.Ok);
            Assert.True(c3.OverwritesExisting);
            Assert.False(c3.InsideSource);

            HmiOutputCheck dirCheck = HmiOutputPolicy.Check(dir, src, true, false);
            Assert.False(dirCheck.Ok);
            Assert.Equal(HmiOutputPolicy.CodeOutputExists, dirCheck.Code);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public void OutputPolicy_InsideSource_AllowsOnlyDeclaredArtifactsWithFlag()
    {
        string src = Path.Combine(Path.GetTempPath(), "hmi_src_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(src, "exports"));
        try
        {
            string csv = Path.Combine(src, "exports", "a.csv");
            // 默认禁止写入工程目录（即使匹配 artifact glob 也不行）
            HmiOutputCheck deny = HmiOutputPolicy.Check(csv, src, false, false);
            Assert.False(deny.Ok);
            Assert.Equal(HmiOutputPolicy.CodeOutputInsideSource, deny.Code);

            // allowInsideProject=true 且命中 exports/*.csv
            HmiOutputCheck ok = HmiOutputPolicy.Check(csv, src, false, true);
            Assert.True(ok.Ok);
            Assert.True(ok.InsideSource);
            Assert.False(ok.OverwritesExisting);

            // 已存在 artifact：overwrite=false -> OUTPUT_EXISTS；true -> OK=true
            File.WriteAllText(csv, "x");
            Assert.Equal(HmiOutputPolicy.CodeOutputExists, HmiOutputPolicy.Check(csv, src, false, true).Code);
            HmiOutputCheck ow = HmiOutputPolicy.Check(csv, src, true, true);
            Assert.True(ow.Ok);
            Assert.True(ow.OverwritesExisting);

            // 工程内普通文件永远禁止覆盖
            string sourceFile = Path.Combine(src, "MAIN.ST");
            File.WriteAllText(sourceFile, "x");
            HmiOutputCheck sf = HmiOutputPolicy.Check(sourceFile, src, true, true);
            Assert.False(sf.Ok);
            Assert.Equal(HmiOutputPolicy.CodeSourceOverwriteForbidden, sf.Code);

            // 未命中 artifact glob 的新路径拒绝
            HmiOutputCheck other = HmiOutputPolicy.Check(Path.Combine(src, "exports", "a.txt"), src, false, true);
            Assert.False(other.Ok);
            Assert.Equal(HmiOutputPolicy.CodeOutputInsideSource, other.Code);

            // hmi_exports / reports 及大小写不敏感
            Assert.True(HmiOutputPolicy.Check(Path.Combine(src, "hmi_exports", "b.csv"), src, false, true).Ok);
            Assert.True(HmiOutputPolicy.Check(Path.Combine(src, "reports", "sub", "c.csv"), src, false, true).Ok);
            Assert.True(HmiOutputPolicy.Check(Path.Combine(src, "EXPORTS", "D.CSV"), src, false, true).Ok);
        }
        finally
        {
            try { Directory.Delete(src, true); } catch { }
        }
    }

    [Theory]
    [InlineData("exports/*.csv", "exports/a.csv", true)]
    [InlineData("exports/*.csv", "exports/sub/a.csv", false)]
    [InlineData("exports/**/*.csv", "exports/sub/deep/a.csv", true)]
    [InlineData("reports/*.csv", "reports/a.csv", true)]
    [InlineData("reports/*.csv", "reports/a.csv.bak", false)]
    [InlineData("hmi_exports/*.csv", "hmi_exports/a.csv", true)]
    [InlineData("exports/*.csv", "exports\\a.csv", true)]
    [InlineData("exports/*.csv", "exports/../a.csv", false)]
    [InlineData("exports/*.csv", "other/a.csv", false)]
    public void GlobMatch_ArtifactPatterns(string glob, string rel, bool expected) =>
        Assert.Equal(expected, HmiOutputPolicy.GlobMatch(glob, rel));

    // ================= 原生基线逐行对照门禁（真实工程） =================
    // 用法：设置 AUTOSHOP_HMI_NATIVE_CSV=AutoShop 原生"导出为HMI变量"CSV、AUTOSHOP_HMI_OWN_CSV=同一工程同一批变量表的 headless 导出 CSV 后运行。
    // 断言：忽略文件头 3 行（导出时间、GUID）后，原生与自家 CSV 的数据行逐行、逐列（名称/连接/类型/长度/数组计数/地址/采集周期/采集模式/上下限/初始值/注释/变量组Id）完全一致。
    [SkippableFact]
    public void NativeBaseline_RealProject_RowsColumnsExactMatch()
    {
        string? nativePath = Environment.GetEnvironmentVariable("AUTOSHOP_HMI_NATIVE_CSV");
        string? ownPath = Environment.GetEnvironmentVariable("AUTOSHOP_HMI_OWN_CSV");
        if (string.IsNullOrWhiteSpace(nativePath) || string.IsNullOrWhiteSpace(ownPath) || !File.Exists(nativePath) || !File.Exists(ownPath))
            Skip.If(true, "Set AUTOSHOP_HMI_NATIVE_CSV and AUTOSHOP_HMI_OWN_CSV to compare a real project export against the AutoShop native export.");

        List<string[]> nat = ParseDataRows(File.ReadAllBytes(nativePath));
        List<string[]> own = ParseDataRows(File.ReadAllBytes(ownPath));
        Assert.Equal(nat.Count, own.Count);

        int nameDiff = 0, addrDiff = 0, commentDiff = 0, otherDiff = 0;
        var samples = new List<string>();
        for (int i = 0; i < nat.Count; i++)
        {
            var a = nat[i]; var b = own[i];
            Assert.Equal(13, a.Length);
            Assert.Equal(13, b.Length);
            if (a[0] != b[0])
            {
                nameDiff++;
                if (samples.Count < 10) samples.Add($"row {i + 1}: name native='{a[0]}' own='{b[0]}'");
                continue;
            }
            for (int c = 1; c < 13; c++)
            {
                if (a[c] == b[c]) continue;
                if (c == 5) { addrDiff++; if (samples.Count < 20) samples.Add($"row {i + 1} {a[0]} [{a[2]} {a[3]}]: 地址 native='{a[5]}' own='{b[5]}'"); }
                else if (c == 11) { commentDiff++; if (samples.Count < 25) samples.Add($"row {i + 1} {a[0]}: 注释 native='{a[11]}' own='{b[11]}'"); }
                else { otherDiff++; if (samples.Count < 30) samples.Add($"row {i + 1} {a[0]} col{c}: native='{a[c]}' own='{b[c]}'"); }
            }
        }
        string summary = $"nativeRows={nat.Count} ownRows={own.Count} nameDiff={nameDiff} addrDiff={addrDiff} commentDiff={commentDiff} otherDiff={otherDiff}\n" + string.Join("\n", samples);
        Assert.True(addrDiff == 0, "地址列存在差异（S1，必须为 0）:\n" + summary);
        Assert.True(commentDiff == 0, "注释列存在差异:\n" + summary);
        Assert.True(otherDiff == 0 && nameDiff == 0, "名称/其余列存在差异:\n" + summary);
    }

    [SkippableFact]
    public void NativeBaseline_FileContract_HashAndHeader()
    {
        string? ownPath = Environment.GetEnvironmentVariable("AUTOSHOP_HMI_OWN_CSV");
        if (string.IsNullOrWhiteSpace(ownPath) || !File.Exists(ownPath))
            Skip.If(true, "Set AUTOSHOP_HMI_OWN_CSV to validate an exported CSV file contract.");
        byte[] raw = File.ReadAllBytes(ownPath);
        Assert.False(raw.Length >= 3 && raw[0] == 0xEF && raw[1] == 0xBB && raw[2] == 0xBF);
        Assert.True(raw.Length > 2 && raw[^2] == (byte)'\r' && raw[^1] == (byte)'\n');
        string text = Encoding.GetEncoding(936, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback).GetString(raw);
        Assert.DoesNotContain("\n", text.Replace("\r\n", ""));
        string[] lines = text.Split("\r\n");
        Assert.Equal("#变量导出文件（汇川）", lines[0]);
        Assert.Matches(@"^#\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}$", lines[1]);
        Assert.Matches(@"^#AutoShop:EasyMonitor\{[0-9A-F-]{36}\}$", lines[2]);
        Assert.Equal(HmiVariableExportRules.ColumnRow, lines[17]);
        for (int i = 18; i < lines.Length - 1; i++)
        {
            var cols = ParseCsvLine(lines[i]);
            Assert.Equal(13, cols.Count);
            Assert.Equal("", cols[1]);
            Assert.Equal("1", cols[4]);
            Assert.Matches(@"^(UB|UW) [0-9A-F]{7}$", cols[5]);
            Assert.Equal("100ms", cols[6]);
            Assert.Equal("1", cols[7]);
            Assert.Equal("", cols[8]);
            Assert.Equal("", cols[9]);
            Assert.Equal("", cols[10]);
            Assert.Equal("1", cols[12]);
        }
    }
}
