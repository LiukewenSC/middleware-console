using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using MiddlewareConsole.Cli;
using MiddlewareConsole.Core;
using MiddlewareConsole.Ui;

namespace MiddlewareConsole;

/// <summary>
/// 单文件入口：无参数开 GUI（含单实例互斥 + 管道唤起），带参数走 CLI 并附着父控制台。
/// </summary>
internal static class Program
{
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AttachConsole(int dwProcessId);

    private static Mutex? _mutex;
    private static MainForm? _form;
    private static CancellationTokenSource? _pipeCts;

    [STAThread]
    private static int Main(string[] args)
    {
        var root = RootContext.FromExecutable();

        // --self-test 只认单独出现：混在其它命令里（如 status --self-test）仍按原命令执行。
        if (args.Length == 1 && string.Equals(args[0], "--self-test", StringComparison.OrdinalIgnoreCase))
        {
            if (!Console.IsOutputRedirected) AttachConsole(-1);
            ConfigureConsoleEncoding();
            ApplicationConfiguration.Initialize();
            var engine = new AppEngine(root);
            using var form = new MainForm(engine, headlessTest: true);
            form.Show();
            Application.DoEvents();
            _ = engine.Supervisor.Refresh();
            Console.WriteLine("PANEL_SELFTEST_OK");
            form.RequestExit();
            form.Close();
            return 0;
        }

        var isCli = args.Length > 0;
        if (isCli)
        {
            // 输出被重定向（脚本/管道）时直接用现有句柄，不附着父控制台避免吞输出。
            if (!Console.IsOutputRedirected) AttachConsole(-1);
            ConfigureConsoleEncoding();
            using var cts = new CancellationTokenSource();
            Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };
            var engine = new AppEngine(root);
            try
            {
                return CliRunner.RunAsync(engine, args, cts.Token).GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[FAIL] {ex.Message}");
                return 1;
            }
        }

        // GUI：单实例。已有实例时发唤起信号后退出。
        var mutexOwned = false;
        try
        {
            _mutex = new Mutex(initiallyOwned: false, "Local\\MiddlewareConsole");
            try { mutexOwned = _mutex.WaitOne(0); }
            catch (AbandonedMutexException) { mutexOwned = true; /* 前任实例被强杀，本实例已接管 */ }
            if (!mutexOwned)
            {
                // 对方可能还在启动（构造引擎+探测较慢、管道未监听），有限重试唤起而不是直接退出装没事。
                for (var attempt = 0; attempt < 5 && !mutexOwned; attempt++)
                {
                    try
                    {
                        using var client = new NamedPipeClientStream(".", "MiddlewareConsole.ShowPanel", PipeDirection.Out);
                        client.Connect(500);
                        using var writer = new StreamWriter(client);
                        writer.WriteLine("SHOW");
                        writer.Flush();
                        return 0;
                    }
                    catch
                    {
                        try { mutexOwned = _mutex.WaitOne(0); } catch (AbandonedMutexException) { mutexOwned = true; }
                    }
                }
                if (!mutexOwned) return 0;
            }
        }
        catch { /* 互斥失败不阻断启动 */ }

        try
        {
            ApplicationConfiguration.Initialize();
            Application.SetColorMode(SystemColorMode.System);
            // 唤起管道先于慢构造启动：窗口出现前收到的 SHOW 也能排队（回调里 _form 为空则忽略，
            // 第二实例的重试会再发一次）。
            StartWakePipe();
            var engine = new AppEngine(root);
            _form = new MainForm(engine);
            Application.Run(_form);
            return 0;
        }
        finally
        {
            _pipeCts?.Cancel();
            if (mutexOwned)
            {
                try { _mutex?.ReleaseMutex(); } catch { }
            }
            try { _mutex?.Dispose(); } catch { }
            _mutex = null;
        }
    }

    /// <summary>
    /// 统一 UTF-8：附着到真实控制台时设置代码页；输出被重定向时没有控制台，
    /// Console.OutputEncoding 会失败，改为直接包装标准输出流。
    /// </summary>
    private static void ConfigureConsoleEncoding()
    {
        try { Console.OutputEncoding = Encoding.UTF8; } catch { }
        try
        {
            if (Console.IsOutputRedirected)
            {
                Console.SetOut(new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true });
                Console.SetError(new StreamWriter(Console.OpenStandardError(), new UTF8Encoding(false)) { AutoFlush = true });
            }
        }
        catch { }
    }

    private static void StartWakePipe()
    {
        _pipeCts = new CancellationTokenSource();
        var ct = _pipeCts.Token;
        _ = Task.Run(async () =>
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    using var server = new NamedPipeServerStream("MiddlewareConsole.ShowPanel",
                        PipeDirection.In, 1, PipeTransmissionMode.Message, PipeOptions.Asynchronous);
                    await server.WaitForConnectionAsync(ct);
                    using var reader = new StreamReader(server);
                    _ = await reader.ReadLineAsync(ct);
                    var form = _form;
                    if (form is not null && !form.IsDisposed)
                        form.BeginInvoke(() => form.ShowFromExternalLaunch());
                }
                catch (OperationCanceledException) { break; }
                catch { await Task.Delay(200, ct).ContinueWith(_ => { }); }
            }
        }, ct);
    }
}
