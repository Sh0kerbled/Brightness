// csc /main:Test /out:Test.exe /r:System.Management.dll /r:Accessibility.dll Test.cs Brightness.cs && Test.exe
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

static class Test
{
    static void Check(bool ok, string what) { if (!ok) throw new Exception("FAIL: " + what); }

    static double Contrast(Color a, Color b)
    {
        double x = Luminance(a), y = Luminance(b);
        return (Math.Max(x, y) + 0.05) / (Math.Min(x, y) + 0.05);
    }

    static double Luminance(Color c)
    {
        Func<int, double> linear = v => v <= 10 ? v / 255.0 / 12.92 : Math.Pow((v / 255.0 + 0.055) / 1.055, 2.4);
        return 0.2126 * linear(c.R) + 0.7152 * linear(c.G) + 0.0722 * linear(c.B);
    }

    static void Main()
    {
        for (int p = 0; p <= 100; p++) Check(Displays.ToPercent(Displays.FromPercent(p, 0, 100), 0, 100) == p, "percent " + p);
        Check(Displays.FromPercent(0, 20, 220) == 20 && Displays.FromPercent(100, 20, 220) == 220, "range");
        Check(Displays.ToPercent(250, 20, 220) == 100, "clamp");
        Check(Displays.DeviceId(@"DISPLAY\DEL40F4\5&1a2b&0&UID4352_0")
           == Displays.DeviceId(@"\\?\DISPLAY#DEL40F4#5&1a2b&0&UID4352#{e6f07b5f-ee97-4a90-b076-33f57bf4eaa7}"), "ids");

        Check(MonitorRow.ValueAt(10, 10, 190, -80) == -80 && MonitorRow.ValueAt(190, 10, 190, -80) == 100, "slider ends");
        Check(MonitorRow.ValueAt(-50, 10, 190, -80) == -80 && MonitorRow.ValueAt(500, 10, 190, -80) == 100, "slider clamp");
        Check(MonitorRow.ValueAt(92, 10, 190, -80) == 0 && MonitorRow.ValueAt(93, 10, 190, -80) == 3, "slider snaps to zero");
        Check(MonitorRow.ValueAt(2, 0, 100, 0) == 2, "no snap without dimming");

        // Текст на стекле читается над любым фоном, полоса ползунка видна.
        foreach (bool light in new[] { false, true })
        {
            var gains = Glass.Gains(light);
            var back = light ? Color.FromArgb(249, 249, 249) : Color.FromArgb(44, 44, 44);
            foreach (int pixel in new[] { 0x000000, 0xFFFFFF, 0x808080, 0xFF0000, 0x00FF00, 0x0000FF, 0xFFFF00, 0x00FFFF, 0xFF00FF })
            {
                var glass = Color.FromArgb(Glass.Tone(pixel, back, gains, light));
                string where = " on " + pixel.ToString("X6") + (light ? " light" : " dark");
                Check(Contrast(glass, light ? Color.FromArgb(27, 27, 27) : Color.White) >= 4.5, "text" + where);
                Check(Contrast(glass, light ? Color.FromArgb(66, 66, 66) : Color.FromArgb(218, 218, 218)) >= 4.5, "legend" + where);
                foreach (var p in Theme.Palettes.Skip(1))
                    Check(Contrast(glass, light ? p.OnLight : p.OnDark) >= 3, p.Name + where + " " + Contrast(glass, light ? p.OnLight : p.OnDark));
            }
        }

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
