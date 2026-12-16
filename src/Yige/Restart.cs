using System.Globalization;

namespace Yige;

// 重启一格：旧进程启动携带 --wait-for 的新进程后退出；新进程先等待旧 PID 结束，
// 让单实例互斥锁释放，再接过正常启动流程。
internal static class RestartHandoff
{
    public const string WaitFlag = "--wait-for";

    public static string[] WaitArguments(int processId) =>
        [WaitFlag, processId.ToString(CultureInfo.InvariantCulture)];

    public static bool TryParseWait(string[] args, out int processId, out string[] remaining)
    {
        processId = 0;
        remaining = args;
        if (args.Length < 2 || args[0] != WaitFlag) return false;
        if (!int.TryParse(args[1], NumberStyles.None, CultureInfo.InvariantCulture, out processId) || processId <= 0)
            return false;
        remaining = args[2..];
        return true;
    }
}
