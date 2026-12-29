using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Linq;
using System.Management;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Win32;

class Display
{
    public string Name;
    public string Device;                  // \\.\DISPLAY1; null: экран не определён
    public int Percent;
    public Func<int, bool> Write;          // null: монитор не управляется
    public Action Close = delegate { };

    int target, written = -1;
    bool closed;

    // Монитор отвечает десятки миллисекунд, поэтому пишем в фоне и пропускаем
    // промежуточные значения: каждая задача отправляет только самое свежее.
    public Task<bool> Set(int percent)
    {
        Volatile.Write(ref target, percent);
        return Task.Run(() =>
        {
            lock (this)
            {
                int value = Volatile.Read(ref target);
                if (closed || value == written) return true;
                bool ok = Retry(() => Write(value));
                written = ok ? value : -1;
                return ok;
            }
        });
    }

    public void Dispose()
    {
        lock (this) { closed = true; Close(); }
    }

    // DDC/CI иногда теряет отдельные команды даже на исправном мониторе.
    public static bool Retry(Func<bool> action)
    {
        for (int i = 0; i < 3; i++)
        {
            try { if (action()) return true; }
            catch (ManagementException) { }
            catch (COMException) { }
            Thread.Sleep(50);
        }
        return false;
    }
}

static class Displays
{
    public static List<Display> Load()
    {
        var result = new List<Display>();
        var names = new Dictionary<string, string>();
        foreach (var m in Wmi("WmiMonitorID"))
        {
            var chars = m["UserFriendlyName"] as ushort[];
            if (chars != null)
                names[DeviceId((string)m["InstanceName"])] = new string(chars.TakeWhile(c => c != 0).Select(c => (char)c).ToArray());
        }

        // Встроенные экраны ноутбуков.
        var panels = new Dictionary<string, Display>();
        foreach (var m in Wmi("WmiMonitorBrightness"))
        {
            string instance = (string)m["InstanceName"];
            result.Add(panels[DeviceId(instance)] = new Display
            {
                Name = "Встроенный экран",
                Percent = Math.Min(100, (int)(byte)m["CurrentBrightness"]),
                Write = percent =>
                {
                    var methods = Wmi("WmiMonitorBrightnessMethods").FirstOrDefault(x => (string)x["InstanceName"] == instance);
                    if (methods == null) return false;
                    methods.InvokeMethod("WmiSetBrightness", new object[] { 1u, (byte)percent });
                    return true;
                }
            });
        }

        // Внешние мониторы.
        var handles = new List<IntPtr>();
        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr h, IntPtr dc, IntPtr rect, IntPtr data) => { handles.Add(h); return true; }, IntPtr.Zero);
        foreach (var handle in handles)
        {
            string device;
            var ids = DeviceIds(handle, out device);
            foreach (var id in ids.Where(panels.ContainsKey)) panels[id].Device = device;
            uint count;
            if (!GetNumberOfPhysicalMonitorsFromHMONITOR(handle, out count) || count == 0) continue;
            var physical = new PHYSICAL_MONITOR[count];
            if (!GetPhysicalMonitorsFromHMONITOR(handle, count, physical)) continue;

            for (int i = 0; i < physical.Length; i++)
            {
                IntPtr monitor = physical[i].Handle;
                uint min = 0, now = 0, max = 0;
                bool ok = Display.Retry(() => GetMonitorBrightness(monitor, out min, out now, out max)) && max > min;
                if (!ok && ids.Any(panels.ContainsKey))   // это матрица ноутбука, она уже в списке
                {
                    DestroyPhysicalMonitor(monitor);
                    continue;
                }

                string name;
                if (i >= ids.Count || !names.TryGetValue(ids[i], out name) || name == "") name = physical[i].Description;
                var display = new Display { Name = name, Device = device, Close = () => DestroyPhysicalMonitor(monitor) };
                if (ok)
                {
                    display.Percent = ToPercent(now, min, max);
                    display.Write = percent => SetMonitorBrightness(monitor, FromPercent(percent, min, max));
                }
                result.Add(display);
            }
        }
        return result;
    }

    public static int ToPercent(uint value, uint min, uint max)
    {
        value = Math.Max(min, Math.Min(max, value));
        return (int)Math.Round((value - min) * 100.0 / (max - min));
    }

    public static uint FromPercent(int percent, uint min, uint max)
    {
        return min + (uint)Math.Round((max - min) * percent / 100.0);
    }

    // WMI:   DISPLAY\DEL40F4\5&1a2b&0&UID4352_0
    // Win32: \\?\DISPLAY#DEL40F4#5&1a2b&0&UID4352#{guid}
    public static string DeviceId(string s)
    {
        s = s.ToUpperInvariant();
        if (!s.StartsWith(@"\\?\")) return s.Substring(0, s.LastIndexOf('_'));
        return string.Join(@"\", s.Substring(4).Split(new[] { '#' }).Take(3));
    }

    static List<string> DeviceIds(IntPtr monitor, out string screen)
    {
        screen = null;
        var ids = new List<string>();
        var info = new MONITORINFOEX { Size = Marshal.SizeOf(typeof(MONITORINFOEX)) };
        if (!GetMonitorInfo(monitor, ref info)) return ids;
        screen = info.Device;
        var device = new DISPLAY_DEVICE { Size = Marshal.SizeOf(typeof(DISPLAY_DEVICE)) };
        for (uint i = 0; EnumDisplayDevices(info.Device, i, ref device, 1 /* EDD_GET_DEVICE_INTERFACE_NAME */); i++)
            if ((device.StateFlags & 1 /* ACTIVE */) != 0 && device.DeviceID.StartsWith(@"\\?\"))
                ids.Add(DeviceId(device.DeviceID));
        return ids;
    }

    static List<ManagementObject> Wmi(string className)
    {
        var list = new List<ManagementObject>();
        try
        {
            using (var search = new ManagementObjectSearcher(@"root\wmi", "SELECT * FROM " + className + " WHERE Active = TRUE"))
                foreach (ManagementObject m in search.Get()) list.Add(m);
        }
        catch (ManagementException) { }    // на ПК без встроенного экрана: «не поддерживается»
        return list;
    }

    delegate bool MonitorEnumProc(IntPtr monitor, IntPtr dc, IntPtr rect, IntPtr data);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode, Pack = 1)]
    struct PHYSICAL_MONITOR
    {
        public IntPtr Handle;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Description;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct MONITORINFOEX
    {
        public int Size, Left, Top, Right, Bottom, WorkLeft, WorkTop, WorkRight, WorkBottom, Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Device;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct DISPLAY_DEVICE
    {
        public int Size;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string DeviceName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceString;
        public int StateFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceID;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceKey;
    }

    [DllImport("user32.dll")] static extern bool EnumDisplayMonitors(IntPtr dc, IntPtr clip, MonitorEnumProc proc, IntPtr data);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool GetMonitorInfo(IntPtr monitor, ref MONITORINFOEX info);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool EnumDisplayDevices(string device, uint index, ref DISPLAY_DEVICE result, uint flags);
    [DllImport("dxva2.dll")] static extern bool GetNumberOfPhysicalMonitorsFromHMONITOR(IntPtr monitor, out uint count);
    [DllImport("dxva2.dll")] static extern bool GetPhysicalMonitorsFromHMONITOR(IntPtr monitor, uint count, [Out] PHYSICAL_MONITOR[] result);
    [DllImport("dxva2.dll")] static extern bool DestroyPhysicalMonitor(IntPtr monitor);
    [DllImport("dxva2.dll")] static extern bool GetMonitorBrightness(IntPtr monitor, out uint min, out uint now, out uint max);
    [DllImport("dxva2.dll")] static extern bool SetMonitorBrightness(IntPtr monitor, uint value);
}

// Подсветка ниже своего минимума не опускается, поэтому дальше темним чёрным слоем поверх экрана.
// shortcut: курсор, меню «Пуск» и игры в эксклюзивном полном экране слой не накрывает; если это мешает, нужен Magnification API (но он темнит все мониторы сразу)
class Dimmer : Form
{
    public const int Max = 80;             // больше нельзя: на экране уже ничего не разобрать
    public int Percent;

    readonly string device;
    readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer { Interval = 500 };

    public Dimmer(string device)
    {
        this.device = device;
        AutoScaleMode = AutoScaleMode.None;
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        ShowInTaskbar = false;
        BackColor = Color.Black;
        timer.Tick += delegate { Place(); };   // панель задач и другие окна «поверх всех» вылезают над слоем
    }

    public void Set(int percent)
    {
        Percent = percent;
        Opacity = percent / 100.0;
        timer.Enabled = percent > 0;
        Place();
    }

    void Place()
    {
        var screen = Screen.AllScreens.FirstOrDefault(s => s.DeviceName == device);
        if (screen != null) Bounds = screen.Bounds;
        Visible = Percent > 0 && screen != null;   // монитор отключили: не темнить соседний
        if (Visible) SetWindowPos(Handle, new IntPtr(-1) /* TOPMOST */, 0, 0, 0, 0, 0x13 /* NOSIZE | NOMOVE | NOACTIVATE */);
    }

    protected override bool ShowWithoutActivation { get { return true; } }

    protected override CreateParams CreateParams
    {
        get
        {
            var p = base.CreateParams;
            p.ExStyle |= 0x80000 | 0x20 | 0x80 | 0x8000000;   // LAYERED | TRANSPARENT (клики насквозь) | TOOLWINDOW | NOACTIVATE
            return p;
        }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        SetWindowDisplayAffinity(Handle, 0x11 /* EXCLUDEFROMCAPTURE */);   // чтобы скриншоты не выходили тёмными
    }

    [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int width, int height, uint flags);
    [DllImport("user32.dll")] static extern bool SetWindowDisplayAffinity(IntPtr window, uint affinity);
}

class Palette
{
    public string Name;
    public Color OnDark, OnLight;          // акцент для тёмной и светлой темы
}

// Цвета панелей Windows: тема панели задач и акцент, системный или выбранный. Перечитываются при каждом открытии.
static class Theme
{
    public static Color Back, Text, Muted, Track, Thumb, Border, Hover, Accent, SystemAccent, Error;
    public static readonly float Scale;
    public static bool Animate = true, Light;

    public static readonly Palette[] Palettes =
    {
        new Palette { Name = "Как в Windows" },
        new Palette { Name = "Янтарь",  OnDark = Color.FromArgb(255, 184, 77),  OnLight = Color.FromArgb(148, 75, 0) },
        new Palette { Name = "Коралл",  OnDark = Color.FromArgb(255, 152, 136), OnLight = Color.FromArgb(178, 52, 36) },
        new Palette { Name = "Роза",    OnDark = Color.FromArgb(255, 145, 200), OnLight = Color.FromArgb(170, 40, 110) },
        new Palette { Name = "Лаванда", OnDark = Color.FromArgb(190, 170, 255), OnLight = Color.FromArgb(100, 72, 190) },
        new Palette { Name = "Мята",    OnDark = Color.FromArgb(105, 225, 185), OnLight = Color.FromArgb(0, 105, 78) },
        new Palette { Name = "Океан",   OnDark = Color.FromArgb(95, 205, 255),  OnLight = Color.FromArgb(0, 95, 150) },
    };

    // Выбор пользователя, хранится в реестре.
    const string settings = @"HKEY_CURRENT_USER\Software\Brightness";
    static int color;
    static bool glass;

    public static int ColorIndex { get { return color; } set { color = value; Registry.SetValue(settings, "Color", value); } }
    public static bool Glass { get { return glass && !SystemInformation.HighContrast; } set { glass = value; Registry.SetValue(settings, "Glass", value ? 1 : 0); } }

    static Theme()
    {
        using (var g = Graphics.FromHwnd(IntPtr.Zero)) Scale = g.DpiX / 96;
        color = Registry.GetValue(settings, "Color", 0) as int? ?? 0;
        if (color < 0 || color >= Palettes.Length) color = 0;
        glass = Equals(Registry.GetValue(settings, "Glass", 0), 1);
        Load();
    }

    public static int Px(int value) { return (int)Math.Round(value * Scale); }

    public static void Load()
    {
        bool on;
        Animate = !SystemParametersInfo(0x1042 /* GETCLIENTAREAANIMATION */, 0, out on, 0) || on;   // «Эффекты анимации» в параметрах Windows
        if (SystemInformation.HighContrast)
        {
            Back = Thumb = SystemColors.Window;
            Text = Muted = Track = Border = Error = SystemColors.WindowText;
            Hover = Accent = SystemAccent = SystemColors.Highlight;
            return;
        }
        const string windows = @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\";
        bool light = Light = Equals(Registry.GetValue(windows + @"Themes\Personalize", "SystemUsesLightTheme", 0), 1);
        Back   = light ? Color.FromArgb(249, 249, 249) : Color.FromArgb(44, 44, 44);
        Text   = light ? Color.FromArgb(27, 27, 27)    : Color.White;
        Muted  = light ? Color.FromArgb(95, 95, 95)    : Color.FromArgb(200, 200, 200);
        Track  = light ? Color.FromArgb(134, 134, 134) : Color.FromArgb(154, 154, 154);
        Thumb  = light ? Color.White                   : Color.FromArgb(69, 69, 69);
        Border = light ? Color.FromArgb(213, 213, 213) : Color.FromArgb(70, 70, 70);
        Hover  = light ? Color.FromArgb(234, 234, 234) : Color.FromArgb(61, 61, 61);
        Error  = light ? Color.FromArgb(196, 43, 28)   : Color.FromArgb(255, 153, 164);

        // Палитра акцента: 8 цветов RGBA от светлого к тёмному. Берём те же оттенки, что и сама Windows.
        var palette = Registry.GetValue(windows + @"Explorer\Accent", "AccentPalette", null) as byte[];
        int i = light ? 16 : 4;
        Accent = SystemAccent = palette != null && palette.Length >= 32 ? Color.FromArgb(palette[i], palette[i + 1], palette[i + 2])
               : light ? Color.FromArgb(0, 103, 192) : Color.FromArgb(76, 194, 255);
        if (color > 0)
        {
            Accent = AccentOf(Palettes[color]);
            Back = Mix(Back, Accent, 0.09f);
            Hover = Mix(Hover, Accent, 0.09f);
            Border = Mix(Border, Accent, 0.15f);
        }
        if (Glass)                             // фон стекла пестрее, поэтому второстепенное контрастнее
        {
            Muted = light ? Color.FromArgb(66, 66, 66) : Color.FromArgb(218, 218, 218);
            Track = light ? Color.FromArgb(100, 100, 100) : Color.FromArgb(182, 182, 182);
        }
    }

    public static Color AccentOf(Palette p) { return Light ? p.OnLight : p.OnDark; }

    static Color Mix(Color a, Color b, float k)
    {
        return Color.FromArgb((int)(a.R + (b.R - a.R) * k), (int)(a.G + (b.G - a.G) * k), (int)(a.B + (b.B - a.B) * k));
    }

    // false: Windows 10, скруглений нет
    public static bool RoundCorners(IntPtr window, bool on = true)
    {
        int corners = on ? 2 /* ROUND */ : 1 /* DONOTROUND */, border = on ? ColorTranslator.ToWin32(Border) : -2 /* COLOR_NONE */;
        if (DwmSetWindowAttribute(window, 33 /* WINDOW_CORNER_PREFERENCE */, ref corners, 4) != 0) return false;
        DwmSetWindowAttribute(window, 34 /* BORDER_COLOR */, ref border, 4);
        return true;
    }

    [DllImport("user32.dll")] static extern bool SystemParametersInfo(uint action, uint param, out bool value, uint flags);
    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);
}

// Таймер кадров: отдаёт время с прошлого кадра в миллисекундах и работает, только пока есть движение.
class Frames : System.Windows.Forms.Timer
{
    readonly Stopwatch clock = new Stopwatch();
    readonly Func<float, bool> frame;      // вернуть false, когда движение закончилось

    public Frames(Func<float, bool> frame) { this.frame = frame; Interval = 15; }

    public void Run() { if (!Enabled) { clock.Restart(); Start(); } }

    protected override void OnTick(EventArgs e)
    {
        float ms = Math.Min(40, (float)clock.Elapsed.TotalMilliseconds);   // после заминки продолжить, а не прыгнуть
        clock.Restart();
        if (!frame(ms)) Stop();
    }
}

class MenuColors : ProfessionalColorTable
{
    public override Color ToolStripDropDownBackground { get { return Theme.Back; } }
    public override Color ImageMarginGradientBegin { get { return Theme.Back; } }
    public override Color ImageMarginGradientMiddle { get { return Theme.Back; } }
    public override Color ImageMarginGradientEnd { get { return Theme.Back; } }
    public override Color MenuBorder { get { return Theme.Border; } }
    public override Color MenuItemBorder { get { return Theme.Hover; } }
    public override Color MenuItemSelected { get { return Theme.Hover; } }
    public override Color MenuItemSelectedGradientBegin { get { return Theme.Hover; } }
    public override Color MenuItemSelectedGradientEnd { get { return Theme.Hover; } }
}

class MenuRenderer : ToolStripProfessionalRenderer
{
    public MenuRenderer() : base(new MenuColors()) { RoundedEdges = false; }

    protected override void OnRenderArrow(ToolStripArrowRenderEventArgs e) { e.ArrowColor = Theme.Text; base.OnRenderArrow(e); }

    // Стандартная галочка чёрная и на тёмном меню не видна. У цветов вместо галочки кольцо вокруг кружка.
    protected override void OnRenderItemCheck(ToolStripItemImageRenderEventArgs e)
    {
        var box = e.ImageRectangle;
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        using (var pen = new Pen(Theme.Text, 1.6f * Theme.Scale))
            if (e.Item.Image != null) e.Graphics.DrawEllipse(pen, box.X + 1, box.Y + 1, box.Width - 3, box.Height - 3);
            else e.Graphics.DrawLines(pen, new[]
            {
                new PointF(box.X + box.Width * 0.2f, box.Y + box.Height * 0.55f),
                new PointF(box.X + box.Width * 0.42f, box.Y + box.Height * 0.75f),
                new PointF(box.X + box.Width * 0.82f, box.Y + box.Height * 0.28f)
            });
    }
}

// «Жидкое стекло»: размывает картинку под окном, у краёв преломляет её, как линза, и кладёт блик по кромке.
// Углы за пределами скругления — просто пиксели экрана, поэтому окно выглядит прозрачным и сглаженным.
class Glass
{
    public Bitmap Image;

    Size size;                                 // для какого окна посчитана геометрия
    int pad, stride;
    int[] red, green, blue, straight;          // откуда брать пиксель: преломлённо (по каналам, с радужной каймой) и напрямую
    float[] cover, edge, rim;                  // внутри ли стекла; близость к краю 0…1; яркость блика
    int[] last;
    Color tint;

    // Возвращает false, если под окном ничего не изменилось.
    public bool Capture(Rectangle window)
    {
        Prepare(window.Size);
        var area = Rectangle.Inflate(window, pad, pad);
        var pixels = new int[area.Width * area.Height];
        using (var shot = new Bitmap(area.Width, area.Height, PixelFormat.Format32bppRgb))
        {
            try { using (var g = Graphics.FromImage(shot)) g.CopyFromScreen(area.Location, Point.Empty, area.Size); }
            catch (Win32Exception) { return false; }   // экран заблокирован или открыт запрос UAC
            var data = shot.LockBits(new Rectangle(Point.Empty, area.Size), ImageLockMode.ReadOnly, PixelFormat.Format32bppRgb);
            Marshal.Copy(data.Scan0, pixels, 0, pixels.Length);
            shot.UnlockBits(data);
        }
        Extend(pixels, area, SystemInformation.VirtualScreen);
        if (last != null && tint == Theme.Back && Same(pixels, last)) return false;
        Render(pixels);
        return true;
    }

    static bool Same(int[] a, int[] b)
    {
        for (int i = 0; i < a.Length; i++) if (a[i] != b[i]) return false;
        return true;
    }

    // За краем экрана снимок чёрный: продолжаем туда крайние пиксели.
    static void Extend(int[] p, Rectangle area, Rectangle screen)
    {
        if (screen.Contains(area) || !screen.IntersectsWith(area)) return;
        for (int y = 0; y < area.Height; y++)
            for (int x = 0; x < area.Width; x++)
            {
                int sx = Math.Max(screen.Left, Math.Min(screen.Right - 1, area.X + x)) - area.X;
                int sy = Math.Max(screen.Top, Math.Min(screen.Bottom - 1, area.Y + y)) - area.Y;
                if (sx != x || sy != y) p[y * area.Width + x] = p[sy * area.Width + sx];
            }
    }

    public void Prepare(Size window)
    {
        if (window == size) return;
        size = window;
        last = null;
        if (Image != null) Image.Dispose();
        Image = new Bitmap(size.Width, size.Height, PixelFormat.Format32bppRgb);

        pad = Theme.Px(24);
        stride = size.Width + 2 * pad;
        int n = size.Width * size.Height;
        red = new int[n]; green = new int[n]; blue = new int[n]; straight = new int[n];
        cover = new float[n]; edge = new float[n]; rim = new float[n];
        float s = Theme.Scale, radius = Math.Min(24 * s, Math.Min(size.Width, size.Height) / 2f), bezel = 16 * s, bend = 26 * s;

        for (int y = 0, i = 0; y < size.Height; y++)
            for (int x = 0; x < size.Width; x++, i++)
            {
                // расстояние до края скруглённого прямоугольника (внутри отрицательное) и направление к нему
                float px = x + 0.5f - size.Width / 2f, py = y + 0.5f - size.Height / 2f;
                float qx = Math.Abs(px) - size.Width / 2f + radius, qy = Math.Abs(py) - size.Height / 2f + radius, nx, ny, distance;
                if (qx > 0 && qy > 0)
                {
                    float length = (float)Math.Sqrt(qx * qx + qy * qy);
                    nx = qx / length; ny = qy / length; distance = length - radius;
                }
                else { nx = qx > qy ? 1 : 0; ny = 1 - nx; distance = Math.Max(qx, qy) - radius; }
                nx *= Math.Sign(px); ny *= Math.Sign(py);

                cover[i] = Clamp(0.5f - distance);
                float t = Clamp(1 + distance / bezel);
                edge[i] = t * t;
                float shift = bend * t * t * t;
                straight[i] = At(x, y);
                red[i] = At(x - nx * shift * 0.85f, y - ny * shift * 0.85f);
                green[i] = At(x - nx * shift, y - ny * shift);
                blue[i] = At(x - nx * shift * 1.15f, y - ny * shift * 1.15f);

                // свет сверху слева, поэтому ярче всего левый верхний и, на просвет, правый нижний край
                float facing = Math.Abs(nx * 0.6f + ny * 0.8f), line = Clamp(1 - Math.Abs(distance + 1.1f * s) / (1.1f * s));
                rim[i] = line * (0.18f + 0.6f * facing * facing) + 0.10f * t * t * t * facing;
            }
    }

    int At(float x, float y)
    {
        int ix = Math.Max(0, Math.Min(size.Width - 1, (int)Math.Round(x))), iy = Math.Max(0, Math.Min(size.Height - 1, (int)Math.Round(y)));
        return (iy + pad) * stride + ix + pad;
    }

    static float Clamp(float v) { return v < 0 ? 0 : v > 1 ? 1 : v; }

    // Сжимает яркость любого фона в узкий диапазон, сохраняя его цвет: текст читается и над белым окном, и над чёрным.
    public static float[] Gains(bool light)
    {
        var gains = new float[256];
        for (int i = 0; i < 256; i++)
        {
            double v = Math.Max(1, light ? 255 - i : i);
            gains[i] = (float)((light ? 65 * (1 - Math.Exp(-v / 80)) : 72 * (1 - Math.Exp(-v / 70))) / v);
        }
        return gains;
    }

    public static int Tone(int pixel, Color back, float[] gains, bool light)
    {
        int r = pixel >> 16 & 255, g = pixel >> 8 & 255, b = pixel & 255;
        int luma = r * 77 + g * 150 + b * 29 >> 8, extreme = light ? Math.Min(r, Math.Min(g, b)) : Math.Max(r, Math.Max(g, b));
        float k = gains[(2 * luma + extreme) / 3];      // самые насыщенные цвета сдерживаем сильнее, иначе на них теряется мелкий текст
        return light ? Pack(back.R + 5 - (255 - r) * k, back.G + 5 - (255 - g) * k, back.B + 5 - (255 - b) * k)
                     : Pack(back.R * 0.36f + r * k, back.G * 0.36f + g * k, back.B * 0.36f + b * k);
    }

    static int Pack(float r, float g, float b)
    {
        return (int)Math.Max(0, Math.Min(255, r)) << 16 | (int)Math.Max(0, Math.Min(255, g)) << 8 | (int)Math.Max(0, Math.Min(255, b));
    }

    public void Render(int[] pixels)
    {
        last = pixels;
        tint = Theme.Back;
        int rows = pixels.Length / stride, r = Theme.Px(7);
        var a = new int[pixels.Length];
        var b = new int[pixels.Length];
        Blur(pixels, a, stride, rows, r); Blur(a, b, rows, stride, r);     // каждый проход ещё и поворачивает картинку
        Blur(b, a, stride, rows, r); Blur(a, b, rows, stride, r);

        var gains = Gains(Theme.Light);
        var result = new int[cover.Length];
        for (int i = 0; i < result.Length; i++)
        {
            int raw = pixels[straight[i]];
            if (cover[i] == 0) { result[i] = raw; continue; }
            float clear = edge[i] * 0.55f, shine = rim[i], c = cover[i];
            int soft = Tone(b[green[i]], tint, gains, Theme.Light);
            result[i] = Channel(pixels[red[i]] >> 16 & 255, soft >> 16 & 255, raw >> 16 & 255, clear, shine, c) << 16
                      | Channel(pixels[green[i]] >> 8 & 255, soft >> 8 & 255, raw >> 8 & 255, clear, shine, c) << 8
                      | Channel(pixels[blue[i]] & 255, soft & 255, raw & 255, clear, shine, c);
        }
        var data = Image.LockBits(new Rectangle(Point.Empty, size), ImageLockMode.WriteOnly, PixelFormat.Format32bppRgb);
        Marshal.Copy(result, 0, data.Scan0, result.Length);
        Image.UnlockBits(data);
    }

    static int Channel(int sharp, int toned, int raw, float clear, float shine, float cover)
    {
        float v = toned + (sharp - toned) * clear;
        v += (255 - v) * shine;
        return (int)(raw + (v - raw) * cover);
    }

    static void Blur(int[] from, int[] to, int width, int height, int r)
    {
        int scale = 65536 / (2 * r + 1);
        for (int y = 0; y < height; y++)
        {
            int row = y * width, red = 0, green = 0, blue = 0;
            for (int x = -r; x <= r; x++)
            {
                int p = from[row + Math.Max(0, Math.Min(width - 1, x))];
                red += p >> 16 & 255; green += p >> 8 & 255; blue += p & 255;
            }
            for (int x = 0; x < width; x++)
            {
                to[x * height + y] = (red * scale >> 16) << 16 | (green * scale >> 16) << 8 | blue * scale >> 16;
                int add = from[row + Math.Min(width - 1, x + r + 1)], drop = from[row + Math.Max(0, x - r)];
                red += (add >> 16 & 255) - (drop >> 16 & 255);
                green += (add >> 8 & 255) - (drop >> 8 & 255);
                blue += (add & 255) - (drop & 255);
            }
        }
    }
}

// Один монитор: значок, название, процент и ползунок.
// Справа от нуля (0…100) подсветка, слева (ниже нуля) затемнение.
class MonitorRow : Control
{
    public event Action Changed = delegate { };

    readonly int minimum;
    readonly Font big = new Font("Segoe UI Semibold", 14), small = new Font("Segoe UI", 9);
    int value, wheel;
    bool hover, dragging, failed;

    // То, что нарисовано сейчас; догоняет настоящее состояние.
    readonly Frames frames;
    float drawn, dot = 5.5f, night;
    Point pressed;

    public MonitorRow(string name, int minimum, int value)
    {
        this.minimum = minimum;
        this.value = value;
        drawn = value;
        night = value < 0 ? 1 : 0;
        frames = new Frames(Step);
        Text = AccessibleName = name;
        Size = new Size(Theme.Px(320), Theme.Px(84));
        Margin = new Padding(0);
        SetStyle(ControlStyles.SupportsTransparentBackColor | ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.Selectable, true);
        BackColor = Color.Transparent;     // фон рисует окно
    }

    public int Value
    {
        get { return value; }
        set
        {
            value = Math.Max(minimum, Math.Min(100, value));
            if (value == this.value) return;
            this.value = value;
            failed = false;
            Animate();
            AccessibilityNotifyClients(AccessibleEvents.ValueChange, -1);
            Changed();
        }
    }

    public string ValueText { get { return (value < 0 ? "\u2212" : "") + Math.Abs(value) + "%"; } }
    public bool Failed { set { failed = value; Invalidate(); } }

    float Left0 { get { return 10 * Theme.Scale; } }             // запас на радиус ручки
    float Right0 { get { return Width - 10 * Theme.Scale; } }

    public static bool OnTrack(int y) { return y >= Theme.Px(30) && y < Theme.Px(62); }   // остальное место строки: за него переносят окно

    public static int ValueAt(float x, float left, float right, int minimum)
    {
        int v = (int)Math.Round(minimum + (x - left) / (right - left) * (100 - minimum));
        if (minimum < 0 && Math.Abs(v) <= 2) return 0;            // «прилипает» к границе подсветки и затемнения
        return Math.Max(minimum, Math.Min(100, v));
    }

    void Animate()
    {
        if (Theme.Animate) frames.Run(); else Step(float.MaxValue);
        Invalidate();
    }

    bool Step(float ms)
    {
        float k = 1 - (float)Math.Exp(-ms / 45);
        bool moving = Approach(ref drawn, value, k, 0.2f)
                    | Approach(ref dot, dragging ? 4.5f : hover ? 6.5f : 5.5f, k, 0.05f)
                    | Approach(ref night, value < 0 ? 1 : 0, k, 0.01f);
        Invalidate();
        return moving;
    }

    static bool Approach(ref float current, float target, float k, float close)
    {
        current += (target - current) * k;
        if (Math.Abs(target - current) > close) return true;
        current = target;
        return false;
    }

    float XOf(float v) { return Left0 + (Right0 - Left0) * (v - minimum) / (100 - minimum); }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        float s = Theme.Scale;
        g.SmoothingMode = SmoothingMode.AntiAlias;

        DrawIcon(g, new RectangleF(1 * s, 6 * s, 18 * s, 18 * s));
        const TextFormatFlags flags = TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine;
        int header = Theme.Px(30), valueWidth = Theme.Px(76), nameLeft = Theme.Px(28);
        TextRenderer.DrawText(g, Text, Font, new Rectangle(nameLeft, 0, Width - nameLeft - valueWidth, header), Theme.Text, flags | TextFormatFlags.EndEllipsis);
        TextRenderer.DrawText(g, ValueText, big, new Rectangle(Width - valueWidth, 0, valueWidth, header), Theme.Text, flags | TextFormatFlags.Right);

        float y = 46 * s, zero = XOf(0), x = XOf(drawn);
        Line(g, Theme.Track, Left0, Right0, y);
        Line(g, Theme.Accent, Math.Min(zero, x), Math.Max(zero, x), y);
        if (minimum < 0)
            using (var pen = new Pen(Theme.Track, 2 * s)) g.DrawLine(pen, zero, y - 7 * s, zero, y + 7 * s);

        Circle(g, Theme.Border, x, y, 10 * s);
        Circle(g, Theme.Thumb, x, y, 9 * s);
        Circle(g, Theme.Accent, x, y, dot * s);

        var legend = new Rectangle(Theme.Px(2), Theme.Px(62), Width - Theme.Px(4), Theme.Px(18));
        if (failed)
            TextRenderer.DrawText(g, "Монитор не ответил", small, legend, Theme.Error, flags);
        else if (minimum < 0)
        {
            TextRenderer.DrawText(g, "Затемнение", small, legend, value < 0 ? Theme.Text : Theme.Muted, flags);
            TextRenderer.DrawText(g, "Подсветка", small, legend, value < 0 ? Theme.Muted : Theme.Text, flags | TextFormatFlags.Right);
        }

        if (Focused && ShowFocusCues)
            using (var pen = new Pen(Theme.Text, 2 * s)) g.DrawEllipse(pen, x - 12 * s, y - 12 * s, 24 * s, 24 * s);
    }

    static void Line(Graphics g, Color color, float x1, float x2, float y)
    {
        if (x2 - x1 < 0.5f) return;
        using (var pen = new Pen(color, 4 * Theme.Scale) { StartCap = LineCap.Round, EndCap = LineCap.Round }) g.DrawLine(pen, x1, y, x2, y);
    }

    static void Circle(Graphics g, Color color, float x, float y, float r)
    {
        using (var brush = new SolidBrush(color)) g.FillEllipse(brush, x - r, y - r, 2 * r, 2 * r);
    }

    // night: 0 — солнце, 1 — месяц, между ними одно перетекает в другое.
    void DrawIcon(Graphics g, RectangleF box)
    {
        float cx = box.X + box.Width / 2, cy = box.Y + box.Height / 2, r = box.Width / 2, day = 1 - night;
        if (day > 0)
            using (var pen = new Pen(Theme.Text, r * 0.18f * day) { StartCap = LineCap.Round, EndCap = LineCap.Round })
                for (int i = 0; i < 8; i++)
                {
                    float dx = (float)Math.Cos(i * Math.PI / 4) * r, dy = (float)Math.Sin(i * Math.PI / 4) * r;
                    g.DrawLine(pen, cx + dx * 0.7f, cy + dy * 0.7f, cx + dx * (0.7f + 0.2f * day), cy + dy * (0.7f + 0.2f * day));
                }
        using (var path = Crescent(cx, cy, r * (0.45f + 0.4f * night), cx + r * (0.45f + 0.5f * day), cy - r * (0.35f + 0.5f * day), r * 0.7f * night))
        using (var brush = new SolidBrush(Theme.Text)) g.FillPath(brush, path);
    }

    // Круг (x, y, r) без той части, которую закрывает круг (x2, y2, r2).
    static GraphicsPath Crescent(float x, float y, float r, float x2, float y2, float r2)
    {
        var path = new GraphicsPath();
        double dx = x2 - x, dy = y2 - y, d = Math.Sqrt(dx * dx + dy * dy);
        if (r2 <= 0 || d >= r + r2 || d <= Math.Abs(r - r2)) { path.AddEllipse(x - r, y - r, 2 * r, 2 * r); return path; }
        const double degrees = 180 / Math.PI;
        double to = Math.Atan2(dy, dx) * degrees;
        double a = Math.Acos((d * d + r * r - r2 * r2) / (2 * d * r)) * degrees, b = Math.Acos((d * d + r2 * r2 - r * r) / (2 * d * r2)) * degrees;
        path.AddArc(x - r, y - r, 2 * r, 2 * r, (float)(to + a), (float)(360 - 2 * a));
        path.AddArc(x2 - r2, y2 - r2, 2 * r2, 2 * r2, (float)(to + 180 + b), (float)(-2 * b));
        path.CloseFigure();
        return path;
    }

    protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); hover = true; Animate(); }
    protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); hover = false; Animate(); }
    protected override void OnGotFocus(EventArgs e) { base.OnGotFocus(e); Invalidate(); }
    protected override void OnLostFocus(EventArgs e) { base.OnLostFocus(e); Invalidate(); }
    protected override void OnChangeUICues(UICuesEventArgs e) { base.OnChangeUICues(e); Invalidate(); }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        Focus();
        if (e.Button != MouseButtons.Left || !OnTrack(e.Y)) return;
        dragging = true;
        pressed = e.Location;
        Animate();
        Value = ValueAt(e.X, Left0, Right0, minimum);
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (!dragging || e.Location == pressed) return;   // Windows присылает движение и без движения, сразу после нажатия
        pressed = new Point(-1, -1);
        Value = ValueAt(e.X, Left0, Right0, minimum);
        drawn = value;                     // при перетаскивании ручка идёт за мышью без задержки
    }

    protected override void OnMouseCaptureChanged(EventArgs e)
    {
        base.OnMouseCaptureChanged(e);
        if (!Capture) { dragging = false; Animate(); }
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        base.OnMouseWheel(e);
        wheel += e.Delta;                  // щелчок колеса (120) = 5%; тачпад присылает доли щелчка
        Value += wheel / 24;
        wheel %= 24;
    }

    protected override bool IsInputKey(Keys key)
    {
        return key == Keys.Left || key == Keys.Right || key == Keys.Up || key == Keys.Down || base.IsInputKey(key);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        switch (e.KeyCode)
        {
            case Keys.Right: case Keys.Up: Value++; break;
            case Keys.Left: case Keys.Down: Value--; break;
            case Keys.PageUp: Value += 10; break;
            case Keys.PageDown: Value -= 10; break;
            case Keys.Home: Value = minimum; break;
            case Keys.End: Value = 100; break;
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) { frames.Dispose(); big.Dispose(); small.Dispose(); }
        base.Dispose(disposing);
    }

    protected override AccessibleObject CreateAccessibilityInstance() { return new Accessible(this); }

    // Чтобы экранный диктор видел обычный ползунок со значением.
    class Accessible : ControlAccessibleObject
    {
        readonly MonitorRow row;
        public Accessible(MonitorRow row) : base(row) { this.row = row; }
        public override AccessibleRole Role { get { return AccessibleRole.Slider; } }
        public override string Value { get { return row.ValueText; } set { } }
    }
}

