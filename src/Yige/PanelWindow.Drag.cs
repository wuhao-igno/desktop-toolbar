using Microsoft.UI.Dispatching;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.Foundation;
using Windows.UI;
using Horizontal = Microsoft.UI.Xaml.HorizontalAlignment;
using Vertical = Microsoft.UI.Xaml.VerticalAlignment;

namespace Yige;

// 指针直操拖拽排序：指针捕获 + 顶层浮动卡片 + 实时避让动画 + 原位提交。
internal sealed partial class PanelWindow
{
    const double TileWidth = 77;
    const double TileHeight = 79;
    const double TileGap = 4;
    const double HoldDelayNormalMs = 220;
    const double HoldDelayEditMs = 120;
    const double MoveThresholdNormal = 8;
    const double MoveThresholdEdit = 6;
    const double PreviewMs = 180;
    const double SettleMs = 150;
    const double PopMs = 120;
    const double PressScale = 0.96;
    const double LiftScale = 1.08;

    enum DragPhase { None, Pending, Dragging, Settling }

    readonly Canvas dragLayer = new() { IsHitTestVisible = false };
    readonly Dictionary<FrameworkElement, List<Storyboard>> animations = [];
    readonly Dictionary<Button, Brush> tabBaseBackgrounds = [];
    readonly List<(Button Tab, int GroupIndex)> groupTabs = [];
    Grid? tileGrid;
    ScrollViewer? tileScroll;
    Border? dropSlot;
    Button? undoButton;
    Button? moreButton;

    DragPhase dragPhase;
    Button? pendingTile;
    Pointer? pendingPointer;
    uint pointerId;
    Point pressRootPoint;
    Point grabOffset;
    Point lastRootPoint;
    DispatcherQueueTimer? holdTimer;
    DispatcherQueueTimer? edgeTimer;
    bool switchingCapture, pointerCaptured;

    Button? dragTile;
    Entry? dragEntry;
    int dragGroup, dragFromIndex, dragTargetIndex;
    int? hoverGroupIndex;
    int dragGeneration;
    Border? ghost;
    CompositeTransform? ghostTransform;
    Button? suppressClickTile;

    bool isDragging => dragPhase == DragPhase.Dragging;
    bool isSettling => dragPhase == DragPhase.Settling;

    static CompositeTransform? TransformOf(FrameworkElement element) => element.RenderTransform as CompositeTransform;

    // ---------- 指针事件 ----------

