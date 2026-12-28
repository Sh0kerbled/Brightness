// csc /main:Test /out:Test.exe /r:System.Management.dll Test.cs Brightness.cs && Test.exe
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

static class Test
{
    static void Check(bool ok, string what) { if (!ok) throw new Exception("FAIL: " + what); }

    static void Main()
    {
        for (int p = 0; p <= 100; p++) Check(Displays.ToPercent(Displays.FromPercent(p, 0, 100), 0, 100) == p, "percent " + p);
        Check(Displays.FromPercent(0, 20, 220) == 20 && Displays.FromPercent(100, 20, 220) == 220, "range");
        Check(Displays.ToPercent(250, 20, 220) == 100, "clamp");
        Check(Displays.DeviceId(@"DISPLAY\DEL40F4\5&1a2b&0&UID4352_0")
           == Displays.DeviceId(@"\\?\DISPLAY#DEL40F4#5&1a2b&0&UID4352#{e6f07b5f-ee97-4a90-b076-33f57bf4eaa7}"), "ids");

        var sent = new List<int>();
        var d = new Display { Write = v => { Thread.Sleep(30); sent.Add(v); return true; } };
        var tasks = new List<Task>();
        for (int i = 1; i <= 100; i++) tasks.Add(d.Set(i));
        Task.WaitAll(tasks.ToArray());
        Check(sent[sent.Count - 1] == 100 && sent.Count < 20, "coalesce, sent " + sent.Count);

        int tries = 0;
        Check(new Display { Write = v => ++tries == 3 }.Set(5).Result, "retry");
        Check(!new Display { Write = v => false }.Set(5).Result, "failure is reported");
        Console.WriteLine("ok");
    }
}
