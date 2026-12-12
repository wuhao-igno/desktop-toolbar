namespace Yige;

internal static class Program
{
    [STAThread]
    static void Main()
    {
        var dir = Directory.CreateTempSubdirectory("Yige-tests-").FullName;
        try
        {
            foreach (var (left, top, w, h) in new[]{ (0,0,3840,2064), (-1920,-300,1920,1032),(1920,0,1280,660) })
            foreach (int anchor in new[]{left,left+w/2,left+w})
            {
                var p=Placement.Fit(left,top,left+w,top+h,anchor,864,980,16);
                if(p.Y<top+16 || p.Y+p.Height!=top+h-16 || p.X<left+16 || p.X+p.Width>left+w-16)
                    throw new Exception("窗口越过工作区");
            }
            Console.WriteLine("工作区与多屏边界通过");
            LibraryTests.Run(Directory.CreateDirectory(Path.Combine(dir,"library")).FullName);
            ShellTests.Run(Directory.CreateDirectory(Path.Combine(dir,"shell")).FullName);
            Console.WriteLine("全部通过");
        }
        finally { Directory.Delete(dir,true); }
    }
}
