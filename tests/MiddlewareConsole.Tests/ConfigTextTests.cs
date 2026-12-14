using System.Text;
using MiddlewareConsole.Core;

namespace MiddlewareConsole.Tests;

public class ConfigTextTests
{
    [Fact]
    public void Ini_SetValue_PreservesCommentsBomAndCrlf()
    {
        var text = "# 头\n[mysqld]\r\n# 缓冲池说明\r\ninnodb_buffer_pool_size=64M  # inline\r\nport=3306\r\n\r\n[client]\r\nport=3306\r\n";
        var doc = ConfigDocument.FromText(text, ConfigFormat.Ini, hasBom: true, newline: "\r\n");
        Assert.True(doc.TryGetValue("innodb_buffer_pool_size", out var v, "mysqld"));
        Assert.Equal("64M", v);

        doc.SetValue("innodb_buffer_pool_size", "128M", section: "mysqld");
        var bytes = doc.ToBytes();
        Assert.True(bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF, "UTF-8 BOM 保留");
        var roundTrip = ConfigDocument.ParseBytes(bytes, ConfigFormat.Ini);
        Assert.True(roundTrip.TryGetValue("innodb_buffer_pool_size", out var v2, "mysqld"));
        Assert.Equal("128M", v2);
        var asText = Encoding.UTF8.GetString(bytes);
        Assert.Contains("# 缓冲池说明", asText);
        Assert.Contains("# inline", asText);
        Assert.Contains("\r\n", asText);
    }

    [Fact]
    public void Ini_Port_AllOccurrences()
    {
        var text = "[mysqld]\nport=3306\n[client]\nport=3306\n";
        var doc = ConfigDocument.FromText(text, ConfigFormat.Ini);
        doc.SetValue("port", "3307", allOccurrences: true);
        Assert.Equal(new[] { "3307", "3307" }, doc.GetAllValues("port"));
    }

    [Fact]
    public void MissingKey_AppendsManagedBlock()
    {
        var doc = ConfigDocument.FromText("[mysqld]\nport=3306\n", ConfigFormat.Ini);
        doc.SetValue("innodb_buffer_pool_size", "256M");
        Assert.Contains("# --- managed by MiddlewareConsole (values below are edited by the UI) ---", doc.Lines);
        Assert.Contains("innodb_buffer_pool_size=256M", doc.Lines);
        Assert.True(doc.EndsWithNewline);
    }

    [Fact]
    public void Redis_QuotedPathRoundTrip()
    {
        var doc = ConfigDocument.FromText("port 6379\nlogfile \"C:/Java/DB/logs/redis.log\"\nmaxmemory 128mb\n", ConfigFormat.Redis);
        Assert.True(doc.TryGetValue("logfile", out var v));
        Assert.Equal("\"C:/Java/DB/logs/redis.log\"", v);
        doc.SetValue("maxmemory", "256mb");
        Assert.True(doc.TryGetValue("maxmemory", out var v2));
        Assert.Equal("256mb", v2);
        Assert.True(doc.TryGetValue("port", out var p));
        Assert.Equal("6379", p);
    }

    [Fact]
    public void Yaml_And_Rabbit_And_Heap_Parse()
    {
        var yaml = ConfigDocument.FromText("path.data: C:/Java/DB/data/elasticsearch\nhttp.port: 9200\n", ConfigFormat.Yaml);
        Assert.True(yaml.TryGetValue("path.data", out var pd));
        Assert.Equal("C:/Java/DB/data/elasticsearch", pd);
        yaml.SetValue("http.port", "9201");
        Assert.True(yaml.TryGetValue("http.port", out var hp));
        Assert.Equal("9201", hp);

        var rabbit = ConfigDocument.FromText("listeners.tcp.default = 127.0.0.1:5672\nvm_memory_high_watermark.absolute = 256MiB\n", ConfigFormat.Rabbit);
        Assert.True(rabbit.TryGetValue("listeners.tcp.default", out var lp));
        Assert.Equal("127.0.0.1:5672", lp);
        rabbit.SetValue("listeners.tcp.default", "127.0.0.1:5673");
        Assert.True(rabbit.TryGetValue("listeners.tcp.default", out var lp2));
        Assert.Equal("127.0.0.1:5673", lp2);

        var heap = ConfigDocument.FromText("# heap\n-Xms512m\n-Xmx512m\n", ConfigFormat.Heap);
        Assert.True(heap.TryGetValue("-Xms", out var h));
        Assert.Equal("512m", h);
        heap.SetValue("-Xms", "1g");
        heap.SetValue("-Xmx", "1g");
        Assert.True(heap.TryGetValue("-Xmx", out var h2));
        Assert.Equal("1g", h2);
    }

    [Fact]
    public void Bom_IsStrippedForHeapIniRedisRabbit_ButKeptForYaml()
    {
        var body = Encoding.UTF8.GetBytes("-Xms512m\n-Xmx512m\n");
        var withBom = new byte[] { 0xEF, 0xBB, 0xBF }.Concat(body).ToArray();
        var heap = ConfigDocument.ParseBytes(withBom, ConfigFormat.Heap);
        Assert.True(heap.HasBom);
        var heapBytes = heap.ToBytes();
        Assert.False(heapBytes.Length >= 3 && heapBytes[0] == 0xEF && heapBytes[1] == 0xBB && heapBytes[2] == 0xBF,
            "JVM options 不应输出 BOM");

        var ini = ConfigDocument.ParseBytes(withBom, ConfigFormat.Ini);
        var iniBytes = ini.ToBytes();
        Assert.True(iniBytes.Length >= 3 && iniBytes[0] == 0xEF && iniBytes[1] == 0xBB && iniBytes[2] == 0xBF,
            "ini 保留原 BOM");

        var yamlBody = Encoding.UTF8.GetBytes("http.port: 9200\n");
        var yamlWithBom = new byte[] { 0xEF, 0xBB, 0xBF }.Concat(yamlBody).ToArray();
        var yaml = ConfigDocument.ParseBytes(yamlWithBom, ConfigFormat.Yaml);
        var yamlBytes = yaml.ToBytes();
        Assert.True(yamlBytes.Length >= 3 && yamlBytes[0] == 0xEF && yamlBytes[1] == 0xBB && yamlBytes[2] == 0xBF,
            "YAML 保留原 BOM");
    }

    [Fact]
    public void ParseSizeToMB_ConvertsUnits()
    {
        Assert.Equal(1024, ManagedKeyDef.ParseSizeToMB("1G")!.Value);
        Assert.Equal(512, ManagedKeyDef.ParseSizeToMB("512m")!.Value);
        Assert.Equal(256, ManagedKeyDef.ParseSizeToMB("256MiB")!.Value);
        Assert.Equal(128, ManagedKeyDef.ParseSizeToMB("128mb")!.Value);
        Assert.Null(ManagedKeyDef.ParseSizeToMB("abc"));
    }
}