class MainForm : Form
{
    readonly Dictionary<string, Dimmer> dimmers = new Dictionary<string, Dimmer>();
    readonly Func<List<Display>> load;
    readonly TableLayoutPanel rows = new TableLayoutPanel { ColumnCount = 1, AutoSize = true, Dock = DockStyle.Fill, BackColor = Color.Transparent };
    List<Display> displays = new List<Display>();
    readonly Frames frames;
    bool loading, square, open;
    float shown;                           // 0 — скрыто, 1 — открыто
    int hiddenAt;
    Point? moved;                          // куда окно перенесли; null — стоит в углу у трея
    Glass glass;                           // null — обычный фон
    readonly System.Windows.Forms.Timer watch = new System.Windows.Forms.Timer { Interval = 40 };   // следит, что под стеклом
    Size? grab;                            // за какую точку его сейчас держат

    public MainForm(Func<List<Display>> load)
    {
        this.load = load;
        frames = new Frames(Step);
        watch.Tick += delegate { RefreshGlass(); };
        DoubleBuffered = true;
        Opacity = 0;
        AutoScaleMode = AutoScaleMode.None;    // размеры считает Theme.Px
        Font = new Font("Segoe UI", 10);
        Text = "Яркость";
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        TopMost = true;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        Padding = new Padding(Theme.Px(18), Theme.Px(14), Theme.Px(18), Theme.Px(12));
        StartPosition = FormStartPosition.Manual;
        Controls.Add(rows);
        DragBy(this);
        DragBy(rows);
        rows.ControlAdded += (s, e) => DragBy(e.Control);
        Message("Ищу мониторы…");
    }

