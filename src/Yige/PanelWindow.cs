using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Input;
using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics;
using Windows.System;
using Windows.UI;
using WinRT.Interop;
using Horizontal = Microsoft.UI.Xaml.HorizontalAlignment;
using Vertical = Microsoft.UI.Xaml.VerticalAlignment;

namespace Yige;

internal sealed partial class PanelWindow : Window
{
    readonly nint hwnd;
    readonly Library library = new(Program.Data);
    readonly Launcher launcher = new(Program.Data);
    readonly Grid root = new() { Padding = new Thickness(16, 14, 16, 14), RowSpacing = 10, AllowDrop = true };
    readonly TextBlock notice = Text("", 12);
    readonly StackPanel header = Row();
    readonly Grid body = new();
    readonly Grid footer = new();
    readonly List<Button> tiles = [];
    (Native.Rect Work, int X, double Scale) anchor;
    bool visible, edit, picking, busy, pinMode, exiting;
    int group, dialogDepth;
    long hiddenAt;
    string? dragging;
    CancellationTokenSource lifetime = new();
    string GroupName => library.Groups[group].Name;
    IReadOnlyList<Entry> Items => library.Groups[group].Items;
    bool Keep => picking || edit || busy || dialogDepth > 0 || pinMode;

    internal PanelWindow()
    {
        Title = "一格";
        hwnd = WindowNative.GetWindowHandle(this);
        AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "Yige.ico"));
        var presenter = (OverlappedPresenter)AppWindow.Presenter;
        presenter.IsResizable = false;
        presenter.IsMaximizable = false;
        presenter.IsMinimizable = false;
        presenter.SetBorderAndTitleBar(false, false);
        AppWindow.IsShownInSwitchers = false;
        int corner = 2;
        Native.DwmSetWindowAttribute(hwnd, 33, ref corner, sizeof(int));
        SystemBackdrop = new DesktopAcrylicBackdrop();
        Content = root;
        root.ActualThemeChanged += (_, _) => Tint();
        Tint();
        root.RowDefinitions.Add(new() { Height = GridLength.Auto });
        root.RowDefinitions.Add(new() { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new() { Height = GridLength.Auto });
        root.RowDefinitions.Add(new() { Height = GridLength.Auto });
        Put(root, header, 0);
        Put(root, body, 1);
        Put(root, notice, 2);
        Put(root, footer, 3);
        notice.TextWrapping = TextWrapping.Wrap;
        notice.MaxLines = 2;
        notice.TextTrimming = TextTrimming.CharacterEllipsis;
        notice.Opacity = .85;
        notice.Visibility = Visibility.Collapsed;
        root.KeyDown += Key;
        root.DragOver += ExternalOver;
        root.Drop += ExternalDrop;
        Activated += (_, a) =>
        {
            if (a.WindowActivationState != WindowActivationState.Deactivated || Keep || !visible) return;
            Hide(true);
        };
        AppWindow.Closing += (_, a) => { if (!exiting) { a.Cancel = true; Hide(); } };
    }

    void Tint() => root.Background = new SolidColorBrush(root.ActualTheme == ElementTheme.Dark
        ? Color.FromArgb(118, 23, 32, 38) : Color.FromArgb(136, 245, 250, 252));

    internal void Command(int action)
    {
        if (action == 2) { Quit(); return; }
        if (dialogDepth > 0 || busy) { Native.SetForegroundWindow(hwnd); return; }
        if (action == 1 && visible) { Hide(); return; }
        // 点击固定按钮时系统先让当前弹窗失焦，再发起第二次启动。
        if (action == 1 && !visible && hiddenAt > 0 && Environment.TickCount64 - hiddenAt < 300) { hiddenAt = 0; return; }
        pinMode = action == 3;
        AppWindow.IsShownInSwitchers = pinMode;
        group = 0;
        anchor = Native.Anchor();
        visible = true;
        Home(false, pinMode ? "右键任务栏上的一格，选择「固定到任务栏」。" : library.Warning);
        AppWindow.Show();
        Activate();
        Native.SetForegroundWindow(hwnd);
        if (tiles.Count > 0) tiles[0].Focus(FocusState.Programmatic);
    }

    void Hide(bool lost = false)
    {
        if (!visible || busy || dialogDepth > 0) return;
        hiddenAt = lost ? Environment.TickCount64 : 0;
        visible = false;
        lifetime.Cancel();
        AppWindow.Hide();
        pinMode = false;
        AppWindow.IsShownInSwitchers = false;
        ((OverlappedPresenter)AppWindow.Presenter).IsAlwaysOnTop = false;
    }

    void Quit() { exiting = true; lifetime.Cancel(); Application.Current.Exit(); }

    void Fit(int width, int height)
    {
        int Px(int v) => (int)Math.Round(v * anchor.Scale);
        var r = anchor.Work;
        var p = Placement.Fit(r.Left, r.Top, r.Right, r.Bottom, anchor.X, Px(width), Px(height), Px(9));
        AppWindow.MoveAndResize(new RectInt32(p.X, p.Y, p.Width, p.Height));
        ((OverlappedPresenter)AppWindow.Presenter).IsAlwaysOnTop = edit || picking;
    }

    void Reset()
    {
        lifetime.Cancel();
        lifetime.Dispose();
        lifetime = new();
        header.Children.Clear();
        body.Children.Clear();
        footer.Children.Clear();
        footer.Visibility = Visibility.Collapsed;
        tiles.Clear();
        Info(null);
    }

    void Info(string? text)
    {
        notice.Text = text ?? "";
        notice.Visibility = string.IsNullOrWhiteSpace(text) ? Visibility.Collapsed : Visibility.Visible;
        ToolTipService.SetToolTip(notice, text ?? "");
    }
    static StackPanel Row(double gap = 5) => new() { Orientation = Orientation.Horizontal, Spacing = gap, VerticalAlignment = Vertical.Center };
    static TextBlock Text(string text, double size = 14, bool bold = false) => new()
    {
        Text = text,
        FontSize = size,
        VerticalAlignment = Vertical.Center,
        TextTrimming = TextTrimming.CharacterEllipsis,
        FontWeight = bold ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal
    };
    static void Put(Grid grid, FrameworkElement child, int row = 0, int column = 0)
    {
        Grid.SetRow(child, row); Grid.SetColumn(child, column); grid.Children.Add(child);
    }
    static Button Btn(string label, Action onClick, bool primary = false)
    {
        var b = new Button { Content = label, Padding = new Thickness(11, 5, 11, 6), FontSize = 13, MinHeight = 32, CornerRadius = new CornerRadius(7) };
        if (primary) b.Style = (Style)Application.Current.Resources["AccentButtonStyle"];
        b.Click += (_, _) => onClick();
        return b;
    }
    static Button Glyph(string glyph, string label, Action action)
    {
        var b = Btn(label, action);
        b.Content = new FontIcon { Glyph = glyph, FontSize = 15 };
        b.Width = 32; b.Height = 32; b.Padding = new Thickness(0);
        b.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        b.BorderThickness = new Thickness(0);
        ToolTipService.SetToolTip(b, label);
        AutomationProperties.SetName(b, label);
        return b;
    }
    static MenuFlyoutItem MenuItem(string text, Action action)
    {
        var item = new MenuFlyoutItem { Text = text };
        item.Click += (_, _) => action();
        return item;
    }
    void Bottom(FrameworkElement left, FrameworkElement right)
    {
        footer.Visibility = Visibility.Visible;
        left.HorizontalAlignment = Horizontal.Left; right.HorizontalAlignment = Horizontal.Right;
        footer.Children.Add(left); footer.Children.Add(right);
    }

    void Home(bool organize = false, string? message = null)
    {
        Reset();
        edit = organize; picking = false;
        group = Math.Clamp(group, 0, library.Groups.Count - 1);
        var tabs = Row(3);
        for (int i = 0; i < library.Groups.Count; i++)
        {
            int index = i;
            var tab = Btn(library.Groups[i].Name, () => { group = index; Home(edit); });
            tab.MaxWidth = 108;
            tab.Content = Text(library.Groups[i].Name, 13, group == index);
            tab.BorderThickness = new Thickness(0);
            tab.Background = new SolidColorBrush(group == index ? Color.FromArgb(45, 14, 169, 146) : Microsoft.UI.Colors.Transparent);
            ToolTipService.SetToolTip(tab, library.Groups[i].Name);
            AutomationProperties.SetName(tab, library.Groups[i].Name);
            tabs.Children.Add(tab);
        }
        var tabScroll = new ScrollViewer
        {
            Content = tabs,
            Width = 286,
            HorizontalScrollMode = ScrollMode.Enabled,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled
        };
        var chosen = (Button)tabs.Children[group];
        tabScroll.Loaded += (_, _) => chosen.StartBringIntoView();
        header.Children.Add(tabScroll);
        header.Children.Add(Glyph(edit ? "\uE73E" : "\uE70F", edit ? "完成整理" : "整理应用", () => Home(!edit)));
        header.Children.Add(Glyph("\uE710", "添加应用", () => Pick(0)));
        var more = Glyph("\uE712", "更多选项", () => { });
        more.Flyout = Options();
        header.Children.Add(more);
        var grid = new Grid { RowSpacing = 4 };
        for (int i = 0; i < 5; i++) grid.ColumnDefinitions.Add(new ColumnDefinition());
        for (int i = 0; i < Items.Count; i++)
        {
            if (i % 5 == 0) grid.RowDefinitions.Add(new() { Height = GridLength.Auto });
            var tile = Tile(Items[i], i);
            Put(grid, tile, i / 5, i % 5);
            tiles.Add(tile);
        }
        if (Items.Count == 0)
        {
            var empty = new StackPanel { Spacing = 10, VerticalAlignment = Vertical.Center, HorizontalAlignment = Horizontal.Center };
            var first = library.Groups.All(g => g.Items.Count == 0);
            var title = Text(first ? "把常用应用收进一格" : "还没有添加应用", 17, true);
            title.HorizontalAlignment = Horizontal.Center;
            empty.Children.Add(title);
            var hint = Text(first ? "勾选已有入口，试开后再手动取消固定。" : "从应用库选择，或拖入快捷方式。", 13);
            hint.Opacity = .75; hint.HorizontalAlignment = Horizontal.Center;
            empty.Children.Add(hint);
            var actions = Row(8); actions.HorizontalAlignment = Horizontal.Center; actions.Margin = new Thickness(0, 6, 0, 0);
            actions.Children.Add(Btn("任务栏候选", () => Pick(0), true));
            actions.Children.Add(Btn("应用库", () => Pick(1)));
            empty.Children.Add(actions);
            body.Children.Add(empty);
        }
        else body.Children.Add(new ScrollViewer { Content = grid, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        if (edit)
        {
            var tools = Row();
            var undo = Btn("撤销", () => Change(library.Undo));
            undo.IsEnabled = library.CanUndo;
            tools.Children.Add(undo);
            tools.Children.Add(Btn("完成", () => Home(), true));
            Bottom(Text("拖动排序，点图标可移动或移除", 12), tools);
        }
        else if (pinMode) Bottom(Text("固定后，即可从任务栏打开", 12), Btn("完成", () => { pinMode = false; Hide(); }, true));
        Info(message);
        SizeHome();
    }

    void SizeHome()
    {
        int area = Items.Count == 0 ? 168 : Math.Clamp((Items.Count + 4) / 5, 1, 4) * 84;
        Fit(432, 92 + area + (notice.Visibility == Visibility.Visible ? 50 : 0) + (edit || pinMode ? 44 : 0));
    }

    MenuFlyout Options()
    {
        var menu = new MenuFlyout();
        for (int i = 0; i < library.Groups.Count; i++)
        {
            int idx = i;
            menu.Items.Add(MenuItem($"{library.Groups[i].Name}    {library.Groups[i].Items.Count}", () => { group = idx; Home(edit); }));
        }
        menu.Items.Add(new MenuFlyoutSeparator());
        menu.Items.Add(MenuItem("新建分组", () => GroupDialog(false)));
        if (group != 0)
        {
            menu.Items.Add(MenuItem("重命名分组", () => GroupDialog(true)));
            if (Items.Count == 0) menu.Items.Add(MenuItem("删除空分组", () => Change(() => library.RemoveGroup(group))));
        }
        if (library.CanUndo) menu.Items.Add(MenuItem("撤销上次整理", () => Change(library.Undo)));
        menu.Items.Add(new MenuFlyoutSeparator());
        var startup = new ToggleMenuFlyoutItem { Text = "登录时启动", IsChecked = Program.Startup };
        startup.Click += (_, _) =>
        {
            try { Program.Startup = startup.IsChecked; }
            catch (Exception e) { startup.IsChecked = !startup.IsChecked; Info(e.Message); SizeHome(); }
        };
        menu.Items.Add(startup);
        menu.Items.Add(MenuItem("固定到任务栏…", () => Command(3)));
        menu.Items.Add(MenuItem("退出一格", Quit));
        return menu;
    }

    async void GroupDialog(bool rename)
    {
        dialogDepth++;
        try
        {
            Fit(432, 365);
            var box = new TextBox { PlaceholderText = "分组名称", Text = rename ? GroupName : "", MaxLength = 16 };
            var dialog = new ContentDialog
            {
                XamlRoot = root.XamlRoot,
                Title = rename ? "重命名分组" : "新建分组",
                Content = box,
                PrimaryButtonText = "保存",
                CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Primary
            };
            dialog.Opened += (_, _) => { box.Focus(FocusState.Programmatic); box.SelectAll(); };
            if (await dialog.ShowAsync() == ContentDialogResult.Primary)
            {
                if (rename) library.RenameGroup(group, box.Text);
                else { library.AddGroup(box.Text); group = library.Groups.Count - 1; }
            }
            Home(edit);
        }
        catch (Exception e) { Home(edit, e.Message); }
        finally { dialogDepth--; }
    }

    void Change(Action action)
    {
        try { action(); Home(edit); }
        catch (Exception e) { Home(edit, e.Message); }
    }

    Button Tile(Entry entry, int index)
    {
        var tile = new Button
        {
            Width = 77,
            Height = 79,
            Padding = new Thickness(2),
            BorderThickness = new Thickness(0),
            CornerRadius = new CornerRadius(9),
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            HorizontalAlignment = Horizontal.Center,
            CanDrag = edit,
            AllowDrop = edit
        };
        var stack = new StackPanel { Spacing = 5, HorizontalAlignment = Horizontal.Center };
        stack.Children.Add(Icon(entry, 35));
        var name = Text(entry.Name, 12); name.Width = 73; name.TextAlignment = TextAlignment.Center;
        stack.Children.Add(name);
        tile.Content = stack;
        AutomationProperties.SetName(tile, entry.Name);
        ToolTipService.SetToolTip(tile, entry.Name);
        var menu = EntryMenu(entry, index);
        tile.ContextFlyout = menu;
        tile.Click += (_, _) => { if (edit) menu.ShowAt(tile); else Launch(entry, tile); };
        if (edit)
        {
            tile.DragStarting += (_, a) => { dragging = entry.Id; a.Data.SetText(entry.Id); a.AllowedOperations = DataPackageOperation.Move; };
            tile.DropCompleted += (_, _) => dragging = null;
            tile.DragOver += (_, a) => { if (dragging != null) { a.AcceptedOperation = DataPackageOperation.Move; a.Handled = true; } };
            tile.Drop += (_, a) =>
            {
                if (dragging is not string id) return;
                a.Handled = true; dragging = null;
                if (id != entry.Id) Change(() => library.Move(id, group, index));
            };
        }
        return tile;
    }

    MenuFlyout EntryMenu(Entry entry, int index)
    {
        var menu = new MenuFlyout();
        if (index > 0) menu.Items.Add(MenuItem("前移", () => Change(() => library.Move(entry.Id, group, index - 1))));
        if (index + 1 < Items.Count) menu.Items.Add(MenuItem("后移", () => Change(() => library.Move(entry.Id, group, index + 1))));
        for (int i = 0; i < library.Groups.Count; i++)
        {
            int dest = i;
            if (i != group) menu.Items.Add(MenuItem("移到「" + library.Groups[i].Name + "」", () => Change(() => library.Move(entry.Id, dest, int.MaxValue))));
        }
        menu.Items.Add(MenuItem("重新选择目标…", () => Pick(1, entry.Id)));
        menu.Items.Add(MenuItem("从一格移除", () => Change(() => library.Remove(entry.Id))));
        return menu;
    }

    void Launch(Entry entry, Button tile)
    {
        try { launcher.Open(entry); Hide(); }
        catch (Exception e)
        {
            Info("打开失败，可右键重新选择目标。" + e.Message);
            SizeHome();
            tile.Focus(FocusState.Keyboard);
        }
    }

    void Key(object sender, KeyRoutedEventArgs e)
    {
        if (busy || dialogDepth > 0 || e.Handled) return;
        if (e.Key == VirtualKey.Escape)
        {
            e.Handled = true;
            if (picking || edit) Home(); else Hide();
            return;
        }
        if (picking) return;
        var index = tiles.FindIndex(t => t.FocusState != FocusState.Unfocused);
        int step = e.Key switch { VirtualKey.Left => -1, VirtualKey.Right => 1, VirtualKey.Down => 5, VirtualKey.Up => -5, _ => 0 };
        if (index >= 0 && step != 0 && index + step >= 0 && index + step < tiles.Count)
        {
            tiles[index + step].Focus(FocusState.Keyboard); e.Handled = true;
        }
    }
}
