using Xunit;

namespace InovanceAutoshop.Tests;

public class CaptureScrollDeadlineTests
{
    [Fact]
    public void ResolveMs_Defaults_WhenRawIsNullOrInvalid()
    {
        Assert.Equal(InovanceAutoshop.Worker.CaptureScrollDeadline.DefaultMs, InovanceAutoshop.Worker.CaptureScrollDeadline.ResolveMs(null));
        Assert.Equal(InovanceAutoshop.Worker.CaptureScrollDeadline.DefaultMs, InovanceAutoshop.Worker.CaptureScrollDeadline.ResolveMs(""));
        Assert.Equal(InovanceAutoshop.Worker.CaptureScrollDeadline.DefaultMs, InovanceAutoshop.Worker.CaptureScrollDeadline.ResolveMs("abc"));
        Assert.Equal(InovanceAutoshop.Worker.CaptureScrollDeadline.DefaultMs, InovanceAutoshop.Worker.CaptureScrollDeadline.ResolveMs("0"));
        Assert.Equal(InovanceAutoshop.Worker.CaptureScrollDeadline.DefaultMs, InovanceAutoshop.Worker.CaptureScrollDeadline.ResolveMs("-1"));
    }

    [Fact]
    public void ResolveMs_UsesPositiveValue()
    {
        Assert.Equal(5000, InovanceAutoshop.Worker.CaptureScrollDeadline.ResolveMs("5000"));
        Assert.Equal(1, InovanceAutoshop.Worker.CaptureScrollDeadline.ResolveMs("1"));
    }

    [Fact]
    public void ResolveMs_ReadsEnvironmentVariable_WhenRawNotSupplied()
    {
        string saved = Environment.GetEnvironmentVariable(InovanceAutoshop.Worker.CaptureScrollDeadline.EnvVar) ?? "";
        try
        {
            Environment.SetEnvironmentVariable(InovanceAutoshop.Worker.CaptureScrollDeadline.EnvVar, "7777");
            Assert.Equal(7777, InovanceAutoshop.Worker.CaptureScrollDeadline.ResolveMs());
            Environment.SetEnvironmentVariable(InovanceAutoshop.Worker.CaptureScrollDeadline.EnvVar, "not-a-number");
            Assert.Equal(InovanceAutoshop.Worker.CaptureScrollDeadline.DefaultMs, InovanceAutoshop.Worker.CaptureScrollDeadline.ResolveMs());
        }
        finally
        {
            Environment.SetEnvironmentVariable(InovanceAutoshop.Worker.CaptureScrollDeadline.EnvVar, string.IsNullOrEmpty(saved) ? null : saved);
        }
    }
}
