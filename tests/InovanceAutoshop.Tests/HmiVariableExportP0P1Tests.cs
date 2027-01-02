using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using InovanceAutoshop.Worker;
using Xunit;

namespace InovanceAutoshop.Tests;

// P0/P1 补测：规则层地址/表项边界、合成工程原生真值逐行对照、live fail-closed 场景固化、
// 输出失败原子性、变量改名/删除/地址表残留旧名交叉校验、非 GBK 字符 fail-closed。
public class HmiVariableExportP0P1RulesTests
{
    [Theory]
    [InlineData(0x0, 1, 0x0, true, "")]
    [InlineData(0x0FFFFFFF, 0x10000000, 0x0FFFFFFF, true, "")]
    public void TryValidateLeafAddress_ValidBoundary(ulong raw, ulong ownerEnd, uint expected, bool ok, string expectedCode)
    {
        bool r = HmiVariableExportRules.TryValidateLeafAddress("T", "v", raw, ownerEnd, out uint addr, out string code, out string message);
        Assert.Equal(ok, r);
        Assert.Equal(expected, addr);
        Assert.Equal(expectedCode, code);
        Assert.Equal("", message);
    }

    [Fact]
    public void TryValidateLeafAddress_OutOfSevenHexRange_ReturnsAddrOutOfRange()
    {
        bool r = HmiVariableExportRules.TryValidateLeafAddress("MainVar", "v", 0x10000000, 0x10000010, out uint addr, out string code, out string message);
        Assert.False(r);
        Assert.Equal(0u, addr);
        Assert.Equal("ADDR_OUT_OF_RANGE", code);
        Assert.Contains("MainVar.v", message);
        Assert.Contains("0x10000000", message);
    }

    [Theory]
    [InlineData(0x1000u, 0x1000u)] // raw == ownerEnd: first leaf outside declared range
    [InlineData(0x1001u, 0x1000u)]
    public void TryValidateLeafAddress_LayoutOutOfOwnerRange_ReturnsAddrLayoutOutOfRange(uint raw, uint ownerEnd)
    {
        bool r = HmiVariableExportRules.TryValidateLeafAddress("MainVar", "st.member", raw, ownerEnd, out uint addr, out string code, out string message);
        Assert.False(r);
        Assert.Equal(0u, addr);
        Assert.Equal("ADDR_LAYOUT_OUT_OF_RANGE", code);
        Assert.Contains("MainVar.st.member", message);
        Assert.Contains("0x" + ownerEnd.ToString("X"), message);
    }

    [Fact]
    public void ValidateTableEntry_NullPointerOrEmptyName_FailsClosedWithTableEntryInvalid()
    {
        var nullIssue = HmiVariableExportRules.ValidateTableEntry("MainVar", 3, pointerPresent: false, name: null);
        Assert.NotNull(nullIssue);
        Assert.Equal("TABLE_ENTRY_INVALID", nullIssue!.Value.Code);
        Assert.Contains("MainVar", nullIssue.Value.Message);
        Assert.Contains("#3", nullIssue.Value.Message);

        foreach (string? bad in new[] { null, "", "   ", "\t" })
        {
            var issue = HmiVariableExportRules.ValidateTableEntry("MainVar", 7, pointerPresent: true, name: bad);
            Assert.NotNull(issue);
            Assert.Equal("TABLE_ENTRY_INVALID", issue!.Value.Code);
            Assert.Contains("#7", issue.Value.Message);
        }

        Assert.Null(HmiVariableExportRules.ValidateTableEntry("MainVar", 0, pointerPresent: true, name: "bFlag"));
    }
}

public class HmiVariableExportP0P1LiveTests
{
    private static string RepoRoot => McpTestHost.RepoRoot;
    private static string McpExePath => McpTestHost.ResolveMcpExePath();

