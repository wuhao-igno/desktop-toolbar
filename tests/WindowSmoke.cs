using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using System.Runtime.InteropServices;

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
            Home(true);
            await Task.Delay(100);
            Home();
            await Task.Delay(100);
            Launch(Items[0],tiles[0]);
            var launched=Path.Combine(AppContext.BaseDirectory,"launched.txt");
            await Until(()=>File.Exists(launched),"从独立副本启动");
            var result=File.ReadAllText(launched);
            if(result!="ok")throw new Exception(result);
            if(visible || new Library(Program.Data).Groups[0].Items.Count!=1)throw new Exception("收起或重新读取失败");
            File.WriteAllText(file,"原生窗口验收通过：打开候选、应用库搜索、预览去重、独立副本、整理、启动、收起、重新读取。");
        }
        catch(Exception e)
        {
            File.WriteAllText(Path.Combine(Environment.GetEnvironmentVariable("YIGE_SMOKE_REPORT")!),e.ToString());
            Environment.ExitCode=1;
        }
        finally {Quit();}
    }
}
