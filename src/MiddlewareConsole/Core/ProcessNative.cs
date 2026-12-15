using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.InteropServices;

[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("MiddlewareConsole.Tests")]

namespace MiddlewareConsole.Core;

/// <summary>快速读取本机 TCP 监听端口与 PID（iphlpapi GetExtendedTcpTable）。</summary>
public static class TcpTable
{
    [StructLayout(LayoutKind.Sequential)]
    private struct MibTcpRowOwnerPid
    {
        public uint State;
        public uint LocalAddr;
        public uint LocalPort;
        public uint RemoteAddr;
        public uint RemotePort;
        public uint OwningPid;
    }

    // 注：本机 Windows 上 AF_INET6 + OWNER_PID_ALL 返回 ERROR_INVALID_PARAMETER，
    // 仅 OWNER_MODULE_CONNECTIONS 变长行可用；下方仅在行宽可整除推导时按 PID 行布局解析，否则跳过 IPv6。

    [DllImport("iphlpapi.dll", SetLastError = true)]
    private static extern uint GetExtendedTcpTable(IntPtr pTcpTable, ref int pdwSize, bool bOrder, int ulAf, int tableClass, uint reserved);

    private const uint ErrorInsufficientBuffer = 122;
    private const uint TcpStateListen = 2;

    private static int SwapPort(uint networkOrderPort) =>
        ((int)(networkOrderPort & 0xFF) << 8) | (int)((networkOrderPort >> 8) & 0xFF);

    /// <summary>返回端口 -> 监听 PID。两次调用间表增长时按新尺寸重试，避免拿到空表。</summary>
    public static Dictionary<int, int> GetListeners()
    {
        var result = new Dictionary<int, int>();
        FillListenersV4(result);
        FillListenersV6(result);
        return result;
    }

    private static void FillListenersV4(Dictionary<int, int> result)
    {
        var rowSize = Marshal.SizeOf<MibTcpRowOwnerPid>();
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var size = 0;
            GetExtendedTcpTable(IntPtr.Zero, ref size, false, 2, 3, 0);
            if (size <= 0) return;
            var buffer = Marshal.AllocHGlobal(size);
            try
            {
                var ret = GetExtendedTcpTable(buffer, ref size, false, 2, 3, 0);
                if (ret == ErrorInsufficientBuffer) continue;
                if (ret != 0) return;
                var count = Marshal.ReadInt32(buffer);
                if (count < 0 || 4L + (long)count * rowSize > size) return;
                var row = IntPtr.Add(buffer, 4);
                for (var i = 0; i < count; i++)
                {
                    var entry = Marshal.PtrToStructure<MibTcpRowOwnerPid>(row);
                    if (entry.State == TcpStateListen)
                    {
                        var port = SwapPort(entry.LocalPort);
                        if (port > 0) result[port] = (int)entry.OwningPid;
                    }
                    row = IntPtr.Add(row, rowSize);
                }
                return;
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }
    }

    /// <summary>
    /// IPv6：仅当 (总长-表头) 能被行数整除且推导出 PID 行布局（行宽≥48 且恰 48）时解析；
    /// 本机返回的是变长模块连接行，整除不成立则跳过——宁可漏检 IPv6 监听也不能误报端口归属。
    /// </summary>
    private static void FillListenersV6(Dictionary<int, int> result)
    {
        const int pidRowSize = 48;
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var size = 0;
            if (GetExtendedTcpTable(IntPtr.Zero, ref size, false, 23, 3, 0) == ErrorInsufficientBuffer && size <= 0) return;
            if (size <= 4) return;
            var buffer = Marshal.AllocHGlobal(size);
            try
            {
                var ret = GetExtendedTcpTable(buffer, ref size, false, 23, 3, 0);
                if (ret == ErrorInsufficientBuffer) continue;
                if (ret != 0) return;
                var count = Marshal.ReadInt32(buffer);
                if (count <= 0 || (size - 4) % count != 0) return;
                var rowSize = (size - 4) / count;
                if (rowSize != pidRowSize) return;
                var row = IntPtr.Add(buffer, 4);
                for (var i = 0; i < count; i++)
                {
                    var state = (uint)Marshal.ReadInt32(row);
                    if (state == TcpStateListen)
                    {
                        var port = SwapPort((uint)Marshal.ReadInt32(IntPtr.Add(row, 20)));
                        var pid = Marshal.ReadInt32(IntPtr.Add(row, 44));
                        if (port > 0 && !result.ContainsKey(port)) result[port] = pid;
                    }
                    row = IntPtr.Add(row, rowSize);
                }
                return;
            }
            finally { Marshal.FreeHGlobal(buffer); }
        }
    }

    public static int? PortOwner(int port) =>
        GetListeners().TryGetValue(port, out var pid) ? pid : null;
}