    private static (int ExitCode, string Stdout, string Stderr) RunCli(string toolName, object? argsObj = null, IDictionary<string, string?>? env = null)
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
            if (env != null)
            {
                foreach (var kv in env)
                {
                    if (kv.Value == null) psi.Environment.Remove(kv.Key);
                    else psi.Environment[kv.Key] = kv.Value;
                }
            }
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
            p.WaitForExit(240_000);
            return (p.ExitCode, stdout, stderr);
        }
        finally
        {
            if (!string.IsNullOrEmpty(tmpArgFile) && File.Exists(tmpArgFile)) File.Delete(tmpArgFile);
        }
    }

    private static JsonElement Json(string stdout)
    {
        using var doc = JsonDocument.Parse(stdout);
        return doc.RootElement.Clone();
    }

    private static object ExportArgs(string projectPath, string outputPath, string addressSync = "never", bool overwrite = false) => new
    {
        projectPath,
        tables = new[] { "MainVar" },
        outputPath,
        addressSync,
        overwrite
    };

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

    private static string NewProjectCopy(string fixtureProjectDir, string tempRoot, string name)
    {
        string dst = Path.Combine(tempRoot, name);
        CopyDirectory(fixtureProjectDir, dst);
        return Path.Combine(dst, "HmiFixture.hcp");
    }

    private static string NewOutDir(string tempRoot, string name)
    {
        string dir = Path.Combine(tempRoot, "out_" + name);
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static Dictionary<string, string> SnapshotProject(string projectDir)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string file in Directory.EnumerateFiles(projectDir, "*", SearchOption.AllDirectories))
        {
            string rel = Path.GetRelativePath(projectDir, file);
            using FileStream fs = File.OpenRead(file);
            string hash = Convert.ToHexString(SHA256.HashData(fs));
            map[rel] = hash + "@" + fs.Length;
        }
        return map;
    }

    private static string[] ReadStrictGbkLines(string path)
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        byte[] raw = File.ReadAllBytes(path);
        Assert.False(raw.Length >= 3 && raw[0] == 0xEF && raw[1] == 0xBB && raw[2] == 0xBF);
        return Encoding.GetEncoding(936, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback)
            .GetString(raw).Split("\r\n");
    }

    private static string[] DataRows(string[] lines)
    {
        Assert.Equal("名称,连接,数据类型,长度,数组计数,地址,采集周期,采集模式,上限,下限,初始值,注释,变量组Id", lines[17]);
        return lines.Skip(18).Where(l => l.Length > 0).ToArray();
    }

    private static void AssertFatal(JsonElement root, string expectedCode, string outputPath, string outDir)
    {
        Assert.False(root.GetProperty("ok").GetBoolean(), $"expected failure {expectedCode}");
        Assert.Equal(expectedCode, root.GetProperty("code").GetString());
        string[] issueCodes = root.GetProperty("issues").EnumerateArray().Select(e => e.GetProperty("code").GetString()!).ToArray();
        Assert.Contains(expectedCode, issueCodes);
        Assert.False(File.Exists(outputPath), $"fail-closed export must not leave {outputPath}");
        Assert.Empty(Directory.EnumerateFiles(outDir, "*.tmp-*"));
    }

    [SkippableFact]
    public void SyntheticFixture_NativeBaseline_FailClosed_Atomicity_AndCrossChecks()
    {
        string? fixture = Environment.GetEnvironmentVariable("AUTOSHOP_HMI_SYNTH_FIXTURE");
        if (string.IsNullOrWhiteSpace(fixture) || !Directory.Exists(Path.Combine(fixture, "project")))
            Skip.If(true, "Set AUTOSHOP_HMI_SYNTH_FIXTURE to tests/fixtures/hmi_synthetic to run synthetic live HMI export tests.");
        string fixtureProject = Path.Combine(fixture, "project");
        string nativeCsv = Path.Combine(fixture, "MainVar_native.csv");
        Assert.True(File.Exists(nativeCsv), $"missing native baseline {nativeCsv}");
        Assert.True(File.Exists(McpExePath), $"Build solution first so '{McpExePath}' exists.");

        string tempRoot = Path.Combine(Path.GetTempPath(), "inovance_hmi_p0p1_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        try
        {
            // P0-1: synthetic project export must match AutoShop native MainVar export row-by-row (62 rows, 0 diff).
            string baseHcp = NewProjectCopy(fixtureProject, tempRoot, "proj_base");
            string baseDir = Path.GetDirectoryName(baseHcp)!;
            var before = SnapshotProject(baseDir);
            string outDir = NewOutDir(tempRoot, "baseline");
            string ownCsv = Path.Combine(outDir, "own.csv");
            var r = RunCli("autoshop_export_hmi_variables", ExportArgs(baseHcp, ownCsv));
            Assert.True(r.ExitCode == 0, r.Stdout + "\n" + r.Stderr);
            JsonElement root = Json(r.Stdout);
            Assert.True(root.GetProperty("ok").GetBoolean(), r.Stdout);
            Assert.Equal(62, root.GetProperty("rowCount").GetInt32());
            Assert.Equal(new[] { "MainVar" }, root.GetProperty("tablesUsed").EnumerateArray().Select(e => e.GetString()!).ToArray());
            string[] ownLines = ReadStrictGbkLines(ownCsv);
            string[] nativeLines = ReadStrictGbkLines(nativeCsv);
            Assert.StartsWith("#AutoShop:H5uTcpMonitor{", ownLines[2]);
            Assert.Equal(nativeLines[2].Split('{')[0], ownLines[2].Split('{')[0]);
            string[] ownRows = DataRows(ownLines);
            string[] nativeRows = DataRows(nativeLines);
            Assert.Equal(62, ownRows.Length);
            Assert.Equal(nativeRows, ownRows); // exact line equality including address/type/length/comment/order
            var after = SnapshotProject(baseDir);
            Assert.Equal(before.Count, after.Count);
            foreach (var kv in before) Assert.Equal(kv.Value, after[kv.Key]);

            // D1 (redesigned): folderName exports ALL .gvt tables in the folder by default, regardless of naming
            // prefix; optional tablePrefix filters case-insensitively; no prefix match fails closed with no output.
            string mixedHcp = NewProjectCopy(fixtureProject, tempRoot, "proj_mixed_folder");
            string mixedDir = Path.GetDirectoryName(mixedHcp)!;
            var rMixedAdd = RunCli("autoshop_upsert_variables", new
            {
                projectPath = mixedHcp,
                tableName = "H_MixedTable",
                variables = new[] { new { name = "hMixed", dataType = "BOOL", comment = "hmi mixed" } }
            });
            Assert.True(rMixedAdd.ExitCode == 0, rMixedAdd.Stdout + "\n" + rMixedAdd.Stderr);
            Assert.True(Json(rMixedAdd.Stdout).GetProperty("ok").GetBoolean(), rMixedAdd.Stdout);
            var rMixedAdd2 = RunCli("autoshop_upsert_variables", new
            {
                projectPath = mixedHcp,
                tableName = "ScreenVar",
                variables = new[] { new { name = "sVar", dataType = "INT", comment = "non H_ table" } }
            });
            Assert.True(rMixedAdd2.ExitCode == 0, rMixedAdd2.Stdout + "\n" + rMixedAdd2.Stderr);
            Assert.True(Json(rMixedAdd2.Stdout).GetProperty("ok").GetBoolean(), rMixedAdd2.Stdout);
            File.AppendAllText(Path.Combine(mixedDir, "VarNameAndAddr.csv"), "hMixed\t0X2250500\t混合表变量\t1\r\n", Encoding.Unicode);
            File.AppendAllText(Path.Combine(mixedDir, "VarNameAndAddr.csv"), "sVar\t0X2250510\t任意命名表变量\t1\r\n", Encoding.Unicode);
            string mixedFolderTxt = Path.Combine(mixedDir, "folder.txt");
            string mixedText = File.ReadAllText(mixedFolderTxt);
            string mixedAnchor = "\tFILE\tMainVar.gvt\r\nFB";
            Assert.Contains(mixedAnchor, mixedText);
            mixedText = mixedText.Replace(mixedAnchor,
                "\tFILE\tMainVar.gvt\r\n\tFOLDER\tMixedFolder\r\n\t\tFILE\tH_MixedTable.gvt\r\n\t\tFILE\tScreenVar.gvt\r\nFB");
            File.WriteAllText(mixedFolderTxt, mixedText, new UTF8Encoding(false));
            string mixedOutDir = NewOutDir(tempRoot, "mixed_folder");
            string mixedOut = Path.Combine(mixedOutDir, "mixed.csv");
            var rMixed = RunCli("autoshop_export_hmi_variables", new { projectPath = mixedHcp, folderName = "MixedFolder", outputPath = mixedOut, addressSync = "never", overwrite = false });
            Assert.True(rMixed.ExitCode == 0, rMixed.Stdout + "\n" + rMixed.Stderr);
            JsonElement mixedRoot = Json(rMixed.Stdout);
            Assert.True(mixedRoot.GetProperty("ok").GetBoolean(), rMixed.Stdout);
            Assert.Equal(2, mixedRoot.GetProperty("rowCount").GetInt32());
            Assert.Equal(new[] { "H_MixedTable", "ScreenVar" }, mixedRoot.GetProperty("tablesUsed").EnumerateArray().Select(e => e.GetString()!).ToArray());
            string[] mixedRows = DataRows(ReadStrictGbkLines(mixedOut));
            Assert.Equal(2, mixedRows.Length);
            Assert.StartsWith("\"hMixed\",", mixedRows[0]);
            Assert.StartsWith("\"sVar\",", mixedRows[1]);

            string prefixOutDir = NewOutDir(tempRoot, "mixed_folder_prefix");
            string prefixOut = Path.Combine(prefixOutDir, "prefix.csv");
            var rPrefix = RunCli("autoshop_export_hmi_variables", new { projectPath = mixedHcp, folderName = "MixedFolder", tablePrefix = "H_", outputPath = prefixOut, addressSync = "never", overwrite = false });
            Assert.True(rPrefix.ExitCode == 0, rPrefix.Stdout + "\n" + rPrefix.Stderr);
            JsonElement prefixRoot = Json(rPrefix.Stdout);
            Assert.True(prefixRoot.GetProperty("ok").GetBoolean(), rPrefix.Stdout);
            Assert.Equal(1, prefixRoot.GetProperty("rowCount").GetInt32());
            Assert.Equal(new[] { "H_MixedTable" }, prefixRoot.GetProperty("tablesUsed").EnumerateArray().Select(e => e.GetString()!).ToArray());
            Assert.Single(DataRows(ReadStrictGbkLines(prefixOut)));

            string noMatchOutDir = NewOutDir(tempRoot, "mixed_folder_nomatch");
            string noMatchOut = Path.Combine(noMatchOutDir, "nomatch.csv");
            var rNoMatch = RunCli("autoshop_export_hmi_variables", new { projectPath = mixedHcp, folderName = "MixedFolder", tablePrefix = "NoSuchPrefix", outputPath = noMatchOut, addressSync = "never", overwrite = false });
            Assert.False(File.Exists(noMatchOut));
            string noMatchText = rNoMatch.Stdout + "\n" + rNoMatch.Stderr;
            Assert.Contains("NoSuchPrefix", noMatchText);
            Assert.Contains("H_MixedTable", noMatchText);
            Assert.Contains("ScreenVar", noMatchText);
            if (rNoMatch.ExitCode == 0)
                Assert.False(Json(rNoMatch.Stdout).GetProperty("ok").GetBoolean());

            // allTables=true exports every project global variable table (MainVar + all .gvt tables in HCP),
            // including tables in folders with arbitrary names, equivalent to native "全部变量" root UserVar.
            string allOutDir = NewOutDir(tempRoot, "all_tables");
            string allOut = Path.Combine(allOutDir, "all.csv");
            var rAll = RunCli("autoshop_export_hmi_variables", new { projectPath = mixedHcp, allTables = true, outputPath = allOut, addressSync = "never", overwrite = false });
            Assert.True(rAll.ExitCode == 0, rAll.Stdout + "\n" + rAll.Stderr);
            JsonElement allRoot = Json(rAll.Stdout);
            Assert.True(allRoot.GetProperty("ok").GetBoolean(), rAll.Stdout);
            Assert.Equal(64, allRoot.GetProperty("rowCount").GetInt32());
            string[] allTablesUsed = allRoot.GetProperty("tablesUsed").EnumerateArray().Select(e => e.GetString()!).ToArray();
            Assert.Contains("MainVar", allTablesUsed);
            Assert.Contains("H_MixedTable", allTablesUsed);
            Assert.Contains("ScreenVar", allTablesUsed);
            string[] allRows = DataRows(ReadStrictGbkLines(allOut));
            Assert.Equal(64, allRows.Length);
            Assert.Contains(allRows, row => row.StartsWith("\"hMixed\",", StringComparison.Ordinal));
            Assert.Contains(allRows, row => row.StartsWith("\"sVar\",", StringComparison.Ordinal));

            string allConflictOut = Path.Combine(NewOutDir(tempRoot, "all_tables_conflict"), "all_conflict.csv");
            var rAllConflict = RunCli("autoshop_export_hmi_variables", new { projectPath = mixedHcp, allTables = true, folderName = "MixedFolder", outputPath = allConflictOut, addressSync = "never", overwrite = false });
            Assert.False(File.Exists(allConflictOut));
            if (rAllConflict.ExitCode == 0)
                Assert.False(Json(rAllConflict.Stdout).GetProperty("ok").GetBoolean());

            // Type coverage: BYTE (UInt8) and system union _uBOOL8_UNION_DUT (overlapping member addresses)
            // plus an array of unions must match the native overlapping layout.
            string unionHcp = NewProjectCopy(fixtureProject, tempRoot, "proj_union_byte");
            string unionDir = Path.GetDirectoryName(unionHcp)!;
            var rUnionAdd = RunCli("autoshop_upsert_variables", new
            {
                projectPath = unionHcp,
                tableName = "MainVar",
                variables = new[]
                {
                    new { name = "vByte", dataType = "BYTE", comment = "BYTE test" },
                    new { name = "vU8", dataType = "_uBOOL8_UNION_DUT", comment = "union test" },
                    new { name = "vArrU8", dataType = "_uBOOL8_UNION_DUT[2]", comment = "union array test" }
                }
            });
            Assert.True(rUnionAdd.ExitCode == 0, rUnionAdd.Stdout + "\n" + rUnionAdd.Stderr);
            Assert.True(Json(rUnionAdd.Stdout).GetProperty("ok").GetBoolean(), rUnionAdd.Stdout);
            File.AppendAllText(Path.Combine(unionDir, "VarNameAndAddr.csv"),
                "vByte\t0X2250F00\tBYTE\t1\r\nvU8\t0X2250F10\tunion\t1\r\nvArrU8\t0X2250F20\tunion array\t1\r\n",
                Encoding.Unicode);
            string unionOutDir = NewOutDir(tempRoot, "union_byte");
            string unionOut = Path.Combine(unionOutDir, "types.csv");
            var rUnion = RunCli("autoshop_export_hmi_variables", new { projectPath = unionHcp, tables = new[] { "MainVar" }, outputPath = unionOut, addressSync = "never", overwrite = false });
            Assert.True(rUnion.ExitCode == 0, rUnion.Stdout + "\n" + rUnion.Stderr);
            JsonElement unionRoot = Json(rUnion.Stdout);
            Assert.True(unionRoot.GetProperty("ok").GetBoolean(), rUnion.Stdout);
            Assert.Equal(90, unionRoot.GetProperty("rowCount").GetInt32());
            string[] typeRows = DataRows(ReadStrictGbkLines(unionOut));
            Assert.Equal(90, typeRows.Length);
            static string AddressField(string row) => row.Split(',')[5].Trim('"');
            static uint BitOf(string addr) => Convert.ToUInt32(addr.Substring(3), 16);
            string byteRow = Assert.Single(typeRows, r => r.StartsWith("\"vByte\",", StringComparison.Ordinal));
            Assert.Contains(",\"UInt8\",\"1\",\"1\",\"UW ", byteRow);
            string u8Ab0 = typeRows.Single(r => r.StartsWith("\"vU8.ab[0]\",", StringComparison.Ordinal));
            Assert.Contains(",\"Bool\",\"1\",\"1\",\"UB ", u8Ab0);
            uint u8Base = BitOf(AddressField(u8Ab0));
            string u8Byte = typeRows.Single(r => r.StartsWith("\"vU8.byte0\",", StringComparison.Ordinal));
            Assert.Contains(",\"UInt8\",\"1\",\"1\",\"UW ", u8Byte);
            Assert.Equal(u8Base, BitOf(AddressField(u8Byte)));
            string u8Ab7 = typeRows.Single(r => r.StartsWith("\"vU8.ab[7]\",", StringComparison.Ordinal));
            Assert.StartsWith("UB ", AddressField(u8Ab7));
            Assert.Equal(u8Base + 7, BitOf(AddressField(u8Ab7)));
            string arrAb0 = typeRows.Single(r => r.StartsWith("\"vArrU8[0].ab[0]\",", StringComparison.Ordinal));
            uint arrBase = BitOf(AddressField(arrAb0));
            Assert.Contains(",\"UW ", typeRows.Single(r => r.StartsWith("\"vArrU8[0].byte0\",", StringComparison.Ordinal)));
            Assert.Equal(arrBase, BitOf(AddressField(typeRows.Single(r => r.StartsWith("\"vArrU8[0].byte0\",", StringComparison.Ordinal)))));
            string arr1Ab0 = typeRows.Single(r => r.StartsWith("\"vArrU8[1].ab[0]\",", StringComparison.Ordinal));
            Assert.Equal(arrBase + 8, BitOf(AddressField(arr1Ab0)));
            Assert.StartsWith("UB ", AddressField(arr1Ab0));
            Assert.Equal(arrBase + 8, BitOf(AddressField(typeRows.Single(r => r.StartsWith("\"vArrU8[1].byte0\",", StringComparison.Ordinal)))));

            // Enum variables: native "导出为HMI变量" silently omits enum rows. Our export must also
            // omit them (with an ENUM_SKIPPED warning) and keep all other rows unchanged.
            string enumHcp = NewProjectCopy(fixtureProject, tempRoot, "proj_enum_skip");
            var rEnumAdd = RunCli("autoshop_upsert_enums", new
            {
                projectPath = enumHcp,
                enums = new[]
                {
                    new { name = "E_Test", values = new[] { new { name = "IDLE", value = 0 }, new { name = "RUN", value = 1 } } }
                }
            });
            Assert.True(rEnumAdd.ExitCode == 0, rEnumAdd.Stdout + "\n" + rEnumAdd.Stderr);
            Assert.True(Json(rEnumAdd.Stdout).GetProperty("ok").GetBoolean(), rEnumAdd.Stdout);
            var rEnumVar = RunCli("autoshop_upsert_variables", new
            {
                projectPath = enumHcp,
                tableName = "MainVar",
                variables = new[] { new { name = "eState", dataType = "E_Test", comment = "enum test" } }
            });
            Assert.True(rEnumVar.ExitCode == 0, rEnumVar.Stdout + "\n" + rEnumVar.Stderr);
            Assert.True(Json(rEnumVar.Stdout).GetProperty("ok").GetBoolean(), rEnumVar.Stdout);
            string enumOutDir = NewOutDir(tempRoot, "enum_skip");
            string enumOut = Path.Combine(enumOutDir, "enum.csv");
            var rEnum = RunCli("autoshop_export_hmi_variables", new { projectPath = enumHcp, tables = new[] { "MainVar" }, outputPath = enumOut, addressSync = "never", overwrite = false });
            Assert.True(rEnum.ExitCode == 0, rEnum.Stdout + "\n" + rEnum.Stderr);
            JsonElement enumRoot = Json(rEnum.Stdout);
            Assert.True(enumRoot.GetProperty("ok").GetBoolean(), rEnum.Stdout);
            Assert.Equal(62, enumRoot.GetProperty("rowCount").GetInt32());
            Assert.DoesNotContain(DataRows(ReadStrictGbkLines(enumOut)), r => r.StartsWith("\"eState\",", StringComparison.Ordinal));
            Assert.Contains(enumRoot.GetProperty("warnings").EnumerateArray(), w => (w.GetString() ?? "").Contains("ENUM_SKIPPED", StringComparison.Ordinal));

            // Struct containing an enum member: native omits the enum member row but keeps laying out
            // following members using the enum's 32-bit width (BOOL packed before/after, INT aligned).
            var rEnumStruct = RunCli("autoshop_upsert_structs", new
            {
                projectPath = enumHcp,
                structs = new[]
                {
                    new
                    {
                        name = "ST_WithEnum",
                        members = new[]
                        {
                            new { name = "b", dataType = "BOOL" },
                            new { name = "e", dataType = "E_Test" },
                            new { name = "i", dataType = "INT" }
                        }
                    }
                }
            });
            Assert.True(rEnumStruct.ExitCode == 0, rEnumStruct.Stdout + "\n" + rEnumStruct.Stderr);
            Assert.True(Json(rEnumStruct.Stdout).GetProperty("ok").GetBoolean(), rEnumStruct.Stdout);
            var rEnumStructVars = RunCli("autoshop_upsert_variables", new
            {
                projectPath = enumHcp,
                tableName = "MainVar",
                variables = new[]
                {
                    new { name = "stEnum", dataType = "ST_WithEnum", comment = "struct with enum" },
                    new { name = "eArr", dataType = "E_Test[2]", comment = "enum array" }
                }
            });
            Assert.True(rEnumStructVars.ExitCode == 0, rEnumStructVars.Stdout + "\n" + rEnumStructVars.Stderr);
            Assert.True(Json(rEnumStructVars.Stdout).GetProperty("ok").GetBoolean(), rEnumStructVars.Stdout);
            File.AppendAllText(Path.Combine(Path.GetDirectoryName(enumHcp)!, "VarNameAndAddr.csv"),
                "stEnum\t0X2250F40\tstruct with enum\t1\r\n", Encoding.Unicode);
            string enumStructOutDir = NewOutDir(tempRoot, "enum_struct");
            string enumStructOut = Path.Combine(enumStructOutDir, "enum_struct.csv");
            var rEnumStructExport = RunCli("autoshop_export_hmi_variables", new { projectPath = enumHcp, tables = new[] { "MainVar" }, outputPath = enumStructOut, addressSync = "never", overwrite = false });
            Assert.True(rEnumStructExport.ExitCode == 0, rEnumStructExport.Stdout + "\n" + rEnumStructExport.Stderr);
            JsonElement enumStructRoot = Json(rEnumStructExport.Stdout);
            Assert.True(enumStructRoot.GetProperty("ok").GetBoolean(), rEnumStructExport.Stdout);
            Assert.Equal(64, enumStructRoot.GetProperty("rowCount").GetInt32());
            string[] enumStructRows = DataRows(ReadStrictGbkLines(enumStructOut));
            Assert.Equal(64, enumStructRows.Length);
            Assert.DoesNotContain(enumStructRows, r => r.StartsWith("\"eArr", StringComparison.Ordinal));
            Assert.DoesNotContain(enumStructRows, r => r.StartsWith("\"stEnum.e\"", StringComparison.Ordinal));
            string stB = Assert.Single(enumStructRows, r => r.StartsWith("\"stEnum.b\",", StringComparison.Ordinal));
            string stI = Assert.Single(enumStructRows, r => r.StartsWith("\"stEnum.i\",", StringComparison.Ordinal));
            Assert.StartsWith("UB ", AddressField(stB));
            uint stBase = BitOf(AddressField(stB));
            Assert.StartsWith("UW ", AddressField(stI));
            Assert.Equal(stBase + 0x30, BitOf(AddressField(stI)));

            // D2: empty selected table with an existing address map
            string emptyHcp = NewProjectCopy(fixtureProject, tempRoot, "proj_empty_table");
            var rEmptyAdd = RunCli("autoshop_upsert_variables", new
            {
                projectPath = emptyHcp,
                tableName = "EmptyHmi",
                variables = Array.Empty<object>()
            });
            Assert.True(rEmptyAdd.ExitCode == 0, rEmptyAdd.Stdout + "\n" + rEmptyAdd.Stderr);
            Assert.True(Json(rEmptyAdd.Stdout).GetProperty("ok").GetBoolean(), rEmptyAdd.Stdout);
            string emptyOutDir = NewOutDir(tempRoot, "empty_table");
            string emptyOut = Path.Combine(emptyOutDir, "empty.csv");
            var rEmpty = RunCli("autoshop_export_hmi_variables", new { projectPath = emptyHcp, tables = new[] { "EmptyHmi" }, outputPath = emptyOut, addressSync = "never", overwrite = false });
            Assert.True(rEmpty.ExitCode == 0, rEmpty.Stdout + "\n" + rEmpty.Stderr);
            JsonElement emptyRoot = Json(rEmpty.Stdout);
            Assert.True(emptyRoot.GetProperty("ok").GetBoolean(), rEmpty.Stdout);
            Assert.Equal(0, emptyRoot.GetProperty("rowCount").GetInt32());
            Assert.Empty(DataRows(ReadStrictGbkLines(emptyOut)));

            // D4: upsert_variables updating i16/i32 must update in place (no duplicate variable row / ADDR_CONFLICT).
            string updHcp = NewProjectCopy(fixtureProject, tempRoot, "proj_update_i16");
            foreach (string name in new[] { "i16", "i32" })
            {
                var rUpd = RunCli("autoshop_upsert_variables", new
                {
                    projectPath = updHcp,
                    tableName = "MainVar",
                    variables = new[] { new { name, dataType = name == "i16" ? "DINT" : "INT", comment = "updated_" + name } }
                });
                Assert.True(rUpd.ExitCode == 0, rUpd.Stdout + "\n" + rUpd.Stderr);
                Assert.True(Json(rUpd.Stdout).GetProperty("ok").GetBoolean(), rUpd.Stdout);
            }
            var rUpdInsp = RunCli("autoshop_inspect_project", new { projectPath = updHcp, includePouSource = false });
            Assert.True(rUpdInsp.ExitCode == 0, rUpdInsp.Stdout + "\n" + rUpdInsp.Stderr);
            var updGlobals = Json(rUpdInsp.Stdout).GetProperty("variables").GetProperty("globals").EnumerateArray().ToList();
            Assert.Single(updGlobals, g => g.GetProperty("name").GetString() == "i16");
            Assert.Single(updGlobals, g => g.GetProperty("name").GetString() == "i32");
            Assert.Equal("DINT", updGlobals.Single(g => g.GetProperty("name").GetString() == "i16").GetProperty("dataType").GetString());
            Assert.Equal("INT", updGlobals.Single(g => g.GetProperty("name").GetString() == "i32").GetProperty("dataType").GetString());
            string updOutDir = NewOutDir(tempRoot, "update_i16");
            string updOut = Path.Combine(updOutDir, "updated.csv");
            var rUpdExport = RunCli("autoshop_export_hmi_variables", ExportArgs(updHcp, updOut, "never"));
            Assert.True(rUpdExport.ExitCode == 0, rUpdExport.Stdout + "\n" + rUpdExport.Stderr);
            JsonElement updRoot = Json(rUpdExport.Stdout);
            Assert.True(updRoot.GetProperty("ok").GetBoolean(), rUpdExport.Stdout);
            Assert.Equal(62, updRoot.GetProperty("rowCount").GetInt32());

            // P0-2a: missing address map -> ADDR_MAP_MISSING, no output file.
            string nomapHcp = NewProjectCopy(fixtureProject, tempRoot, "proj_nomap");
            File.Delete(Path.Combine(Path.GetDirectoryName(nomapHcp)!, "VarNameAndAddr.csv"));
            string nomapOutDir = NewOutDir(tempRoot, "nomap");
            string nomapOut = Path.Combine(nomapOutDir, "nomap.csv");
            var rNoMap = RunCli("autoshop_export_hmi_variables", ExportArgs(nomapHcp, nomapOut));
            AssertFatal(Json(rNoMap.Stdout), "ADDR_MAP_MISSING", nomapOut, nomapOutDir);

            // P0-2b: variable present in gvt but missing from saved address map -> ADDR_UNALLOCATED (never).
            string unallocNeverHcp = NewProjectCopy(fixtureProject, tempRoot, "proj_unalloc_never");
            string unallocNeverDir = Path.GetDirectoryName(unallocNeverHcp)!;
            string mapNever = Path.Combine(unallocNeverDir, "VarNameAndAddr.csv");
            string mapTextNever = File.ReadAllText(mapNever, Encoding.Unicode);
            string filteredNever = string.Join("\r\n", mapTextNever.Split("\r\n").Where(l => !l.StartsWith("i16\t", StringComparison.Ordinal)));
            File.WriteAllText(mapNever, filteredNever, Encoding.Unicode);
            string unallocNeverOutDir = NewOutDir(tempRoot, "unalloc_never");
            string unallocNeverOut = Path.Combine(unallocNeverOutDir, "unalloc_never.csv");
            var rUnallocNever = RunCli("autoshop_export_hmi_variables", ExportArgs(unallocNeverHcp, unallocNeverOut, "never"));
            AssertFatal(Json(rUnallocNever.Stdout), "ADDR_UNALLOCATED", unallocNeverOut, unallocNeverOutDir);

            // P0-2c: same missing-map variable with addressSync=auto -> still ADDR_UNALLOCATED, no output.
            string unallocAutoHcp = NewProjectCopy(fixtureProject, tempRoot, "proj_unalloc_auto");
            string unallocAutoDir = Path.GetDirectoryName(unallocAutoHcp)!;
            string mapAuto = Path.Combine(unallocAutoDir, "VarNameAndAddr.csv");
            string mapTextAuto = File.ReadAllText(mapAuto, Encoding.Unicode);
            string filteredAuto = string.Join("\r\n", mapTextAuto.Split("\r\n").Where(l => !l.StartsWith("i16\t", StringComparison.Ordinal)));
            File.WriteAllText(mapAuto, filteredAuto, Encoding.Unicode);
            string unallocAutoOutDir = NewOutDir(tempRoot, "unalloc_auto");
            string unallocAutoOut = Path.Combine(unallocAutoOutDir, "unalloc_auto.csv");
            var rUnallocAuto = RunCli("autoshop_export_hmi_variables", ExportArgs(unallocAutoHcp, unallocAutoOut, "auto"));
            AssertFatal(Json(rUnallocAuto.Stdout), "ADDR_UNALLOCATED", unallocAutoOut, unallocAutoOutDir);

            // P1-6: stale/extra map entry for a deleted/renamed-away variable must not leak a row; export stays valid.
            string staleHcp = NewProjectCopy(fixtureProject, tempRoot, "proj_stale");
            string staleDir = Path.GetDirectoryName(staleHcp)!;
            string staleMap = Path.Combine(staleDir, "VarNameAndAddr.csv");
            File.AppendAllText(staleMap, "H_Legacy\t0X2250500\t旧变量\t1\r\n", Encoding.Unicode);
            string staleOutDir = NewOutDir(tempRoot, "stale");
            string staleOut = Path.Combine(staleOutDir, "stale.csv");
            var rStale = RunCli("autoshop_export_hmi_variables", ExportArgs(staleHcp, staleOut, "never"));
            Assert.True(rStale.ExitCode == 0, rStale.Stdout + "\n" + rStale.Stderr);
            Assert.True(Json(rStale.Stdout).GetProperty("ok").GetBoolean(), rStale.Stdout);
            Assert.Equal(nativeRows, DataRows(ReadStrictGbkLines(staleOut)));
            Assert.DoesNotContain("H_Legacy", File.ReadAllText(staleOut, Encoding.GetEncoding(936)));

            // P0-3: engine-level address conflict (injected via test-only env) -> ADDR_CONFLICT, no output.
            string conflictHcp = NewProjectCopy(fixtureProject, tempRoot, "proj_conflict");
            string conflictOutDir = NewOutDir(tempRoot, "conflict");
            string conflictOut = Path.Combine(conflictOutDir, "conflict.csv");
            var rConflict = RunCli("autoshop_export_hmi_variables", ExportArgs(conflictHcp, conflictOut, "never"),
                new Dictionary<string, string?> { ["INOVANCE_MCP_ENABLE_TEST_HOOKS"] = "1", ["INOVANCE_MCP_HMI_TEST_ADDR_OVERRIDE"] = "{\"bFlag\":\"0x22503C0\"}" });
            AssertFatal(Json(rConflict.Stdout), "ADDR_CONFLICT", conflictOut, conflictOutDir);

            // P0-2d: unsupported struct-like type (POINTER) on a variable -> UNKNOWN_STRUCT, no output.
            string ptrHcp = NewProjectCopy(fixtureProject, tempRoot, "proj_pointer");
            string ptrOutDir = NewOutDir(tempRoot, "pointer");
            string ptrOut = Path.Combine(ptrOutDir, "pointer.csv");
            var rPtr = RunCli("autoshop_export_hmi_variables", ExportArgs(ptrHcp, ptrOut, "never"),
                new Dictionary<string, string?> { ["INOVANCE_MCP_ENABLE_TEST_HOOKS"] = "1", ["INOVANCE_MCP_HMI_TEST_TYPE_OVERRIDE"] = "{\"i16\":\"POINTER\"}" });
            AssertFatal(Json(rPtr.Stdout), "UNKNOWN_STRUCT", ptrOut, ptrOutDir);

            // P0-3: engine-level address > 7 hex digits -> ADDR_OUT_OF_RANGE, no output.
            string oorHcp = NewProjectCopy(fixtureProject, tempRoot, "proj_oor");
            string oorOutDir = NewOutDir(tempRoot, "oor");
            string oorOut = Path.Combine(oorOutDir, "oor.csv");
            var rOor = RunCli("autoshop_export_hmi_variables", ExportArgs(oorHcp, oorOut, "never"),
                new Dictionary<string, string?> { ["INOVANCE_MCP_ENABLE_TEST_HOOKS"] = "1", ["INOVANCE_MCP_HMI_TEST_ADDR_OVERRIDE"] = "{\"bFlag\":\"0x10000000\"}" });
            AssertFatal(Json(rOor.Stdout), "ADDR_OUT_OF_RANGE", oorOut, oorOutDir);

            // P0-3: engine-level leaf computed outside its declared struct bit range -> ADDR_LAYOUT_OUT_OF_RANGE, no output.
            string layoutHcp = NewProjectCopy(fixtureProject, tempRoot, "proj_layout");
            string layoutOutDir = NewOutDir(tempRoot, "layout");
            string layoutOut = Path.Combine(layoutOutDir, "layout.csv");
            var rLayout = RunCli("autoshop_export_hmi_variables", ExportArgs(layoutHcp, layoutOut, "never"),
                new Dictionary<string, string?> { ["INOVANCE_MCP_ENABLE_TEST_HOOKS"] = "1", ["INOVANCE_MCP_HMI_TEST_BITLEN_OVERRIDE"] = "{\"ST_HmiProbe\":\"16\"}" });
            AssertFatal(Json(rLayout.Stdout), "ADDR_LAYOUT_OUT_OF_RANGE", layoutOut, layoutOutDir);

            // L2-2: without the explicit master gate, all three test override hooks must be ignored.
            string gateOffHcp = NewProjectCopy(fixtureProject, tempRoot, "proj_gateoff");
            string gateOffOutDir = NewOutDir(tempRoot, "gateoff");
            string gateOffOut = Path.Combine(gateOffOutDir, "gateoff.csv");
            var rGateOff = RunCli("autoshop_export_hmi_variables", ExportArgs(gateOffHcp, gateOffOut, "never"),
                new Dictionary<string, string?>
                {
                    ["INOVANCE_MCP_ENABLE_TEST_HOOKS"] = null,
                    ["INOVANCE_MCP_HMI_TEST_ADDR_OVERRIDE"] = "{\"bFlag\":\"0x22503C0\"}",
                    ["INOVANCE_MCP_HMI_TEST_TYPE_OVERRIDE"] = "{\"i16\":\"POINTER\"}",
                    ["INOVANCE_MCP_HMI_TEST_BITLEN_OVERRIDE"] = "{\"ST_HmiProbe\":\"16\"}"
                });
            Assert.True(rGateOff.ExitCode == 0, rGateOff.Stdout + "\n" + rGateOff.Stderr);
            Assert.True(Json(rGateOff.Stdout).GetProperty("ok").GetBoolean(), rGateOff.Stdout);
            Assert.Equal(nativeRows, DataRows(ReadStrictGbkLines(gateOffOut)));

            // P1-4: output failure atomicity -- locked existing target must fail, preserve old bytes, leave no tmp residue.
            string atomicHcp = NewProjectCopy(fixtureProject, tempRoot, "proj_atomic");
            string atomicOutDir = NewOutDir(tempRoot, "atomic");
            string atomicOut = Path.Combine(atomicOutDir, "existing.csv");
            byte[] sentinel = Encoding.ASCII.GetBytes("OLD-CSV-SENTINEL-MUST-SURVIVE");
            File.WriteAllBytes(atomicOut, sentinel);
            using (new FileStream(atomicOut, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                var rLocked = RunCli("autoshop_export_hmi_variables", ExportArgs(atomicHcp, atomicOut, "never", overwrite: true));
                JsonElement lockedRoot = Json(rLocked.Stdout);
                Assert.False(lockedRoot.GetProperty("ok").GetBoolean(), rLocked.Stdout);
                Assert.Equal("OVERWRITE_BACKUP_FAILED", lockedRoot.GetProperty("code").GetString());
                Assert.Empty(Directory.EnumerateFiles(atomicOutDir, "*.tmp-*"));
            }
            Assert.Equal(sentinel, File.ReadAllBytes(atomicOut));

            // P1-7: non-GBK character in comment (emoji) -> CSV_ENCODING_LOSS, no lossy '?' output, no file.
            string emojiHcp = NewProjectCopy(fixtureProject, tempRoot, "proj_emoji");
            var rEmojiUpsert = RunCli("autoshop_upsert_variables", new
            {
                projectPath = emojiHcp,
                tableName = "MainVar",
                variables = new[] { new { name = "bFlag", dataType = "BOOL", comment = "含😀" } }
            });
            Assert.True(rEmojiUpsert.ExitCode == 0, rEmojiUpsert.Stdout + "\n" + rEmojiUpsert.Stderr);
            Assert.True(Json(rEmojiUpsert.Stdout).GetProperty("ok").GetBoolean(), rEmojiUpsert.Stdout);
            string emojiOutDir = NewOutDir(tempRoot, "emoji");
            string emojiOut = Path.Combine(emojiOutDir, "emoji.csv");
            var rEmoji = RunCli("autoshop_export_hmi_variables", ExportArgs(emojiHcp, emojiOut, "never"));
            AssertFatal(Json(rEmoji.Stdout), "CSV_ENCODING_LOSS", emojiOut, emojiOutDir);
        }
        finally
        {
            try { if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, true); } catch { }
        }
    }
}