    // Щелчок по значку при открытом окне сначала прячет окно (оно теряет фокус), и без этой проверки тут же открыл бы его снова.
    public bool JustHidden { get { return !open && unchecked((uint)(Environment.TickCount - hiddenAt)) < 300; } }

    protected override void OnVisibleChanged(EventArgs e)
    {
        base.OnVisibleChanged(e);
        if (!Visible) { watch.Stop(); return; }
        ApplyTheme();
        Open();
        Reload();
    }

    public void ApplyTheme()
    {
        Theme.Load();
        BackColor = Theme.Back;
        foreach (var label in rows.Controls.OfType<Label>()) label.ForeColor = Theme.Muted;

        // Стекло снимает экран под окном, поэтому само окно в снимок попадать не должно. До Windows 10 2004 так нельзя: остаётся обычный фон.
        bool on = Theme.Glass && SetWindowDisplayAffinity(Handle, 0x11 /* EXCLUDEFROMCAPTURE */);
        if (!on) SetWindowDisplayAffinity(Handle, 0);
        glass = on ? glass ?? new Glass() : null;
        watch.Enabled = on && Visible;
        square = !Theme.RoundCorners(Handle, !on) && !on;
        RefreshGlass();
        Invalidate(true);
    }

    void RefreshGlass()
    {
        if (glass != null && glass.Capture(Bounds)) Invalidate(true);
    }