/// <summary>隐藏运行子进程并（可选）等待退出、收集输出。</summary>
public static class Proc
{
    public static ProcessStartInfo Hidden(string fileName, IEnumerable<string> args, string? workingDirectory = null)
    {
        var psi = new ProcessStartInfo
        {
            FileName = fileName,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden,
            UseShellExecute = false,
            WorkingDirectory = workingDirectory ?? Path.GetTempPath(),
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        return psi;
    }

    /// <summary>运行并等待，返回 (退出码, stdout+stderr)。超时返回 null 退出码。stdinText 非空时写入子进程标准输入后关闭（供 mysql 客户端读入 SQL）。</summary>
    public static async Task<(int? ExitCode, string Output)> RunAsync(
        ProcessStartInfo psi, int timeoutMs = 30000, CancellationToken ct = default, string? stdinText = null)
    {
        psi.RedirectStandardOutput = true;
        psi.RedirectStandardError = true;
        psi.StandardOutputEncoding = System.Text.Encoding.UTF8;
        psi.StandardErrorEncoding = System.Text.Encoding.UTF8;
        if (stdinText is not null)
        {
            psi.RedirectStandardInput = true;
            psi.StandardInputEncoding = System.Text.Encoding.UTF8;
        }
        using var proc = new Process { StartInfo = psi };
        var outTask = null as Task<string>;
        var errTask = null as Task<string>;
        // 超时令牌必须同时约束输出读取：子进程派生的孙进程继承了 stdout 管道时，
        // 只等进程退出不绑令牌读取会一直挂到调用方取消为止。
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeoutMs);
        try
        {
            proc.Start();
            outTask = proc.StandardOutput.ReadToEndAsync(timeoutCts.Token);
            errTask = proc.StandardError.ReadToEndAsync(timeoutCts.Token);
            if (stdinText is not null)
            {
                try
                {
                    await proc.StandardInput.WriteAsync(stdinText.AsMemory(), timeoutCts.Token);
                    proc.StandardInput.Close();
                }
                catch (OperationCanceledException) { throw; }
                catch { /* 写入失败由子进程退出码暴露 */ }
            }
        }
        catch (Exception ex)
        {
            return (null, ex.Message);
        }
        try
        {
            await proc.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
            // 杀后有限等待进程真退出，调用方才能假设子进程已不在。
            try
            {
                using var grace = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await proc.WaitForExitAsync(grace.Token).ConfigureAwait(false);
            }
            catch { }
            return (null, await SafeRead(outTask) + await SafeRead(errTask));
        }
        var output = await SafeRead(outTask) + await SafeRead(errTask);
        return (proc.ExitCode, output);
    }

