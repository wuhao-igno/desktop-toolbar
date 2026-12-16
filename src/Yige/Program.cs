using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Diagnostics;
using Windows.Graphics;
using Microsoft.Win32;

namespace Yige;

internal static class Program
{
#if YIGE_SMOKE
    internal static readonly string Data = Directory.CreateTempSubdirectory("Yige-Smoke-").FullName;
    static readonly string Channel = "Yige-Smoke-" + Environment.ProcessId;
#else
    internal static readonly string Data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DesktopToolbar");
    static readonly string Channel = $"Yige-{WindowsIdentity.GetCurrent().User!.Value}-{Process.GetCurrentProcess().SessionId}";
#endif
    internal static string Initial = "";
    internal static void Log(Exception ex)
    {
        try
        {
            Directory.CreateDirectory(Data);
            var path = Path.Combine(Data, "errors.log");
            if (File.Exists(path) && new FileInfo(path).Length > 512000) File.Move(path, path + ".old", true);
            File.AppendAllText(path, $"{DateTime.Now:s} {ex}\n");
        }
        catch { }
    }

    // 由当前实例在退出前调用：新进程会等待当前 PID 退出后取得互斥锁。
    internal static void StartRestartedInstance()
    {
        var exe = Environment.ProcessPath ?? throw new InvalidOperationException("找不到一格的可执行文件。");
        var start = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            WorkingDirectory = AppContext.BaseDirectory
        };
        foreach (var arg in RestartHandoff.WaitArguments(Environment.ProcessId)) start.ArgumentList.Add(arg);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("无法启动新的一格。");
    }

    [STAThread]
    public static int Main(string[] args)
    {
        try
        {
#if YIGE_SMOKE
            if (args.Length==1 && args[0]=="--child")
            {
                var mode = Environment.GetEnvironmentVariable("ELECTRON_RUN_AS_NODE");
                var report = Path.Combine(AppContext.BaseDirectory, "launched.txt");
                File.WriteAllText(report + ".tmp",
                    string.IsNullOrEmpty(mode) ? "ok" : "子进程继承了 ELECTRON_RUN_AS_NODE");
                File.Move(report + ".tmp", report);
                return 0;
            }
#endif
            // 从 Electron 开发工具启动时，避免让后续桌面应用误入 Node.js 模式。仅修改本进程。
            Environment.SetEnvironmentVariable("ELECTRON_RUN_AS_NODE", null, EnvironmentVariableTarget.Process);
            if (RestartHandoff.TryParseWait(args, out int previousPid, out var remaining))
            {
                args = remaining;
                try
                {
                    using var previous = Process.GetProcessById(previousPid);
                    if (!previous.WaitForExit(10000))
                    {
                        Log(new TimeoutException("重启一格时等待旧实例退出超时。"));
                        return 1;
                    }
                }
                catch (ArgumentException) { /* 旧实例已经退出。 */ }
            }
            Initial = args.FirstOrDefault() ?? "";
            using var mutex = new Mutex(true, @"Local\" + Channel, out var first);
            if (!first)
            {
                if (Initial == "--background") return 0;
                using var client = new NamedPipeClientStream(".", Channel, PipeDirection.Out, PipeOptions.CurrentUserOnly);
                client.Connect(4000);
                if (Native.GetNamedPipeServerProcessId(client.SafePipeHandle, out uint pid))
                    Native.AllowSetForegroundWindow(pid);
                client.WriteByte(Initial switch { "--exit" => 2, "--pin" => 3, _ => 1 });
                return 0;
            }
            if (Initial == "--exit") return 0;
            Native.SetCurrentProcessExplicitAppUserModelID("Yige.DesktopToolbar");
            WinRT.ComWrappersSupport.InitializeComWrappers();
            Application.Start(_ =>
            {
                SynchronizationContext.SetSynchronizationContext(new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread()));
                _app = new YigeApp();
            });
            return 0;
        }
        catch (Exception ex) { Log(ex); return 1; }
    }
    static YigeApp? _app;

    internal static async Task Listen(DispatcherQueue queue, Action<int> onCommand)
    {
        while (true)
        {
            try
            {
                using var server = new NamedPipeServerStream(Channel, PipeDirection.In, 1, PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await server.WaitForConnectionAsync().ConfigureAwait(false);
                using var timeout = new CancellationTokenSource(1500);
                var data = new byte[1];
                if (await server.ReadAsync(data, timeout.Token).ConfigureAwait(false) == 1 && data[0] is >= 1 and <= 3)
                    queue.TryEnqueue(() => onCommand(data[0]));
            }
            catch (Exception ex) { Log(ex); await Task.Delay(250).ConfigureAwait(false); }
        }
    }

    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    internal static bool Startup
    {
        get => !string.IsNullOrWhiteSpace(Registry.GetValue(@"HKEY_CURRENT_USER\" + RunKey, "Yige", null) as string);
        set
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKey);
            if (value) key.SetValue("Yige", $"\"{Environment.ProcessPath}\" --background");
            else key.DeleteValue("Yige", false);
        }
    }
}

public sealed partial class YigeApp : Application
{
    PanelWindow? panel;
    public YigeApp()
    {
        UnhandledException += (_, e) => Program.Log(e.Exception);
        InitializeComponent();
    }
    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        try
        {
            panel = new PanelWindow();
#if YIGE_SMOKE
            panel.Smoke();
#else
            _ = Program.Listen(panel.DispatcherQueue, panel.Command);
            if (Program.Initial != "--background") panel.Command(Program.Initial == "--pin" ? 3 : 1);
#endif
        }
        catch (Exception e) { Program.Log(e); Environment.ExitCode = 1; Exit(); }
    }
}

internal static class Native
{
    [StructLayout(LayoutKind.Sequential)]
    internal struct Point { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)]
    internal struct Rect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)]
    internal struct MonitorInfo { public int Size; public Rect Screen, Work; public int Flags; }
    [DllImport("kernel32.dll")] internal static extern bool GetNamedPipeServerProcessId(Microsoft.Win32.SafeHandles.SafePipeHandle pipe, out uint id);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] internal static extern int SetCurrentProcessExplicitAppUserModelID(string id);
    [DllImport("user32.dll")] internal static extern bool AllowSetForegroundWindow(uint id);
    [DllImport("user32.dll")] internal static extern bool SetForegroundWindow(nint hwnd);

    [DllImport("user32.dll")] internal static extern bool GetCursorPos(out Point point);
    [DllImport("user32.dll")] static extern nint MonitorFromPoint(Point point, int flags);
    [DllImport("user32.dll")] static extern bool GetMonitorInfoW(nint monitor, ref MonitorInfo info);
    [DllImport("shcore.dll")] static extern int GetDpiForMonitor(nint monitor, int type, out uint x, out uint y);
    [DllImport("dwmapi.dll")] internal static extern int DwmSetWindowAttribute(nint hwnd, int attr, ref int value, int length);
    internal static (Rect Work, int X, double Scale) Anchor()
    {
        GetCursorPos(out Point p);
        var m = MonitorFromPoint(p, 2);
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (!GetMonitorInfoW(m, ref info)) throw new InvalidOperationException("无法定位当前屏幕");
        var scale = GetDpiForMonitor(m, 0, out uint dpi, out _) == 0 ? dpi / 96.0 : 1;
        var work = info.Work;
        if (work.Bottom == info.Screen.Bottom) work.Bottom -= (int)(48 * scale);
        var x = p.Y >= work.Bottom - 8 * scale ? p.X : (work.Left + work.Right) / 2;
        return (work, x, scale);
    }
}