    [DllImport("user32.dll")] static extern bool SetWindowDisplayAffinity(IntPtr window, uint affinity);

    protected override void OnPaintBackground(PaintEventArgs e)
    {
        if (glass == null) { base.OnPaintBackground(e); return; }
        e.Graphics.InterpolationMode = InterpolationMode.NearestNeighbor;
        e.Graphics.PixelOffsetMode = PixelOffsetMode.Half;
        e.Graphics.DrawImage(glass.Image, new Rectangle(Point.Empty, glass.Image.Size));
        e.Graphics.PixelOffsetMode = PixelOffsetMode.Default;
    }

    public void Open()
    {
        open = true;
        Show();
        Activate();
        frames.Run();
    }

    void Collapse()
    {
        if (!open) return;
        open = false;
        Drop();
        hiddenAt = Environment.TickCount;
        frames.Run();
    }

    // Появляется за 200 мс с торможением, исчезает быстрее, за 120 мс, с разгоном.
    bool Step(float ms)
    {
        float step = Theme.Animate ? ms / (open ? 200 : 120) : 1;
        shown = Math.Max(0, Math.Min(1, shown + (open ? step : -step)));
        Place();
        Opacity = Ease(shown);
        if (!open && shown == 0) Hide();
        return open ? shown < 1 : shown > 0;
    }