    private static async Task<string> SafeRead(Task<string>? t)
    {
        if (t is null) return "";
        try
        {
            // 进程已退出但管道被孙进程占有时给有限宽限，超时返回已读到的部分（放弃剩余）。
            var done = await Task.WhenAny(t, Task.Delay(TimeSpan.FromSeconds(2))).ConfigureAwait(false);
            return done == t ? await t.ConfigureAwait(false) : "";
        }
        catch { return ""; }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct StartupInfo
    {
        public int cb;
        public string? lpReserved;
        public string? lpDesktop;
        public string? lpTitle;
        public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
        public short wShowWindow, cbReserved2;
        public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation
    {
        public IntPtr hProcess;
        public IntPtr hThread;
        public int dwProcessId;
        public int dwThreadId;
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CreateProcessW(string? lpApplicationName, string lpCommandLine,
        IntPtr lpProcessAttributes, IntPtr lpThreadAttributes, bool bInheritHandles,
        uint dwCreationFlags, byte[]? lpEnvironment, string? lpCurrentDirectory,
        ref StartupInfo lpStartupInfo, out ProcessInformation lpProcessInformation);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);

    // CREATE_NO_WINDOW：给控制台子进程一个隐藏控制台（不会弹窗），且不继承调用方句柄。
    // 不能用 DETACHED_PROCESS：它没有控制台，子进程（mysqld 等）会自己新建一个可见窗口。
    private const uint CreateNoWindow = 0x08000000;
    private const uint CreateUnicodeEnvironment = 0x00000400;

    /// <summary>
    /// 隐藏、脱离、且不继承任何句柄地启动组件。
    /// bInheritHandles=false 很关键：否则 CLI 的输出重定向文件会被 mysqld 等长驻进程继承并锁住。
    /// </summary>
    /// <summary>进程工具单一真源（Supervisor/Provisioner 共用，避免三份拷贝行为漂移）。</summary>
    public static bool IsAlive(int pid)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            return !p.HasExited;
        }
        catch { return false; }
    }

