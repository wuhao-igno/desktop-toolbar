using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using System.Runtime.InteropServices;
using Windows.Foundation;

namespace Yige;

// 仅在隔离构建中编译，不通过真实鼠标和键盘发出操作。
internal sealed partial class PanelWindow
{
    internal async void Smoke()
    {
        var file=Path.Combine(AppContext.BaseDirectory,"pass.txt");
        try
        {
            static async Task Until(Func<bool> test,string step)
            {
                for(int i=0;i<200;i++){if(test())return;await Task.Delay(50);}
                throw new Exception(step+" 超时");
            }
            anchor=(new Native.Rect{Left=-18000,Top=-18000,Right=-14000,Bottom=-14000},-15000,1);
            visible=true;
            Home();
            AppWindow.Show(false);
            await Task.Delay(150);
            Pick(0);
            await Until(()=>pins!=null,"打开任务栏候选");
            Pick(1);
            await Until(()=>all!=null,"打开应用库");
            filter.Text="不存在的测试应用 Yige-SMOKE";
            await Task.Delay(100);
            if(results.Children.OfType<CheckBox>().Any())throw new Exception("搜索未过滤");
            var copy=Path.Combine(AppContext.BaseDirectory,"YigeProbe.exe");
            File.Copy(Environment.ProcessPath!,copy,true);
            var link=Path.Combine(Program.Data,"测试入口.lnk");
            dynamic shell=Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell",true)!)!;
            dynamic shortcut=shell.CreateShortcut(link);
            shortcut.TargetPath=copy;
            shortcut.Arguments="--child";
            shortcut.WorkingDirectory=AppContext.BaseDirectory;
            shortcut.Save();
            Marshal.ReleaseComObject(shortcut);
            Marshal.ReleaseComObject(shell);
            await Preview([link,link,Path.Combine(Program.Data,"错误.txt")]);
            if(checks.Count!=1)throw new Exception("混合导入去重失败");
            Save();
            await Until(()=>!busy,"保存入口");
            if(Items.Count!=1 || tiles.Count!=1)throw new Exception("主面板未显示新入口 "+notice.Text);
            File.Delete(link);
            // 预设页与常用页共用 SizeHome()，切换时高度和位置必须完全一致；这里不触发真实预设执行。
            Home();
            await Task.Delay(50);
            var (yp, hp) = (AppWindow.Position.Y, AppWindow.Size.Height);
            inPresets = true; Home();
            await Task.Delay(80);
            if (!inPresets || edit) throw new Exception("预设模式状态错误");
            if (tiles.Count != PresetRegistry.All.Count) throw new Exception($"预设卡片未渲染：{tiles.Count}");
            if (AppWindow.Size.Height != hp || AppWindow.Position.Y != yp)
                throw new Exception($"切到预设后高度或位置变化：({yp},{hp}) -> ({AppWindow.Position.Y},{AppWindow.Size.Height})");
            inPresets = false; group = 0; Home();
            await Task.Delay(80);
            if (AppWindow.Size.Height != hp || AppWindow.Position.Y != yp)
                throw new Exception($"切回常用后高度或位置变化：({yp},{hp}) -> ({AppWindow.Position.Y},{AppWindow.Size.Height})");
            library.Add(1, Enumerable.Range(0, 11).Select(i => new Entry($"smoke-{i}", $"测试{i}", "exe", copy, $"smoke-key-{i}")));
            group = 0; Home();
            await Task.Delay(50);
            var (y0, h0) = (AppWindow.Position.Y, AppWindow.Size.Height);
            group = 1; Home();
            await Task.Delay(50);
            var (y1, h1) = (AppWindow.Position.Y, AppWindow.Size.Height);
            group = 2; Home();
            await Task.Delay(50);
            var (y2, h2) = (AppWindow.Position.Y, AppWindow.Size.Height);
            if (h0 != 92 + 252 || h0 != h1 || h1 != h2 || y0 != y1 || y1 != y2)
                throw new Exception($"切分组后高度或位置变化：({y0},{h0}) -> ({y1},{h1}) -> ({y2},{h2})");
            library.Undo();
            group = 0;
            Home(true);
            await Task.Delay(100);
            Home();
            await Task.Delay(100);
            // 原生排序验收：在隔离构建中直接驱动排序引擎，覆盖原位重排、取消与跨组投放。
            var extra = Enumerable.Range(0, 5)
                .Select(i => new Entry($"reorder-{i}", $"排序{i}", "exe", copy, $"reorder-key-{i}"))
                .ToArray();
            library.Add(0, extra);
            group = 0;
            Home();
            await Task.Delay(150);
            if (Items.Count != 6 || tiles.Count != 6) throw new Exception($"排序测试数据未显示：{Items.Count}/{tiles.Count}");
            var expectedHeight = 92 + Placement.HomeArea(library.Groups.Select(g => g.Items.Count));
            var heightBefore = AppWindow.Size.Height;
            var yBefore = AppWindow.Position.Y;
            if (heightBefore != expectedHeight) throw new Exception($"排序前高度异常：{heightBefore}，期望 {expectedHeight}");
            Point SlotCenter(int index)
            {
                if (tileGrid == null) throw new Exception("排序网格未创建");
                double cellW = tileGrid.ActualWidth / ReorderMath.Columns;
                double cellH = 79 + 4;
                var (sx, sy) = ReorderMath.SlotPosition(index, cellW, cellH, 77, 79);
                return tileGrid.TransformToVisual(root).TransformPoint(new Point(sx + 38.5, sy + 39.5));
            }
            bool TransformsReset()
            {
                if (dragLayer.Children.Count != 0) return false;
                if (dropSlot == null || dropSlot.Visibility != Visibility.Collapsed) return false;
                return tiles.All(t => t.Opacity == 1 && t.RenderTransform is CompositeTransform tr
                    && tr.TranslateX == 0 && tr.TranslateY == 0 && tr.ScaleX == 1 && tr.ScaleY == 1);
            }
            var originalIds = Items.Select(e => e.Id).ToArray();
            var start = SlotCenter(0);
            var targetPoint = SlotCenter(3);
            if (!TestBeginDrag(0, start.X, start.Y)) throw new Exception("未能激活排序拖拽");
            TestMoveDrag(targetPoint.X, targetPoint.Y);
            if (dragTargetIndex != 3) throw new Exception($"拖拽落点计算错误：{dragTargetIndex}");
            if (dragTile == null || dragTile.Opacity != 0) throw new Exception("拖拽时原图标应隐藏");
            TestDropDrag();
            await Until(() => !isSettling, "同组排序落位动画");
            var expectedIds = new[] { originalIds[1], originalIds[2], originalIds[3], originalIds[0], originalIds[4], originalIds[5] };
            if (!Items.Select(e => e.Id).SequenceEqual(expectedIds)) throw new Exception("原位重排后模型顺序错误");
            if (!tiles.Select(t => ((Entry)t.Tag!).Id).SequenceEqual(expectedIds)) throw new Exception("原位重排后图标列表顺序错误");
            for (int i = 0; i < tiles.Count; i++)
            {
                if (Grid.GetRow(tiles[i]) != i / 5 || Grid.GetColumn(tiles[i]) != i % 5)
                    throw new Exception($"第 {i} 个图标网格位置错误：({Grid.GetRow(tiles[i])},{Grid.GetColumn(tiles[i])})");
            }
            var persisted = new Library(Program.Data).Groups[0].Items.Select(e => e.Id).ToArray();
            if (!persisted.SequenceEqual(expectedIds)) throw new Exception("原位重排后持久化顺序错误");
            if (!TransformsReset()) throw new Exception("落位后视觉状态未复位");
            if (AppWindow.Size.Height != heightBefore || AppWindow.Position.Y != yBefore)
                throw new Exception($"排序后窗口高度或位置变化：({heightBefore}) -> ({AppWindow.Size.Height})");
            // 取消拖拽不改顺序。
            start = SlotCenter(0);
            targetPoint = SlotCenter(5);
            if (!TestBeginDrag(0, start.X, start.Y)) throw new Exception("未能再次激活排序拖拽");
            TestMoveDrag(targetPoint.X, targetPoint.Y);
            TestCancelDrag();
            await Task.Delay(60);
            if (!Items.Select(e => e.Id).SequenceEqual(expectedIds)) throw new Exception("取消拖拽不应修改顺序");
            if (!tiles.Select(t => ((Entry)t.Tag!).Id).SequenceEqual(expectedIds)) throw new Exception("取消拖拽不应修改图标顺序");
            if (!TransformsReset()) throw new Exception("取消拖拽后视觉状态未复位");
            // 跨组投放：把第一个图标拖到「开发」标签。
            var movingId = Items[0].Id;
            var tab = groupTabs.First(t => t.GroupIndex == 1).Tab;
            var tabCenter = tab.TransformToVisual(root).TransformPoint(new Point(tab.ActualWidth / 2, tab.ActualHeight / 2));
            start = SlotCenter(0);
            if (!TestBeginDrag(0, start.X, start.Y)) throw new Exception("未能激活跨组拖拽");
            TestMoveDrag(tabCenter.X, tabCenter.Y);
            if (hoverGroupIndex != 1) throw new Exception($"跨组悬停未命中：{hoverGroupIndex}");
            if (dropSlot!.Visibility != Visibility.Collapsed) throw new Exception("悬停分组时占位槽应隐藏");
            TestDropDrag();
            await Task.Delay(120);
            if (Items.Any(e => e.Id == movingId)) throw new Exception("跨组投放后当前组仍包含该图标");
            var reloaded = new Library(Program.Data);
            if (reloaded.Groups[1].Items.LastOrDefault()?.Id != movingId) throw new Exception("跨组投放未持久化到目标分组末尾");
            if (reloaded.Groups[0].Items.Count != 5) throw new Exception($"跨组投放后原分组数量错误：{reloaded.Groups[0].Items.Count}");
            foreach (var e in extra) library.Remove(e.Id);
            group = 0;
            Home();
            await Task.Delay(100);
            if (Items.Count != 1 || tiles.Count != 1) throw new Exception("排序测试清理失败");
            Launch(Items[0],tiles[0]);
            var launched=Path.Combine(AppContext.BaseDirectory,"launched.txt");
            await Until(()=>File.Exists(launched),"从独立副本启动");
            var result=File.ReadAllText(launched);
            if(result!="ok")throw new Exception(result);
            if(visible || new Library(Program.Data).Groups[0].Items.Count!=1)throw new Exception("收起或重新读取失败");
            File.WriteAllText(file,"原生窗口验收通过：打开候选、应用库搜索、预览去重、独立副本、预设页高度、整理、原位排序、取消排序、跨组投放、启动、收起、重新读取。");
        }
        catch(Exception e)
        {
            File.WriteAllText(Path.Combine(Environment.GetEnvironmentVariable("YIGE_SMOKE_REPORT")!),e.ToString());
            Environment.ExitCode=1;
        }
        finally {Quit();}
    }
}
