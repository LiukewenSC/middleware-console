using DBDevCenter.Core;

namespace DBDevCenter.Tests;

public class MiscTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "dbdev-misc-" + Guid.NewGuid().ToString("N"));

    public MiscTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { }
    }

    [Theory]
    [InlineData("mysql", "mysql")]
    [InlineData("redis", "redis")]
    [InlineData("rabbitmq", "rabbitmq")]
    [InlineData("rabbit", "rabbitmq")]
    [InlineData("mq", "rabbitmq")]
    [InlineData("es", "es")]
    [InlineData("elasticsearch", "es")]
    [InlineData("all", "all")]
    [InlineData("MYSQL", "mysql")]
    public void ResolveTarget_Aliases(string input, string expected)
    {
        Assert.Equal(expected, Descriptors.ResolveTarget(input));
    }

    [Fact]
    public void ResolveTarget_Unknown_ReturnsNull()
    {
        Assert.Null(Descriptors.ResolveTarget("postgres"));
        Assert.Null(Descriptors.ResolveTarget(""));
        Assert.Null(Descriptors.ResolveTarget(null));
    }

    [Fact]
    public void DevLog_Rotates_WhenExceedingLimit()
    {
        var root = new RootContext(_dir);
        using var log = new DevLog(root);
        var big = new string('x', 2 * 1024 * 1024 + 10);
        log.Info(big);
        log.Info("second");
        var dir = Path.Combine(_dir, "logs", "devcenter");
        Assert.True(File.Exists(Path.Combine(dir, "devcenter.log")));
        Assert.True(File.Exists(Path.Combine(dir, "devcenter.1.log")), "超过 2MB 后应轮转出 devcenter.1.log");
    }
}