    public static string? PathOf(int pid)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            return p.MainModule?.FileName;
        }
        catch { return null; }
    }

    [DllImport("ntdll.dll")]
    private static extern int NtQueryInformationProcess(IntPtr h, int cls, IntPtr info, uint len, out uint retLen);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, bool inherit, int pid);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool ReadProcessMemory(IntPtr h, IntPtr addr, byte[] buf, int len, out IntPtr read);

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessBasicInformation
    {
        public IntPtr Reserved1;
        public IntPtr PebBaseAddress;
        public IntPtr Reserved2a;
        public IntPtr Reserved2b;
        public IntPtr UniqueProcessId;
        public IntPtr Reserved3;
    }

    private static byte[]? ReadMem(IntPtr h, IntPtr addr, int len)
    {
        var buf = new byte[len];
        return ReadProcessMemory(h, addr, buf, len, out var read) && read.ToInt64() == len ? buf : null;
    }

    /// <summary>读取目标进程命令行（PEB 的 ProcessParameters.CommandLine，x64 偏移）。无权限/非 x64/失败返回 null，调用方走 pid 文件兜底。</summary>
    public static string? CommandLineOf(int pid)
    {
        if (IntPtr.Size != 8) return null;
        IntPtr h = OpenProcess(0x0410, false, pid); // QUERY_INFORMATION | VM_READ
        if (h == IntPtr.Zero) return null;
        try
        {
            var size = (uint)Marshal.SizeOf<ProcessBasicInformation>();
            var raw = Marshal.AllocHGlobal((int)size);
            try
            {
                if (NtQueryInformationProcess(h, 0, raw, size, out _) != 0) return null;
                var pbi = Marshal.PtrToStructure<ProcessBasicInformation>(raw);
                return CommandLineFromPeb(h, pbi.PebBaseAddress);
            }
            finally { Marshal.FreeHGlobal(raw); }
        }
        catch { return null; }
        finally { CloseHandle(h); }
    }

    private static string? CommandLineFromPeb(IntPtr h, IntPtr peb)
    {
        try
        {
            var ppBytes = ReadMem(h, IntPtr.Add(peb, 0x20), IntPtr.Size);
            if (ppBytes is null) return null;
            var pp = new IntPtr(BitConverter.ToInt64(ppBytes, 0));
            if (pp == IntPtr.Zero) return null;
            // RTL_USER_PROCESS_PARAMETERS.CommandLine(UNICODE_STRING) at +0x70；Buffer 在 +0x78。
            var cl = ReadMem(h, IntPtr.Add(pp, 0x70), 16);
            if (cl is null) return null;
            var len = BitConverter.ToUInt16(cl, 0);
            var bufPtr = new IntPtr(BitConverter.ToInt64(cl, 8));
            if (len == 0 || bufPtr == IntPtr.Zero) return null;
            var data = ReadMem(h, bufPtr, len);
            return data is null ? null : System.Text.Encoding.Unicode.GetString(data);
        }
        catch { return null; }
    }

    /// <summary>本根目录（可含遗留根）下该组件的全部自有进程 PID（按进程名枚举 + 路径归属）。</summary>
    public static List<int> FindOwnedPids(ComponentDescriptor d, RootContext root, string? legacyRootPath = null)
    {
        var result = new List<int>();
        foreach (var name in d.ProcessNames.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            foreach (var p in Process.GetProcessesByName(name))
            {
                try
                {
                    var path = p.MainModule?.FileName;
                    if (string.IsNullOrEmpty(path)) continue;
                    if (!Supervisor.IsOurProcess(d, root, legacyRootPath, path, p.ProcessName, false)) continue;
                    result.Add(p.Id);
                }
                catch { /* 进程已退出或无权限读取模块路径 */ }
                finally { p.Dispose(); }
            }
        }
        return result;
    }

    /// <summary>Windows 命令行参数引用：空格/引号时加引号，尾随与引号前反斜杠按 CRT 规则翻倍/转义。</summary>
    public static string QuoteArg(string arg, bool forceQuote = false)
    {
        if (!forceQuote && arg.Length > 0 && !arg.Any(c => c is ' ' or '\t' or '"'))
            return arg;
        var sb = new System.Text.StringBuilder();
        sb.Append('"');
        // 反斜杠先累积不输出：遇到普通字符时原样补回，遇到引号时按 CRT 规则翻倍再转义引号，
        // 结尾反斜杠翻倍避免把闭合引号转义掉。
        var backslashes = 0;
        foreach (var ch in arg)
        {
            if (ch == '\\') { backslashes++; continue; }
            if (ch == '"')
            {
                sb.Append('\\', backslashes * 2 + 1);
                sb.Append('"');
            }
            else
            {
                sb.Append('\\', backslashes);
                sb.Append(ch);
            }
            backslashes = 0;
        }
        sb.Append('\\', backslashes * 2);
        sb.Append('"');
        return sb.ToString();
    }

    public static int StartDetached(string fileName, IReadOnlyList<string> args, string? workingDirectory = null)
        => StartDetached(fileName, args, workingDirectory, null);

    /// <summary>同上，但可覆盖子进程环境变量（如 Nacos 的 JAVA_HOME）：以当前进程环境为基底、按不区分大小写替换后排序拼成 Unicode 环境块。</summary>
    public static int StartDetached(string fileName, IReadOnlyList<string> args, string? workingDirectory,
        IReadOnlyDictionary<string, string>? environmentOverrides)
    {
        var cmdLine = new System.Text.StringBuilder();
        cmdLine.Append(QuoteArg(fileName, forceQuote: true));
        foreach (var a in args) cmdLine.Append(' ').Append(QuoteArg(a, forceQuote: true));
        var si = new StartupInfo { cb = Marshal.SizeOf<StartupInfo>() };
        var envBlock = environmentOverrides is null ? null : BuildEnvironmentBlock(environmentOverrides);
        if (!CreateProcessW(null, cmdLine.ToString(), IntPtr.Zero, IntPtr.Zero, false,
                CreateNoWindow | CreateUnicodeEnvironment, envBlock, workingDirectory, ref si, out var pi))
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error(), $"无法启动进程：{fileName}");
        var pid = pi.dwProcessId;
        try { CloseHandle(pi.hProcess); } catch { }
        try { CloseHandle(pi.hThread); } catch { }
        return pid;
    }

    /// <summary>拼 CreateProcess 所需的环境块（name=value\0…\0\0，按键排序；覆盖按不区分大小写替换）。纯函数可单测。</summary>
    internal static byte[] BuildEnvironmentBlock(IReadOnlyDictionary<string, string> overrides)
    {
        var entries = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (System.Collections.DictionaryEntry e in Environment.GetEnvironmentVariables())
            entries[e.Key.ToString()!] = e.Value?.ToString() ?? "";
        foreach (var (k, v) in overrides) entries[k] = v;
        var sb = new System.Text.StringBuilder();
        foreach (var k in entries.Keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase))
            sb.Append(k).Append('=').Append(entries[k]).Append('\0');
        sb.Append('\0');
        return System.Text.Encoding.Unicode.GetBytes(sb.ToString());
    }

    /// <summary>在 PATH 中定位可执行文件路径（找不到返回 null）。</summary>
    public static string? FindOnPath(string fileName)
    {
        var path = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var dir in path.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var candidate = Path.Combine(dir, fileName);
            if (File.Exists(candidate)) return candidate;
        }
        return null;
    }
}

