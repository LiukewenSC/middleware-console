using System.Diagnostics;
using System.Runtime.InteropServices;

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

    [DllImport("iphlpapi.dll", SetLastError = true)]
    private static extern uint GetExtendedTcpTable(IntPtr pTcpTable, ref int pdwSize, bool bOrder, int ulAf, int tableClass, uint reserved);

    /// <summary>返回端口 -> 监听 PID。</summary>
    public static Dictionary<int, int> GetListeners()
    {
        var result = new Dictionary<int, int>();
        var size = 0;
        GetExtendedTcpTable(IntPtr.Zero, ref size, false, 2, 3, 0);
        if (size <= 0) return result;
        var buffer = Marshal.AllocHGlobal(size);
        try
        {
            var ret = GetExtendedTcpTable(buffer, ref size, false, 2, 3, 0);
            if (ret != 0) return result;
            var count = Marshal.ReadInt32(buffer);
            var rowSize = Marshal.SizeOf<MibTcpRowOwnerPid>();
            var row = IntPtr.Add(buffer, 4);
            for (var i = 0; i < count; i++)
            {
                var entry = Marshal.PtrToStructure<MibTcpRowOwnerPid>(row);
                if (entry.State == 2) // MIB_TCP_STATE_LISTEN
                {
                    var port = ((int)(entry.LocalPort & 0xFF) << 8) | (int)((entry.LocalPort >> 8) & 0xFF);
                    if (port > 0) result[port] = (int)entry.OwningPid;
                }
                row = IntPtr.Add(row, rowSize);
            }
        }
        finally { Marshal.FreeHGlobal(buffer); }
        return result;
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

    /// <summary>运行并等待，返回 (退出码, stdout+stderr)。超时返回 null 退出码。</summary>
    public static async Task<(int? ExitCode, string Output)> RunAsync(
        ProcessStartInfo psi, int timeoutMs = 30000, CancellationToken ct = default)
    {
        psi.RedirectStandardOutput = true;
        psi.RedirectStandardError = true;
        psi.StandardOutputEncoding = System.Text.Encoding.UTF8;
        psi.StandardErrorEncoding = System.Text.Encoding.UTF8;
        using var proc = new Process { StartInfo = psi };
        var outTask = null as Task<string>;
        var errTask = null as Task<string>;
        try
        {
            proc.Start();
            outTask = proc.StandardOutput.ReadToEndAsync(ct);
            errTask = proc.StandardError.ReadToEndAsync(ct);
        }
        catch (Exception ex)
        {
            return (null, ex.Message);
        }
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeoutMs);
        try
        {
            await proc.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
            return (null, await SafeRead(outTask) + await SafeRead(errTask));
        }
        var output = await SafeRead(outTask) + await SafeRead(errTask);
        return (proc.ExitCode, output);
    }

    private static async Task<string> SafeRead(Task<string>? t)
    {
        if (t is null) return "";
        try { return await t; } catch { return ""; }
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
        uint dwCreationFlags, IntPtr lpEnvironment, string? lpCurrentDirectory,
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
    public static int StartDetached(string fileName, IReadOnlyList<string> args, string? workingDirectory = null)
    {
        var cmdLine = new System.Text.StringBuilder();
        cmdLine.Append('"').Append(fileName).Append('"');
        foreach (var a in args) cmdLine.Append(' ').Append('"').Append(a.Replace("\"", "\\\"")).Append('"');
        var si = new StartupInfo { cb = Marshal.SizeOf<StartupInfo>() };
        if (!CreateProcessW(null, cmdLine.ToString(), IntPtr.Zero, IntPtr.Zero, false,
                CreateNoWindow | CreateUnicodeEnvironment, IntPtr.Zero, workingDirectory, ref si, out var pi))
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error(), $"无法启动进程：{fileName}");
        var pid = pi.dwProcessId;
        try { CloseHandle(pi.hProcess); } catch { }
        try { CloseHandle(pi.hThread); } catch { }
        return pid;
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
