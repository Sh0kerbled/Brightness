using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Management;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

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

class MainForm : Form
{
    readonly Dictionary<string, Dimmer> dimmers = new Dictionary<string, Dimmer>();
    readonly Func<List<Display>> load;
    readonly TableLayoutPanel rows = new TableLayoutPanel { ColumnCount = 1, AutoSize = true, Dock = DockStyle.Fill };
    List<Display> displays = new List<Display>();
    bool loading;

    public MainForm(Func<List<Display>> load)
    {
        this.load = load;
        AutoScaleDimensions = new SizeF(96, 96);
        AutoScaleMode = AutoScaleMode.Dpi;
        Font = new Font("Segoe UI", 10);
        Text = "Яркость";
        BackColor = Color.White;
        FormBorderStyle = FormBorderStyle.FixedToolWindow;
        ShowInTaskbar = false;
        TopMost = true;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        Padding = new Padding(12);
        StartPosition = FormStartPosition.Manual;
        Controls.Add(rows);
        Message("Ищу мониторы…");
    }

    protected override void OnVisibleChanged(EventArgs e)
    {
        base.OnVisibleChanged(e);
        if (Visible) { MoveToCorner(); Reload(); }
    }

    protected override void OnDeactivate(EventArgs e) { base.OnDeactivate(e); Hide(); }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        base.OnFormClosing(e);
        if (e.CloseReason == CloseReason.UserClosing) { e.Cancel = true; Hide(); }
    }

    void MoveToCorner()
    {
        var area = Screen.PrimaryScreen.WorkingArea;
        Location = new Point(area.Right - Width - 12, area.Bottom - Height - 12);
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
        MoveToCorner();
    }

    void Clear()
    {
        while (rows.Controls.Count > 0) rows.Controls[0].Dispose();
    }

    Label Message(string text)
    {
        var label = new Label { Text = text, AutoSize = true, MaximumSize = new Size(LogicalToPixels(300), 0), Margin = new Padding(3, 3, 3, 8) };
        rows.Controls.Add(label);
        return label;
    }

    int LogicalToPixels(int value) { using (var g = CreateGraphics()) return (int)(value * g.DpiX / 96); }

    void AddRow(Display d)
    {
        if (d.Write == null)
        {
            Message(d.Name + ": яркость недоступна. Включите DDC/CI в меню самого монитора.").ForeColor = Color.DimGray;
            return;
        }
        Dimmer dimmer = null;
        if (d.Device != null && !dimmers.TryGetValue(d.Device, out dimmer)) dimmers[d.Device] = dimmer = new Dimmer(d.Device);

        // Правая часть ползунка (0…100) — подсветка, левая (ниже нуля) — затемнение.
        var slider = new TrackBar
        {
            Minimum = dimmer == null ? 0 : -Dimmer.Max, Maximum = 100,
            Value = dimmer != null && dimmer.Percent > 0 ? -dimmer.Percent : d.Percent,
            TickStyle = TickStyle.None, LargeChange = 10,
            Width = LogicalToPixels(300), AccessibleName = "Яркость: " + d.Name
        };
        Func<string> caption = () => d.Name + ": " + (slider.Value < 0 ? "0%, затемнение " + -slider.Value + "%" : slider.Value + "%");
        var label = Message(caption());
        slider.ValueChanged += async delegate
        {
            label.Text = caption();
            if (dimmer != null) dimmer.Set(Math.Max(0, -slider.Value));
            label.Text = await d.Set(Math.Max(0, slider.Value)) ? caption() : d.Name + ": монитор не ответил";
        };
        rows.Controls.Add(slider);
    }
}

static class Program
{
    [DllImport("user32.dll")] static extern bool SetProcessDPIAware();

    [STAThread]
    static void Main()
    {
        bool first;
        using (var show = new EventWaitHandle(false, EventResetMode.AutoReset, "Local\\BrightnessShow", out first))
        {
            if (!first) { show.Set(); return; }   // уже запущено: просто открыть окно

            SetProcessDPIAware();
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            var form = new MainForm(Displays.Load);
            Action open = () => { form.Show(); form.Activate(); };
            var menu = new ContextMenuStrip();
            menu.Items.Add("Открыть", null, delegate { open(); });
            menu.Items.Add("Выход", null, delegate { Application.Exit(); });
            using (var tray = new NotifyIcon { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath), Text = "Яркость", ContextMenuStrip = menu, Visible = true })
            {
                tray.MouseClick += (s, e) => { if (e.Button == MouseButtons.Left) open(); };
                form.Load += delegate
                {
                    ThreadPool.RegisterWaitForSingleObject(show, delegate { form.BeginInvoke(open); }, null, -1, false);
                };
                Application.Run(form);
            }
        }
    }
}
