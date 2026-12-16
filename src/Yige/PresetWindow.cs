using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Yige;

// 预设的后台启动：等代理的主窗口出现后发送 WM_CLOSE，让应用走自己的「关闭到托盘」逻辑。
// 不改应用配置，也不结束进程；找不到窗口或进程已自行静默启动时视为已在后台。
internal static class PresetWindow
{
    const uint WmClose = 0x0010;
    const uint GwOwner = 4;
    const int SwHide = 0;

    delegate bool EnumWindowsProc(nint hwnd, nint lParam);

    [DllImport("user32.dll")] static extern bool EnumWindows(EnumWindowsProc callback, nint lParam);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(nint hwnd, out uint processId);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(nint hwnd);
    [DllImport("user32.dll")] static extern bool IsIconic(nint hwnd);
    [DllImport("user32.dll")] static extern bool GetWindowRect(nint hwnd, out Rect rect);
    [DllImport("user32.dll")] static extern nint GetWindow(nint hwnd, uint command);
    [DllImport("user32.dll")] static extern bool PostMessageW(nint hwnd, uint message, nint wParam, nint lParam);
    [DllImport("user32.dll")] static extern bool ShowWindow(nint hwnd, int command);
    [DllImport("user32.dll")] static extern bool IsWindow(nint hwnd);

    struct Rect
    {
        public int Left, Top, Right, Bottom;
    }

    public static async Task<bool> SendToTrayWhenReadyAsync(string process, CancellationToken ct)
    {
        var watch = Stopwatch.StartNew();
        while (watch.Elapsed < TimeSpan.FromSeconds(8))
        {
            ct.ThrowIfCancellationRequested();
            var hwnd = FindMainWindow(process);
            if (hwnd != 0)
            {
                // 等启动阶段的显示稳定下来，避免刚关就被应用重新显示。
                await Task.Delay(300, ct);
                if (!IsWindowVisible(hwnd) || IsIconic(hwnd)) return true;
                PostMessageW(hwnd, WmClose, 0, 0);
                var closing = Stopwatch.StartNew();
                while (closing.Elapsed < TimeSpan.FromMilliseconds(1500))
                {
                    await Task.Delay(50, ct);
                    if (!IsWindow(hwnd)) return HasProcess(process);
                    if (!IsWindowVisible(hwnd) || IsIconic(hwnd)) return true;
                }
                // 应用没有响应关闭消息时的兜底：只隐藏窗口，不结束进程。
                ShowWindow(hwnd, SwHide);
                return !IsWindowVisible(hwnd) || !IsWindow(hwnd);
            }
            if (!HasProcess(process)) return false;
            await Task.Delay(100, ct);
        }
        // 进程已起来但一直没有主窗口，通常是应用自身启用了静默启动，已经是目标状态。
        return HasProcess(process);
    }

    static bool HasProcess(string process)
    {
        var items = Process.GetProcessesByName(process);
        try { return items.Length > 0; }
        finally { foreach (var item in items) item.Dispose(); }
    }

    static nint FindMainWindow(string process)
    {
        var items = Process.GetProcessesByName(process);
        try
        {
            if (items.Length == 0) return 0;
            var ids = items.Select(item => (uint)item.Id).ToHashSet();
            nint found = 0;
            EnumWindows((hwnd, _) =>
            {
                GetWindowThreadProcessId(hwnd, out uint processId);
                if (!ids.Contains(processId)) return true;
                if (!IsWindowVisible(hwnd) || GetWindow(hwnd, GwOwner) != 0) return true;
                if (!GetWindowRect(hwnd, out var rect)) return true;
                int width = rect.Right - rect.Left, height = rect.Bottom - rect.Top;
                // 过滤掉 Tauri/托盘等 26×26 的辅助窗口；最小化到托盘的主窗口也接受。
                if (!IsIconic(hwnd) && (width < 300 || height < 200)) return true;
                found = hwnd;
                return false;
            }, 0);
            return found;
        }
        finally { foreach (var item in items) item.Dispose(); }
    }
}
