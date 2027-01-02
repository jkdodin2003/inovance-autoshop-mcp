using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using InovanceAutoshop.Worker;
using Xunit;

namespace InovanceAutoshop.Tests;

public class GuiCaptureTests
{
    private static string RepoRoot => McpTestHost.RepoRoot;

    private static string McpExePath => McpTestHost.ResolveMcpExePath();

    [Theory]
    [InlineData(null, "top")]
    [InlineData("", "top")]
    [InlineData("top", "top")]
    [InlineData("TOP", "top")]
    [InlineData("bottom", "bottom")]
    [InlineData("end", "bottom")]
    [InlineData("none", "none")]
    [InlineData("page", "page:1")]
    [InlineData("page:0", "page:0")]
    [InlineData("page:12", "page:12")]
    [InlineData("PAGE:200", "page:200")]
    [InlineData("ratio:0", "ratio:0")]
    [InlineData("ratio:1.0", "ratio:1")]
    [InlineData("ratio:.5", "ratio:0.5")]
    [InlineData("RATIO:0.250", "ratio:0.25")]
    public void NormalizeCaptureScroll_AcceptsExpectedForms(string? raw, string expected)
    {
        Assert.Equal(expected, AutoshopEngine.NormalizeCaptureScroll(raw));
    }

    [Theory]
    [InlineData("garbage")]
    [InlineData("page:-1")]
    [InlineData("page:201")]
    [InlineData("page:abc")]
    [InlineData("ratio:-0.1")]
    [InlineData("ratio:1.5")]
    [InlineData("ratio:abc")]
    [InlineData("top:1")]
    public void NormalizeCaptureScroll_RejectsInvalidValues(string raw)
    {
        Assert.Throws<ArgumentException>(() => AutoshopEngine.NormalizeCaptureScroll(raw));
    }

    [Theory]
    [InlineData(null, "window")]
    [InlineData("", "window")]
    [InlineData("window", "window")]
    [InlineData("FULL", "window")]
    [InlineData("ladder", "ladder")]
    [InlineData("VIEW", "ladder")]
    public void NormalizeCaptureCrop_AcceptsExpectedForms(string? raw, string expected)
    {
        Assert.Equal(expected, AutoshopEngine.NormalizeCaptureCrop(raw));
    }

    [Theory]
    [InlineData("toolbar")]
    [InlineData("ladder:1")]
    [InlineData("none")]
    public void NormalizeCaptureCrop_RejectsInvalidValues(string raw)
    {
        Assert.Throws<ArgumentException>(() => AutoshopEngine.NormalizeCaptureCrop(raw));
    }

    [Fact]
    public void ClampCropRect_ClampsToImageBounds()
    {
        Assert.True(AutoshopEngine.ClampCropRect(100, 80, 10, 20, 30, 40, out int x, out int y, out int w, out int h));
        Assert.Equal((10, 20, 30, 40), (x, y, w, h));

        Assert.True(AutoshopEngine.ClampCropRect(100, 80, -5, -5, 20, 20, out x, out y, out w, out h));
        Assert.Equal((0, 0, 15, 15), (x, y, w, h));

        Assert.True(AutoshopEngine.ClampCropRect(100, 80, 90, 70, 50, 50, out x, out y, out w, out h));
        Assert.Equal((90, 70, 10, 10), (x, y, w, h));

        Assert.False(AutoshopEngine.ClampCropRect(100, 80, 120, 10, 10, 10, out _, out _, out _, out _));
        Assert.False(AutoshopEngine.ClampCropRect(100, 80, 10, 10, 0, 10, out _, out _, out _, out _));
    }

