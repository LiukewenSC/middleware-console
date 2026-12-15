namespace MiddlewareConsole.Core;

/// <summary>
/// 组件启动脚本生成器。脚本内容始终是纯 ASCII，路径全部通过 %~dp0（run\）相对推导，
/// 因此根目录包含空格、中文等非 ASCII 字符时也不会因 ASCII 编码写入而损坏。
/// </summary>
public static class LaunchScripts
{
    private const string Tail = "\r\n";

    public static string Build(ComponentDescriptor d, RootContext root, string cookie = "")
    {
        _ = root;
        // cookie 会拼进 set "...=..." 行：含引号/%/空白的非法值在这里直接拒绝，而不是生成坏脚本。
        if (d.Id == "rabbitmq" && cookie.Length > 0 &&
            !System.Text.RegularExpressions.Regex.IsMatch(cookie, "^[A-Za-z0-9_.@-]+$"))
            throw new ArgumentException($"Erlang cookie 包含不合法字符（仅允许字母数字与 _ . @ -）：{cookie}");
        return d.Id switch
        {
            "mysql" => string.Join(Tail,
            [
                "@echo off",
                "cd /d \"%~dp0..\\mysql\" || exit /b 1",
                "\"%~dp0..\\mysql\\bin\\mysqld.exe\" --defaults-file=\"%~dp0..\\mysql\\my.ini\" >> \"%~dp0..\\logs\\mysql-console.out.log\" 2>> \"%~dp0..\\logs\\mysql-console.err.log\"",
            ]) + Tail,
            "redis" => string.Join(Tail,
            [
                "@echo off",
                "cd /d \"%~dp0..\\redis\" || exit /b 1",
                "\"%~dp0..\\redis\\redis-server.exe\" db.conf >> \"%~dp0..\\logs\\redis-console.out.log\" 2>> \"%~dp0..\\logs\\redis-console.err.log\"",
            ]) + Tail,
            "rabbitmq" => string.Join(Tail,
            [
                "@echo off",
                "for %%F in (\"%~dp0..\\data\\rabbitmq\") do set \"RABBITMQ_BASE=%%~fF\"",
                "for %%F in (\"%~dp0..\\rabbitmq\\rabbitmq-env-conf.bat\") do set \"RABBITMQ_CONF_ENV_FILE=%%~fF\"",
                "for %%F in (\"%~dp0..\\erlang\") do set \"ERLANG_HOME=%%~fF\"",
                $"set \"RABBITMQ_ERLANG_COOKIE={cookie}\"",
                "\"%~dp0..\\rabbitmq\\sbin\\rabbitmq-server.bat\" >> \"%~dp0..\\logs\\rabbitmq\\console.out.log\" 2>> \"%~dp0..\\logs\\rabbitmq\\console.err.log\"",
            ]) + Tail,
            "es" => string.Join(Tail,
            [
                "@echo off",
                "cd /d \"%~dp0..\\elasticsearch\" || exit /b 1",
                "\"%~dp0..\\elasticsearch\\bin\\elasticsearch.bat\" >> \"%~dp0..\\logs\\elasticsearch\\console.out.log\" 2>> \"%~dp0..\\logs\\elasticsearch\\console.err.log\"",
            ]) + Tail,
            _ => string.Empty,
        };
    }
}
