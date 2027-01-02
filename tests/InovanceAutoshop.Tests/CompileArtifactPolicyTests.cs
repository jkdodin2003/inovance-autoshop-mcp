using InovanceAutoshop.Worker;
using Xunit;

namespace InovanceAutoshop.Tests;

public class CompileArtifactPolicyTests
{
    [Theory]
    [InlineData(null, "B_AI")]
    [InlineData("", "B_AI")]
    [InlineData("B_AI", "B_AI")]
    [InlineData("  B_AI_20270101  ", "B_AI_20270101")]
    [InlineData("B_AI ", "B_AI")]
    [InlineData("\u4ea7\u7269_1", "\u4ea7\u7269_1")]
    [InlineData("kept.outputs", "kept.outputs")]
    public void TryNormalizeFolderName_AcceptsDefaultAndSimpleNames(string? raw, string expected)
    {
        Assert.True(CompileArtifactPolicy.TryNormalizeFolderName(raw, out string name, out string? error));
        Assert.Equal(expected, name);
        Assert.Null(error);
    }

    [Theory]
    [InlineData("..")]
    [InlineData(".")]
    [InlineData("a/b")]
    [InlineData("a\\b")]
    [InlineData("C:B_AI")]
    [InlineData("C:\\B_AI")]
    [InlineData("\\\\server\\share")]
    [InlineData("B_AI.")]
    [InlineData("a*b")]
    [InlineData("a?b")]
    [InlineData("a|b")]
    [InlineData("Compile")]
    [InlineData("temp")]
    [InlineData("STTemp")]
    [InlineData("CON")]
    [InlineData("nul")]
    [InlineData("COM1")]
    public void TryNormalizeFolderName_RejectsUnsafeOrReservedNames(string raw)
    {
        Assert.False(CompileArtifactPolicy.TryNormalizeFolderName(raw, out _, out string? error));
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    [Fact]
    public void TryNormalizeFolderName_RejectsOverlongName()
    {
        Assert.False(CompileArtifactPolicy.TryNormalizeFolderName(new string('B', 65), out _, out _));
    }

    [Fact]
    public void IsSupportedStSeries_MatchesWhitelistOnly()
    {
        Assert.True(CompileArtifactPolicy.IsSupportedStSeries("Easy500Series"));
        Assert.True(CompileArtifactPolicy.IsSupportedStSeries("Easy300Series"));
        Assert.True(CompileArtifactPolicy.IsSupportedStSeries("H5USeries"));
        Assert.True(CompileArtifactPolicy.IsSupportedStSeries("ITU7000Series"));
        Assert.False(CompileArtifactPolicy.IsSupportedStSeries("H3USeries"));
        Assert.False(CompileArtifactPolicy.IsSupportedStSeries("Easy500Series2"));
        Assert.False(CompileArtifactPolicy.IsSupportedStSeries(""));
        Assert.False(CompileArtifactPolicy.IsSupportedStSeries(null));
    }

    [Fact]
    public void IsShadowSkippedDirectory_SkipsCompilerDirsAndArtifactFolders()
    {
        Assert.True(CompileArtifactPolicy.IsShadowSkippedDirectory("Compile", "B_AI"));
        Assert.True(CompileArtifactPolicy.IsShadowSkippedDirectory("temp", "B_AI"));
        Assert.True(CompileArtifactPolicy.IsShadowSkippedDirectory("STTemp", "B_AI"));
        Assert.True(CompileArtifactPolicy.IsShadowSkippedDirectory("B_AI", "B_AI"));
        Assert.True(CompileArtifactPolicy.IsShadowSkippedDirectory("B_AI", "KeptDir"));
        Assert.True(CompileArtifactPolicy.IsShadowSkippedDirectory("KeptDir", "KeptDir"));
        Assert.False(CompileArtifactPolicy.IsShadowSkippedDirectory("KeptDir", "B_AI"));
        Assert.False(CompileArtifactPolicy.IsShadowSkippedDirectory("Common", "B_AI"));
    }

    [Theory]
    [InlineData("Output.prg", true)]
    [InlineData("userprog.prg", true)]
    [InlineData("OUTPUT.PRG", true)]
    [InlineData("Compile", false)]
    [InlineData("Compile/Output.prg", true)]
    [InlineData("Compile/sub/helper.bin", true)]
    [InlineData("Compile\\sub\\helper.bin", true)]
    [InlineData("CompileX/Output.prg", false)]
    [InlineData("sub/Output.prg", false)]
    [InlineData("MAIN.LD", false)]
    [InlineData("B_AI/Output.prg", false)]
    [InlineData("Compile/../Output.prg", false)]
    [InlineData("", false)]
    public void IsKeptArtifactPath_AcceptsRootPrgAndCompileTreeOnly(string rel, bool expected)
    {
        Assert.Equal(expected, CompileArtifactPolicy.IsKeptArtifactPath(rel));
    }

    [Fact]
    public void CollectArtifactRelativePaths_ReturnsOnlyPrgOutputsAndCompileFiles()
    {
        string root = Path.Combine(Path.GetTempPath(), "autoshop_keep_policy_" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "Compile", "sub"));
            Directory.CreateDirectory(Path.Combine(root, "B_AI"));
            File.WriteAllText(Path.Combine(root, "Output.prg"), "o");
            File.WriteAllText(Path.Combine(root, "userprog.prg"), "u");
            File.WriteAllText(Path.Combine(root, "MAIN.LD"), "ld");
            File.WriteAllText(Path.Combine(root, "Compile", "listing.lst"), "l");
            File.WriteAllText(Path.Combine(root, "Compile", "sub", "step.bin"), "s");
            File.WriteAllText(Path.Combine(root, "B_AI", "Output.prg"), "old");

            List<string> rels = CompileArtifactPolicy.CollectArtifactRelativePaths(root);

            Assert.Equal(new[] { "Compile/listing.lst", "Compile/sub/step.bin", "Output.prg", "userprog.prg" }, rels);
        }
        finally
        {
            try { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); } catch { }
        }
    }
}