/// <summary>解析到的 Java 运行时信息（外部 JDK，供 Nacos 等依赖系统 Java 的组件使用）。</summary>
public sealed record JavaRuntimeInfo(string JavaExe, string JavaHome, int MajorVersion, string VersionText);

/// <summary>Java 运行时解析：JAVA_HOME 优先（已设但无效直接报错，不回退 PATH），否则 PATH 上的 java.exe；主版本 ≥17 才合格。</summary>
public static class JavaRuntime
{
    public const int MinimumMajor = 17;

    public static (JavaRuntimeInfo? Info, string? Error) Resolve() =>
        ResolveInternal(Environment.GetEnvironmentVariable, ProbeVersion);

    internal static (JavaRuntimeInfo? Info, string? Error) ResolveInternal(
        Func<string, string?> getEnv, Func<string, (int? Major, string Text)> probe)
    {
        var javaHome = getEnv("JAVA_HOME");
        if (!string.IsNullOrWhiteSpace(javaHome))
        {
            var exe = Path.Combine(javaHome, "bin", "java.exe");
            if (!File.Exists(exe))
                return (null, $"环境变量 JAVA_HOME=「{javaHome}」下找不到 bin\\java.exe，请将 JAVA_HOME 指向 JDK {MinimumMajor}+ 的安装目录");
            return Check(exe, javaHome.TrimEnd('\\', '/'), probe);
        }

        var path = getEnv("PATH") ?? "";
        foreach (var dir in path.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var exe = Path.Combine(dir, "java.exe");
            if (!File.Exists(exe)) continue;
            var (info, error) = Check(exe, Path.GetDirectoryName(Path.GetDirectoryName(exe)) ?? "", probe);
            if (info is not null) return (info, null);
            if (error is not null && error.Contains("版本")) return (null, error); // PATH 上的低版本不继续找，直接指出
        }
        return (null, "未找到 Java：请设置环境变量 JAVA_HOME 指向 JDK 17+ 的安装目录（或把 JDK 的 bin 加入 PATH）");
    }

    private static (JavaRuntimeInfo? Info, string? Error) Check(string exe, string javaHome,
        Func<string, (int? Major, string Text)> probe)
    {
        var (major, text) = probe(exe);
        if (major is null)
            return (null, $"无法识别 Java 版本（{exe}）：{text}，请将 JAVA_HOME 指向 JDK {MinimumMajor}+");
        if (major.Value < MinimumMajor)
            return (null, $"Java 主版本过低：检测到 {major.Value}（{exe}），Nacos 需要 JDK {MinimumMajor}+，请将 JAVA_HOME 指向更高版本的 JDK");
        return (new JavaRuntimeInfo(exe, javaHome, major.Value, text), null);
    }

    internal static (int? Major, string Text) ProbeVersion(string exe)
    {
        try
        {
            var psi = Proc.Hidden(exe, ["-version"]);
            var result = Proc.RunAsync(psi, 10000).GetAwaiter().GetResult();
            return (ParseMajorVersion(result.Output), result.Output.Trim());
        }
        catch (Exception ex) { return (null, ex.Message); }
    }

