using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Windows.Graphics.Imaging;

namespace Yige;

internal sealed record LaunchPlan(string Target, string Arguments, string WorkingDirectory, ProcessWindowStyle WindowStyle);

public sealed class Launcher(string dataDir)
{
    private static readonly StringComparison IgnoreCase = StringComparison.OrdinalIgnoreCase;
    private static readonly string Explorer = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
    private static readonly Regex AppId = new(@"^[\w.-]+_[a-zA-Z0-9]+![\w.-]+\z", RegexOptions.CultureInvariant);
    private static readonly string[] Interpreters =
        ["cmd.exe", "powershell.exe", "pwsh.exe", "wscript.exe", "cscript.exe", "mshta.exe"];

    public IReadOnlyList<Entry> Discover(bool pinned)
    {
        var entries = new Dictionary<string, Entry>();
        if (pinned)
        {
            // 这里只提取可能的固定入口。该目录不能反映真实按钮顺序，也可能有缺项。
            AddLinks(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                @"Microsoft\Internet Explorer\Quick Launch\User Pinned\TaskBar"), false);
        }
        else
        {
            AddLinks(Environment.GetFolderPath(Environment.SpecialFolder.Programs), true);
            AddLinks(Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms), true);
            AddPackagedApps(entries);
        }
        return entries.Values.OrderBy(x => x.Name, StringComparer.CurrentCultureIgnoreCase).ToList();

        void AddLinks(string folder, bool recurse)
        {
            if (!Directory.Exists(folder)) return;
            var options = new EnumerationOptions
            {
                RecurseSubdirectories = recurse,
                IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.Hidden | FileAttributes.System
            };
            try
            {
                foreach (var path in Directory.EnumerateFiles(folder, "*.lnk", options))
                {
                    try
                    {
                        var entry = FromFile(path);
                        entries.TryAdd(entry.Key, entry);
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
                    {
                        // 跳过无效入口，仍保留其他可用项。
                    }
                }
            }
            catch (IOException) { /* 枚举中目录可能随应用卸载而消失。 */ }
        }
    }

    private static void AddPackagedApps(Dictionary<string, Entry> entries)
    {
        // Win32 使用开始菜单中的实际快捷方式，避免只按显示名猜测参数和工作目录。
        dynamic? shell = null, apps = null, list = null;
        try
        {
            shell = Activator.CreateInstance(Type.GetTypeFromProgID("Shell.Application", true)!);
            apps = shell!.NameSpace("shell:AppsFolder");
            if (apps == null) return;
            list = apps.Items();
            int count = list.Count;
            for (int i = 0; i < count; i++)
            {
                dynamic? item = null;
                try
                {
                    item = list.Item(i);
                    if (item == null) continue;
                    string? id = item.Path;
                    if (id == null || !AppId.IsMatch(id)) continue;
                    string? name = item.Name;
                    if (string.IsNullOrWhiteSpace(name)) continue;
                    var entry = Package(name, id);
                    entries.TryAdd(entry.Key, entry);
                }
                catch (COMException) { /* 不可读取的系统项 */ }
                finally { Release(item); }
            }
        }
        catch (COMException) { /* 应用目录不可用时仍允许选择本地快捷方式。 */ }
        finally { Release(list); Release(apps); Release(shell); }
    }

    private static void Release(object? obj)
    {
        if (obj != null && Marshal.IsComObject(obj)) Marshal.ReleaseComObject(obj);
    }

    private static string Hash(string s) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s)));

    private static Entry Package(string name, string id)
    {
        if (!AppId.IsMatch(id)) throw new InvalidOperationException("应用标识无效，请从应用库重新选择。");
        return new Entry(Guid.NewGuid().ToString("N"), name, "app", id, Hash(id.ToUpperInvariant()));
    }

    private static string LocalPath(string path)
    {
        path = Environment.ExpandEnvironmentVariables(path);
        if (path.Length < 3 || !Path.IsPathFullyQualified(path) || !char.IsAsciiLetter(path[0]) ||
            path[1] != ':' || path.AsSpan(2).Contains(':') || new DriveInfo(path[..3]).DriveType == DriveType.Network)
            throw new ArgumentException("仅支持本机磁盘上的应用和快捷方式。");
        return Path.GetFullPath(path);
    }

    public Entry FromFile(string path)
    {
        path = LocalPath(path);
        if (!File.Exists(path)) throw new FileNotFoundException("入口已失效，请重新选择应用。", path);
        var name = Path.GetFileNameWithoutExtension(path);
        string target = path, args = "", work = "";
        bool link = path.EndsWith(".lnk", IgnoreCase);
        if (link)
        {
            try
            {
                (target, args, work, _) = ReadLink(path);
                if (AppId.IsMatch(target)) return Package(name, target);
                target = LocalPath(target);
                if (!string.IsNullOrWhiteSpace(work)) work = LocalPath(work);
            }
            catch (COMException error)
            {
                throw new InvalidOperationException("无法读取快捷方式，请改选程序文件。", error);
            }
        }
        if (!target.EndsWith(".exe", IgnoreCase))
            throw new ArgumentException("仅支持应用程序（.exe）及指向应用的快捷方式（.lnk）。");
        if (!File.Exists(target)) throw new FileNotFoundException("快捷方式指向的应用已不存在。", target);
        if (!GetBinaryTypeW(target, out uint binaryType) || binaryType is not (0 or 6))
            throw new InvalidOperationException("此文件不是可用的 Windows 应用，请改从应用库选择。");
        if (target.Equals(Environment.ProcessPath, IgnoreCase))
            throw new ArgumentException("不能将一格本身添加到面板。");
        if (args.Length > 0 && Interpreters.Contains(Path.GetFileName(target), StringComparer.OrdinalIgnoreCase))
            throw new ArgumentException("暂不支持命令或脚本快捷方式。");
        // 本地路径忽略大小写，参数原样参与去重。例如同一个浏览器的不同配置应保持独立。
        if (string.IsNullOrWhiteSpace(work)) work = Path.GetDirectoryName(target)!;
        string key = Hash(target.ToUpperInvariant() + "\0" + Path.TrimEndingDirectorySeparator(work).ToUpperInvariant() + "\0" + args);
        return new Entry(Guid.NewGuid().ToString("N"), name, link ? "lnk" : "exe", path, key) { DisplayTarget = target };
    }

    private static (string Target, string Args, string Work, int ShowCmd) ReadLink(string path)
    {
        // 在交给系统解析前拒绝显式要求以其他身份运行的快捷方式。
        Span<byte> header = stackalloc byte[24];
        using (var file = File.OpenRead(path))
        {
            if (file.Length < 76) throw new InvalidOperationException("快捷方式已损坏，请改选程序文件。");
            file.ReadExactly(header);
        }
        if ((BitConverter.ToUInt32(header[20..]) & 0x2000) != 0) // SLDF_RUNAS_USER
            throw new InvalidOperationException("不接受要求提升权限的快捷方式，请选择普通应用入口。");

        var link = (IShellLink)Activator.CreateInstance(Type.GetTypeFromCLSID(new("00021401-0000-0000-C000-000000000046"), true)!)!;
        try
        {
            ((IPersistFile)link).Load(path, 0);
            var target = new StringBuilder(32768);
            var args = new StringBuilder(32768);
            var work = new StringBuilder(32768);
            link.GetPath(target, target.Capacity, 0, 4); // SLGP_RAWPATH，不触发交互式目标查找。
            link.GetArguments(args, args.Capacity);
            link.GetWorkingDirectory(work, work.Capacity);
            link.GetShowCmd(out int showCmd);
            if (target.Length == 0)
            {
                // 资源管理器及部分打包应用的任务栏快捷方式只有 Shell 标识，没有文件路径。
                dynamic? shell = null, folder = null, item = null;
                try
                {
                    shell = Activator.CreateInstance(Type.GetTypeFromProgID("Shell.Application", true)!);
                    folder = shell!.NameSpace(Path.GetDirectoryName(path));
                    if (folder != null) item = folder.ParseName(Path.GetFileName(path));
                    string? id = item?.ExtendedProperty("System.AppUserModel.ID");
                    if (id == "Microsoft.Windows.Explorer") return (Explorer, "", "", showCmd);
                    if (id != null && AppId.IsMatch(id)) return (id, "", "", showCmd);
                }
                finally { Release(item); Release(folder); Release(shell); }
                throw new InvalidOperationException("此快捷方式未指向可识别的应用，请从应用库添加。");
            }
            return (target.ToString(), args.ToString(), work.ToString(), showCmd);
        }
        finally { Release(link); }
    }

    private Entry Validate(Entry candidate)
    {
        var actual = candidate.Kind == "app" ? Package(candidate.Name, candidate.Target) : FromFile(candidate.Target);
        if (actual.Kind != candidate.Kind || actual.Key != candidate.Key)
            throw new InvalidOperationException("入口已改变，请重新选择应用。");
        return actual with { Name = candidate.Name };
    }

    public Entry Import(Entry candidate)
    {
        Entry entry = Validate(candidate);
        if (entry.Kind == "lnk")
        {
            string links = Directory.CreateDirectory(Path.Combine(dataDir, "Links")).FullName;
            string copy = Path.Combine(links, entry.Id + ".lnk");
            File.Copy(entry.Target, copy);
            entry = entry with { Target = copy };
            Validate(entry);
        }
        return entry with { IconPath = GetIcon(entry) };
    }

    public void Open(Entry entry)
    {
        entry = Validate(entry);
        try
        {
            if (entry.Kind == "app")
            {
                var manager = (IActivationManager)Activator.CreateInstance(
                    Type.GetTypeFromCLSID(new("45BA127D-10A8-46EA-8AB7-56EA9078943C"), true)!)!;
                try { manager.ActivateApplication(entry.Target, null, 0, out _); }
                finally { Release(manager); }
            }
            else
            {
                // 直接启动快捷方式解析出的目标程序，保留参数、工作目录和窗口选项。
                // 不经由快捷方式副本启动，避免任务栏把 GUID 副本名和空白快捷方式图标当作应用身份。
                var plan = ResolveLaunch(entry);
                using var process = Process.Start(new ProcessStartInfo(plan.Target)
                {
                    UseShellExecute = true,
                    WorkingDirectory = plan.WorkingDirectory,
                    Arguments = plan.Arguments,
                    WindowStyle = plan.WindowStyle,
                });
            }
        }
        catch (Exception e) when (e is COMException or Win32Exception or UnauthorizedAccessException)
        {
            throw new InvalidOperationException($"无法启动「{entry.Name}」，请确认仍已安装或重新选择。", e);
        }
    }

    internal LaunchPlan ResolveLaunch(Entry entry)
    {
        if (entry.Kind != "lnk")
        {
            var target = entry.DisplayTarget;
            return new(target, "", Path.GetDirectoryName(target) ?? "", ProcessWindowStyle.Normal);
        }

        var (linkTarget, args, work, showCmd) = ReadLink(entry.Target);
        if (string.IsNullOrWhiteSpace(work)) work = Path.GetDirectoryName(linkTarget) ?? "";
        return new(linkTarget, args, work, MapWindowStyle(showCmd));
    }

    private static ProcessWindowStyle MapWindowStyle(int showCmd) => showCmd switch
    {
        3 => ProcessWindowStyle.Maximized,
        2 or 7 => ProcessWindowStyle.Minimized,
        _ => ProcessWindowStyle.Normal,
    };

    public string? GetIcon(Entry entry)
    {
        try
        {
            var dir = Directory.CreateDirectory(Path.Combine(dataDir, "Icons"));
            string path = Path.Combine(dir.FullName, Hash(entry.Key) + ".png");
            if (File.Exists(path)) return path;
            string source = entry.Kind == "app" ? @"shell:AppsFolder\" + entry.Target : entry.Target;
            var factoryId = typeof(IImageFactory).GUID;
            SHCreateItemFromParsingName(source, 0, ref factoryId, out var factory);
            nint bitmap = 0;
            try
            {
                factory.GetImage(new Size(96, 96), 4, out bitmap); // SIIGBF_ICONONLY
                WriteIcon(bitmap, path);
            }
            finally
            {
                if (bitmap != 0) DeleteObject(bitmap);
                Release(factory);
            }
            return path;
        }
        catch (Exception e) when (e is COMException or IOException or UnauthorizedAccessException or ArgumentException or Win32Exception or InvalidOperationException)
        {
            // 获取图标失败时由界面绘制占位符，不影响添加与启动。
            return null;
        }
    }

    private static void WriteIcon(nint bitmap, string path)
    {
        if (GetObjectW(bitmap, Marshal.SizeOf<Bitmap>(), out var image) == 0 ||
            image.Width is <= 0 or > 1024 || image.Height is <= 0 or > 1024)
            throw new InvalidOperationException("图标尺寸无效。");
        var header = new BitmapInfo { Size = 40, Width = image.Width, Height = -image.Height, Planes = 1, Bits = 32 };
        byte[] pixels = new byte[image.Width * image.Height * 4];
        nint dc = CreateCompatibleDC(0);
        try
        {
            if (GetDIBits(dc, bitmap, 0, image.Height, pixels, ref header, 0) != image.Height)
                throw new InvalidOperationException("无法读取图标。");
        }
        finally { DeleteDC(dc); }

        // WinRT 编码在后台完成。先写临时文件，避免多个视图同时读取不完整的 PNG。
        string tmp = path + "." + Guid.NewGuid().ToString("N");
        try
        {
            Task.Run(async () =>
            {
                using var file = File.Create(tmp);
                using var stream = file.AsRandomAccessStream();
                var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
                encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
                    (uint)image.Width, (uint)image.Height, 96, 96, pixels);
                await encoder.FlushAsync();
            }).GetAwaiter().GetResult();
            File.Move(tmp, path, true);
        }
        finally { File.Delete(tmp); }
    }

    [ComImport, Guid("000214F9-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellLink
    {
        void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder path, int count, nint data, uint flags);
        void GetIDList(out nint id);
        void SetIDList(nint id);
        void GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder description, int count);
        void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string description);
        void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder work, int count);
        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string work);
        void GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder args, int count);
        void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string args);
        void GetHotkey(out short hotkey);
        void SetHotkey(short hotkey);
        void GetShowCmd(out int showCmd);
    }

    [ComImport, Guid("2E941141-7F97-4756-BA1D-9DECDE894A3D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IActivationManager
    {
        void ActivateApplication([MarshalAs(UnmanagedType.LPWStr)] string id,
            [MarshalAs(UnmanagedType.LPWStr)] string? args, uint flags, out uint pid);
    }

    [ComImport, Guid("BCC18B79-BA16-442F-80C4-8A59C30C463B"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IImageFactory
    {
        void GetImage(Size size, uint flags, out nint bitmap);
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct Size(int Width, int Height);
    [StructLayout(LayoutKind.Sequential)]
    private struct Bitmap { public int Type, Width, Height, RowBytes; public ushort Planes, Bits; public nint Pointer; }
    [StructLayout(LayoutKind.Sequential, Size = 40)]
    private struct BitmapInfo { public uint Size; public int Width, Height; public ushort Planes, Bits; }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, PreserveSig = false)]
    private static extern void SHCreateItemFromParsingName(string path, nint context, ref Guid id, out IImageFactory item);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool GetBinaryTypeW(string file, out uint type);
    [DllImport("gdi32.dll")] private static extern int GetObjectW(nint obj, int size, out Bitmap info);
    [DllImport("gdi32.dll")] private static extern int GetDIBits(nint dc, nint bitmap, int first, int rows, [Out] byte[] pixels, ref BitmapInfo header, uint usage);
    [DllImport("gdi32.dll")] private static extern nint CreateCompatibleDC(nint dc);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(nint dc);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(nint obj);
}