    static float Ease(float t) { return 1 - (1 - t) * (1 - t) * (1 - t); }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        if (square) using (var pen = new Pen(Theme.Border)) e.Graphics.DrawRectangle(pen, 0, 0, Width - 1, Height - 1);
    }

    protected override void OnResize(EventArgs e) { base.OnResize(e); RefreshGlass(); Invalidate(); }
    protected override void OnDeactivate(EventArgs e) { base.OnDeactivate(e); Collapse(); }

    protected override bool ProcessDialogKey(Keys key)
    {
        if (key != Keys.Escape) return base.ProcessDialogKey(key);
        Collapse();
        return true;
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        base.OnFormClosing(e);
        if (e.CloseReason == CloseReason.UserClosing) { e.Cancel = true; Collapse(); }
    }

    void DragBy(Control c)
    {
        c.MouseDown += (s, e) =>
        {
            if (e.Button != MouseButtons.Left || c is MonitorRow && MonitorRow.OnTrack(e.Y)) return;
            grab = new Size(Cursor.Position.X - Left, Cursor.Position.Y - Top);
        };
        c.MouseMove += (s, e) =>
        {
            if (grab == null || Cursor.Position - grab.Value == Location) return;
            moved = Cursor.Position - grab.Value;
            c.Cursor = Cursors.SizeAll;
            Place();
        };
        c.MouseUp += (s, e) => { c.Cursor = Cursors.Default; Drop(); };
    }

    void Drop()
    {
        if (grab == null) return;
        grab = null;
        Place();
        if (moved != null) moved = Location;
    }

    void Place()
    {
        int margin = Theme.Px(12);
        var area = Screen.PrimaryScreen.WorkingArea;
        var at = moved ?? new Point(area.Right - Width - margin, area.Bottom - Height - margin);
        if (moved != null && grab == null)     // отпустили за краем или монитор отключили: вернуть на экран целиком
        {
            area = Screen.FromRectangle(new Rectangle(at, Size)).WorkingArea;
            at.X = Math.Max(area.Left, Math.Min(area.Right - Width, at.X));
            at.Y = Math.Max(area.Top, Math.Min(area.Bottom - Height, at.Y));
        }
        if (grab == null) at.Y += (int)Math.Round(Theme.Px(24) * (1 - Ease(shown)));
        if (Location == at) return;
        Location = at;
        RefreshGlass();
        if (glass != null) Update();       // стекло должно успевать за перетаскиванием
    }

    // Перечитываем при каждом открытии: монитор могли подключить, а яркость изменить кнопками.
    async void Reload()
    {
        if (loading) return;
        loading = true;
        rows.Enabled = false;
        var old = displays;
        try
        {
            displays = await Task.Run(load);
            rows.SuspendLayout();
            Clear();
            foreach (var d in displays) AddRow(d);
            if (displays.Count == 0) Message("Мониторы не найдены.");
            rows.ResumeLayout();
            await Task.Run(() => old.ForEach(d => d.Dispose()));
        }
        catch (Exception ex) { Clear(); Message("Не удалось прочитать мониторы: " + ex.Message); }
        rows.Enabled = true;
        loading = false;
        Place();
        var first = rows.Controls.OfType<MonitorRow>().FirstOrDefault();
        if (first != null) first.Select();     // колесо и стрелки работают сразу
    }

    void Clear()
    {
        while (rows.Controls.Count > 0) rows.Controls[0].Dispose();
    }

    void Message(string text)
    {
        rows.Controls.Add(new Label
        {
            Text = text, AutoSize = true, MaximumSize = new Size(Theme.Px(320), 0),
            Margin = new Padding(0, Theme.Px(rows.Controls.Count > 0 ? 14 : 4), 0, Theme.Px(8)), ForeColor = Theme.Muted, BackColor = Color.Transparent
        });
    }

    void AddRow(Display d)
    {
        if (d.Write == null)
        {
            Message(d.Name + ": яркость недоступна. Включите DDC/CI в меню самого монитора.");
            return;
        }
        Dimmer dimmer = null;
        if (d.Device != null && !dimmers.TryGetValue(d.Device, out dimmer)) dimmers[d.Device] = dimmer = new Dimmer(d.Device);

        var row = new MonitorRow(d.Name, dimmer == null ? 0 : -Dimmer.Max, dimmer != null && dimmer.Percent > 0 ? -dimmer.Percent : d.Percent);
        if (rows.Controls.Count > 0) row.Margin = new Padding(0, Theme.Px(12), 0, 0);
        row.Changed += async delegate
        {
            if (dimmer != null) dimmer.Set(Math.Max(0, -row.Value));
            bool ok = await d.Set(Math.Max(0, row.Value));
            if (!row.IsDisposed) row.Failed = !ok;
        };
        rows.Controls.Add(row);
    }
}

