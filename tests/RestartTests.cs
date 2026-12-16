namespace Yige;

static class RestartTests
{
    static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    public static void Run()
    {
        var args = RestartHandoff.WaitArguments(1234);
        Check(args.SequenceEqual(["--wait-for", "1234"]), "重启参数格式错误");
        Check(RestartHandoff.TryParseWait(args, out int pid, out var remaining) && pid == 1234 && remaining.Length == 0,
            "应能识别旧实例 PID");
        Check(RestartHandoff.TryParseWait(["--wait-for", "42", "--background"], out pid, out remaining)
            && pid == 42 && remaining.SequenceEqual(["--background"]), "后续启动参数应保留");
        Check(!RestartHandoff.TryParseWait(["--wait-for"], out _, out _), "缺少 PID 时不应匹配");
        Check(!RestartHandoff.TryParseWait(["--wait-for", "0"], out _, out _), "零 PID 不应匹配");
        Check(!RestartHandoff.TryParseWait(["--wait-for", "-1"], out _, out _), "负 PID 不应匹配");
        Check(!RestartHandoff.TryParseWait(["--wait-for", "abc"], out _, out _), "非数字 PID 不应匹配");
        Check(!RestartHandoff.TryParseWait(["--background"], out _, out _), "普通启动不应被当作重启交接");
        Console.WriteLine("重启一格参数交接测试通过");
    }
}
