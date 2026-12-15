using MiddlewareConsole.Core;

namespace MiddlewareConsole.Tests;

/// <summary>全局检查第 5 批：命令行引用等纯函数回归。</summary>
public class GlobalCheckBatch5Tests
{
    [Theory]
    // 无空格/引号：原样返回
    [InlineData("plain", "plain", false)]
    // 空参数：强制空引号（forceQuote 与否都应加引号，否则参数会消失）
    [InlineData("", "\"\"", true)]
    // 空格：加一层引号
    [InlineData("a b", "\"a b\"", true)]
    // 尾随反斜杠：引号前必须翻倍，否则末尾 \" 会把闭合引号转义掉
    [InlineData("C:\\dir\\", "\"C:\\dir\\\\\"", true)]
    // 内嵌引号：转义为 \"
    [InlineData("a\"b", "\"a\\\"b\"", true)]
    // 引号前反斜杠：翻倍后再转义引号
    [InlineData("a\\\"b", "\"a\\\\\\\"b\"", true)]
    public void QuoteArg_QuotingRules(string input, string expected, bool forceQuote)
    {
        Assert.Equal(expected, Proc.QuoteArg(input, forceQuote));
    }

    [Fact]
    public void QuoteArg_ForcedQuoteAlwaysWraps()
    {
        Assert.Equal("\"plain\"", Proc.QuoteArg("plain", forceQuote: true));
        Assert.Equal("\"C:\\Program Files\\x.exe\"", Proc.QuoteArg(@"C:\Program Files\x.exe", forceQuote: true));
    }
}