// Автозапуск для текущего пользователя. Диспетчер задач хранит своё «отключено» отдельно, поэтому учитываем и его.
static class Autostart
{
    const string run = @"Software\Microsoft\Windows\CurrentVersion\Run", name = "Brightness";
    const string approved = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";

    static string Command { get { return "\"" + Application.ExecutablePath + "\" /tray"; } }

    public static bool Enabled
    {
        get
        {
            using (var key = Registry.CurrentUser.OpenSubKey(run))
            using (var manager = Registry.CurrentUser.OpenSubKey(approved))
            {
                var state = manager == null ? null : manager.GetValue(name) as byte[];
                bool disabled = state != null && state.Length > 0 && (state[0] & 1) != 0;
                return key != null && Command.Equals(key.GetValue(name) as string, StringComparison.OrdinalIgnoreCase) && !disabled;
            }
        }
        set
        {
            using (var key = Registry.CurrentUser.CreateSubKey(run))
                if (value) key.SetValue(name, Command); else key.DeleteValue(name, false);
            using (var manager = Registry.CurrentUser.OpenSubKey(approved, true))
                if (manager != null) manager.DeleteValue(name, false);
        }
    }
}

static class Program
{
    [DllImport("user32.dll")] static extern bool SetProcessDPIAware();

    [STAThread]
    static void Main(string[] args)
    {
        bool first;
        using (var show = new EventWaitHandle(false, EventResetMode.AutoReset, "Local\\BrightnessShow", out first))
        {
            if (!first) { show.Set(); return; }   // уже запущено: просто открыть окно

            SetProcessDPIAware();
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            var form = new MainForm(Displays.Load);
            Action open = form.Open;
            var menu = CreateMenu(open, form.ApplyTheme);
            form.ContextMenuStrip = menu;
            using (var icon = typeof(Program).Assembly.GetManifestResourceStream("Brightness.ico"))
            using (var tray = new NotifyIcon { Icon = new Icon(icon, SystemInformation.SmallIconSize), Text = "Яркость", ContextMenuStrip = menu, Visible = true })
            {
                tray.MouseClick += (s, e) => { if (e.Button == MouseButtons.Left && !form.JustHidden) open(); };
                var handle = form.Handle;                      // создать окно, не показывая: без этого BeginInvoke не работает
                ThreadPool.RegisterWaitForSingleObject(show, delegate { form.BeginInvoke(open); }, null, -1, false);
                if (!args.Contains("/tray")) form.BeginInvoke(open);   // при автозапуске тихо ждём в трее
                Application.Run();
            }
        }
    }