    /// <summary>从 `java -version` 输出解析主版本（兼容 1.8 写法与无引号形式）。解析不出返回 null。</summary>
    internal static int? ParseMajorVersion(string text)
    {
        var m = System.Text.RegularExpressions.Regex.Match(text, @"version\s+""?([0-9]+(?:\.[0-9]+)*)");
        if (!m.Success)
            m = System.Text.RegularExpressions.Regex.Match(text, @"\b(?:openjdk|java)\s+([0-9]+(?:\.[0-9]+)*)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (!m.Success)
            m = System.Text.RegularExpressions.Regex.Match(text, @"""([0-9]+(?:\.[0-9]+)*)""");
        if (!m.Success)
            m = System.Text.RegularExpressions.Regex.Match(text, @"(?:Temurin|jdk)[-_]?([0-9]+(?:\.[0-9]+)*)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (!m.Success) return null;
        var parts = m.Groups[1].Value.Split('.');
        if (parts.Length > 1 && parts[0] == "1" && int.TryParse(parts[1], out var legacy)) return legacy;
        return int.TryParse(parts[0], out var major) ? major : null;
    }
}

/// <summary>组件版本探测（与旧 db.ps1 的 Get-ServiceVersion 对齐）。</summary>
public static class VersionProbe
{
    public static string? Probe(ComponentDescriptor descriptor, RootContext root)
    {
        try
        {
            var exePath = descriptor.ExePath(root);
            switch (descriptor.VersionKind)
            {
                case VersionProbeKind.ExeVersion:
                    if (!File.Exists(exePath)) return null;
                    var psi = Proc.Hidden(exePath, ["--version"]);
                    var result = Proc.RunAsync(psi, 10000).GetAwaiter().GetResult();
                    var output = result.Output;
                    if (descriptor.Id == "mysql")
                    {
                        var m = System.Text.RegularExpressions.Regex.Match(output, @"Ver\s+([0-9.]+)");
                        if (m.Success) return m.Groups[1].Value;
                    }
                    else if (descriptor.Id == "redis")
                    {
                        var m = System.Text.RegularExpressions.Regex.Match(output, @"v=([0-9.]+)");
                        if (m.Success) return m.Groups[1].Value;
                    }
                    return null;
                case VersionProbeKind.JarFileName:
                    var libDir = Path.Combine(descriptor.DirPath(root), "lib");
                    if (!Directory.Exists(libDir)) return null;
                    var jar = Directory.EnumerateFiles(libDir, "elasticsearch-*.jar")
                        .FirstOrDefault(f => System.Text.RegularExpressions.Regex.IsMatch(Path.GetFileName(f), @"^elasticsearch-[0-9.]+\.jar$"));
                    if (jar is null) return null;
                    var match = System.Text.RegularExpressions.Regex.Match(Path.GetFileName(jar), @"elasticsearch-([0-9.]+)\.jar");
                    return match.Success ? match.Groups[1].Value : null;
                case VersionProbeKind.PluginDirectory:
                    var pluginsDir = Path.Combine(descriptor.DirPath(root), "plugins");
                    if (!Directory.Exists(pluginsDir)) return null;
                    foreach (var d in Directory.EnumerateDirectories(pluginsDir, "rabbit-*"))
                    {
                        var m = System.Text.RegularExpressions.Regex.Match(Path.GetFileName(d), @"^rabbit-([0-9.]+)$");
                        if (m.Success) return m.Groups[1].Value;
                    }
                    return null;
                case VersionProbeKind.JarManifest:
                {
                    // Nacos：读 target\nacos-server.jar 的 MANIFEST Implementation-Version（文件名不带版本）。
                    var jarPath = Path.Combine(descriptor.DirPath(root), "target", "nacos-server.jar");
                    if (!File.Exists(jarPath)) return null;
                    using var z = ZipFile.OpenRead(jarPath);
                    var entry = z.Entries.FirstOrDefault(e => string.Equals(e.FullName, "META-INF/MANIFEST.MF", StringComparison.OrdinalIgnoreCase));
                    if (entry is null) return null;
                    using var reader = new StreamReader(entry.Open());
                    string? specVersion = null;
                    string? line;
                    while ((line = reader.ReadLine()) is not null)
                    {
                        if (line.StartsWith("Implementation-Version:", StringComparison.OrdinalIgnoreCase))
                            return line["Implementation-Version:".Length..].Trim();
                        if (line.StartsWith("Specification-Version:", StringComparison.OrdinalIgnoreCase))
                            specVersion = line["Specification-Version:".Length..].Trim();
                    }
                    return specVersion;
                }
                case VersionProbeKind.OtpVersionFile:
                    var releasesDir = Path.Combine(descriptor.DirPath(root), "releases");
                    if (!Directory.Exists(releasesDir)) return null;
                    foreach (var versionFile in Directory.EnumerateFiles(releasesDir, "OTP_VERSION", SearchOption.AllDirectories))
                    {
                        var text = File.ReadAllText(versionFile).Trim();
                        if (text.Length > 0) return text;
                    }
                    return null;
                default:
                    return null;
            }
        }
        catch { return null; }
    }
}