    private static byte[] DecodePngIdat(byte[] png, out int w, out int h)
    {
        w = h = 0;
        byte[]? idat = null;
        int pos = 8;
        while (pos + 12 <= png.Length)
        {
            int len = (png[pos] << 24) | (png[pos + 1] << 16) | (png[pos + 2] << 8) | png[pos + 3];
            string type = Encoding.ASCII.GetString(png, pos + 4, 4);
            int data = pos + 8;
            if (type == "IHDR")
            {
                w = (png[data] << 24) | (png[data + 1] << 16) | (png[data + 2] << 8) | png[data + 3];
                h = (png[data + 4] << 24) | (png[data + 5] << 16) | (png[data + 6] << 8) | png[data + 7];
            }
            else if (type == "IDAT")
            {
                idat = png[data..(data + len)];
            }
            pos += 12 + len;
        }
        Assert.NotNull(idat);
        using var ms = new MemoryStream(idat!);
        using var z = new ZLibStream(ms, CompressionMode.Decompress);
        using var o = new MemoryStream();
        z.CopyTo(o);
        return o.ToArray();
    }

    [Fact]
    public void EncodePngFromBgraBottomUpCropped_EncodesOnlyCropRegion()
    {
        // 2x2 BGRA. Pixel values listed as B,G,R: bottom row (1,2,3) (4,5,6); top row (7,8,9) (10,11,12).
        byte[] bgra =
        [
            1, 2, 3, 255,   4, 5, 6, 255,
            7, 8, 9, 255,  10, 11, 12, 255
        ];
        // Crop the top-right single pixel (x=1, y=0 from top, 1x1).
        byte[] png = AutoshopEngine.EncodePngFromBgraBottomUpCropped(bgra, 2, 2, 1, 0, 1, 1);
        byte[] raw = DecodePngIdat(png, out int w, out int h);
        Assert.Equal(1, w);
        Assert.Equal(1, h);
        Assert.Equal(new byte[] { 0, 12, 11, 10 }, raw);

        // Crop the bottom-left pixel (x=0, y=1 from top, 1x1).
        png = AutoshopEngine.EncodePngFromBgraBottomUpCropped(bgra, 2, 2, 0, 1, 1, 1);
        raw = DecodePngIdat(png, out w, out h);
        Assert.Equal(new byte[] { 0, 3, 2, 1 }, raw);
    }

    [Fact]
    public void EncodePngFromBgraBottomUpCropped_RejectsInvalidCropOrBuffer()
    {
        byte[] bgra = new byte[2 * 2 * 4];
        Assert.Throws<ArgumentOutOfRangeException>(() => AutoshopEngine.EncodePngFromBgraBottomUpCropped(bgra, 2, 2, 1, 1, 2, 2));
        Assert.Throws<ArgumentOutOfRangeException>(() => AutoshopEngine.EncodePngFromBgraBottomUpCropped(bgra, 2, 2, 0, 0, 0, 1));
        Assert.Throws<ArgumentException>(() => AutoshopEngine.EncodePngFromBgraBottomUpCropped(new byte[4], 2, 2, 0, 0, 1, 1));
    }

    [Fact]
    public void EncodePngFromBgraBottomUp_ProducesRgbPngWithTopDownRows()
    {
        // 2x2 BGRA, bottom-up rows. Each pixel little-endian: B,G,R,A.
        // bottom row: BGR(1,2,3) BGR(4,5,6); top row: BGR(7,8,9) BGR(10,11,12) -> RGB: (3,2,1)(6,5,4) / (9,8,7)(12,11,10)
        byte[] bgra =
        [
            1, 2, 3, 255,   4, 5, 6, 255,
            7, 8, 9, 255,  10, 11, 12, 255
        ];
        byte[] png = AutoshopEngine.EncodePngFromBgraBottomUp(bgra, 2, 2);

        Assert.True(png.Length > 8);
        Assert.Equal(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }, png[..8]);

        int w = 0, h = 0, depth = 0, color = 0;
        byte[]? idat = null;
        int pos = 8;
        while (pos + 12 <= png.Length)
        {
            int len = (png[pos] << 24) | (png[pos + 1] << 16) | (png[pos + 2] << 8) | png[pos + 3];
            string type = Encoding.ASCII.GetString(png, pos + 4, 4);
            int data = pos + 8;
            if (type == "IHDR")
            {
                w = (png[data] << 24) | (png[data + 1] << 16) | (png[data + 2] << 8) | png[data + 3];
                h = (png[data + 4] << 24) | (png[data + 5] << 16) | (png[data + 6] << 8) | png[data + 7];
                depth = png[data + 8];
                color = png[data + 9];
            }
            else if (type == "IDAT")
            {
                idat = png[data..(data + len)];
            }
            pos += 12 + len;
        }
        Assert.Equal(2, w);
        Assert.Equal(2, h);
        Assert.Equal(8, depth);
        Assert.Equal(2, color); // RGB
        Assert.NotNull(idat);

