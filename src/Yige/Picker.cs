using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Automation;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage.Pickers;
using WinRT.Interop;
using Horizontal = Microsoft.UI.Xaml.HorizontalAlignment;
using Vertical = Microsoft.UI.Xaml.VerticalAlignment;

namespace Yige;

internal sealed partial class PanelWindow
{
    readonly Dictionary<string, Entry> checks = new();
    IReadOnlyList<Entry> candidates = [];
    IReadOnlyList<Entry>? pins, all;
    string? replacement;
    StackPanel results = null!;
    TextBlock total = null!;
    Button save = null!;
    TextBox filter = null!;
    ScrollViewer scroll = null!;

    readonly SemaphoreSlim iconSlots = new(2);
    readonly Dictionary<string, string> iconCache = new();

    static Task<T> Sta<T>(Func<T> work)
    {
        var done = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try { done.SetResult(work()); }
            catch (Exception e) { done.SetException(e); }
        })
        { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return done.Task;
    }

    FrameworkElement Icon(Entry entry, int size)
    {
        var image = new Image { Width = size, Height = size };
        var placeholder = new FontIcon { Glyph = "\uECAA", FontSize = size * .77, Opacity = .8 };
        var holder = new Grid { Width = size, Height = size };
        holder.Children.Add(placeholder);
        holder.Children.Add(image);
        var token = lifetime.Token;
        image.ImageOpened += (_, _) => placeholder.Visibility = Visibility.Collapsed;
        image.Loaded += async (_, _) =>
        {
            if (token.IsCancellationRequested || image.Source != null) return;
            try
            {
                var path = entry.IconPath ?? iconCache.GetValueOrDefault(entry.Key);
                if (path == null || !File.Exists(path))
                {
                    await iconSlots.WaitAsync(token);
                    try { path = await Sta(() => launcher.GetIcon(entry)); }
                    finally { iconSlots.Release(); }
                }
                if (token.IsCancellationRequested || path == null) return;
                iconCache[entry.Key] = path;
                image.Source = new BitmapImage(new Uri(path));
            }
            catch (OperationCanceledException) { }
            catch (Exception e) { Program.Log(e); }
        };
        return holder;
    }

    async void Pick(int tab, string? replaceId = null, IReadOnlyList<Entry>? files = null, string? error = null)
    {
        if (busy) return;
        if (!picking) { checks.Clear(); replacement = replaceId; pins = null; all = null; }
        picking = true; edit = false; inPresets = false; candidates = [];
        Reset();
        var token = lifetime.Token;
        Fit(514, 554);
        var back = Glyph("\uE72B", "返回", () => { if (!busy) Home(); });
        header.Children.Add(back);
        header.Children.Add(Text(replacement == null ? "添加到「" + GroupName + "」" : "重新选择目标", 16, true));
        var layout = new Grid { RowSpacing = 8 };
        layout.RowDefinitions.Add(new() { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new() { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new() { Height = new GridLength(1, GridUnitType.Star) });
        var sources = Row(6);
        sources.Children.Add(Btn("任务栏候选", () => Pick(0), tab == 0));
        sources.Children.Add(Btn("应用库", () => Pick(1), tab == 1));
        sources.Children.Add(Btn("选择文件…", ChooseFiles, tab == 2));
        Put(layout, sources);
        filter = new TextBox { PlaceholderText = "搜索名称，或拖入 .lnk 和 .exe" };
        AutomationProperties.SetName(filter, "搜索应用");
        Put(layout, filter, 1);
        results = new StackPanel { Spacing = 2 };
        scroll = new ScrollViewer { Content = results, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        Put(layout, scroll, 2);
        body.Children.Add(layout);
        total = Text("", 12); total.MaxWidth = 315;
        save = Btn(replacement == null ? "确认添加" : "替换入口", Save, true);
        Bottom(total, save);
        UpdateCount();
        Info(error ?? (tab == 0 ? "候选可能不全。添加并试开后，请手动取消原来的固定。" : "可多选应用，已加入的入口会标明所在分组。"));
        results.Children.Add(Text("正在读取应用…", 13));
        try
        {
            IReadOnlyList<Entry> rows;
            if (files != null) rows = files;
            else
            {
                var cached = tab == 0 ? pins : all;
                rows = cached ?? await Sta(() => launcher.Discover(tab == 0));
                if (token.IsCancellationRequested) return;
                if (tab == 0) pins = rows; else all = rows;

            }
            if (token.IsCancellationRequested) return;
            candidates = rows.Where(e => !string.Equals(e.DisplayTarget, Environment.ProcessPath, StringComparison.OrdinalIgnoreCase))
                .DistinctBy(e => e.Key).ToArray();
            if (files != null)
                foreach (var e in candidates.Where(e => Existing(e) == null))
                {
                    if (replacement != null && checks.Count > 0) break;
                    checks[e.Key] = e;
                }
            filter.TextChanged += (_, _) => { if (!token.IsCancellationRequested) ListRows(); };
            ListRows();
        }
        catch (Exception e) { results.Children.Clear(); Info("读取失败，可换用其他来源。" + e.Message); }
    }

    string? Existing(Entry e) => library.Groups.FirstOrDefault(g => g.Items.Any(item => item.Key == e.Key && item.Id != replacement))?.Name;

    void ListRows()
    {
        results.Children.Clear();
        scroll.ChangeView(null, 0, null, true);
        var query = filter.Text.Trim();
        var matches = candidates.Where(e => e.Name.Contains(query, StringComparison.OrdinalIgnoreCase)).ToList();
        if (matches.Count == 0) results.Children.Add(Text("未找到应用，请换个关键词或选择文件。", 13));
        int next = 0;
        void Load()
        {
            var stop = Math.Min(next + 32, matches.Count);
            for (; next < stop; next++)
            {
                var entry = matches[next];
                var inGroup = Existing(entry);
                var line = Row(11);
                line.Children.Add(Icon(entry, 29));
                var desc = new StackPanel { Width = 371, Spacing = 1 };
                desc.Children.Add(Text(entry.Name + (inGroup == null ? "" : "  ·  已在" + inGroup), 14, true));
                var target = Text(entry.DisplayTarget, 11); target.Opacity = .72;
                desc.Children.Add(target);
                line.Children.Add(desc);
                var check = new CheckBox
                {
                    Content = line,
                    HorizontalAlignment = Horizontal.Stretch,
                    IsChecked = checks.ContainsKey(entry.Key),
                    IsEnabled = inGroup == null,
                    MinHeight = 50
                };
                ToolTipService.SetToolTip(check, entry.DisplayTarget);
                AutomationProperties.SetName(check, entry.Name);
                check.Click += (_, _) =>
                {
                    if (check.IsChecked == true)
                    {
                        if (replacement != null)
                        {
                            checks.Clear();
                            foreach (var other in results.Children.OfType<CheckBox>()) if (other != check) other.IsChecked = false;
                        }
                        checks[entry.Key] = entry;
                    }
                    else checks.Remove(entry.Key);
                    UpdateCount();
                };
                results.Children.Add(check);
            }
            if (next < matches.Count)
            {
                Button? more = null;
                more = Btn($"继续显示（剩余 {matches.Count - next} 项）", () => { results.Children.Remove(more!); Load(); });
                results.Children.Add(more);
            }
        }
        Load();
        UpdateCount();
    }

    void UpdateCount()
    {
        total.Text = $"已选 {checks.Count} 项  ·  当前来源 {candidates.Count} 项";
        save.IsEnabled = checks.Count > 0;
    }

    async void ChooseFiles()
    {
        if (busy) return;
        dialogDepth++;
        ((Microsoft.UI.Windowing.OverlappedPresenter)AppWindow.Presenter).IsAlwaysOnTop = false;
        try
        {
            var picker = new FileOpenPicker();
            InitializeWithWindow.Initialize(picker, hwnd);
            picker.FileTypeFilter.Add(".lnk");
            picker.FileTypeFilter.Add(".exe");
            var picked = await picker.PickMultipleFilesAsync();
            if (picked.Count > 0) await Preview(picked.Select(f => f.Path).ToArray());
        }
        catch (Exception e) { Info(e.Message); }
        finally
        {
            dialogDepth--;
            if (picking) ((Microsoft.UI.Windowing.OverlappedPresenter)AppWindow.Presenter).IsAlwaysOnTop = true;
        }
    }

    void ExternalOver(object sender, DragEventArgs e)
    {
        if (!busy && !inPresets && e.DataView.Contains(StandardDataFormats.StorageItems))
        {
            e.AcceptedOperation = DataPackageOperation.Copy;
            e.DragUIOverride.Caption = "预览要加入的应用";
            e.Handled = true;
        }
    }

    async void ExternalDrop(object sender, DragEventArgs e)
    {
        if (busy || inPresets || !e.DataView.Contains(StandardDataFormats.StorageItems)) return;
        e.Handled = true;
        var hold = e.GetDeferral();
        try
        {
            var files = await e.DataView.GetStorageItemsAsync();
            await Preview(files.Select(f => f.Path).ToArray());
        }
        catch (Exception ex) { Home(true, ex.Message); }
        finally { hold.Complete(); }
    }

    void SetBusy(bool value)
    {
        busy = value;
        header.IsHitTestVisible = body.IsHitTestVisible = footer.IsHitTestVisible = !value;
        if (picking) { filter.IsEnabled = !value; save.IsEnabled = !value && checks.Count != 0; }
    }

    async Task Preview(string[] paths)
    {
        if (paths.Length == 0) return;
        SetBusy(true);
        var good = new List<Entry>();
        var errors = new List<string>();
        try
        {
            await Sta(() =>
            {
                foreach (var path in paths)
                {
                    try { good.Add(launcher.FromFile(path)); }
                    catch (Exception ex) { errors.Add(Path.GetFileName(path) + "  " + ex.Message); }
                }
                return true;
            });
        }
        finally { SetBusy(false); }
        Pick(2, files: good, error: errors.Count == 0 ? "请核对文件和目标，确认后才加入。" : $"跳过 {errors.Count} 项。" + string.Join("\n", errors));
    }

    async void Save()
    {
        if (busy || checks.Count == 0) return;
        SetBusy(true);
        Info("正在保存独立入口…");
        var toImport = checks.Values.ToArray();
        var good = new List<Entry>();
        var errors = new List<string>();
        try
        {
            await Sta(() =>
            {
                foreach (var e in toImport)
                {
                    try { good.Add(launcher.Import(e)); }
                    catch (Exception ex) { errors.Add(e.Name + "  " + ex.Message); }
                }
                return true;
            });
            if (good.Count == 0) { Info("无法加入。" + string.Join("\n", errors)); return; }
            if (replacement == null) library.Add(group, good);
            else library.Replace(replacement, good[0]);
            var message = errors.Count > 0 ? $"已保存 {good.Count} 项，跳过 {errors.Count} 项。" + string.Join("\n", errors) :
                replacement != null ? "已更新入口。" : $"已添加 {good.Count} 项。请试开后再手动取消原来的固定。";
            Home(false, message);
        }
        catch (Exception e) { Info(e.Message); }
        finally { SetBusy(false); }
    }
}
