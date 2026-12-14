using MiddlewareConsole.Core;

namespace MiddlewareConsole.Tests;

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
    public void RabbitTemplate_UsesStableUniqueNodeName()
    {
        var root1 = new RootContext(Path.Combine(_dir, "a"));
        var root2 = new RootContext(Path.Combine(_dir, "b"));
        root1.EnsureLayout();
        root2.EnsureLayout();
        var rabbit = Descriptors.ById("rabbitmq")!;
        Templates.WriteAll(rabbit, root1, overwrite: true);
        Templates.WriteAll(rabbit, root2, overwrite: true);

        var env1 = File.ReadAllText(Path.Combine(root1.RootPath, "rabbitmq", "rabbitmq-env-conf.bat"));
        var env2 = File.ReadAllText(Path.Combine(root2.RootPath, "rabbitmq", "rabbitmq-env-conf.bat"));
        Assert.Contains($"rabbit_dbdev_{root1.StableHash()}@localhost", env1);
        Assert.Contains($"rabbit_dbdev_{root2.StableHash()}@localhost", env2);
        Assert.NotEqual(root1.StableHash(), root2.StableHash());
        Assert.Equal(root1.StableHash(), new RootContext(root1.RootPath).StableHash());
    }

    [Fact]
    public void DevLog_Rotates_WhenExceedingLimit()
    {
        var root = new RootContext(_dir);
        using var log = new DevLog(root);
        var big = new string('x', 2 * 1024 * 1024 + 10);
        log.Info(big);
        log.Info("second");
        var dir = Path.Combine(_dir, "logs", "middleware-console");
        Assert.True(File.Exists(Path.Combine(dir, "middleware-console.log")));
        Assert.True(File.Exists(Path.Combine(dir, "middleware-console.1.log")), "超过 2MB 后应轮转出 middleware-console.1.log");
    }
}
