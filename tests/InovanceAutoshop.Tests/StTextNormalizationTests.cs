using Xunit;

namespace InovanceAutoshop.Tests;

public class StTextNormalizationTests
{
    [Fact]
    public void NormalizeStCode_StripsLeadingBom()
    {
        Assert.Equal("iOut := iIn;", InovanceAutoshop.Worker.StTextNormalization.NormalizeStCode("\uFEFFiOut := iIn;"));
        Assert.Equal("a\r\nb", InovanceAutoshop.Worker.StTextNormalization.NormalizeStCode("\uFEFF\uFEFFa\r\nb"));
    }

    [Fact]
    public void NormalizeStCode_KeepsBomThatIsNotLeading()
    {
        Assert.Equal("a\uFEFFb", InovanceAutoshop.Worker.StTextNormalization.NormalizeStCode("a\uFEFFb"));
    }

    [Fact]
    public void NormalizeStCode_NormalizesLineEndingsToCrlf()
    {
        Assert.Equal("a\r\nb\r\nc", InovanceAutoshop.Worker.StTextNormalization.NormalizeStCode("a\nb\r\nc"));
        Assert.Equal("a\r\nb\r\nc", InovanceAutoshop.Worker.StTextNormalization.NormalizeStCode("a\rb\rc"));
        Assert.Equal("", InovanceAutoshop.Worker.StTextNormalization.NormalizeStCode(null));
    }

    [Fact]
    public void NormalizeStCode_LeavesPlainCodeUnchanged()
    {
        const string code = "IF a THEN\r\n    b := 1;\r\nEND_IF;";
        Assert.Equal(code, InovanceAutoshop.Worker.StTextNormalization.NormalizeStCode(code));
    }

    [Fact]
    public void FindNul_ReturnsNullWhenNoNul()
    {
        Assert.Null(InovanceAutoshop.Worker.StTextNormalization.FindNul(null));
        Assert.Null(InovanceAutoshop.Worker.StTextNormalization.FindNul(""));
        Assert.Null(InovanceAutoshop.Worker.StTextNormalization.FindNul("IF a THEN\r\n    b := 1;\r\nEND_IF;"));
    }

    [Fact]
    public void FindNul_ReportsLineAndColumnOfFirstNul()
    {
        Assert.Equal((1, 1), InovanceAutoshop.Worker.StTextNormalization.FindNul("\0abc"));
        Assert.Equal((1, 4), InovanceAutoshop.Worker.StTextNormalization.FindNul("abc\0def\0ghi"));
        Assert.Equal((3, 2), InovanceAutoshop.Worker.StTextNormalization.FindNul("a\r\nb\r\nx\0c"));
        Assert.Equal((2, 3), InovanceAutoshop.Worker.StTextNormalization.FindNul("a\nxy\0z"));
        Assert.Equal((2, 2), InovanceAutoshop.Worker.StTextNormalization.FindNul("a\rb\0c"));
        Assert.Equal((2, 2), InovanceAutoshop.Worker.StTextNormalization.FindNul("上升沿1\r\n沿\0"));
    }
}