    void TilePointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (dragPhase != DragPhase.None) return;
        if (busy || picking || inPresets || dialogDepth > 0) return;
        if (sender is not Button tile) return;
        if (tiles.IndexOf(tile) < 0 || tile.Tag is not Entry) return;
        var point = e.GetCurrentPoint(tile);
        var props = point.Properties;
        if (props.IsRightButtonPressed || props.IsMiddleButtonPressed || props.IsXButton1Pressed || props.IsXButton2Pressed) return;
        if (e.Pointer.PointerDeviceType == PointerDeviceType.Mouse && !props.IsLeftButtonPressed) return;
        suppressClickTile = null;
        pendingTile = tile;
        pendingPointer = e.Pointer;
        pointerId = e.Pointer.PointerId;
        pressRootPoint = e.GetCurrentPoint(root).Position;
        lastRootPoint = pressRootPoint;
        grabOffset = point.Position;
        dragGeneration++;
        dragPhase = DragPhase.Pending;
        AnimateScale(tile, PressScale, 80);
        var timer = EnsureHoldTimer();
        timer.Interval = TimeSpan.FromMilliseconds(edit ? HoldDelayEditMs : HoldDelayNormalMs);
        timer.Start();
    }

    void HoldTimerTick(DispatcherQueueTimer timer, object args)
    {
        timer.Stop();
        if (dragPhase == DragPhase.Pending) ActivateDrag(lastRootPoint);
    }

    void RootPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (dragPhase == DragPhase.Pending)
        {
            if (e.Pointer.PointerId != pointerId) return;
            var p = e.GetCurrentPoint(root).Position;
            lastRootPoint = p;
            double dx = p.X - pressRootPoint.X;
            double dy = p.Y - pressRootPoint.Y;
            double distance = Math.Sqrt(dx * dx + dy * dy);
            if (edit)
            {
                if (distance > MoveThresholdEdit) ActivateDrag(p);
            }
            else if (distance > MoveThresholdNormal) CancelPending();
            return;
        }
        if (dragPhase == DragPhase.Dragging && e.Pointer.PointerId == pointerId)
        {
            UpdateDragPosition(e.GetCurrentPoint(root).Position);
            e.Handled = true;
        }
    }

    void RootPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (dragPhase == DragPhase.Pending && e.Pointer.PointerId == pointerId)
        {
            CancelPending();
            return;
        }
        if (dragPhase == DragPhase.Dragging && e.Pointer.PointerId == pointerId)
        {
            FinishDrag(e.GetCurrentPoint(root).Position);
            e.Handled = true;
        }
    }

    void RootPointerCanceled(object sender, PointerRoutedEventArgs e)
    {
        if ((dragPhase == DragPhase.Pending || dragPhase == DragPhase.Dragging) && e.Pointer.PointerId == pointerId)
            CancelDragImmediate();
    }

    void RootPointerCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        if (switchingCapture) return;
        if (dragPhase == DragPhase.Pending && e.Pointer.PointerId == pointerId && ReferenceEquals(e.OriginalSource, pendingTile))
        {
            CancelPending();
            return;
        }
        if (dragPhase == DragPhase.Dragging && e.Pointer.PointerId == pointerId && pointerCaptured && ReferenceEquals(e.OriginalSource, root))
            CancelDragImmediate();
    }

    // ---------- 待触发（长按/小幅移动） ----------

    void CancelPending()
    {
        if (dragPhase != DragPhase.Pending) return;
        var tile = pendingTile;
        StopHoldTimer();
        dragPhase = DragPhase.None;
        pendingTile = null;
        pendingPointer = null;
        pointerId = 0;
        if (tile != null) AnimateScale(tile, 1.0, 80);
    }

    // ---------- 激活拖拽 ----------

    bool ActivateDrag(Point rootPoint)
    {
        if (dragPhase != DragPhase.Pending) return false;
        var tile = pendingTile;
        var pointer = pendingPointer;
        if (tile == null || tiles.IndexOf(tile) < 0 || tile.Tag is not Entry entry
            || busy || picking || inPresets || dialogDepth > 0)
        {
            CancelDragImmediate();
            return false;
        }
        StopHoldTimer();
        int fromIndex = tiles.IndexOf(tile);

        if (pointer != null)
        {
            switchingCapture = true;
            tile.ReleasePointerCaptures();
            bool captured = root.CapturePointer(pointer);
            switchingCapture = false;
            if (!captured)
            {
                dragPhase = DragPhase.None;
                pendingTile = null;
                pendingPointer = null;
                pointerId = 0;
                ResetTileVisual(tile);
                return false;
            }
            pointerCaptured = true;
        }
        else pointerCaptured = false;

        dragGroup = group;
        dragFromIndex = fromIndex;
        dragTargetIndex = fromIndex;
        dragEntry = entry;
        dragTile = tile;
        dragPhase = DragPhase.Dragging;
        dragGeneration++;
        suppressClickTile = tile;
        pendingTile = null;
        pendingPointer = null;

        // 测量前停止按压缩放，避免浮动卡片起点偏移。
        ResetTileVisual(tile);
        var origin = tile.TransformToVisual(dragLayer).TransformPoint(new Point(0, 0));
        ghost = BuildGhost(tile, entry);
        ghostTransform = TransformOf(ghost);
        Canvas.SetLeft(ghost, origin.X);
        Canvas.SetTop(ghost, origin.Y);
        dragLayer.Children.Add(ghost);
        if (ghostTransform != null)
        {
            ghostTransform.ScaleX = 1;
            ghostTransform.ScaleY = 1;
            BeginAnimation(ghost, StoryboardFor(ghostTransform, PopMs, ("ScaleX", LiftScale), ("ScaleY", LiftScale)));
        }
        tile.Opacity = 0;
        UpdateDropSlot();
        UpdateDragPosition(rootPoint);
        return true;
    }

    Border BuildGhost(Button tile, Entry entry)
    {
        bool dark = root.ActualTheme == ElementTheme.Dark;
        var result = new Border
        {
            Width = TileWidth,
            Height = TileHeight,
            Padding = new Thickness(2),
            CornerRadius = new CornerRadius(9),
            Background = new SolidColorBrush(dark ? Color.FromArgb(238, 38, 48, 55) : Color.FromArgb(244, 252, 254, 255)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(150, 14, 169, 146)),
            BorderThickness = new Thickness(1),
            IsHitTestVisible = false,
            RenderTransformOrigin = new Point(0.5, 0.5),
            RenderTransform = new CompositeTransform()
        };
        var stack = new StackPanel { Spacing = 5, HorizontalAlignment = Horizontal.Center, VerticalAlignment = Vertical.Center };
        var source = FindImage(tile)?.Source;
        UIElement icon;
        if (source != null)
            icon = new Image { Width = 35, Height = 35, Source = source };
        else
            icon = new FontIcon { Glyph = "\uECAA", FontSize = 27, Opacity = .8, Width = 35, Height = 35, HorizontalAlignment = Horizontal.Center };
        stack.Children.Add(icon);
        var name = Text(entry.Name, 12);
        name.Width = 73;
        name.TextAlignment = TextAlignment.Center;
        stack.Children.Add(name);
        result.Child = stack;
        return result;
    }

    static Image? FindImage(DependencyObject node)
    {
        int count = VisualTreeHelper.GetChildrenCount(node);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(node, i);
            if (child is Image image && image.Source != null) return image;
            var nested = FindImage(child);
            if (nested != null) return nested;
        }
        return null;
    }

    // ---------- 拖动中：跟手、跨组悬停、组内避让、自动滚动 ----------

    void UpdateDragPosition(Point rootPoint)
    {
        if (dragPhase != DragPhase.Dragging || ghost == null || tileGrid == null || dragTile == null) return;
        lastRootPoint = rootPoint;
        var layerPoint = root.TransformToVisual(dragLayer).TransformPoint(rootPoint);
        Canvas.SetLeft(ghost, layerPoint.X - grabOffset.X);
        Canvas.SetTop(ghost, layerPoint.Y - grabOffset.Y);

        var prevHover = hoverGroupIndex;
        int? hover = FindHoverGroup(rootPoint);
        if (hover != prevHover)
        {
            if (prevHover is int oldGi) RestoreTab(oldGi);
            hoverGroupIndex = hover;
            if (hover is int newGi) HighlightTab(newGi);
        }

        if (hover != null)
        {
            if (dropSlot != null) dropSlot.Visibility = Visibility.Collapsed;
            if (prevHover != hover) AnimatePreview();
        }
        else if (tiles.Count > 0)
        {
            var centerRoot = new Point(
                rootPoint.X + TileWidth / 2.0 - grabOffset.X,
                rootPoint.Y + TileHeight / 2.0 - grabOffset.Y);
            var centerGrid = root.TransformToVisual(tileGrid).TransformPoint(centerRoot);
            double cellW = tileGrid.ActualWidth / ReorderMath.Columns;
            double cellH = TileHeight + TileGap;
            int next = ReorderMath.HitTestSlot(centerGrid.X, centerGrid.Y, cellW, cellH, tiles.Count, dragTargetIndex);
            bool targetChanged = next != dragTargetIndex;
            if (targetChanged) dragTargetIndex = next;
            UpdateDropSlot();
            if (targetChanged || prevHover != null) AnimatePreview();
        }
        UpdateEdgeScroll();
    }

    int? FindHoverGroup(Point rootPoint)
    {
        foreach (var (tab, groupIndex) in groupTabs)
        {
            if (groupIndex == dragGroup) continue;
            if (tab.ActualWidth <= 0 || tab.ActualHeight <= 0) continue;
            var topLeft = tab.TransformToVisual(root).TransformPoint(new Point(0, 0));
            if (rootPoint.X >= topLeft.X && rootPoint.X <= topLeft.X + tab.ActualWidth
                && rootPoint.Y >= topLeft.Y - 4 && rootPoint.Y <= topLeft.Y + tab.ActualHeight + 4)
                return groupIndex;
        }
        return null;
    }

    void HighlightTab(int groupIndex)
    {
        foreach (var (tab, index) in groupTabs)
        {
            if (index != groupIndex) continue;
            tab.BorderThickness = new Thickness(1.5);
            tab.BorderBrush = new SolidColorBrush(Color.FromArgb(200, 14, 169, 146));
            tab.Background = new SolidColorBrush(Color.FromArgb(96, 14, 169, 146));
        }
    }

    void RestoreTab(int groupIndex)
    {
        foreach (var (tab, index) in groupTabs)
        {
            if (index != groupIndex) continue;
            tab.BorderThickness = new Thickness(0);
            tab.BorderBrush = null;
            tab.Background = tabBaseBackgrounds.TryGetValue(tab, out var brush)
                ? brush : new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        }
    }

    void ClearHover()
    {
        if (hoverGroupIndex is not int gi) return;
        hoverGroupIndex = null;
        RestoreTab(gi);
    }

    void UpdateDropSlot()
    {
        if (dropSlot == null || tileGrid == null || tiles.Count == 0) return;
        int target = Math.Clamp(dragTargetIndex, 0, tiles.Count - 1);
        Grid.SetRow(dropSlot, target / ReorderMath.Columns);
        Grid.SetColumn(dropSlot, target % ReorderMath.Columns);
        dropSlot.Visibility = Visibility.Visible;
    }

    void AnimatePreview()
    {
        if (tileGrid == null || tiles.Count == 0) return;
        double cellW = tileGrid.ActualWidth / ReorderMath.Columns;
        if (cellW <= 0) return;
        double cellH = TileHeight + TileGap;
        bool hovering = hoverGroupIndex != null;
        for (int i = 0; i < tiles.Count; i++)
        {
            var tile = tiles[i];
            if (tile == dragTile) continue;
            if (TransformOf(tile) is not CompositeTransform transform) continue;
            int visual = hovering ? i : ReorderMath.VisualIndex(i, dragFromIndex, dragTargetIndex);
            var (ox, oy) = ReorderMath.SlotPosition(i, cellW, cellH, TileWidth, TileHeight);
            var (vx, vy) = ReorderMath.SlotPosition(visual, cellW, cellH, TileWidth, TileHeight);
            BeginAnimation(tile, StoryboardFor(transform, PreviewMs, ("TranslateX", vx - ox), ("TranslateY", vy - oy)));
        }
    }

    void UpdateEdgeScroll()
    {
        if (dragPhase != DragPhase.Dragging || EdgeDelta() == 0)
        {
            StopEdgeScroll();
            return;
        }
        var timer = EnsureEdgeTimer();
        if (!timer.IsRunning) timer.Start();
    }

    double EdgeDelta()
    {
        if (hoverGroupIndex != null) return 0;
        if (tileScroll == null || tileScroll.ScrollableHeight <= 0) return 0;
        var point = root.TransformToVisual(tileScroll).TransformPoint(lastRootPoint);
        return ReorderMath.AutoScrollDelta(point.Y, tileScroll.ViewportHeight);
    }

    void EdgeTimerTick(DispatcherQueueTimer timer, object args)
    {
        if (dragPhase != DragPhase.Dragging || tileScroll == null)
        {
            StopEdgeScroll();
            return;
        }
        double delta = EdgeDelta();
        if (delta == 0)
        {
            StopEdgeScroll();
            return;
        }
        double current = tileScroll.VerticalOffset;
        double next = Math.Clamp(current + delta, 0, tileScroll.ScrollableHeight);
        if (Math.Abs(next - current) < 0.01) return;
        tileScroll.ChangeView(null, next, null, true);
        if (dragPhase == DragPhase.Dragging) UpdateDragPosition(lastRootPoint);
    }

    DispatcherQueueTimer EnsureHoldTimer()
    {
        if (holdTimer == null)
        {
            holdTimer = root.DispatcherQueue.CreateTimer();
            holdTimer.IsRepeating = false;
            holdTimer.Tick += HoldTimerTick;
        }
        return holdTimer;
    }

    DispatcherQueueTimer EnsureEdgeTimer()
    {
        if (edgeTimer == null)
        {
            edgeTimer = root.DispatcherQueue.CreateTimer();
            edgeTimer.IsRepeating = true;
            edgeTimer.Interval = TimeSpan.FromMilliseconds(16);
            edgeTimer.Tick += EdgeTimerTick;
        }
        return edgeTimer;
    }

    void StopHoldTimer() => holdTimer?.Stop();
    void StopEdgeScroll() => edgeTimer?.Stop();

    // ---------- 松手落位 ----------

    void FinishDrag(Point rootPoint)
    {
        if (dragPhase != DragPhase.Dragging || dragTile == null || dragEntry == null) return;
        if (ghost == null || ghostTransform == null || tileGrid == null)
        {
            CancelDragImmediate();
            return;
        }
        UpdateDragPosition(rootPoint);
        StopEdgeScroll();
        StopHoldTimer();

        var tile = dragTile;
        var entry = dragEntry;
        var groupIndex = dragGroup;
        var fromIndex = dragFromIndex;
        var gen = ++dragGeneration;
        dragPhase = DragPhase.Settling;
        if (pointerCaptured)
        {
            pointerCaptured = false;
            root.ReleasePointerCaptures();
        }
        ClearSuppressedClickLater(tile);

        if (hoverGroupIndex is int destGroup && destGroup != groupIndex && destGroup >= 0 && destGroup < library.Groups.Count)
        {
            dragPhase = DragPhase.None;
            ClearHover();
            RemoveGhost();
            if (dropSlot != null) dropSlot.Visibility = Visibility.Collapsed;
            ResetAllTileVisuals();
            ClearDragFields();
            try
            {
                library.Move(entry.Id, destGroup, int.MaxValue);
                Home(edit, $"已将「{entry.Name}」移到「{library.Groups[destGroup].Name}」");
            }
            catch (Exception ex) { Home(edit, ex.Message); }
            return;
        }

        int target = Math.Clamp(dragTargetIndex, 0, Math.Max(0, tiles.Count - 1));
        double cellW = tileGrid.ActualWidth / ReorderMath.Columns;
        double cellH = TileHeight + TileGap;
        var (sx, sy) = ReorderMath.SlotPosition(target, cellW, cellH, TileWidth, TileHeight);
        var slotLayer = tileGrid.TransformToVisual(dragLayer).TransformPoint(new Point(sx, sy));
        double dx = slotLayer.X - Canvas.GetLeft(ghost);
        double dy = slotLayer.Y - Canvas.GetTop(ghost);
        // 缩放从抬起状态平滑收回到 1.0；平移不设置 From，从当前值出发。
        StopAnimations(ghost);
        ghostTransform.ScaleX = LiftScale;
        ghostTransform.ScaleY = LiftScale;
        ghostTransform.TranslateX = 0;
        ghostTransform.TranslateY = 0;
        var slide = StoryboardFor(ghostTransform, SettleMs,
            ("TranslateX", dx), ("TranslateY", dy), ("ScaleX", 1.0), ("ScaleY", 1.0));
        slide.Completed += (_, _) => CompleteDrop(gen, tile, entry, groupIndex, fromIndex, target);
        BeginAnimation(ghost, slide);
    }

    void CompleteDrop(int gen, Button tile, Entry entry, int groupIndex, int fromIndex, int targetIndex)
    {
        if (gen != dragGeneration) return;
        dragGeneration++;
        dragPhase = DragPhase.None;
        ClearHover();
        RemoveGhost();
        if (dropSlot != null) dropSlot.Visibility = Visibility.Collapsed;
        ResetAllTileVisuals();
        ClearDragFields();

        if (targetIndex == fromIndex || targetIndex < 0 || targetIndex >= tiles.Count) return;
        try { library.Move(entry.Id, groupIndex, targetIndex); }
        catch (Exception ex)
        {
            Home(edit, ex.Message);
            return;
        }
        ApplyOrderInPlace(fromIndex, targetIndex);
    }

    // 原位提交：不重建界面，不重载图标，不改变滚动位置。
    void ApplyOrderInPlace(int fromIndex, int targetIndex)
    {
        if (tiles.Count == 0) return;
        var old = tiles.ToArray();
        var reordered = new Button[old.Length];
        for (int i = 0; i < old.Length; i++)
        {
            int visual = i == fromIndex ? targetIndex : ReorderMath.VisualIndex(i, fromIndex, targetIndex);
            if (visual < 0 || visual >= old.Length) visual = i;
            reordered[visual] = old[i];
        }
        tiles.Clear();
        tiles.AddRange(reordered);
        for (int i = 0; i < tiles.Count; i++)
        {
            var tile = tiles[i];
            Grid.SetRow(tile, i / ReorderMath.Columns);
            Grid.SetColumn(tile, i % ReorderMath.Columns);
            if (tile.Tag is Entry item) tile.ContextFlyout = EntryMenu(item, i);
        }
        if (edit && undoButton != null) undoButton.IsEnabled = library.CanUndo;
        if (moreButton != null) moreButton.Flyout = Options();
    }

    void ClearDragFields()
    {
        dragTile = null;
        dragEntry = null;
        dragGroup = 0;
        dragFromIndex = -1;
        dragTargetIndex = 0;
        hoverGroupIndex = null;
        pendingTile = null;
        pendingPointer = null;
        pointerId = 0;
        pointerCaptured = false;
        switchingCapture = false;
    }

    internal void CancelDragImmediate()
    {
        var phase = dragPhase;
        var oldTile = pendingTile ?? dragTile;
        StopHoldTimer();
        StopEdgeScroll();
        dragGeneration++;
        dragPhase = DragPhase.None;
        if (pointerCaptured)
        {
            pointerCaptured = false;
            root.ReleasePointerCaptures();
        }
        ClearHover();
        bool hadDrag = phase is DragPhase.Dragging or DragPhase.Settling;
        // 先断开字段再清理，避免清理过程中的捕获事件再次进入。
        ClearDragFields();
        RemoveGhost();
        if (dropSlot != null) dropSlot.Visibility = Visibility.Collapsed;
        if (hadDrag || oldTile != null) ResetAllTileVisuals();
        if (oldTile != null) ClearSuppressedClickLater(oldTile);
    }

    // ---------- 视觉状态与动画工具 ----------

    void ResetAllTileVisuals()
    {
        foreach (var tile in tiles) ResetTileVisual(tile);
    }

    void ResetTileVisual(Button tile)
    {
        StopAnimations(tile);
        if (TransformOf(tile) is CompositeTransform transform)
        {
            transform.TranslateX = 0;
            transform.TranslateY = 0;
            transform.ScaleX = 1;
            transform.ScaleY = 1;
        }
        tile.Opacity = 1;
    }

    void RemoveGhost()
    {
        if (ghost == null) return;
        StopAnimations(ghost);
        dragLayer.Children.Remove(ghost);
        ghost = null;
        ghostTransform = null;
    }

    void ClearSuppressedClickLater(Button tile)
    {
        root.DispatcherQueue.TryEnqueue(() =>
        {
            if (suppressClickTile == tile) suppressClickTile = null;
        });
    }

    void AnimateScale(FrameworkElement element, double scale, double ms)
    {
        if (TransformOf(element) is not CompositeTransform transform) return;
        BeginAnimation(element, StoryboardFor(transform, ms, ("ScaleX", scale), ("ScaleY", scale)));
    }

    static Storyboard StoryboardFor(CompositeTransform transform, double ms, params (string Property, double To)[] values)
    {
        var storyboard = new Storyboard();
        foreach (var (property, to) in values)
        {
            var animation = new DoubleAnimation
            {
                To = to,
                Duration = new Duration(TimeSpan.FromMilliseconds(ms)),
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };
            Storyboard.SetTarget(animation, transform);
            Storyboard.SetTargetProperty(animation, property);
            storyboard.Children.Add(animation);
        }
        return storyboard;
    }

    // 同一元素的新动画直接叠加，不手动停止旧动画，以便无 From 时从当前值平滑重定向。
    void BeginAnimation(FrameworkElement key, Storyboard storyboard)
    {
        if (!animations.TryGetValue(key, out var list)) animations[key] = list = [];
        list.Add(storyboard);
        storyboard.Begin();
    }

    void StopAnimations(FrameworkElement key)
    {
        if (!animations.Remove(key, out var list)) return;
        foreach (var storyboard in list)
        {
            try { storyboard.Stop(); }
            catch { }
        }
    }

    void ClearAllAnimations()
    {
        foreach (var list in animations.Values)
            foreach (var storyboard in list)
            {
                try { storyboard.Stop(); }
                catch { }
            }
        animations.Clear();
    }

#if YIGE_SMOKE
    internal bool TestBeginDrag(int index, double rootX, double rootY)
    {
        if (dragPhase != DragPhase.None || index < 0 || index >= tiles.Count) return false;
        var tile = tiles[index];
        if (tile.Tag is not Entry) return false;
        pendingTile = tile;
        pendingPointer = null;
        pointerId = 0;
        grabOffset = new Point(TileWidth / 2.0, TileHeight / 2.0);
        pressRootPoint = lastRootPoint = new Point(rootX, rootY);
        dragPhase = DragPhase.Pending;
        return ActivateDrag(lastRootPoint);
    }

    internal void TestMoveDrag(double rootX, double rootY)
    {
        if (dragPhase == DragPhase.Dragging) UpdateDragPosition(new Point(rootX, rootY));
    }

    internal void TestDropDrag()
    {
        if (dragPhase == DragPhase.Dragging) FinishDrag(lastRootPoint);
    }

    internal void TestCancelDrag() => CancelDragImmediate();
#endif
}