        byte[] raw;
        using (var ms = new MemoryStream(idat!))
        using (var z = new ZLibStream(ms, CompressionMode.Decompress))
        using (var o = new MemoryStream())
        {
            z.CopyTo(o);
            raw = o.ToArray();
        }
        // Each row: filter byte 0 + 2 px * 3 bytes. PNG row 0 = top row (source row 1).
        Assert.Equal(new byte[] { 0, 9, 8, 7, 12, 11, 10, 0, 3, 2, 1, 6, 5, 4 }, raw);
    }

    [Fact]
    public void DefaultCapturePngPath_SanitizesProjectAndPouNames()
    {
        string p = AutoshopEngine.DefaultCapturePngPath("A/B:C*", "SBR_060_自动D");
        Assert.EndsWith(".png", p);
        string name = Path.GetFileName(p);
        Assert.DoesNotContain('/', name);
        Assert.DoesNotContain(':', name);
        Assert.DoesNotContain('*', name);
        Assert.Contains("SBR_060_", name);
        Assert.Contains("A_B_C", name);

        string tagged = AutoshopEngine.DefaultCapturePngPath("proj", "MAIN", "ladder_ratio:0.5");
        string tname = Path.GetFileName(tagged);
        Assert.Contains("MAIN_ladder_ratio_0.5_", tname);
        Assert.EndsWith(".png", tname);
    }

    [Fact]
    public void ToolCatalog_ExposesCaptureLadderAndVisualVerifyOptions()
    {
        var cap = InovanceAutoshop.McpServer.McpToolCatalog.FindTool("autoshop_capture_ladder");
        Assert.NotNull(cap);
        Assert.Equal("capture_ladder", cap!.Action);
        var props = cap.InputSchema["properties"]!.AsObject();
        Assert.True(props.ContainsKey("projectPath"));
        Assert.True(props.ContainsKey("pouName"));
        Assert.True(props.ContainsKey("scroll"));
        Assert.True(props.ContainsKey("outputPng"));
        Assert.True(props.ContainsKey("shots"));
        Assert.True(props.ContainsKey("pouNames"));
        Assert.True(props.ContainsKey("crop"));
        Assert.True(props.ContainsKey("overwrite"));

        var conv = InovanceAutoshop.McpServer.McpToolCatalog.FindTool("autoshop_convert_ladder_inplace");
        Assert.NotNull(conv);
        var cprops = conv!.InputSchema["properties"]!.AsObject();
        Assert.True(cprops.ContainsKey("visualVerify"));
        Assert.True(cprops.ContainsKey("visualScroll"));
        Assert.True(cprops.ContainsKey("direction"));
    }

    [Fact]
    public void ConvertSchema_DocumentsSkippedInstructionsAndBatchAtomicity()
    {
        var conv = InovanceAutoshop.McpServer.McpToolCatalog.FindTool("autoshop_convert_ladder_inplace");
        Assert.NotNull(conv);
        var props = conv!.InputSchema["properties"]!.AsObject();

        // 1d_to_2d reports unconvertible instructions in plan.skipped instead of failing the POU.
        string direction = props["direction"]!["description"]!.GetValue<string>();
        Assert.Contains("plan.skipped", direction);
        Assert.Contains("ZRST", direction);
        Assert.Contains("PLS", direction);

        // Batch calls are all-or-nothing at commit; the schema must say so instead of "independently".
        string pouNames = props["pouNames"]!["description"]!.GetValue<string>();
        Assert.Contains("All-or-nothing", pouNames);
        Assert.DoesNotContain("verified and rolled back independently", pouNames);

        // Element-rectangle overlap is a regression indicator only, never a baseline gate.
        string allowUnhealthy = props["allowUnhealthyBaseline"]!["description"]!.GetValue<string>();
        Assert.Contains("never used as a gate", allowUnhealthy);
        Assert.DoesNotContain("invalid STB geometry or element rectangle overlaps", allowUnhealthy);
    }

    [Fact]
    public void CompileProjectSchema_MarksPackHcppAsIgnoredCompatibilityFlag()
    {
        var compile = InovanceAutoshop.McpServer.McpToolCatalog.FindTool("autoshop_compile_project");
        Assert.NotNull(compile);
        var props = compile!.InputSchema["properties"]!.AsObject();
        string pack = props["packHcpp"]!["description"]!.GetValue<string>();
        Assert.Contains("Ignored", pack);
        Assert.Contains("never repacks", pack);
        Assert.DoesNotContain("repacking after compile", pack);
        Assert.Contains("legacy packHcpp flag is accepted", compile.Description);
        Assert.Contains("hcppPath=null", compile.Description);
    }

    [Fact]
    public void CheckCaptureOutputPath_RejectsNonPngInsideSourceUncAndExistingWithoutOverwrite()
    {
        string root = Path.Combine(Path.GetTempPath(), "inovance_capture_policy_" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            string src = Path.Combine(root, "proj");
            string outside = Path.Combine(root, "out");
            Directory.CreateDirectory(src);
            Directory.CreateDirectory(outside);
            File.WriteAllText(Path.Combine(src, "MAIN.LD"), "x");
            File.WriteAllBytes(Path.Combine(src, "keep.png"), new byte[] { 1, 2, 3 });
            File.WriteAllBytes(Path.Combine(outside, "existing.png"), new byte[] { 9 });

            // Outside of the source project, new target: allowed.
            var ok = AutoshopEngine.CheckCaptureOutputPath(Path.Combine(outside, "new.png"), src, overwrite: false);
            Assert.True(ok.Ok, ok.Error);
            Assert.Equal("OK", ok.Code);
            Assert.Equal(Path.GetFullPath(Path.Combine(outside, "new.png")), ok.FullPath);

            // Non-.png targets are always rejected, existing or not, so source/project files can never be hit.
            Assert.Equal("INVALID_ARGUMENT", AutoshopEngine.CheckCaptureOutputPath(Path.Combine(outside, "shot.LD"), src, true).Code);
            Assert.Equal("INVALID_ARGUMENT", AutoshopEngine.CheckCaptureOutputPath(Path.Combine(outside, "shot.png.txt"), src, true).Code);
            File.WriteAllText(Path.Combine(outside, "existing.txt"), "old");
            Assert.Equal("INVALID_ARGUMENT", AutoshopEngine.CheckCaptureOutputPath(Path.Combine(outside, "existing.txt"), src, true).Code);

            // Anything inside the source project directory is rejected, even with overwrite=true.
            Assert.Equal("OUTPUT_INSIDE_SOURCE", AutoshopEngine.CheckCaptureOutputPath(Path.Combine(src, "MAIN.LD"), src, true).Code);
            Assert.Equal("OUTPUT_INSIDE_SOURCE", AutoshopEngine.CheckCaptureOutputPath(Path.Combine(src, "new.png"), src, false).Code);
            Assert.Equal("OUTPUT_INSIDE_SOURCE", AutoshopEngine.CheckCaptureOutputPath(Path.Combine(src, "keep.png"), src, true).Code);
            Assert.Equal("OUTPUT_INSIDE_SOURCE", AutoshopEngine.CheckCaptureOutputPath(Path.Combine(src, "sub", "deep.png"), src, true).Code);

            // Existing outside target: needs overwrite=true (matches artifact-output policy).
            Assert.Equal("OUTPUT_EXISTS", AutoshopEngine.CheckCaptureOutputPath(Path.Combine(outside, "existing.png"), src, false).Code);
            Assert.True(AutoshopEngine.CheckCaptureOutputPath(Path.Combine(outside, "existing.png"), src, true).Ok);

            // UNC/device paths and empty input.
            Assert.Equal("UNSUPPORTED_PATH", AutoshopEngine.CheckCaptureOutputPath(@"\\server\share\x.png", src, true).Code);
            Assert.Equal("INVALID_ARGUMENT", AutoshopEngine.CheckCaptureOutputPath("   ", src, true).Code);

            // A junction outside the project that resolves into it must not bypass the check.
            string junc = Path.Combine(outside, "junc_in");
            if (TryCreateJunction(junc, src))
            {
                Assert.Equal("OUTPUT_INSIDE_SOURCE", AutoshopEngine.CheckCaptureOutputPath(Path.Combine(junc, "evil.png"), src, true).Code);
            }

            // NTFS alternate data stream targets are rejected (both the capture policy and the
            // generic report/verify output policy).
            string adsTarget = Path.Combine(outside, "shot.png") + ":ads";
            Assert.Equal("UNSUPPORTED_PATH", AutoshopEngine.CheckCaptureOutputPath(adsTarget, src, true).Code);
            Assert.Equal("UNSUPPORTED_PATH", ProjectPaths.CheckOutputPath(adsTarget, src, null, false).Code);

            // Two lexical paths that reach the same real file through a junction alias
            // canonicalize to the same real path, so duplicate-target detection catches aliases.
            string aliasDir = Path.Combine(outside, "alias_dir");
            if (TryCreateJunction(aliasDir, outside))
            {
                var viaReal = AutoshopEngine.CheckCaptureOutputPath(Path.Combine(outside, "alias.png"), src, overwrite: true);
                var viaJunc = AutoshopEngine.CheckCaptureOutputPath(Path.Combine(aliasDir, "alias.png"), src, overwrite: true);
                Assert.True(viaReal.Ok && viaJunc.Ok, $"{viaReal.Error} / {viaJunc.Error}");
                Assert.Equal(viaReal.FullPath, viaJunc.FullPath);
            }
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { }
        }
    }

    private static bool TryCreateJunction(string linkPath, string targetPath)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = $"/c mklink /J \"{linkPath}\" \"{targetPath}\"",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            using Process p = Process.Start(psi)!;
            p.WaitForExit(15000);
            return p.ExitCode == 0 && Directory.Exists(linkPath);
        }
        catch { return false; }
    }

    private static string BuildRepoMcpExe()
    {
        return McpExePath;
    }

    [SkippableFact]
    public void CaptureLadder_OptionalLiveProject_ProducesPng()
    {
        string? envProject = Environment.GetEnvironmentVariable("AUTOSHOP_CAPTURE_E2E_PROJECT");
        if (string.IsNullOrWhiteSpace(envProject) || (!File.Exists(envProject) && !Directory.Exists(envProject)))
            Skip.If(true, "Set AUTOSHOP_CAPTURE_E2E_PROJECT to a disposable copy of an AutoShop project (.hcp or directory) to run the live hidden-desktop capture test. Optional AUTOSHOP_CAPTURE_E2E_POU selects the POU (default MAIN).");
        string exe = BuildRepoMcpExe();
        Assert.True(File.Exists(exe), $"Build solution first so '{exe}' exists.");

        string? pou = Environment.GetEnvironmentVariable("AUTOSHOP_CAPTURE_E2E_POU");
        if (string.IsNullOrWhiteSpace(pou)) pou = "MAIN";

        string tmpRoot = Path.Combine(Path.GetTempPath(), "inovance_capture_e2e_" + Guid.NewGuid().ToString("N")[..8]);
        string srcDir = Directory.Exists(envProject!) ? envProject! : Path.GetDirectoryName(envProject!)!;
        string projDir = Path.Combine(tmpRoot, "proj");
        string png = Path.Combine(tmpRoot, "capture.png");
        try
        {
            CopyDir(srcDir, projDir);
            string argFile = Path.Combine(tmpRoot, "args.json");
            Directory.CreateDirectory(tmpRoot);
            File.WriteAllText(argFile, JsonSerializer.Serialize(new
            {
                projectPath = projDir,
                pouName = pou,
                scroll = "top",
                outputPng = png,
                timeoutSeconds = 40
            }), new UTF8Encoding(false));

            var psi = new ProcessStartInfo
            {
                FileName = exe,
                WorkingDirectory = RepoRoot,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };
            psi.ArgumentList.Add("cli");
            psi.ArgumentList.Add("autoshop_capture_ladder");
            psi.ArgumentList.Add("@" + argFile);
            psi.Environment["AUTOSHOP_TX_HOME"] = Path.Combine(tmpRoot, "txhome");
            using Process p = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start MCP CLI.");
            Task<string> stderrTask = p.StandardError.ReadToEndAsync();
            string stdout = p.StandardOutput.ReadToEnd();
            string stderr = stderrTask.GetAwaiter().GetResult();
            Assert.True(p.WaitForExit(180_000), "capture_ladder CLI timed out.");
            Assert.False(string.IsNullOrWhiteSpace(stdout), $"capture_ladder CLI produced no output (exit={p.ExitCode}): {stderr}");

            using JsonDocument doc = JsonDocument.Parse(stdout);
            JsonElement root = doc.RootElement;
            Assert.True(root.GetProperty("ok").GetBoolean(), stdout);
            Assert.Equal(pou, root.GetProperty("openedPou").GetString(), ignoreCase: true);
            Assert.True(root.GetProperty("width").GetInt32() >= 800, stdout);
            Assert.True(root.GetProperty("height").GetInt32() >= 480, stdout);
            Assert.True(File.Exists(png), "PNG was not written: " + png);
            byte[] bytes = File.ReadAllBytes(png);
            Assert.True(bytes.Length > 5_000, $"PNG suspiciously small ({bytes.Length} bytes).");
            Assert.Equal(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }, bytes[..8]);
        }
        finally
        {
            try { if (Directory.Exists(tmpRoot)) Directory.Delete(tmpRoot, recursive: true); } catch { }
        }
    }

    private static void CopyDir(string src, string dst)
    {
        Directory.CreateDirectory(dst);
        foreach (string f in Directory.EnumerateFiles(src, "*", SearchOption.TopDirectoryOnly))
            File.Copy(f, Path.Combine(dst, Path.GetFileName(f)), overwrite: true);
        foreach (string d in Directory.EnumerateDirectories(src, "*", SearchOption.TopDirectoryOnly))
            CopyDir(d, Path.Combine(dst, Path.GetFileName(d)));
    }

    [Fact]
    public void ClampCaptureClientSize_FitsDisplayAndKeepsMinimum()
    {
        // Fits: unchanged.
        var fit = AutoshopEngine.ClampCaptureClientSize(1600, 1000, 16, 39, 1920, 1080);
        Assert.Equal((1600, 1000, false), fit);

        // Larger than the display: clamped to screen minus frame.
        var wide = AutoshopEngine.ClampCaptureClientSize(3840, 2160, 16, 39, 1920, 1080);
        Assert.Equal((1904, 1041, true), wide);

        // Unknown screen (<=0): no clamp.
        var unknown = AutoshopEngine.ClampCaptureClientSize(3000, 2000, 16, 39, 0, 0);
        Assert.Equal((3000, 2000, false), unknown);

        // Minimum guard.
        var tiny = AutoshopEngine.ClampCaptureClientSize(10, 10, 0, 0, 0, 0);
        Assert.Equal((320, 240, false), tiny);

        // Tiny screen never collapses below the minimum client size.
        var tinyScreen = AutoshopEngine.ClampCaptureClientSize(1600, 1000, 16, 39, 200, 150);
        Assert.Equal((320, 240, true), tinyScreen);
    }

    [Fact]
    public void ClassifyCaptureDialog_OnlyAcknowledgementDialogsAreAutoClosed()
    {
        // No buttons or a single OK / 确定 => informational, auto-close.
        Assert.Equal(AutoshopEngine.CaptureDialogAction.AutoClose, AutoshopEngine.ClassifyCaptureDialog(new List<(int, string)>()));
        Assert.Equal(AutoshopEngine.CaptureDialogAction.AutoClose, AutoshopEngine.ClassifyCaptureDialog(new List<(int, string)> { (1, "确定") }));
        Assert.Equal(AutoshopEngine.CaptureDialogAction.AutoClose, AutoshopEngine.ClassifyCaptureDialog(new List<(int, string)> { (0, "OK") }));
        Assert.Equal(AutoshopEngine.CaptureDialogAction.AutoClose, AutoshopEngine.ClassifyCaptureDialog(new List<(int, string)> { (2, "&Close") }));
        Assert.Equal(AutoshopEngine.CaptureDialogAction.AutoClose, AutoshopEngine.ClassifyCaptureDialog(new List<(int, string)> { (2, "知道了。") }));

        // Any real choice (OK/Cancel, Yes/No, Retry/Abort) => blocking, never silently dismissed.
        Assert.Equal(AutoshopEngine.CaptureDialogAction.Blocking, AutoshopEngine.ClassifyCaptureDialog(new List<(int, string)> { (1, "确定"), (2, "取消") }));
        Assert.Equal(AutoshopEngine.CaptureDialogAction.Blocking, AutoshopEngine.ClassifyCaptureDialog(new List<(int, string)> { (6, "是(&Y)"), (7, "否(&N)") }));
        Assert.Equal(AutoshopEngine.CaptureDialogAction.Blocking, AutoshopEngine.ClassifyCaptureDialog(new List<(int, string)> { (4, "重试"), (3, "中止") }));

        Assert.True(AutoshopEngine.IsAcknowledgementButton(1, "anything"));
        Assert.False(AutoshopEngine.IsAcknowledgementButton(2, "取消"));
        Assert.False(AutoshopEngine.IsAcknowledgementButton(6, "是(&Y)"));
        Assert.True(AutoshopEngine.IsAcknowledgementButton(100, " 确定 "));
        Assert.True(AutoshopEngine.IsAcknowledgementButton(100, "好的!"));
    }

    [Fact]
    public void CaptureFallbackDeadline_UsesDefaultOrPositiveEnv()
    {
        Assert.Equal(30_000, CaptureFallbackDeadline.ResolveMs(null));
        Assert.Equal(5_000, CaptureFallbackDeadline.ResolveMs("5000"));
        Assert.Equal(30_000, CaptureFallbackDeadline.ResolveMs("0"));
        Assert.Equal(30_000, CaptureFallbackDeadline.ResolveMs("-3"));
        Assert.Equal(30_000, CaptureFallbackDeadline.ResolveMs("abc"));
        Assert.Equal("AUTOSHOP_CAPTURE_FALLBACK_DEADLINE_MS", CaptureFallbackDeadline.EnvVar);
    }

    [Fact]
    public void GuiCaptureCopyRules_SkipArchivesBackupsAndCompileArtifacts()
    {
        Assert.True(AutoshopEngine.ShouldSkipGuiCaptureCopyFile("proj.hcpp"));
        Assert.True(AutoshopEngine.ShouldSkipGuiCaptureCopyFile("PROJ.HCPP"));
        Assert.True(AutoshopEngine.ShouldSkipGuiCaptureCopyFile("proj_备份_20260101.hcp"));
        Assert.False(AutoshopEngine.ShouldSkipGuiCaptureCopyFile("proj.hcp"));
        Assert.False(AutoshopEngine.ShouldSkipGuiCaptureCopyFile("MAIN.LD"));

        Assert.True(AutoshopEngine.ShouldSkipGuiCaptureCopyDirectory("proj_备份_20260101"));
        Assert.True(AutoshopEngine.ShouldSkipGuiCaptureCopyDirectory("Compile"));
        Assert.True(AutoshopEngine.ShouldSkipGuiCaptureCopyDirectory(""));
        Assert.False(AutoshopEngine.ShouldSkipGuiCaptureCopyDirectory("SBR"));
    }

    [Fact]
    public void ToolCatalog_ExposesGuiProbe()
    {
        var probe = InovanceAutoshop.McpServer.McpToolCatalog.FindTool("autoshop_gui_probe");
        Assert.NotNull(probe);
        Assert.Equal("gui_probe", probe!.Action);
        var props = probe.InputSchema["properties"]!.AsObject();
        Assert.True(props.ContainsKey("projectPath"));
        Assert.True(props.ContainsKey("includeChildren"));
        Assert.True(props.ContainsKey("includeMenus"));
        Assert.True(props.ContainsKey("maxChildren"));
        Assert.True(props.ContainsKey("timeoutSeconds"));
    }
}