    public static ContextMenuStrip CreateMenu(Action open, Action applyTheme)
    {
        var menu = new ContextMenuStrip { Font = new Font("Segoe UI", 10), Renderer = new MenuRenderer() };
        Action changed = () => { applyTheme(); open(); };      // сразу показать, что получилось

        var colors = new ToolStripMenuItem("Цвет");
        colors.DropDown.Font = menu.Font;
        colors.DropDown.Renderer = menu.Renderer;
        for (int i = 0; i < Theme.Palettes.Length; i++)
        {
            int index = i;
            colors.DropDownItems.Add(Theme.Palettes[i].Name, null, delegate { Theme.ColorIndex = index; changed(); });
        }
        var glass = new ToolStripMenuItem("Жидкое стекло", null, delegate { Theme.Glass = !Theme.Glass; changed(); });

        var autostart = new ToolStripMenuItem("Запускать с Windows", null, delegate { Autostart.Enabled = !Autostart.Enabled; });

        menu.Items.Add("Открыть", null, delegate { open(); });
        menu.Items.Add(colors);
        menu.Items.Add(glass);
        menu.Items.Add(autostart);
        menu.Items.Add("Выход", null, delegate { Application.Exit(); });

        var items = menu.Items.Cast<ToolStripItem>().Concat(colors.DropDownItems.Cast<ToolStripItem>()).ToList();
        foreach (var item in items) item.Padding = new Padding(0, Theme.Px(4), 0, Theme.Px(4));
        menu.ImageScalingSize = colors.DropDown.ImageScalingSize = new Size(Theme.Px(18), Theme.Px(18));
        colors.DropDown.HandleCreated += delegate { Theme.RoundCorners(colors.DropDown.Handle); };
        menu.Opening += delegate
        {
            Theme.Load();
            menu.BackColor = colors.DropDown.BackColor = Theme.Back;
            foreach (var item in items) item.ForeColor = Theme.Text;
            glass.Checked = Theme.Glass;
            autostart.Checked = Autostart.Enabled;
            for (int i = 0; i < Theme.Palettes.Length; i++)
            {
                var item = (ToolStripMenuItem)colors.DropDownItems[i];
                item.Checked = i == Theme.ColorIndex;
                if (item.Image != null) item.Image.Dispose();
                item.Image = Dot(i == 0 ? Theme.SystemAccent : Theme.AccentOf(Theme.Palettes[i]));
            }
            Theme.RoundCorners(menu.Handle);
        };
        return menu;
    }

    static Bitmap Dot(Color color)
    {
        int size = Theme.Px(18), gap = Theme.Px(4);
        var image = new Bitmap(size, size);
        using (var g = Graphics.FromImage(image))
        using (var brush = new SolidBrush(color))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.FillEllipse(brush, gap, gap, size - 2 * gap - 1, size - 2 * gap - 1);
        }
        return image;
    }
}
