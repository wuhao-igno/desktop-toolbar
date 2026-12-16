using Microsoft.UI.Windowing;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Input;
using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation;
using Windows.Graphics;
using Windows.System;
using Windows.UI;
using Windows.UI.Core;
using WinRT.Interop;
using Horizontal = Microsoft.UI.Xaml.HorizontalAlignment;
using Vertical = Microsoft.UI.Xaml.VerticalAlignment;

namespace Yige;

internal sealed partial class PanelWindow : Window
{
    readonly nint hwnd;
    readonly Library library = new(Program.Data);
    readonly Launcher launcher = new(Program.Data);
    readonly PresetRunner presets = new();
    readonly Grid root = new() { Padding = new Thickness(16, 14, 16, 14), RowSpacing = 10, AllowDrop = true };
    readonly TextBlock notice = Text("", 12);
    readonly StackPanel header = Row();
    readonly Grid body = new();
    readonly Grid footer = new();
    readonly List<Button> tiles = [];
    (Native.Rect Work, int X, double Scale) anchor;
    bool visible, edit, picking, busy, pinMode, exiting, inPresets;
    int group, dialogDepth;
    long hiddenAt;
    CancellationTokenSource lifetime = new();
    string GroupName => library.Groups[group].Name;
    IReadOnlyList<Entry> Items => library.Groups[group].Items;
    bool Keep => picking || edit || busy || dialogDepth > 0 || pinMode || isDragging || isSettling;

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
        Grid.SetRowSpan(dragLayer, 4);
        root.Children.Add(dragLayer);
        root.AddHandler(UIElement.PointerMovedEvent, new PointerEventHandler(RootPointerMoved), true);
        root.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler(RootPointerReleased), true);
        root.AddHandler(UIElement.PointerCanceledEvent, new PointerEventHandler(RootPointerCanceled), true);
        root.AddHandler(UIElement.PointerCaptureLostEvent, new PointerEventHandler(RootPointerCaptureLost), true);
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
            if (exiting || a.WindowActivationState != WindowActivationState.Deactivated || Keep || !visible) return;
            // 重启/退出时新实例会很快取得前台；旧窗口这时已经在关闭，不能再调用 Hide。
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
        inPresets = false;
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
        CancelDragImmediate();
        hiddenAt = lost ? Environment.TickCount64 : 0;
        visible = false;
        lifetime.Cancel();
        AppWindow.Hide();
        pinMode = false;
        AppWindow.IsShownInSwitchers = false;
        ((OverlappedPresenter)AppWindow.Presenter).IsAlwaysOnTop = false;
    }

    void Quit() { exiting = true; lifetime.Cancel(); Application.Current.Exit(); }

    void Restart()
    {
        try { Program.StartRestartedInstance(); }
        catch (Exception e)
        {
            Program.Log(e);
            Home(edit, "无法重启一格。" + e.Message);
            return;
        }
        exiting = true;
        lifetime.Cancel();
        Application.Current.Exit();
    }

    void Fit(int width, int height)
    {
        int Px(int v) => (int)Math.Round(v * anchor.Scale);
        var r = anchor.Work;
        var p = Placement.Fit(r.Left, r.Top, r.Right, r.Bottom, anchor.X, Px(width), Px(height), Px(9));
        var target = new RectInt32(p.X, p.Y, p.Width, p.Height);
        if (AppWindow.Position.X != target.X || AppWindow.Position.Y != target.Y
            || AppWindow.Size.Width != target.Width || AppWindow.Size.Height != target.Height)
            AppWindow.MoveAndResize(target);
        ((OverlappedPresenter)AppWindow.Presenter).IsAlwaysOnTop = edit || picking;
    }

    void Reset()
    {
        CancelDragImmediate();
        lifetime.Cancel();
        lifetime.Dispose();
        lifetime = new();
        header.Children.Clear();
        body.Children.Clear();
        footer.Children.Clear();
        footer.Visibility = Visibility.Collapsed;
        tiles.Clear();
        groupTabs.Clear();
        tabBaseBackgrounds.Clear();
        tileGrid = null;
        tileScroll = null;
        dropSlot = null;
        undoButton = null;
        moreButton = null;
        ClearAllAnimations();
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
        edit = organize && !inPresets; picking = false;
        group = Math.Clamp(group, 0, library.Groups.Count - 1);
        var tabs = Row(3);
        // 视觉顺序：[常用] [预设] [开发] [工具]…
        Add(library.Groups[0].Name, !inPresets && group == 0, () => { inPresets = false; group = 0; Home(edit); }, 0);
        Add("预设", inPresets, () => { inPresets = true; edit = false; group = 0; Home(); });
        for (int i = 1; i < library.Groups.Count; i++)
        {
            int index = i;
            Add(library.Groups[i].Name, !inPresets && group == index, () => { inPresets = false; group = index; Home(edit); }, index);
        }
        var tabScroll = new ScrollViewer
        {
            Content = tabs,
            Width = 286,
            HorizontalScrollMode = ScrollMode.Enabled,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled
        };
        // 顶部多了一个「预设」Tab，库分组 i 的视觉下标是 i == 0 ? 0 : i + 1。
        var chosen = (Button)tabs.Children[inPresets ? 1 : group == 0 ? 0 : group + 1];
        tabScroll.Loaded += (_, _) => chosen.StartBringIntoView();
        header.Children.Add(tabScroll);
        var pencil = Glyph(edit ? "\uE73E" : "\uE70F", edit ? "完成整理" : "整理应用", () => Home(!edit));
        var plus = Glyph("\uE710", "添加应用", () => Pick(0));
        if (inPresets)
        {
            // 保持按钮可见以避免布局跳动，但不允许在预设页整理或添加。
            pencil.IsEnabled = plus.IsEnabled = false;
            ToolTipService.SetToolTip(pencil, "预设模式在代码中维护");
            ToolTipService.SetToolTip(plus, "预设模式在代码中维护");
        }
        header.Children.Add(pencil);
        header.Children.Add(plus);
        var more = Glyph("\uE712", "更多选项", () => { });
        more.Flyout = Options();
        moreButton = more;
        header.Children.Add(more);
        if (inPresets) PresetList();
        else
        {
            var grid = new Grid { RowSpacing = TileGap, VerticalAlignment = Vertical.Top };
            for (int i = 0; i < 5; i++) grid.ColumnDefinitions.Add(new ColumnDefinition());
            var slot = new Border
            {
                Width = TileWidth,
                Height = TileHeight,
                CornerRadius = new CornerRadius(9),
                IsHitTestVisible = false,
                Visibility = Visibility.Collapsed,
                Background = new SolidColorBrush(Color.FromArgb(24, 14, 169, 146)),
                BorderBrush = new SolidColorBrush(Color.FromArgb(110, 14, 169, 146)),
                BorderThickness = new Thickness(1.5),
                HorizontalAlignment = Horizontal.Center,
                VerticalAlignment = Vertical.Top,
                RenderTransform = new CompositeTransform()
            };
            Canvas.SetZIndex(slot, -1);
            dropSlot = slot;
            grid.Children.Add(slot);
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
            else
            {
                tileGrid = grid;
                var scroll = new ScrollViewer { Content = grid, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
                scroll.ViewChanged += (_, _) =>
                {
                    if (dragPhase == DragPhase.Dragging) UpdateDragPosition(lastRootPoint);
                };
                tileScroll = scroll;
                body.Children.Add(scroll);
            }
        }
        if (edit)
        {
            var tools = Row();
            var undo = Btn("撤销", () => Change(library.Undo));
            undo.IsEnabled = library.CanUndo;
            undoButton = undo;
            tools.Children.Add(undo);
            tools.Children.Add(Btn("完成", () => Home(), true));
            Bottom(Text("拖动排序或拖到分组，点图标更多操作", 12), tools);
        }
        else if (pinMode) Bottom(Text("固定后，即可从任务栏打开", 12), Btn("完成", () => { pinMode = false; Hide(); }, true));
        Info(message);
        SizeHome();

        void Add(string name, bool active, Action select, int groupIndex = -1)
        {
            var tab = Btn(name, select);
            tab.MaxWidth = 108;
            tab.Content = Text(name, 13, active);
            tab.BorderThickness = new Thickness(0);
            tab.Background = new SolidColorBrush(active ? Color.FromArgb(45, 14, 169, 146) : Microsoft.UI.Colors.Transparent);
            ToolTipService.SetToolTip(tab, name);
            AutomationProperties.SetName(tab, name);
            tabs.Children.Add(tab);
            if (groupIndex >= 0)
            {
                groupTabs.Add((tab, groupIndex));
                tabBaseBackgrounds[tab] = tab.Background;
            }
        }
    }

    void PresetList()
    {
        var list = new StackPanel { Spacing = 8 };
        foreach (var preset in PresetRegistry.All)
        {
            var card = PresetCard(preset);
            list.Children.Add(card);
            tiles.Add(card);
        }
        body.Children.Add(new ScrollViewer
        {
            Content = list,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollMode = ScrollMode.Disabled,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        });
    }

    Button PresetCard(PresetDefinition preset)
    {
        var card = new Button
        {
            Padding = new Thickness(12, 10, 12, 10),
            CornerRadius = new CornerRadius(10),
            BorderThickness = new Thickness(1),
            Background = new SolidColorBrush(Color.FromArgb(26, 120, 170, 190)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(48, 120, 170, 190)),
            HorizontalAlignment = Horizontal.Stretch,
            HorizontalContentAlignment = Horizontal.Stretch,
            MinHeight = 58
        };
        var layout = new Grid { ColumnSpacing = 12 };
        layout.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        layout.ColumnDefinitions.Add(new() { Width = new GridLength(1, GridUnitType.Star) });
        layout.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        var badge = new Border
        {
            Width = 36, Height = 36,
            CornerRadius = new CornerRadius(9),
            Background = new SolidColorBrush(Color.FromArgb(38, 14, 169, 146)),
            VerticalAlignment = Vertical.Center,
            Child = new FontIcon { Glyph = preset.Glyph, FontSize = 18, HorizontalAlignment = Horizontal.Center }
        };
        var texts = new StackPanel { Spacing = 2, VerticalAlignment = Vertical.Center };
        texts.Children.Add(Text(preset.Name, 14, true));
        var description = Text(preset.Description, 12);
        description.Opacity = .72;
        description.TextWrapping = TextWrapping.Wrap;
        description.MaxLines = 2;
        texts.Children.Add(description);
        var run = new FontIcon
        {
            Glyph = "\uE768", FontSize = 16, Opacity = .7,
            VerticalAlignment = Vertical.Center
        };
        Put(layout, badge, 0, 0);
        Put(layout, texts, 0, 1);
        Put(layout, run, 0, 2);
        card.Content = layout;
        AutomationProperties.SetName(card, preset.Name);
        ToolTipService.SetToolTip(card, preset.Description);
        card.Click += (_, _) => RunPreset(preset, card);
        return card;
    }

    async void RunPreset(PresetDefinition preset, Button card)
    {
        if (busy) return;
        SetBusy(true);
        foreach (var tile in tiles) tile.IsEnabled = false;
        card.IsEnabled = false;
        Info("正在执行「" + preset.Name + "」…");
        SizeHome();
        PresetRunResult? result = null;
        Exception? failure = null;
        try { result = await Task.Run(() => presets.RunAsync(preset)); }
        catch (Exception e) { failure = e; }
        finally { SetBusy(false); }
        if (failure != null)
        {
            Program.Log(failure);
            Home(false, "执行「" + preset.Name + "」时出错。" + failure.Message);
            return;
        }
        if (result!.Succeeded) { Hide(); return; }
        var message = result.Summary + " " + string.Join("；", result.Errors);
        Program.Log(new InvalidOperationException(message));
        Home(false, message);
    }

    void SizeHome()
    {
        int area = Placement.HomeArea(library.Groups.Select(g => g.Items.Count));
        Fit(432, 92 + area + (notice.Visibility == Visibility.Visible ? 50 : 0) + (edit || pinMode ? 44 : 0));
    }

    MenuFlyout Options()
    {
        var menu = new MenuFlyout();
        menu.Items.Add(MenuItem($"{library.Groups[0].Name}    {library.Groups[0].Items.Count}", () => { inPresets = false; group = 0; Home(edit); }));
        menu.Items.Add(MenuItem($"预设    {PresetRegistry.All.Count}", () => { inPresets = true; edit = false; group = 0; Home(); }));
        for (int i = 1; i < library.Groups.Count; i++)
        {
            int idx = i;
            menu.Items.Add(MenuItem($"{library.Groups[i].Name}    {library.Groups[i].Items.Count}", () => { inPresets = false; group = idx; Home(edit); }));
        }
        menu.Items.Add(new MenuFlyoutSeparator());
        menu.Items.Add(MenuItem("新建分组", () => GroupDialog(false)));
        if (!inPresets && group != 0)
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
        menu.Items.Add(MenuItem("重启一格", Restart));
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
                else { library.AddGroup(box.Text); group = library.Groups.Count - 1; inPresets = false; }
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
            Width = TileWidth,
            Height = TileHeight,
            Padding = new Thickness(2),
            BorderThickness = new Thickness(0),
            CornerRadius = new CornerRadius(9),
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            HorizontalAlignment = Horizontal.Center,
            RenderTransformOrigin = new Point(0.5, 0.5),
            RenderTransform = new CompositeTransform(),
            Tag = entry
        };
        var stack = new StackPanel { Spacing = 5, HorizontalAlignment = Horizontal.Center };
        stack.Children.Add(Icon(entry, 35));
        var name = Text(entry.Name, 12); name.Width = 73; name.TextAlignment = TextAlignment.Center;
        stack.Children.Add(name);
        tile.Content = stack;
        AutomationProperties.SetName(tile, entry.Name);
        ToolTipService.SetToolTip(tile, entry.Name);
        tile.ContextFlyout = EntryMenu(entry, index);
        tile.Click += (_, _) =>
        {
            if (suppressClickTile == tile) return;
            if (tiles.IndexOf(tile) < 0) return;
            if (edit) tile.ContextFlyout?.ShowAt(tile);
            else if (tile.Tag is Entry item) Launch(item, tile);
        };
        tile.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(TilePointerPressed), true);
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
            if (dragPhase == DragPhase.Pending) CancelPending();
            else if (dragPhase != DragPhase.None) CancelDragImmediate();
            else if (picking || edit) Home();
            else Hide();
            return;
        }
        if (dragPhase == DragPhase.Pending || dragPhase == DragPhase.Dragging || dragPhase == DragPhase.Settling) return;
        if (picking) return;
        if (e.Key == VirtualKey.Z && !inPresets && library.CanUndo
            && (InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control) & CoreVirtualKeyStates.Down) != 0)
        {
            e.Handled = true;
            Change(library.Undo);
            return;
        }
        var index = tiles.FindIndex(t => t.FocusState != FocusState.Unfocused);
        // 预设卡片单列排列，四个方向都按 1 移动；普通分组保持 5 列的网格步长。
        int step = inPresets
            ? e.Key switch { VirtualKey.Left => -1, VirtualKey.Right => 1, VirtualKey.Down => 1, VirtualKey.Up => -1, _ => 0 }
            : e.Key switch { VirtualKey.Left => -1, VirtualKey.Right => 1, VirtualKey.Down => 5, VirtualKey.Up => -5, _ => 0 };
        if (index >= 0 && step != 0 && index + step >= 0 && index + step < tiles.Count)
        {
            tiles[index + step].Focus(FocusState.Keyboard); e.Handled = true;
        }
    }
}
