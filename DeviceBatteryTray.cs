using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace DeviceBatteryTray
{
    internal static class Program
    {
        [STAThread]
        private static void Main(string[] args)
        {
            Native.SetProcessDPIAware();

            bool firstInstance;
            using (Mutex mutex = new Mutex(true, "DeviceBatteryTray_SingleInstance", out firstInstance))
            using (EventWaitHandle openEvent = new EventWaitHandle(false, EventResetMode.AutoReset, "DeviceBatteryTray_Open"))
            {
                if (!firstInstance)
                {
                    try { openEvent.Set(); }
                    catch { }
                    return;
                }

                bool openNow = false;
                bool preview = false;
                bool pinned = false;
                bool openSettings = false;
                if (args != null)
                {
                    for (int i = 0; i < args.Length; i++)
                    {
                        if (string.Equals(args[i], "--open", StringComparison.OrdinalIgnoreCase)) openNow = true;
                        if (string.Equals(args[i], "--preview", StringComparison.OrdinalIgnoreCase)) preview = true;
                        if (string.Equals(args[i], "--pinned", StringComparison.OrdinalIgnoreCase)) pinned = true;
                        if (string.Equals(args[i], "--settings", StringComparison.OrdinalIgnoreCase)) openSettings = true;
                    }
                }

                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                using (TrayApp app = new TrayApp(openEvent, openNow, preview, pinned, openSettings))
                {
                    Application.Run(app);
                }
                GC.KeepAlive(mutex);
            }
        }
    }

    internal sealed class TrayApp : ApplicationContext
    {
        private readonly NotifyIcon _tray;
        private readonly ContextMenuStrip _menu;
        private readonly BatteryPanel _panel;
        private readonly Appearance _appearance;
        private readonly bool _pinned;
        private SettingsForm _settings;
        private readonly EventWaitHandle _openEvent;
        private readonly Thread _eventThread;
        private readonly bool _preview;
        private System.Windows.Forms.Timer _refreshTimer;
        private volatile bool _stopping;
        private volatile bool _busy;
        private BatteryReading _mouse;
        private BatteryReading _keyboard;
        private int _mouseLastReal = -1;
        private DateTime _lastUpdated = DateTime.MinValue;
        private Icon _currentIcon;
        private IntPtr _currentHIcon = IntPtr.Zero;
        private bool _wasVisibleOnDown;
        private bool _disposed;

        public TrayApp(EventWaitHandle openEvent, bool openNow, bool preview, bool pinned, bool openSettings)
        {
            _openEvent = openEvent;
            _preview = preview;
            _pinned = pinned;
            _appearance = LastState.LoadAppearance();
            _panel = new BatteryPanel(this, pinned);
            _panel.SetAppearance(_appearance);
            _panel.Handle.ToString();
            _mouseLastReal = LastState.LoadMousePercent();
            if (_mouseLastReal >= 0) _panel.SetLastRealMouse(_mouseLastReal);
            _mouse = BatteryReading.NotFound();
            _keyboard = BatteryReading.NotFound();

            _menu = BuildMenu();
            _tray = new NotifyIcon();
            _tray.Text = "外设电量";
            _tray.ContextMenuStrip = _menu;
            _tray.MouseDown += TrayMouseDown;
            _tray.MouseClick += TrayMouseClick;
            UpdateTrayIcon();
            _tray.Visible = true;

            _eventThread = new Thread(EventLoop);
            _eventThread.IsBackground = true;
            _eventThread.Start();

            if (preview)
            {
                BatteryReading seedMouse = BatteryReading.Ok(63, false, false);
                _mouseLastReal = 63;
                _keyboard = BatteryReading.Ok(18, false, false);
                _panel.SetReadings(seedMouse, _keyboard, DateTime.Now);
                _mouse = BatteryReading.Ok(100, true, false);
                _lastUpdated = DateTime.Now;
                _panel.SetReadings(_mouse, _keyboard, _lastUpdated);
                UpdateTrayIcon();
                Log.Write("preview mode enabled (charging shows last real 63%)");
            }
            else
            {
                _refreshTimer = new System.Windows.Forms.Timer();
                _refreshTimer.Interval = 120000;
                _refreshTimer.Tick += delegate { RequestRefresh(false); };
                _refreshTimer.Start();
                RequestRefresh(true);
            }

            if (openNow)
            {
                System.Windows.Forms.Timer showTimer = new System.Windows.Forms.Timer();
                showTimer.Interval = 450;
                showTimer.Tick += delegate
                {
                    showTimer.Stop();
                    showTimer.Dispose();
                    _panel.ShowPanel(false);
                };
                showTimer.Start();
            }

            if (openSettings)
            {
                System.Windows.Forms.Timer settingsTimer = new System.Windows.Forms.Timer();
                settingsTimer.Interval = 600;
                settingsTimer.Tick += delegate
                {
                    settingsTimer.Stop();
                    settingsTimer.Dispose();
                    OpenSettings();
                };
                settingsTimer.Start();
            }

            Log.Write("started preview=" + preview + " openNow=" + openNow);
        }

        private ContextMenuStrip BuildMenu()
        {
            ContextMenuStrip menu = new ContextMenuStrip();
            menu.Renderer = new DarkMenuRenderer();
            menu.ShowImageMargin = false;
            menu.Font = new Font("Microsoft YaHei UI", 9f, FontStyle.Regular, GraphicsUnit.Point);
            menu.Padding = new Padding(0, 4, 0, 4);

            ToolStripMenuItem open = new ToolStripMenuItem("打开面板");
            open.Font = new Font(menu.Font, FontStyle.Bold);
            open.Click += delegate { _panel.ShowPanel(true); };

            ToolStripMenuItem refresh = new ToolStripMenuItem("立即刷新");
            refresh.Click += delegate { RequestRefresh(true); };

            ToolStripMenuItem exit = new ToolStripMenuItem("退出");
            exit.Click += delegate { ExitApp(); };

            ToolStripMenuItem settings = new ToolStripMenuItem("设置");
            settings.Click += delegate { OpenSettings(); };

            menu.Items.Add(open);
            menu.Items.Add(refresh);
            menu.Items.Add(settings);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(exit);
            return menu;
        }

        public bool SettingsOpen
        {
            get { return _settings != null && !_settings.IsDisposed && _settings.Visible; }
        }

        public void OpenSettings()
        {
            if (_settings != null && !_settings.IsDisposed)
            {
                _settings.Activate();
                return;
            }

            _panel.ShowPanel(false);
            _settings = new SettingsForm(this, _appearance);
            Screen screen = Screen.FromPoint(_panel.Location);
            Rectangle work = screen.WorkingArea;
            int x = _panel.Left - _settings.Width - 12;
            int y = _panel.Bottom - _settings.Height;
            if (x < work.Left + 8) x = Math.Min(_panel.Right + 12, work.Right - _settings.Width - 8);
            x = Math.Max(work.Left + 8, Math.Min(x, work.Right - _settings.Width - 8));
            y = Math.Max(work.Top + 8, Math.Min(y, work.Bottom - _settings.Height - 8));
            _settings.Location = new Point(x, y);
            _settings.FormClosed += delegate
            {
                _settings = null;
                if (!_pinned && !_stopping) _panel.HidePanel();
            };
            _settings.Show();
            _settings.Activate();
            Log.Write("settings opened");
        }

        public void ApplyAppearance(bool persist)
        {
            _panel.SetAppearance(_appearance);
            if (persist)
            {
                LastState.SaveAppearance(_appearance);
                Log.Write("appearance transparency=" + _appearance.Transparency
                    + " panel=" + _appearance.PanelPreset + " text=" + _appearance.TextPreset);
            }
        }

        private void TrayMouseDown(object sender, MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left) _wasVisibleOnDown = _panel.Visible;
        }

        private void TrayMouseClick(object sender, MouseEventArgs e)
        {
            if (e.Button != MouseButtons.Left) return;
            if (_wasVisibleOnDown) _panel.HidePanel();
            else _panel.ShowPanel(true);
        }

        private void EventLoop()
        {
            while (!_stopping)
            {
                bool signaled;
                try { signaled = _openEvent.WaitOne(500); }
                catch (ObjectDisposedException) { break; }
                if (_stopping) break;
                if (!signaled) continue;
                try
                {
                    _panel.BeginInvoke(new Action(delegate { _panel.ShowPanel(false); }));
                }
                catch (Exception) { }
            }
        }

        public void RequestRefresh(bool userInitiated)
        {
            if (_preview || _stopping || _busy) return;
            _busy = true;
            _panel.SetBusy(true);
            Thread worker = new Thread(ReadWorker);
            worker.IsBackground = true;
            worker.Start();
            if (userInitiated) Log.Write("manual refresh requested");
        }

        private void ReadWorker()
        {
            BatteryReading mouse;
            BatteryReading keyboard;
            try
            {
                DeviceReader.ReadAll(out mouse, out keyboard);
            }
            catch (Exception ex)
            {
                mouse = BatteryReading.Failed("读取异常");
                keyboard = BatteryReading.Failed("读取异常");
                Log.Write("ReadAll exception: " + ex.Message);
            }

            if (_stopping) return;
            try
            {
                _panel.BeginInvoke(new Action(delegate { ApplyReadings(mouse, keyboard); }));
            }
            catch (Exception) { }
        }

        private void ApplyReadings(BatteryReading mouse, BatteryReading keyboard)
        {
            if (_stopping) return;
            _mouse = mouse;
            _keyboard = keyboard;
            if (mouse != null && mouse.Success && !mouse.Charging)
            {
                _mouseLastReal = mouse.Percent;
                LastState.SaveMousePercent(mouse.Percent);
            }
            _lastUpdated = DateTime.Now;
            _busy = false;
            _panel.SetReadings(mouse, keyboard, _lastUpdated);
            UpdateTrayIcon();
            Log.Write("read mouse=" + mouse + " keyboard=" + keyboard);
        }

        private string BuildTooltip(bool charging)
        {
            string m = "未连接";
            string k = "未连接";
            if (_mouse != null && _mouse.Connected)
            {
                if (_mouse.Success && _mouse.Charging)
                    m = _mouseLastReal >= 0 ? "上次" + _mouseLastReal + "%" : "--";
                else if (_mouse.Success)
                    m = _mouse.Percent + "%";
                else
                    m = _mouseLastReal >= 0 ? "上次" + _mouseLastReal + "%" : "--";
            }
            if (_keyboard != null && _keyboard.Connected)
            {
                k = _keyboard.Success ? _keyboard.Percent + "%" : "--";
            }
            string text = "MCHOSE A5 " + m + " · VXE V87 " + k;
            if (charging) text += " · 充电中";
            if (text.Length > 63) text = text.Substring(0, 63);
            return text;
        }

        private void UpdateTrayIcon()
        {
            bool mouseOk = _mouse != null && _mouse.Success;
            bool keyboardOk = _keyboard != null && _keyboard.Success;
            bool mouseCharging = mouseOk && _mouse.Charging;
            bool charging = mouseCharging || (keyboardOk && _keyboard.Charging);
            bool anyConnected = (_mouse != null && _mouse.Connected) || (_keyboard != null && _keyboard.Connected);

            int mousePercent = -1;
            if (mouseOk)
            {
                if (mouseCharging) mousePercent = _mouseLastReal >= 0 ? _mouseLastReal : -1;
                else mousePercent = _mouse.Percent;
            }
            else if (_mouse != null && _mouse.Connected && _mouseLastReal >= 0)
            {
                mousePercent = _mouseLastReal;
            }

            int percent = -1;
            if (mousePercent >= 0 && keyboardOk) percent = Math.Min(mousePercent, _keyboard.Percent);
            else if (mousePercent >= 0) percent = mousePercent;
            else if (keyboardOk) percent = _keyboard.Percent;

            IntPtr hIcon;
            Icon icon = TrayIconFactory.Create(percent, charging, anyConnected, out hIcon);
            Icon oldIcon = _currentIcon;
            IntPtr oldHIcon = _currentHIcon;
            _currentIcon = icon;
            _currentHIcon = hIcon;
            _tray.Icon = icon;
            _tray.Text = BuildTooltip(charging);
            if (oldIcon != null) oldIcon.Dispose();
            if (oldHIcon != IntPtr.Zero)
            {
                IntPtr toDestroy = oldHIcon;
                ThreadPool.QueueUserWorkItem(delegate(object state)
                {
                    Thread.Sleep(2000);
                    Native.DestroyIcon(toDestroy);
                });
            }
        }

        private void ExitApp()
        {
            _stopping = true;
            try { _openEvent.Set(); }
            catch { }
            if (_refreshTimer != null) _refreshTimer.Stop();
            _tray.Visible = false;
            _panel.HidePanel();
            ExitThread();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && !_disposed)
            {
                _disposed = true;
                _stopping = true;
                try { _openEvent.Set(); }
                catch { }
                if (_refreshTimer != null)
                {
                    _refreshTimer.Stop();
                    _refreshTimer.Dispose();
                }
                if (_eventThread != null && _eventThread.IsAlive)
                {
                    try { _eventThread.Join(800); }
                    catch { }
                }
                if (_tray != null)
                {
                    _tray.Visible = false;
                    _tray.Dispose();
                }
                if (_menu != null) _menu.Dispose();
                if (_settings != null) _settings.Dispose();
                if (_currentIcon != null) _currentIcon.Dispose();
                if (_currentHIcon != IntPtr.Zero)
                {
                    Native.DestroyIcon(_currentHIcon);
                    _currentHIcon = IntPtr.Zero;
                }
                if (_panel != null) _panel.Dispose();
            }
            base.Dispose(disposing);
        }
    }

    internal sealed class CardState
    {
        public string Brand;
        public string Model;
        public bool IsMouse;
        public BatteryReading Reading;
        public int LastPercent = -1;
        public int LastRealPercent = -1;

        public void SetReading(BatteryReading reading)
        {
            Reading = reading;
            if (reading != null && reading.Success)
            {
                LastPercent = reading.Percent;
                if (!reading.Charging) LastRealPercent = reading.Percent;
            }
        }
    }

    internal sealed class BatteryReading
    {
        public bool Connected;
        public bool Success;
        public int Percent;
        public bool Charging;
        public bool Full;
        public bool IsSleeping;
        public bool IsOffline;
        public string Error;

        public static BatteryReading Ok(int percent, bool charging, bool full)
        {
            BatteryReading r = new BatteryReading();
            r.Connected = true;
            r.Success = true;
            r.Percent = percent;
            r.Charging = charging;
            r.Full = full;
            return r;
        }

        public static BatteryReading NotFound()
        {
            BatteryReading r = new BatteryReading();
            r.Connected = false;
            return r;
        }

        public static BatteryReading Sleeping()
        {
            BatteryReading r = new BatteryReading();
            r.Connected = true;
            r.IsSleeping = true;
            return r;
        }

        // The 2.4G dongle is still enumerated but answers A4 "not linked": the
        // device is powered off or running on its cable. This is not an error.
        public static BatteryReading Offline()
        {
            BatteryReading r = new BatteryReading();
            r.Connected = true;
            r.IsOffline = true;
            return r;
        }

        public static BatteryReading Failed(string error)
        {
            BatteryReading r = new BatteryReading();
            r.Connected = true;
            r.Error = error;
            return r;
        }

        public override string ToString()
        {
            if (!Connected) return "not-connected";
            if (Success) return "ok " + Percent + "%" + (Charging ? " charging" : (Full ? " full" : ""));
            if (IsSleeping) return "sleeping";
            if (IsOffline) return "offline";
            return "error:" + (Error == null ? "" : Error);
        }
    }

    internal sealed class HidInterface
    {
        public string Path;
        public ushort VendorId;
        public ushort ProductId;
        public ushort UsagePage;
        public ushort Usage;
        public int InputLength;
        public int OutputLength;
        public int FeatureLength;
    }

    internal static class DeviceReader
    {
        private const ushort MouseVid = 0x2023;
        private const ushort MousePid = 0xF013;
        private const ushort KeyboardVid = 0x320F;
        private const ushort KeyboardPid = 0x5088;

        public static void ReadAll(out BatteryReading mouse, out BatteryReading keyboard)
        {
            List<HidInterface> interfaces = EnumerateHidInterfaces();
            mouse = ReadMouse(interfaces);
            keyboard = ReadKeyboard(interfaces);
        }

        private static List<HidInterface> EnumerateHidInterfaces()
        {
            List<HidInterface> result = new List<HidInterface>();
            Guid hidGuid;
            Native.HidD_GetHidGuid(out hidGuid);
            IntPtr set = Native.SetupDiGetClassDevs(ref hidGuid, IntPtr.Zero, IntPtr.Zero,
                Native.DIGCF_PRESENT | Native.DIGCF_DEVICEINTERFACE);
            if (set == Native.INVALID_HANDLE_VALUE) return result;

            try
            {
                uint index = 0;
                while (true)
                {
                    Native.SP_DEVICE_INTERFACE_DATA did = new Native.SP_DEVICE_INTERFACE_DATA();
                    did.cbSize = Marshal.SizeOf(typeof(Native.SP_DEVICE_INTERFACE_DATA));
                    if (!Native.SetupDiEnumDeviceInterfaces(set, IntPtr.Zero, ref hidGuid, index, ref did)) break;
                    index++;

                    uint required = 0;
                    Native.SetupDiGetDeviceInterfaceDetail(set, ref did, IntPtr.Zero, 0, out required, IntPtr.Zero);
                    if (required == 0) continue;

                    IntPtr detail = Marshal.AllocHGlobal((int)required);
                    try
                    {
                        Marshal.WriteInt32(detail, IntPtr.Size == 8 ? 8 : 6);
                        uint dummy;
                        if (!Native.SetupDiGetDeviceInterfaceDetail(set, ref did, detail, required, out dummy, IntPtr.Zero))
                            continue;
                        string path = Marshal.PtrToStringUni(IntPtr.Add(detail, 4));
                        if (string.IsNullOrEmpty(path)) continue;

                        if (path.IndexOf("VID_2023", StringComparison.OrdinalIgnoreCase) < 0 &&
                            path.IndexOf("VID_320F", StringComparison.OrdinalIgnoreCase) < 0)
                            continue;

                        IntPtr handle = Native.CreateFileW(path, Native.GENERIC_READ,
                            Native.FILE_SHARE_READ | Native.FILE_SHARE_WRITE, IntPtr.Zero,
                            Native.OPEN_EXISTING, 0, IntPtr.Zero);
                        if (handle == Native.INVALID_HANDLE_VALUE || handle == IntPtr.Zero) continue;

                        try
                        {
                            Native.HIDD_ATTRIBUTES attr = new Native.HIDD_ATTRIBUTES();
                            attr.Size = Marshal.SizeOf(typeof(Native.HIDD_ATTRIBUTES));
                            if (!Native.HidD_GetAttributes(handle, ref attr)) continue;
                            if (attr.VendorID != MouseVid && attr.VendorID != KeyboardVid) continue;

                            Native.HIDP_CAPS caps = new Native.HIDP_CAPS();
                            caps.Reserved = new ushort[17];
                            IntPtr preparsed;
                            if (!Native.HidD_GetPreparsedData(handle, out preparsed)) continue;
                            try
                            {
                                if (Native.HidP_GetCaps(preparsed, ref caps) != Native.HIDP_STATUS_SUCCESS) continue;
                            }
                            finally
                            {
                                Native.HidD_FreePreparsedData(preparsed);
                            }

                            HidInterface iface = new HidInterface();
                            iface.Path = path;
                            iface.VendorId = attr.VendorID;
                            iface.ProductId = attr.ProductID;
                            iface.UsagePage = caps.UsagePage;
                            iface.Usage = caps.Usage;
                            iface.InputLength = caps.InputReportByteLength;
                            iface.OutputLength = caps.OutputReportByteLength;
                            iface.FeatureLength = caps.FeatureReportByteLength;
                            result.Add(iface);
                        }
                        finally
                        {
                            Native.CloseHandle(handle);
                        }
                    }
                    finally
                    {
                        Marshal.FreeHGlobal(detail);
                    }
                }
            }
            finally
            {
                Native.SetupDiDestroyDeviceInfoList(set);
            }
            return result;
        }

        private static HidInterface Find(List<HidInterface> interfaces, ushort vid, ushort pid, ushort usagePage, ushort usage)
        {
            for (int i = 0; i < interfaces.Count; i++)
            {
                HidInterface it = interfaces[i];
                if (it.VendorId == vid && it.ProductId == pid && it.UsagePage == usagePage && it.Usage == usage)
                    return it;
            }
            return null;
        }

        private static BatteryReading ReadMouse(List<HidInterface> interfaces)
        {
            // Wired device first: while the mouse is charging, the 2.4G dongle
            // stays present but answers with an A4 "not linked" frame.
            ushort[] pids = new ushort[] { 0xF019, 0xF017, 0xF013, 0xF015 };
            bool foundAny = false;
            bool unlinked = false;

            for (int p = 0; p < pids.Length; p++)
            {
                HidInterface iface = Find(interfaces, MouseVid, pids[p], 0xFFFF, 0x0000);
                if (iface == null) continue;
                foundAny = true;

                IntPtr handle = Native.CreateFileW(iface.Path,
                    Native.GENERIC_READ | Native.GENERIC_WRITE,
                    Native.FILE_SHARE_READ | Native.FILE_SHARE_WRITE,
                    IntPtr.Zero, Native.OPEN_EXISTING, 0, IntPtr.Zero);
                if (handle == Native.INVALID_HANDLE_VALUE || handle == IntPtr.Zero)
                    continue;

                try
                {
                    for (int attempt = 0; attempt < 2; attempt++)
                    {
                        byte[] request = new byte[65];
                        request[3] = 0x02;
                        request[4] = 0x02;
                        request[6] = 0x83;

                        if (Native.HidD_SetFeature(handle, request, request.Length))
                        {
                            Thread.Sleep(50);
                            byte[] response = new byte[65];
                            response[3] = 0x02;
                            if (Native.HidD_GetFeature(handle, response, response.Length))
                            {
                                int percent = response[8];
                                int chargeRaw = response[7];
                                if (response[1] == 0xA4)
                                {
                                    // "Not linked" is a definitive answer, observed on both
                                    // attempts in practice, so stop retrying this interface and
                                    // move on to the wired PID. Keep the line short: this is
                                    // the normal case whenever the mouse is off.
                                    Log.Write("mouse pid=0x" + pids[p].ToString("X4") + " unlinked (A4)");
                                    unlinked = true;
                                    break;
                                }
                                Log.Write("mouse pid=0x" + pids[p].ToString("X4") + " raw=" + BitConverter.ToString(response));
                                if (response[1] == 0xA1 && response[6] == 0x83 && percent <= 100 && chargeRaw <= 2)
                                {
                                    return BatteryReading.Ok(percent, chargeRaw == 1, chargeRaw == 2);
                                }
                            }
                        }
                        Thread.Sleep(80);
                    }
                }
                finally
                {
                    Native.CloseHandle(handle);
                }
            }

            if (!foundAny) return BatteryReading.NotFound();
            if (unlinked) return BatteryReading.Offline();
            return BatteryReading.Failed("未读到电量");
        }

        private static BatteryReading ReadKeyboard(List<HidInterface> interfaces)
        {
            HidInterface iface = Find(interfaces, KeyboardVid, KeyboardPid, 0xFF1C, 0x0092);
            if (iface == null) return BatteryReading.NotFound();

            IntPtr writeHandle = Native.CreateFileW(iface.Path,
                Native.GENERIC_WRITE,
                Native.FILE_SHARE_READ | Native.FILE_SHARE_WRITE,
                IntPtr.Zero, Native.OPEN_EXISTING, Native.FILE_FLAG_OVERLAPPED, IntPtr.Zero);
            IntPtr readHandle = Native.CreateFileW(iface.Path,
                Native.GENERIC_READ,
                Native.FILE_SHARE_READ | Native.FILE_SHARE_WRITE,
                IntPtr.Zero, Native.OPEN_EXISTING, Native.FILE_FLAG_OVERLAPPED, IntPtr.Zero);

            if (writeHandle == Native.INVALID_HANDLE_VALUE || writeHandle == IntPtr.Zero ||
                readHandle == Native.INVALID_HANDLE_VALUE || readHandle == IntPtr.Zero)
            {
                if (writeHandle != Native.INVALID_HANDLE_VALUE && writeHandle != IntPtr.Zero) Native.CloseHandle(writeHandle);
                if (readHandle != Native.INVALID_HANDLE_VALUE && readHandle != IntPtr.Zero) Native.CloseHandle(readHandle);
                return BatteryReading.Failed("通道被占用");
            }

            try
            {
                byte[] frame = new byte[64];
                frame[0] = 0x04;
                frame[3] = 0x1A;
                frame[4] = 0x06;

                bool wroteOnce = false;
                for (int attempt = 0; attempt < 4; attempt++)
                {
                    Drain(readHandle);
                    int written;
                    if (OverlappedTransfer(writeHandle, frame, true, 150, out written))
                    {
                        wroteOnce = true;
                        for (int i = 0; i < 5; i++)
                        {
                            int got;
                            byte[] response = new byte[64];
                            if (!OverlappedTransfer(readHandle, response, false, 60, out got)) continue;
                            if (got <= 0) continue;
                            if (response[3] == 0x1A && response[8] <= 100)
                            {
                                Log.Write("keyboard raw=" + BitConverter.ToString(response));
                                return BatteryReading.Ok(response[8], response[9] != 0, false);
                            }
                        }
                    }
                    Thread.Sleep(50);
                }

                if (!wroteOnce) return BatteryReading.Failed("发送超时");
                return BatteryReading.Sleeping();
            }
            finally
            {
                Native.CloseHandle(readHandle);
                Native.CloseHandle(writeHandle);
            }
        }

        private static void Drain(IntPtr readHandle)
        {
            for (int i = 0; i < 12; i++)
            {
                byte[] buffer = new byte[64];
                int got;
                if (!OverlappedTransfer(readHandle, buffer, false, 0, out got)) break;
                if (got <= 0) break;
            }
        }

        private static bool OverlappedTransfer(IntPtr handle, byte[] buffer, bool write, uint timeoutMs, out int transferred)
        {
            transferred = 0;
            IntPtr ev = Native.CreateEventW(IntPtr.Zero, true, false, null);
            if (ev == IntPtr.Zero) return false;

            GCHandle pin = GCHandle.Alloc(buffer, GCHandleType.Pinned);
            try
            {
                Native.OVERLAPPED ov = new Native.OVERLAPPED();
                ov.hEvent = ev;
                uint n;
                bool ok;
                if (write)
                    ok = Native.WriteFile(handle, pin.AddrOfPinnedObject(), (uint)buffer.Length, out n, ref ov);
                else
                    ok = Native.ReadFile(handle, pin.AddrOfPinnedObject(), (uint)buffer.Length, out n, ref ov);

                if (!ok)
                {
                    int err = Marshal.GetLastWin32Error();
                    if (err != Native.ERROR_IO_PENDING) return false;
                    uint wait = Native.WaitForSingleObject(ev, timeoutMs);
                    if (wait != Native.WAIT_OBJECT_0)
                    {
                        Native.CancelIoEx(handle, ref ov);
                        Native.WaitForSingleObject(ev, 100);
                        uint dummy;
                        Native.GetOverlappedResult(handle, ref ov, out dummy, false);
                        return false;
                    }
                }

                uint got;
                if (!Native.GetOverlappedResult(handle, ref ov, out got, false)) return false;
                transferred = (int)got;
                return true;
            }
            finally
            {
                pin.Free();
                Native.CloseHandle(ev);
            }
        }
    }

    internal struct TextPalette
    {
        public readonly Color Primary;
        public readonly Color Secondary;
        public readonly Color Accent;
        public readonly Color Icon;

        public TextPalette(Color primary, Color secondary, Color accent, Color icon)
        {
            Primary = primary;
            Secondary = secondary;
            Accent = accent;
            Icon = icon;
        }

        public static TextPalette FromPrimary(Color primary)
        {
            return new TextPalette(primary,
                UiDraw.Scale(primary, 0.62f),
                UiDraw.Scale(primary, 0.75f),
                UiDraw.Scale(primary, 0.86f));
        }
    }

    internal sealed class Appearance
    {
        public static readonly Color[] PanelPresets =
        {
            Color.FromArgb(44, 51, 63),
            Color.FromArgb(26, 27, 31),
            Color.FromArgb(62, 53, 44),
            Color.FromArgb(38, 54, 47),
            Color.FromArgb(52, 45, 66)
        };
        public static readonly string[] PanelPresetNames = { "石墨蓝", "曜石黑", "暖沙", "松绿", "雾紫", "自定义" };
        public static readonly TextPalette[] TextPresets =
        {
            new TextPalette(Color.FromArgb(206, 211, 219), Color.FromArgb(128, 137, 151),
                Color.FromArgb(128, 149, 174), Color.FromArgb(176, 186, 202)),
            new TextPalette(Color.FromArgb(245, 247, 250), Color.FromArgb(168, 174, 184),
                Color.FromArgb(205, 212, 224), Color.FromArgb(212, 218, 228)),
            new TextPalette(Color.FromArgb(242, 233, 219), Color.FromArgb(180, 169, 151),
                Color.FromArgb(216, 198, 168), Color.FromArgb(218, 208, 190)),
            new TextPalette(Color.FromArgb(199, 224, 248), Color.FromArgb(128, 157, 190),
                Color.FromArgb(139, 181, 226), Color.FromArgb(168, 198, 229))
        };
        public static readonly string[] TextPresetNames = { "默认", "纯白", "暖白", "冷蓝", "自定" };
        public const int CustomPanelIndex = 5;
        public const int CustomTextIndex = 4;

        public int Transparency = 22;
        public int PanelPreset;
        public Color CustomPanel = PanelPresets[0];
        public int TextPreset;
        public Color CustomText = TextPresets[0].Primary;

        public static Appearance CreateDefault()
        {
            return new Appearance();
        }

        public void Reset()
        {
            Transparency = 22;
            PanelPreset = 0;
            CustomPanel = PanelPresets[0];
            TextPreset = 0;
            CustomText = TextPresets[0].Primary;
        }

        public Color PanelBase
        {
            get
            {
                if (PanelPreset >= 0 && PanelPreset < PanelPresets.Length) return PanelPresets[PanelPreset];
                return CustomPanel;
            }
        }

        public int TopAlpha
        {
            get
            {
                int alpha = (int)Math.Round(255f * (1f - Transparency / 100f));
                if (alpha < 20) alpha = 20;
                if (alpha > 250) alpha = 250;
                return alpha;
            }
        }

        public Color PanelTop
        {
            get { return Color.FromArgb(TopAlpha, PanelBase); }
        }

        public Color PanelBottom
        {
            get { return Color.FromArgb(Math.Min(255, TopAlpha + 25), UiDraw.Scale(PanelBase, 0.55f)); }
        }

        public int SheenAlpha
        {
            get
            {
                int sheen = 40 - (TopAlpha - 100) * 36 / 135;
                if (sheen < 4) sheen = 4;
                if (sheen > 40) sheen = 40;
                return sheen;
            }
        }

        public int BorderAlpha
        {
            get
            {
                int border = 55 - (TopAlpha - 100) * 33 / 135;
                if (border < 22) border = 22;
                if (border > 55) border = 55;
                return border;
            }
        }

        public Color BorderColor
        {
            get { return UiDraw.Mix(UiDraw.Lighten(PanelBase, 0.5f), Color.FromArgb(148, 168, 198), 0.45f); }
        }

        public TextPalette Text
        {
            get
            {
                if (TextPreset >= 0 && TextPreset < TextPresets.Length) return TextPresets[TextPreset];
                return TextPalette.FromPrimary(CustomText);
            }
        }
    }

    internal sealed class BatteryPanel : Form
    {
        private readonly TrayApp _app;
        private readonly float _scale;
        private readonly bool _pinned;
        private readonly CardState _mouseCard;
        private readonly CardState _keyboardCard;
        private readonly Font _labelFont;
        private readonly Font _brandFont;
        private readonly Font _modelFont;
        private readonly Font _pctFont;
        private readonly Font _statusFont;
        private Appearance _appearance = Appearance.CreateDefault();
        private readonly System.Windows.Forms.Timer _fadeTimer;
        private readonly System.Windows.Forms.Timer _spinTimer;
        private RectangleF _refreshRect;
        private bool _refreshHover;
        private float _spin;
        private bool _spinVisible;
        private DateTime _spinStarted;
        private bool _busy;
        private DateTime _updated = DateTime.MinValue;
        private float _fade = 1f;
        private bool _dragging;
        private Point _dragOffset;
        private bool _layeredPushFailed;
        private DateTime _suppressUntil = DateTime.MinValue;
        private bool _disposed;

        public BatteryPanel(TrayApp app, bool pinned)
        {
            _app = app;
            _pinned = pinned;
            using (Graphics g = Graphics.FromHwnd(IntPtr.Zero))
            {
                _scale = g.DpiX / 96f;
            }
            if (_scale < 0.9f) _scale = 1f;
            if (_scale > 2.5f) _scale = 2.5f;

            this.AutoScaleMode = AutoScaleMode.None;
            this.FormBorderStyle = FormBorderStyle.None;
            this.ShowInTaskbar = false;
            this.TopMost = true;
            this.StartPosition = FormStartPosition.Manual;
            this.BackColor = Color.FromArgb(23, 24, 27);
            this.DoubleBuffered = true;
            this.KeyPreview = true;
            this.Text = "DeviceBatteryTrayPanel";
            this.SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                          ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);

            _mouseCard = new CardState();
            _mouseCard.Brand = "MCHOSE";
            _mouseCard.Model = "A5 2.4G";
            _mouseCard.IsMouse = true;
            _keyboardCard = new CardState();
            _keyboardCard.Brand = "VXE";
            _keyboardCard.Model = "V87 2.4G";

            _labelFont = new Font("Microsoft YaHei UI", 7.2f, FontStyle.Regular, GraphicsUnit.Point);
            _brandFont = new Font("Segoe UI", 8.5f, FontStyle.Bold, GraphicsUnit.Point);
            _modelFont = new Font("Segoe UI", 11f, FontStyle.Regular, GraphicsUnit.Point);
            _pctFont = new Font("Segoe UI", 10f, FontStyle.Regular, GraphicsUnit.Point);
            _statusFont = new Font("Microsoft YaHei UI", 6.8f, FontStyle.Regular, GraphicsUnit.Point);

            this.ClientSize = new Size(SI(252), SI(154));
            UpdateLayout();
            this.Resize += delegate { UpdateLayout(); };
            this.MouseDown += PanelMouseDown;
            this.MouseMove += PanelMouseMove;
            this.MouseUp += PanelMouseUp;
            this.MouseLeave += PanelMouseLeave;
            this.Deactivate += PanelDeactivate;
            this.KeyDown += PanelKeyDown;

            _fadeTimer = new System.Windows.Forms.Timer();
            _fadeTimer.Interval = 15;
            _fadeTimer.Tick += delegate
            {
                _fade += 0.16f;
                if (_fade >= 1f)
                {
                    _fade = 1f;
                    _fadeTimer.Stop();
                }
                RefreshSurface();
            };

            _spinTimer = new System.Windows.Forms.Timer();
            _spinTimer.Interval = 60;
            _spinTimer.Tick += delegate
            {
                _spin += 0.22f;
                if (_spin > 1f) _spin -= 1f;
                if (!_busy && (DateTime.Now - _spinStarted).TotalMilliseconds >= 450)
                {
                    _spinVisible = false;
                    _spinTimer.Stop();
                    if (Visible) RefreshSurface();
                    return;
                }
                if (Visible && (_busy || _spinVisible)) RefreshSurface();
            };
        }

        private int SI(float value)
        {
            return (int)Math.Round(value * _scale);
        }

        private float S(float value)
        {
            return value * _scale;
        }

        private void UpdateLayout()
        {
            if (Width <= 0 || Height <= 0) return;
            _refreshRect = new RectangleF(ClientSize.Width - S(14) - S(16), S(5), S(16), S(16));
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            ApplyAcrylic();
        }

        private void ApplyAcrylic()
        {
            try
            {
                Native.AccentPolicy policy = new Native.AccentPolicy();
                policy.AccentState = 3;
                policy.AccentFlags = 0;
                policy.GradientColor = 0;
                int size = Marshal.SizeOf(typeof(Native.AccentPolicy));
                IntPtr ptr = Marshal.AllocHGlobal(size);
                try
                {
                    Marshal.StructureToPtr(policy, ptr, false);
                    Native.WindowCompositionAttributeData data = new Native.WindowCompositionAttributeData();
                    data.Attribute = 19;
                    data.Data = ptr;
                    data.SizeOfData = size;
                    Native.SetWindowCompositionAttribute(Handle, ref data);
                }
                finally
                {
                    Marshal.FreeHGlobal(ptr);
                }

                int cornerPreference = 2;
                Native.DwmSetWindowAttribute(Handle, 33, ref cornerPreference, 4);
            }
            catch { }
        }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.ClassStyle &= ~0x00020000;
                cp.ExStyle |= 0x00080000;
                return cp;
            }
        }

        public void SetBusy(bool busy)
        {
            _busy = busy;
            if (busy)
            {
                _spinStarted = DateTime.Now;
                _spinVisible = true;
                _spinTimer.Start();
            }
            else if ((DateTime.Now - _spinStarted).TotalMilliseconds >= 450)
            {
                _spinVisible = false;
                _spinTimer.Stop();
            }
            RefreshSurface();
        }

        public void SetReadings(BatteryReading mouse, BatteryReading keyboard, DateTime updated)
        {
            _mouseCard.SetReading(mouse);
            _keyboardCard.SetReading(keyboard);
            _updated = updated;
            _busy = false;
            RefreshSurface();
        }

        public void SetLastRealMouse(int percent)
        {
            if (_disposed || percent < 0) return;
            if (_mouseCard.LastRealPercent < 0)
            {
                _mouseCard.LastRealPercent = percent;
                RefreshSurface();
            }
        }

        public void SetAppearance(Appearance appearance)
        {
            if (appearance == null) return;
            _appearance = appearance;
            RefreshSurface();
        }

        public void ShowPanel(bool nearCursor)
        {
            if (_disposed) return;
            if (Visible)
            {
                Activate();
                return;
            }

            Point anchor;
            if (nearCursor)
            {
                anchor = Cursor.Position;
            }
            else
            {
                Rectangle primary = Screen.PrimaryScreen.WorkingArea;
                anchor = new Point(primary.Right - 1, primary.Bottom - 1);
            }
            Screen screen = Screen.FromPoint(anchor);
            Rectangle work = screen.WorkingArea;
            int x = nearCursor ? anchor.X - Width + SI(18) : work.Right - Width - SI(18);
            int y = nearCursor ? anchor.Y - Height - SI(10) : work.Bottom - Height - SI(18);
            x = Math.Max(work.Left + SI(8), Math.Min(x, work.Right - Width - SI(8)));
            y = Math.Max(work.Top + SI(8), Math.Min(y, work.Bottom - Height - SI(8)));
            Location = new Point(x, y);

            _suppressUntil = DateTime.Now.AddMilliseconds(450);
            _fade = 0f;
            Show();
            BringToFront();
            Activate();
            Native.SetWindowPos(Handle, new IntPtr(-1), 0, 0, 0, 0, 0x0013);
            ApplyAcrylic();
            RefreshSurface();
            _fadeTimer.Start();

            if (_updated == DateTime.MinValue || DateTime.Now - _updated > TimeSpan.FromSeconds(8))
            {
                if (_app != null) _app.RequestRefresh(false);
            }
        }

        public void HidePanel()
        {
            if (!Visible) return;
            _fadeTimer.Stop();
            Hide();
            _fade = 1f;
        }

        private void PanelDeactivate(object sender, EventArgs e)
        {
            if (_pinned || _dragging || DateTime.Now < _suppressUntil) return;
            if (_app != null && _app.SettingsOpen) return;
            HidePanel();
        }

        private void PanelMouseDown(object sender, MouseEventArgs e)
        {
            if (e.Button != MouseButtons.Left) return;
            if (_refreshRect.Contains(e.X, e.Y))
            {
                if (!_busy && _app != null) _app.RequestRefresh(true);
                return;
            }
            _dragging = true;
            _dragOffset = new Point(Cursor.Position.X - Left, Cursor.Position.Y - Top);
            Capture = true;
            Cursor = Cursors.SizeAll;
        }

        private void PanelMouseUp(object sender, MouseEventArgs e)
        {
            if (e.Button != MouseButtons.Left || !_dragging) return;
            _dragging = false;
            Capture = false;
            Screen screen = Screen.FromPoint(Cursor.Position);
            Rectangle work = screen.WorkingArea;
            int x = Math.Max(work.Left, Math.Min(Left, work.Right - Width));
            int y = Math.Max(work.Top, Math.Min(Top, work.Bottom - Height));
            if (x != Left || y != Top) Location = new Point(x, y);
            Cursor = Cursors.Default;
        }

        private void PanelKeyDown(object sender, KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Escape) HidePanel();
        }

        private void PanelMouseMove(object sender, MouseEventArgs e)
        {
            if (_dragging && (Control.MouseButtons & MouseButtons.Left) == 0)
            {
                _dragging = false;
                Capture = false;
            }
            if (_dragging)
            {
                Point p = Cursor.Position;
                Location = new Point(p.X - _dragOffset.X, p.Y - _dragOffset.Y);
                if (Cursor != Cursors.SizeAll) Cursor = Cursors.SizeAll;
                return;
            }

            bool overRefresh = _refreshRect.Contains(e.X, e.Y);
            if (overRefresh != _refreshHover)
            {
                _refreshHover = overRefresh;
                RefreshSurface();
            }
            Cursor desired = overRefresh ? Cursors.Hand : Cursors.SizeAll;
            if (Cursor != desired) Cursor = desired;
        }

        private void PanelMouseLeave(object sender, EventArgs e)
        {
            if (_dragging) return;
            if (_refreshHover)
            {
                _refreshHover = false;
                RefreshSurface();
            }
            Cursor = Cursors.Default;
        }

        private void RefreshSurface()
        {
            if (!IsHandleCreated || !Visible) return;
            if (Width <= 0 || Height <= 0) return;

            try
            {
                using (Bitmap surface = new Bitmap(Width, Height, PixelFormat.Format32bppArgb))
                {
                    using (Graphics g = Graphics.FromImage(surface))
                    {
                        g.SmoothingMode = SmoothingMode.AntiAlias;
                        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                        DrawPanelContent(g);
                    }

                    int fade = (int)Math.Round(Math.Max(0f, Math.Min(1f, _fade)) * 255f);
                    PremultiplyAndFade(surface, fade);
                    PushLayered(surface);
                }
            }
            catch (Exception ex)
            {
                Log.Write("RefreshSurface failed: " + ex);
            }
        }

        protected override void OnPaintBackground(PaintEventArgs e)
        {
        }

        private static void PremultiplyAndFade(Bitmap bitmap, int fade)
        {
            Rectangle bounds = new Rectangle(0, 0, bitmap.Width, bitmap.Height);
            BitmapData data = bitmap.LockBits(bounds, ImageLockMode.ReadWrite, PixelFormat.Format32bppArgb);
            try
            {
                int length = Math.Abs(data.Stride) * bitmap.Height;
                byte[] buffer = new byte[length];
                Marshal.Copy(data.Scan0, buffer, 0, length);
                for (int y = 0; y < bitmap.Height; y++)
                {
                    int row = y * data.Stride;
                    for (int x = 0; x < bitmap.Width; x++)
                    {
                        int i = row + x * 4;
                        int alpha = buffer[i + 3];
                        if (alpha == 0)
                        {
                            buffer[i] = 0;
                            buffer[i + 1] = 0;
                            buffer[i + 2] = 0;
                            continue;
                        }
                        int outAlpha = (alpha * fade + 127) / 255;
                        if (outAlpha == 0)
                        {
                            buffer[i] = 0;
                            buffer[i + 1] = 0;
                            buffer[i + 2] = 0;
                            buffer[i + 3] = 0;
                            continue;
                        }
                        buffer[i] = (byte)((buffer[i] * outAlpha + 127) / 255);
                        buffer[i + 1] = (byte)((buffer[i + 1] * outAlpha + 127) / 255);
                        buffer[i + 2] = (byte)((buffer[i + 2] * outAlpha + 127) / 255);
                        buffer[i + 3] = (byte)outAlpha;
                    }
                }
                Marshal.Copy(buffer, 0, data.Scan0, length);
            }
            finally
            {
                bitmap.UnlockBits(data);
            }
        }

        private void PushLayered(Bitmap bitmap)
        {
            if (!IsHandleCreated || !Visible) return;

            IntPtr screenDc = Native.GetDC(IntPtr.Zero);
            if (screenDc == IntPtr.Zero) return;
            IntPtr memoryDc = Native.CreateCompatibleDC(screenDc);
            IntPtr hBitmap = IntPtr.Zero;
            IntPtr oldBitmap = IntPtr.Zero;
            BitmapData sourceData = null;
            try
            {
                Native.BITMAPINFO info = new Native.BITMAPINFO();
                info.bmiHeader.biSize = (uint)Marshal.SizeOf(typeof(Native.BITMAPINFOHEADER));
                info.bmiHeader.biWidth = bitmap.Width;
                info.bmiHeader.biHeight = -bitmap.Height;
                info.bmiHeader.biPlanes = 1;
                info.bmiHeader.biBitCount = 32;
                info.bmiHeader.biCompression = 0;

                IntPtr bits;
                hBitmap = Native.CreateDIBSection(screenDc, ref info, 0, out bits, IntPtr.Zero, 0);
                if (hBitmap == IntPtr.Zero) return;

                sourceData = bitmap.LockBits(new Rectangle(0, 0, bitmap.Width, bitmap.Height),
                    ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
                int sourceStride = sourceData.Stride;
                int targetStride = bitmap.Width * 4;
                byte[] row = new byte[targetStride];
                for (int y = 0; y < bitmap.Height; y++)
                {
                    Marshal.Copy(IntPtr.Add(sourceData.Scan0, y * sourceStride), row, 0, targetStride);
                    Marshal.Copy(row, 0, IntPtr.Add(bits, y * targetStride), targetStride);
                }
                bitmap.UnlockBits(sourceData);
                sourceData = null;

                oldBitmap = Native.SelectObject(memoryDc, hBitmap);

                Point destination = Location;
                Size size = new Size(bitmap.Width, bitmap.Height);
                Point source = Point.Empty;
                Native.BLENDFUNCTION blend = new Native.BLENDFUNCTION();
                blend.BlendOp = 0;
                blend.BlendFlags = 0;
                blend.SourceConstantAlpha = 255;
                blend.AlphaFormat = 1;

                bool updated = Native.UpdateLayeredWindow(Handle, screenDc, ref destination, ref size,
                    memoryDc, ref source, 0, ref blend, 2);
                if (!updated && !_layeredPushFailed)
                {
                    _layeredPushFailed = true;
                    Log.Write("UpdateLayeredWindow failed: " + Marshal.GetLastWin32Error());
                }
            }
            finally
            {
                if (sourceData != null) bitmap.UnlockBits(sourceData);
                if (oldBitmap != IntPtr.Zero) Native.SelectObject(memoryDc, oldBitmap);
                if (hBitmap != IntPtr.Zero) Native.DeleteObject(hBitmap);
                if (memoryDc != IntPtr.Zero) Native.DeleteDC(memoryDc);
                Native.ReleaseDC(IntPtr.Zero, screenDc);
            }
        }

        private void DrawPanelContent(Graphics g)
        {
            RectangleF full = new RectangleF(0, 0, Width, Height);
            using (GraphicsPath outer = UiDraw.RoundedRect(full, S(12)))
            {
                using (LinearGradientBrush background = new LinearGradientBrush(full,
                    _appearance.PanelTop, _appearance.PanelBottom, LinearGradientMode.ForwardDiagonal))
                {
                    g.FillPath(background, outer);
                }

                GraphicsState state = g.Save();
                g.SetClip(outer);
                using (GraphicsPath glowPath = new GraphicsPath())
                {
                    glowPath.AddEllipse(new RectangleF(-Width * 0.35f, -Height * 0.9f, Width * 1.3f, Height * 1.8f));
                    using (PathGradientBrush glow = new PathGradientBrush(glowPath))
                    {
                        glow.CenterColor = Color.FromArgb(_appearance.SheenAlpha, 255, 255, 255);
                        glow.SurroundColors = new Color[] { Color.FromArgb(0, 255, 255, 255) };
                        glow.CenterPoint = new PointF(Width * 0.25f, Height * 0.12f);
                        g.FillPath(glow, glowPath);
                    }
                }
                g.Restore(state);
            }

            using (Pen border = new Pen(Color.FromArgb(_appearance.BorderAlpha, _appearance.BorderColor), 1f))
            using (GraphicsPath outline = UiDraw.RoundedRect(new RectangleF(0.5f, 0.5f, Width - 1, Height - 1), S(12)))
            {
                g.DrawPath(border, outline);
            }

            DrawDeviceRow(g, _mouseCard, new RectangleF(S(14), S(14), S(224), S(60)));
            DrawDeviceRow(g, _keyboardCard, new RectangleF(S(14), S(80), S(224), S(60)));
            DrawRefreshButton(g);
        }

        private void DrawRefreshButton(Graphics g)
        {
            TextPalette pal = _appearance.Text;
            bool spinning = _busy || _spinVisible;
            Color color = spinning
                ? UiDraw.Scale(pal.Secondary, 0.87f)
                : (_refreshHover ? UiDraw.Lighten(pal.Primary, 0.16f) : UiDraw.Lighten(pal.Secondary, 0.17f));
            RectangleF inner = new RectangleF(_refreshRect.X + S(2.5f), _refreshRect.Y + S(2.5f), S(11), S(11));
            using (Pen pen = new Pen(color, S(1.1f)))
            {
                pen.StartCap = LineCap.Round;
                pen.EndCap = LineCap.Round;
                if (spinning)
                {
                    g.DrawArc(pen, inner, _spin * 360f, 100f);
                }
                else
                {
                    g.DrawArc(pen, inner, -45f, 275f);
                    float ax = inner.Right - S(0.5f);
                    float ay = inner.Y + inner.Height * 0.22f;
                    g.DrawLine(pen, ax, ay, ax - S(2.8f), ay);
                    g.DrawLine(pen, ax, ay, ax, ay + S(2.8f));
                }
            }
        }

        private void DrawDeviceRow(Graphics g, CardState card, RectangleF rect)
        {
            bool loading = card.Reading == null;
            bool connected = !loading && card.Reading.Connected;
            bool success = !loading && card.Reading.Success;
            bool charging = success && card.Reading.Charging;
            bool full = success && card.Reading.Full;
            bool sleeping = !loading && card.Reading.IsSleeping;
            bool failed = !loading && connected && !success && !sleeping;
            bool notConnected = !loading && !connected;
            bool offline = !loading && card.Reading.IsOffline;
            bool online = connected && !offline;

            TextPalette pal = _appearance.Text;
            Color iconColor = online ? pal.Icon : UiDraw.Scale(pal.Icon, 0.51f);
            RectangleF badge = new RectangleF(rect.X, rect.Y + S(9), S(30), S(30));
            if (card.IsMouse)
            {
                UiDraw.DrawMouseIcon(g, badge, iconColor);
            }
            else
            {
                UiDraw.DrawKeyboardIcon(g, badge, iconColor);
            }

            float textX = rect.X + S(40);
            using (SolidBrush b = new SolidBrush(online ? pal.Secondary : UiDraw.Scale(pal.Secondary, 0.65f)))
            {
                g.DrawString(card.IsMouse ? "鼠标" : "键盘", _labelFont, b, textX, rect.Y + S(4));
            }

            Color brandColor = online ? pal.Accent : UiDraw.Scale(pal.Accent, 0.64f);
            using (SolidBrush b = new SolidBrush(brandColor))
            {
                g.DrawString(card.Brand, _brandFont, b, textX, rect.Y + S(15));
            }

            Color modelColor = online ? pal.Primary : UiDraw.Scale(pal.Primary, 0.485f);
            using (SolidBrush shadow = new SolidBrush(Color.FromArgb(45, 0, 0, 0)))
            {
                g.DrawString(card.Model, _modelFont, shadow, textX, rect.Y + S(29));
            }
            using (SolidBrush b = new SolidBrush(modelColor))
            {
                g.DrawString(card.Model, _modelFont, b, textX, rect.Y + S(28));
            }

            bool stale = false;
            int displayPercent = -1;
            if (success)
            {
                if (card.IsMouse && charging)
                {
                    if (card.LastRealPercent >= 0)
                    {
                        displayPercent = card.LastRealPercent;
                        stale = true;
                    }
                }
                else
                {
                    displayPercent = card.Reading.Percent;
                }
            }
            else if (card.IsMouse && card.LastRealPercent >= 0 && (failed || notConnected))
            {
                displayPercent = card.LastRealPercent;
                stale = true;
            }

            Color percentColor;
            if (stale) percentColor = UiDraw.Scale(pal.Primary, 0.69f);
            else if (success) percentColor = UiDraw.Lighten(pal.Primary, 0.03f);
            else percentColor = UiDraw.Scale(pal.Primary, 0.58f);

            string percentText = displayPercent >= 0 ? displayPercent + "%" : "--";
            SizeF percentSize = g.MeasureString(percentText, _pctFont);
            float percentY = rect.Y + S(14);
            float percentRight = rect.Right - S(22);
            float percentX = percentRight - percentSize.Width;

            float batteryW = S(17);
            float batteryH = S(9);
            float batteryX = percentX - S(5) - batteryW;
            float batteryY = percentY + (percentSize.Height - batteryH) / 2f - S(0.5f);
            UiDraw.DrawBatteryIcon(g, new RectangleF(batteryX, batteryY, batteryW, batteryH),
                iconColor, displayPercent, charging);

            using (SolidBrush shadow = new SolidBrush(Color.FromArgb(40, 0, 0, 0)))
            {
                g.DrawString(percentText, _pctFont, shadow, percentX, percentY + S(1));
            }
            using (SolidBrush b = new SolidBrush(percentColor))
            {
                g.DrawString(percentText, _pctFont, b, percentX, percentY);
            }

            if (charging)
            {
                UiDraw.DrawBolt(g, new RectangleF(rect.Right - S(16), rect.Y + S(16), S(7), S(11)),
                    UiDraw.Lighten(pal.Primary, 0.10f), 0f);
            }

            string status = null;
            if (loading)
            {
                status = "读取中…";
            }
            else if (stale)
            {
                status = "上次读数";
            }
            else if (notConnected)
            {
                status = "未连接";
            }
            else if (full)
            {
                status = "已充满";
            }
            else if (sleeping)
            {
                status = "休眠";
            }
            else if (offline)
            {
                status = "未连接";
            }
            else if (failed)
            {
                status = string.IsNullOrEmpty(card.Reading.Error) ? "读取失败" : card.Reading.Error;
            }

            if (!string.IsNullOrEmpty(status))
            {
                SizeF statusSize = g.MeasureString(status, _statusFont);
                using (SolidBrush b = new SolidBrush(UiDraw.Scale(pal.Secondary, 0.96f)))
                {
                    g.DrawString(status, _statusFont, b, percentRight - statusSize.Width, rect.Y + S(33));
                }
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && !_disposed)
            {
                _disposed = true;
                _fadeTimer.Stop();
                _fadeTimer.Dispose();
                _spinTimer.Stop();
                _spinTimer.Dispose();
                _labelFont.Dispose();
                _brandFont.Dispose();
                _modelFont.Dispose();
                _pctFont.Dispose();
                _statusFont.Dispose();
            }
            base.Dispose(disposing);
        }
    }

    internal sealed class SettingsForm : Form
    {
        private const float LogicalWidth = 296f;
        private const float LogicalHeight = 330f;
        private readonly TrayApp _app;
        private readonly Appearance _appearance;
        private readonly float _scale;
        private readonly Font _titleFont;
        private readonly Font _sectionFont;
        private readonly Font _valueFont;
        private readonly Font _chipFont;
        private readonly Font _chipLabelFont;
        private readonly Font _resetFont;
        private RectangleF _closeRect;
        private RectangleF _sliderHit;
        private RectangleF _resetRect;
        private RectangleF[] _swatchRects;
        private RectangleF[] _chipRects;
        private float _trackX;
        private float _trackW;
        private float _trackY;
        private bool _hoverClose;
        private bool _hoverReset;
        private bool _hoverCollapse;
        private int _hoverSwatch = -1;
        private int _hoverChip = -1;
        private int _dragStrip = -1;
        private int _pickerTarget = -1;
        private float _hue;
        private float _sat;
        private float _val;
        private RectangleF _collapseRect;
        private RectangleF _previewRect;
        private RectangleF[] _stripHits;
        private float _stripX;
        private float _stripW;
        private float[] _stripYs;
        private bool _windowDrag;
        private Point _dragOffset;

        public SettingsForm(TrayApp app, Appearance appearance)
        {
            _app = app;
            _appearance = appearance;
            using (Graphics g = Graphics.FromHwnd(IntPtr.Zero))
            {
                _scale = g.DpiX / 96f;
            }
            if (_scale < 0.9f) _scale = 1f;
            if (_scale > 2.5f) _scale = 2.5f;

            this.AutoScaleMode = AutoScaleMode.None;
            this.FormBorderStyle = FormBorderStyle.None;
            this.ShowInTaskbar = false;
            this.TopMost = true;
            this.StartPosition = FormStartPosition.Manual;
            this.BackColor = Color.FromArgb(32, 35, 42);
            this.DoubleBuffered = true;
            this.KeyPreview = true;
            this.Text = "DeviceBatteryTraySettings";
            this.SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                          ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);

            _titleFont = new Font("Microsoft YaHei UI", 10.5f, FontStyle.Bold, GraphicsUnit.Point);
            _sectionFont = new Font("Microsoft YaHei UI", 7.5f, FontStyle.Regular, GraphicsUnit.Point);
            _valueFont = new Font("Segoe UI", 8.5f, FontStyle.Regular, GraphicsUnit.Point);
            _chipFont = new Font("Segoe UI", 9.5f, FontStyle.Regular, GraphicsUnit.Point);
            _chipLabelFont = new Font("Microsoft YaHei UI", 6.5f, FontStyle.Regular, GraphicsUnit.Point);
            _resetFont = new Font("Microsoft YaHei UI", 7.5f, FontStyle.Regular, GraphicsUnit.Point);

            this.ClientSize = new Size(SI(LogicalWidth), SI(LogicalHeight));
            UpdateLayout();
            this.Resize += delegate { UpdateLayout(); };
            this.MouseDown += SettingsMouseDown;
            this.MouseMove += SettingsMouseMove;
            this.MouseUp += SettingsMouseUp;
            this.MouseLeave += delegate { ClearHover(); };
            this.KeyDown += delegate(object sender, KeyEventArgs e)
            {
                if (e.KeyCode == Keys.Escape) Close();
            };
        }

        private int SI(float value)
        {
            return (int)Math.Round(value * _scale);
        }

        private float S(float value)
        {
            return value * _scale;
        }

        private void UpdateLayout()
        {
            float w = LogicalWidth;
            _closeRect = new RectangleF(S(w - 38), S(14), S(24), S(24));
            _trackX = S(20);
            _trackW = S(w - 40);
            _trackY = S(88);
            _sliderHit = new RectangleF(S(14), S(76), S(w - 28), S(26));
            _swatchRects = new RectangleF[6];
            for (int i = 0; i < 6; i++)
            {
                _swatchRects[i] = new RectangleF(S(20 + i * 38), S(146), S(26), S(26));
            }
            _chipRects = new RectangleF[5];
            for (int i = 0; i < 5; i++)
            {
                _chipRects[i] = new RectangleF(S(20 + i * 52), S(220), S(44), S(34));
            }
            bool pickerOpen = _pickerTarget >= 0;
            _resetRect = new RectangleF(S(16), S(pickerOpen ? 396f : 292f), S(90), S(22));
            if (pickerOpen)
            {
                _collapseRect = new RectangleF(S(w - 64), S(282), S(40), S(20));
                _previewRect = new RectangleF(S(w - 38), S(283), S(18), S(18));
                _stripX = S(56);
                _stripW = S(w - 76);
                _stripYs = new float[] { S(316), S(344), S(372) };
                _stripHits = new RectangleF[3];
                for (int i = 0; i < 3; i++)
                {
                    _stripHits[i] = new RectangleF(S(50), _stripYs[i] - S(10), S(w - 64), S(24));
                }
            }
            int targetHeight = SI(pickerOpen ? 430f : LogicalHeight);
            if (ClientSize.Height != targetHeight)
            {
                ClientSize = new Size(SI(w), targetHeight);
                ClampToScreen();
            }
        }

        private void ClampToScreen()
        {
            Screen screen = Screen.FromPoint(Location);
            Rectangle work = screen.WorkingArea;
            int x = Math.Max(work.Left + 8, Math.Min(Left, work.Right - Width - 8));
            int y = Math.Max(work.Top + 8, Math.Min(Top, work.Bottom - Height - 8));
            if (x != Left || y != Top) Location = new Point(x, y);
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            try
            {
                int cornerPreference = 2;
                Native.DwmSetWindowAttribute(Handle, 33, ref cornerPreference, 4);
            }
            catch { }
        }

        protected override void OnPaintBackground(PaintEventArgs e)
        {
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;

            float w = Width;
            float h = Height;
            using (GraphicsPath card = UiDraw.RoundedRect(new RectangleF(0, 0, w, h), S(8)))
            using (SolidBrush bg = new SolidBrush(Color.FromArgb(32, 35, 42)))
            {
                g.FillPath(bg, card);
            }
            using (GraphicsPath outline = UiDraw.RoundedRect(new RectangleF(0.5f, 0.5f, w - 1, h - 1), S(8)))
            using (Pen border = new Pen(Color.FromArgb(52, 58, 70), 1f))
            {
                g.DrawPath(border, outline);
            }

            using (SolidBrush b = new SolidBrush(Color.FromArgb(228, 233, 242)))
            {
                g.DrawString("设置", _titleFont, b, S(20), S(15));
            }
            DrawClose(g);

            Color sectionColor = Color.FromArgb(122, 128, 140);
            using (SolidBrush b = new SolidBrush(sectionColor))
            {
                g.DrawString("透明度", _sectionFont, b, S(20), S(58));
                g.DrawString("面板颜色", _sectionFont, b, S(20), S(122));
                g.DrawString("字体风格", _sectionFont, b, S(20), S(196));
            }

            string value = _appearance.Transparency + "%";
            SizeF valueSize = g.MeasureString(value, _valueFont);
            using (SolidBrush b = new SolidBrush(Color.FromArgb(190, 198, 212)))
            {
                g.DrawString(value, _valueFont, b, w - S(20) - valueSize.Width, S(56));
            }
            DrawSlider(g);
            DrawSwatches(g);
            DrawChips(g);
            if (_pickerTarget >= 0) DrawPicker(g);

            Color resetColor = _hoverReset ? Color.FromArgb(190, 198, 212) : sectionColor;
            float resetY = _resetRect.Y + S(4);
            using (SolidBrush b = new SolidBrush(resetColor))
            {
                g.DrawString("恢复默认", _resetFont, b, S(20), resetY);
            }
            if (_hoverReset)
            {
                SizeF resetSize = g.MeasureString("恢复默认", _resetFont);
                using (Pen pen = new Pen(resetColor, 1f))
                {
                    g.DrawLine(pen, S(20), resetY + resetSize.Height - S(2),
                        S(20) + resetSize.Width - S(4), resetY + resetSize.Height - S(2));
                }
            }
        }

        private void DrawClose(Graphics g)
        {
            Color color = _hoverClose ? Color.FromArgb(228, 234, 243) : Color.FromArgb(140, 146, 158);
            float pad = S(8);
            using (Pen pen = new Pen(color, S(1.3f)))
            {
                pen.StartCap = LineCap.Round;
                pen.EndCap = LineCap.Round;
                g.DrawLine(pen, _closeRect.X + pad, _closeRect.Y + pad,
                    _closeRect.Right - pad, _closeRect.Bottom - pad);
                g.DrawLine(pen, _closeRect.Right - pad, _closeRect.Y + pad,
                    _closeRect.X + pad, _closeRect.Bottom - pad);
            }
        }

        private void DrawSlider(Graphics g)
        {
            float t = _appearance.Transparency / 100f;
            float knobX = _trackX + _trackW * t;
            float centerY = _trackY + S(2);
            using (GraphicsPath track = UiDraw.RoundedRect(new RectangleF(_trackX, _trackY, _trackW, S(4)), S(2)))
            using (SolidBrush b = new SolidBrush(Color.FromArgb(52, 57, 68)))
            {
                g.FillPath(b, track);
            }
            if (t > 0f)
            {
                using (GraphicsPath fill = UiDraw.RoundedRect(new RectangleF(_trackX, _trackY, Math.Max(S(4), _trackW * t), S(4)), S(2)))
                using (SolidBrush b = new SolidBrush(Color.FromArgb(130, 158, 198)))
                {
                    g.FillPath(b, fill);
                }
            }
            float radius = _dragStrip == 0 ? S(8) : S(7);
            using (SolidBrush b = new SolidBrush(Color.FromArgb(228, 234, 243)))
            {
                g.FillEllipse(b, knobX - radius, centerY - radius, radius * 2f, radius * 2f);
            }
        }

        private void DrawSwatches(Graphics g)
        {
            for (int i = 0; i < _swatchRects.Length; i++)
            {
                RectangleF rect = _swatchRects[i];
                if (i < Appearance.PanelPresets.Length)
                {
                    using (SolidBrush b = new SolidBrush(Appearance.PanelPresets[i]))
                    {
                        g.FillEllipse(b, rect);
                    }
                }
                else
                {
                    Rectangle pie = Rectangle.Round(rect);
                    for (int s = 0; s < 12; s++)
                    {
                        using (SolidBrush b = new SolidBrush(UiDraw.FromHsv(s * 30f, 0.55f, 0.85f)))
                        {
                            g.FillPie(b, pie, s * 30, 30);
                        }
                    }
                    RectangleF inner = new RectangleF(rect.X + S(5), rect.Y + S(5), rect.Width - S(10), rect.Height - S(10));
                    Color innerColor = _appearance.PanelPreset == Appearance.CustomPanelIndex
                        ? _appearance.CustomPanel
                        : Color.FromArgb(32, 35, 42);
                    using (SolidBrush b = new SolidBrush(innerColor))
                    {
                        g.FillEllipse(b, inner);
                    }
                }

                bool selected = _appearance.PanelPreset == i;
                if (selected || _hoverSwatch == i)
                {
                    RectangleF ring = new RectangleF(rect.X - S(3.5f), rect.Y - S(3.5f),
                        rect.Width + S(7), rect.Height + S(7));
                    Color ringColor = selected ? Color.FromArgb(205, 214, 228) : Color.FromArgb(110, 118, 132);
                    using (Pen pen = new Pen(ringColor, selected ? S(1.6f) : S(1f)))
                    {
                        g.DrawEllipse(pen, ring);
                    }
                }
            }
        }

        private void DrawChips(Graphics g)
        {
            for (int i = 0; i < _chipRects.Length; i++)
            {
                RectangleF rect = _chipRects[i];
                bool selected = _appearance.TextPreset == i;
                Color bg = selected ? Color.FromArgb(54, 60, 74)
                    : (_hoverChip == i ? Color.FromArgb(48, 53, 64) : Color.FromArgb(42, 46, 56));
                using (GraphicsPath chip = UiDraw.RoundedRect(rect, S(8)))
                using (SolidBrush b = new SolidBrush(bg))
                {
                    g.FillPath(b, chip);
                }
                using (GraphicsPath chip = UiDraw.RoundedRect(
                    new RectangleF(rect.X + 0.5f, rect.Y + 0.5f, rect.Width - 1, rect.Height - 1), S(8)))
                using (Pen pen = new Pen(selected ? Color.FromArgb(130, 158, 198) : Color.FromArgb(58, 64, 76),
                    selected ? S(1.4f) : S(1f)))
                {
                    g.DrawPath(pen, chip);
                }

                TextPalette palette = i < Appearance.TextPresets.Length
                    ? Appearance.TextPresets[i]
                    : TextPalette.FromPrimary(_appearance.CustomText);
                SizeF aaSize = g.MeasureString("Aa", _chipFont);
                using (SolidBrush b = new SolidBrush(palette.Primary))
                {
                    g.DrawString("Aa", _chipFont, b,
                        rect.X + (rect.Width - aaSize.Width) / 2f,
                        rect.Y + (rect.Height - aaSize.Height) / 2f);
                }

                string label = Appearance.TextPresetNames[i];
                SizeF labelSize = g.MeasureString(label, _chipLabelFont);
                using (SolidBrush b = new SolidBrush(selected ? Color.FromArgb(190, 198, 212) : Color.FromArgb(110, 116, 128)))
                {
                    g.DrawString(label, _chipLabelFont, b,
                        rect.X + (rect.Width - labelSize.Width) / 2f, S(258));
                }
            }
        }

        private void DrawPicker(Graphics g)
        {
            string title = _pickerTarget == 0 ? "自定义面板色" : "自定义字体色";
            using (SolidBrush b = new SolidBrush(Color.FromArgb(122, 128, 140)))
            {
                g.DrawString(title, _sectionFont, b, S(20), S(284));
            }
            Color collapseColor = _hoverCollapse ? Color.FromArgb(190, 198, 212) : Color.FromArgb(122, 128, 140);
            using (SolidBrush b = new SolidBrush(collapseColor))
            {
                g.DrawString("收起", _sectionFont, b, _collapseRect.X, S(284));
            }

            Color current = _pickerTarget == 0 ? _appearance.CustomPanel : _appearance.CustomText;
            using (SolidBrush b = new SolidBrush(current))
            {
                g.FillEllipse(b, _previewRect);
            }
            using (Pen pen = new Pen(Color.FromArgb(70, 76, 88), 1f))
            {
                g.DrawEllipse(pen, _previewRect);
            }

            string[] labels = { "色相", "饱和", "亮度" };
            float[] values = { _hue / 360f, _sat, _val };
            for (int i = 0; i < 3; i++)
            {
                using (SolidBrush b = new SolidBrush(Color.FromArgb(110, 116, 128)))
                {
                    g.DrawString(labels[i], _chipLabelFont, b, S(20), _stripYs[i] - S(5));
                }
                RectangleF track = new RectangleF(_stripX, _stripYs[i], _stripW, S(4));
                using (GraphicsPath path = UiDraw.RoundedRect(track, S(2)))
                {
                    if (i == 0)
                    {
                        using (LinearGradientBrush br = new LinearGradientBrush(track, Color.White, Color.White, 0f))
                        {
                            ColorBlend blend = new ColorBlend();
                            blend.Positions = new float[] { 0f, 1f / 6f, 2f / 6f, 3f / 6f, 4f / 6f, 5f / 6f, 1f };
                            blend.Colors = new Color[]
                            {
                                UiDraw.FromHsv(0f, 0.7f, 0.9f), UiDraw.FromHsv(60f, 0.7f, 0.9f),
                                UiDraw.FromHsv(120f, 0.7f, 0.9f), UiDraw.FromHsv(180f, 0.7f, 0.9f),
                                UiDraw.FromHsv(240f, 0.7f, 0.9f), UiDraw.FromHsv(300f, 0.7f, 0.9f),
                                UiDraw.FromHsv(360f, 0.7f, 0.9f)
                            };
                            br.InterpolationColors = blend;
                            g.FillPath(br, path);
                        }
                    }
                    else
                    {
                        Color from = i == 1 ? UiDraw.FromHsv(_hue, 0f, _val) : UiDraw.FromHsv(_hue, _sat, 0f);
                        Color to = i == 1 ? UiDraw.FromHsv(_hue, 1f, _val) : UiDraw.FromHsv(_hue, _sat, 1f);
                        using (LinearGradientBrush br = new LinearGradientBrush(track, from, to, 0f))
                        {
                            g.FillPath(br, path);
                        }
                    }
                }
                float knobX = _stripX + _stripW * values[i];
                float centerY = _stripYs[i] + S(2);
                float radius = _dragStrip == i + 1 ? S(7) : S(6);
                using (SolidBrush b = new SolidBrush(Color.FromArgb(228, 234, 243)))
                {
                    g.FillEllipse(b, knobX - radius, centerY - radius, radius * 2f, radius * 2f);
                }
            }
        }

        private void SettingsMouseDown(object sender, MouseEventArgs e)
        {
            if (e.Button != MouseButtons.Left) return;
            PointF p = new PointF(e.X, e.Y);

            if (_closeRect.Contains(p))
            {
                Close();
                return;
            }
            if (_resetRect.Contains(p))
            {
                _appearance.Reset();
                Apply(true);
                return;
            }
            for (int i = 0; i < _swatchRects.Length; i++)
            {
                if (_swatchRects[i].Contains(p))
                {
                    if (i == Appearance.CustomPanelIndex) TogglePicker(0);
                    else
                    {
                        _appearance.PanelPreset = i;
                        Apply(true);
                    }
                    return;
                }
            }
            for (int i = 0; i < _chipRects.Length; i++)
            {
                if (_chipRects[i].Contains(p))
                {
                    if (i == Appearance.CustomTextIndex) TogglePicker(1);
                    else
                    {
                        _appearance.TextPreset = i;
                        Apply(true);
                    }
                    return;
                }
            }
            if (_pickerTarget >= 0)
            {
                if (_collapseRect.Contains(p))
                {
                    ClosePicker();
                    return;
                }
                for (int i = 0; i < _stripHits.Length; i++)
                {
                    if (_stripHits[i].Contains(p))
                    {
                        _dragStrip = i + 1;
                        Capture = true;
                        UpdateStrip(_dragStrip, e.X);
                        ApplyPicker(false);
                        return;
                    }
                }
            }
            if (_sliderHit.Contains(p))
            {
                _dragStrip = 0;
                Capture = true;
                UpdateSlider(e.X);
                Apply(false);
                return;
            }

            _windowDrag = true;
            _dragOffset = new Point(Cursor.Position.X - Left, Cursor.Position.Y - Top);
            Capture = true;
        }

        private void SettingsMouseMove(object sender, MouseEventArgs e)
        {
            if (_dragStrip >= 0)
            {
                if ((Control.MouseButtons & MouseButtons.Left) == 0)
                {
                    int strip = _dragStrip;
                    _dragStrip = -1;
                    Capture = false;
                    if (strip == 0) Apply(true);
                    else ApplyPicker(true);
                    return;
                }
                if (_dragStrip == 0)
                {
                    UpdateSlider(e.X);
                    Apply(false);
                }
                else
                {
                    UpdateStrip(_dragStrip, e.X);
                    ApplyPicker(false);
                }
                return;
            }
            if (_windowDrag)
            {
                if ((Control.MouseButtons & MouseButtons.Left) == 0)
                {
                    _windowDrag = false;
                    Capture = false;
                    return;
                }
                Location = new Point(Cursor.Position.X - _dragOffset.X, Cursor.Position.Y - _dragOffset.Y);
                return;
            }

            PointF p = new PointF(e.X, e.Y);
            bool hoverClose = _closeRect.Contains(p);
            bool hoverReset = _resetRect.Contains(p);
            bool hoverCollapse = _pickerTarget >= 0 && _collapseRect.Contains(p);
            int hoverSwatch = HitIndex(_swatchRects, p);
            int hoverChip = HitIndex(_chipRects, p);
            bool hoverSlider = _sliderHit.Contains(p);
            bool hoverStrip = _pickerTarget >= 0 && HitIndex(_stripHits, p) >= 0;
            if (hoverClose != _hoverClose || hoverReset != _hoverReset || hoverCollapse != _hoverCollapse ||
                hoverSwatch != _hoverSwatch || hoverChip != _hoverChip)
            {
                _hoverClose = hoverClose;
                _hoverReset = hoverReset;
                _hoverCollapse = hoverCollapse;
                _hoverSwatch = hoverSwatch;
                _hoverChip = hoverChip;
                Invalidate();
            }
            Cursor desired = (hoverClose || hoverReset || hoverCollapse || hoverSwatch >= 0 || hoverChip >= 0 || hoverSlider || hoverStrip)
                ? Cursors.Hand
                : Cursors.Default;
            if (Cursor != desired) Cursor = desired;
        }

        private void SettingsMouseUp(object sender, MouseEventArgs e)
        {
            if (_dragStrip >= 0)
            {
                int strip = _dragStrip;
                _dragStrip = -1;
                Capture = false;
                if (strip == 0) Apply(true);
                else ApplyPicker(true);
            }
            if (_windowDrag)
            {
                _windowDrag = false;
                Capture = false;
            }
        }

        private void ClearHover()
        {
            if (_hoverClose || _hoverReset || _hoverCollapse || _hoverSwatch >= 0 || _hoverChip >= 0)
            {
                _hoverClose = false;
                _hoverReset = false;
                _hoverCollapse = false;
                _hoverSwatch = -1;
                _hoverChip = -1;
                Invalidate();
            }
            Cursor = Cursors.Default;
        }

        private static int HitIndex(RectangleF[] rects, PointF p)
        {
            for (int i = 0; i < rects.Length; i++)
            {
                if (rects[i].Contains(p)) return i;
            }
            return -1;
        }

        private void UpdateSlider(float x)
        {
            float t = (x - _trackX) / _trackW;
            if (t < 0f) t = 0f;
            if (t > 1f) t = 1f;
            _appearance.Transparency = (int)Math.Round(t * 100f);
        }

        private void TogglePicker(int target)
        {
            if (_pickerTarget == target)
            {
                ClosePicker();
                return;
            }
            _pickerTarget = target;
            Color current = target == 0 ? _appearance.CustomPanel : _appearance.CustomText;
            float h, s, v;
            UiDraw.ToHsv(current, out h, out s, out v);
            _hue = h;
            _sat = s;
            _val = v;
            if (target == 0) _appearance.PanelPreset = Appearance.CustomPanelIndex;
            else _appearance.TextPreset = Appearance.CustomTextIndex;
            UpdateLayout();
            Apply(true);
        }

        private void ClosePicker()
        {
            _pickerTarget = -1;
            _dragStrip = -1;
            UpdateLayout();
            Invalidate();
        }

        private void UpdateStrip(int strip, float x)
        {
            float t = (x - _stripX) / _stripW;
            if (t < 0f) t = 0f;
            if (t > 1f) t = 1f;
            if (strip == 1) _hue = t * 360f;
            else if (strip == 2) _sat = t;
            else _val = t;
        }

        private void ApplyPicker(bool persist)
        {
            Color color = UiDraw.FromHsv(_hue, _sat, _val);
            if (_pickerTarget == 0) _appearance.CustomPanel = color;
            else _appearance.CustomText = color;
            Apply(persist);
        }

        private void Apply(bool persist)
        {
            _app.ApplyAppearance(persist);
            Invalidate();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _titleFont.Dispose();
                _sectionFont.Dispose();
                _valueFont.Dispose();
                _chipFont.Dispose();
                _chipLabelFont.Dispose();
                _resetFont.Dispose();
            }
            base.Dispose(disposing);
        }
    }

    internal static class UiDraw
    {
        public static GraphicsPath RoundedRect(RectangleF rect, float radius)
        {
            GraphicsPath path = new GraphicsPath();
            float d = radius * 2f;
            if (d > rect.Width) d = rect.Width;
            if (d > rect.Height) d = rect.Height;
            if (d <= 0f)
            {
                path.AddRectangle(rect);
                return path;
            }
            path.AddArc(rect.X, rect.Y, d, d, 180f, 90f);
            path.AddArc(rect.Right - d, rect.Y, d, d, 270f, 90f);
            path.AddArc(rect.Right - d, rect.Bottom - d, d, d, 0f, 90f);
            path.AddArc(rect.X, rect.Bottom - d, d, d, 90f, 90f);
            path.CloseFigure();
            return path;
        }

        public static void DrawSpacedText(Graphics g, string text, Font font, Brush brush, float x, float y, float spacing)
        {
            float cx = x;
            for (int i = 0; i < text.Length; i++)
            {
                string ch = text.Substring(i, 1);
                g.DrawString(ch, font, brush, cx, y);
                cx += g.MeasureString(ch, font).Width + spacing;
            }
        }

        public static void DrawMouseIcon(Graphics g, RectangleF badge, Color color)
        {
            float cx = badge.X + badge.Width / 2f;
            float w = badge.Width * 0.32f;
            float h = badge.Height * 0.48f;
            float y = badge.Y + badge.Height * 0.25f;
            using (Pen pen = new Pen(color, badge.Width * 0.036f))
            {
                pen.LineJoin = LineJoin.Round;
                using (GraphicsPath body = RoundedRect(new RectangleF(cx - w / 2f, y, w, h), w / 2f))
                {
                    g.DrawPath(pen, body);
                }
                g.DrawLine(pen, cx, y + badge.Height * 0.025f, cx, y + h * 0.42f);
                using (SolidBrush brush = new SolidBrush(color))
                using (GraphicsPath wheel = RoundedRect(new RectangleF(cx - w * 0.1f, y + h * 0.13f, w * 0.2f, h * 0.26f), w * 0.1f))
                {
                    g.FillPath(brush, wheel);
                }
            }
        }

        public static void DrawKeyboardIcon(Graphics g, RectangleF badge, Color color)
        {
            float w = badge.Width * 0.58f;
            float h = badge.Height * 0.34f;
            float x = badge.X + (badge.Width - w) / 2f;
            float y = badge.Y + (badge.Height - h) / 2f;
            using (Pen pen = new Pen(color, badge.Width * 0.034f))
            {
                pen.LineJoin = LineJoin.Round;
                using (GraphicsPath body = RoundedRect(new RectangleF(x, y, w, h), badge.Width * 0.06f))
                {
                    g.DrawPath(pen, body);
                }
                using (SolidBrush brush = new SolidBrush(color))
                {
                    float keyW = w * 0.1f;
                    float keyH = h * 0.14f;
                    float gapX = w * 0.055f;
                    float gapY = h * 0.12f;
                    float startX = x + w * 0.09f;
                    for (int row = 0; row < 3; row++)
                    {
                        for (int col = 0; col < 5; col++)
                        {
                            float kx = startX + col * (keyW + gapX);
                            float ky = y + h * 0.16f + row * (keyH + gapY);
                            using (GraphicsPath key = RoundedRect(new RectangleF(kx, ky, keyW, keyH), keyH * 0.3f))
                            {
                                g.FillPath(brush, key);
                            }
                        }
                    }
                    using (GraphicsPath space = RoundedRect(new RectangleF(x + w * 0.32f, y + h * 0.72f, w * 0.36f, keyH), keyH * 0.3f))
                    {
                        g.FillPath(brush, space);
                    }
                }
            }
        }

        public static void DrawBatteryIcon(Graphics g, RectangleF rect, Color color, int percent, bool charging)
        {
            float terminalWidth = rect.Width * 0.14f;
            float gap = rect.Width * 0.06f;
            float bodyWidth = rect.Width - terminalWidth - gap;
            float bodyHeight = rect.Height;

            using (Pen pen = new Pen(color, Math.Max(1f, rect.Height * 0.11f)))
            {
                pen.LineJoin = LineJoin.Round;
                using (GraphicsPath body = RoundedRect(new RectangleF(rect.X, rect.Y, bodyWidth, bodyHeight), rect.Height * 0.22f))
                {
                    g.DrawPath(pen, body);
                }

                float terminalHeight = bodyHeight * 0.46f;
                using (GraphicsPath terminal = RoundedRect(new RectangleF(
                    rect.X + bodyWidth + gap, rect.Y + (bodyHeight - terminalHeight) / 2f, terminalWidth, terminalHeight),
                    rect.Height * 0.1f))
                using (SolidBrush brush = new SolidBrush(color))
                {
                    g.FillPath(brush, terminal);
                }
            }

            if (percent > 0)
            {
                float pad = bodyWidth * 0.12f;
                float maxWidth = bodyWidth - pad * 2f;
                float fillWidth = maxWidth * Math.Min(100, percent) / 100f;
                if (fillWidth < Math.Max(1f, pad * 0.6f)) fillWidth = Math.Max(1f, pad * 0.6f);
                RectangleF fill = new RectangleF(rect.X + pad, rect.Y + pad, fillWidth, bodyHeight - pad * 2f);
                Color fillColor = charging
                    ? Color.FromArgb(190, UiDraw.Lighten(color, 0.25f))
                    : Color.FromArgb(150, color.R, color.G, color.B);
                using (SolidBrush brush = new SolidBrush(fillColor))
                {
                    g.FillRectangle(brush, fill);
                }
            }
        }

        public static void DrawBolt(Graphics g, RectangleF rect, Color color, float glowWidth)
        {
            PointF[] points = new PointF[]
            {
                new PointF(rect.X + rect.Width * 0.56f, rect.Y),
                new PointF(rect.X + rect.Width, rect.Y),
                new PointF(rect.X + rect.Width * 0.58f, rect.Y + rect.Height * 0.45f),
                new PointF(rect.X + rect.Width * 0.88f, rect.Y + rect.Height * 0.45f),
                new PointF(rect.X + rect.Width * 0.22f, rect.Y + rect.Height),
                new PointF(rect.X + rect.Width * 0.44f, rect.Y + rect.Height * 0.58f),
                new PointF(rect.X + rect.Width * 0.1f, rect.Y + rect.Height * 0.58f)
            };
            if (glowWidth > 0f)
            {
                using (Pen glow = new Pen(Color.FromArgb(48, color), glowWidth))
                {
                    glow.LineJoin = LineJoin.Round;
                    g.DrawPolygon(glow, points);
                }
            }
            using (SolidBrush brush = new SolidBrush(color))
            {
                g.FillPolygon(brush, points);
            }
        }

        public static Color Scale(Color c, float factor)
        {
            return Color.FromArgb(ClampByte(c.R * factor), ClampByte(c.G * factor), ClampByte(c.B * factor));
        }

        public static Color Lighten(Color c, float amount)
        {
            return Color.FromArgb(
                ClampByte(c.R + (255 - c.R) * amount),
                ClampByte(c.G + (255 - c.G) * amount),
                ClampByte(c.B + (255 - c.B) * amount));
        }

        public static Color Mix(Color a, Color b, float amount)
        {
            return Color.FromArgb(
                ClampByte(a.R + (b.R - a.R) * amount),
                ClampByte(a.G + (b.G - a.G) * amount),
                ClampByte(a.B + (b.B - a.B) * amount));
        }

        public static Color FromHsv(float hue, float saturation, float value)
        {
            int hi = (int)Math.Floor(hue / 60f) % 6;
            float f = hue / 60f - (float)Math.Floor(hue / 60f);
            float p = value * (1f - saturation);
            float q = value * (1f - f * saturation);
            float t = value * (1f - (1f - f) * saturation);
            float r, g, b;
            switch (hi)
            {
                case 0: r = value; g = t; b = p; break;
                case 1: r = q; g = value; b = p; break;
                case 2: r = p; g = value; b = t; break;
                case 3: r = p; g = q; b = value; break;
                case 4: r = t; g = p; b = value; break;
                default: r = value; g = p; b = q; break;
            }
            return Color.FromArgb(ClampByte(r * 255f), ClampByte(g * 255f), ClampByte(b * 255f));
        }

        public static void ToHsv(Color c, out float hue, out float saturation, out float value)
        {
            float r = c.R / 255f;
            float g = c.G / 255f;
            float b = c.B / 255f;
            float max = Math.Max(r, Math.Max(g, b));
            float min = Math.Min(r, Math.Min(g, b));
            float delta = max - min;
            value = max;
            saturation = max <= 0f ? 0f : delta / max;
            if (delta <= 0f) hue = 0f;
            else if (max == r) hue = 60f * (((g - b) / delta) % 6f);
            else if (max == g) hue = 60f * ((b - r) / delta + 2f);
            else hue = 60f * ((r - g) / delta + 4f);
            if (hue < 0f) hue += 360f;
        }

        private static byte ClampByte(float v)
        {
            if (v < 0f) return 0;
            if (v > 255f) return 255;
            return (byte)Math.Round(v);
        }

        public static void DrawCheck(Graphics g, RectangleF rect, Color color, float width)
        {
            using (Pen pen = new Pen(color, width))
            {
                pen.StartCap = LineCap.Round;
                pen.EndCap = LineCap.Round;
                pen.LineJoin = LineJoin.Round;
                g.DrawLines(pen, new PointF[]
                {
                    new PointF(rect.X + rect.Width * 0.08f, rect.Y + rect.Height * 0.52f),
                    new PointF(rect.X + rect.Width * 0.4f, rect.Y + rect.Height * 0.84f),
                    new PointF(rect.X + rect.Width * 0.94f, rect.Y + rect.Height * 0.16f)
                });
            }
        }
    }

    internal static class TrayIconFactory
    {
        public static Icon Create(int percent, bool charging, bool connected, out IntPtr hIcon)
        {
            Bitmap bmp = new Bitmap(32, 32, PixelFormat.Format32bppArgb);
            using (Graphics g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.Clear(Color.Transparent);

                Color shell = connected ? Color.FromArgb(240, 241, 243) : Color.FromArgb(130, 133, 140);
                using (Pen pen = new Pen(shell, 2f))
                {
                    pen.LineJoin = LineJoin.Round;
                    using (GraphicsPath path = UiDraw.RoundedRect(new RectangleF(5.5f, 9f, 17f, 14f), 3.5f))
                    {
                        g.DrawPath(pen, path);
                    }
                }
                using (SolidBrush brush = new SolidBrush(shell))
                using (GraphicsPath terminal = UiDraw.RoundedRect(new RectangleF(23f, 13f, 3.5f, 6f), 1.2f))
                {
                    g.FillPath(brush, terminal);
                }

                if (percent >= 0)
                {
                    int level = Math.Max(0, Math.Min(100, percent));
                    float innerWidth = 12f * level / 100f;
                    if (innerWidth > 0.8f)
                    {
                        Color fill = level < 20 ? Color.FromArgb(140, 143, 150) : Color.FromArgb(206, 208, 213);
                        using (SolidBrush brush = new SolidBrush(fill))
                        using (GraphicsPath path = UiDraw.RoundedRect(new RectangleF(8f, 11.5f, innerWidth, 9f), 2f))
                        {
                            g.FillPath(brush, path);
                        }
                    }
                }
                else if (connected)
                {
                    using (SolidBrush brush = new SolidBrush(Color.FromArgb(110, 130, 133, 140)))
                    {
                        g.FillRectangle(brush, 8f, 15f, 12f, 2f);
                    }
                }

                if (charging)
                {
                    PointF[] bolt = new PointF[]
                    {
                        new PointF(17f, 9f), new PointF(23f, 9f), new PointF(19.5f, 15f),
                        new PointF(22.5f, 15f), new PointF(14f, 25f), new PointF(16.5f, 17f),
                        new PointF(13.5f, 17f)
                    };
                    using (SolidBrush brush = new SolidBrush(Color.FromArgb(224, 197, 139)))
                    {
                        g.FillPolygon(brush, bolt);
                    }
                    using (Pen pen = new Pen(Color.FromArgb(120, 25, 26, 30), 1f))
                    {
                        pen.LineJoin = LineJoin.Round;
                        g.DrawPolygon(pen, bolt);
                    }
                }
            }

            hIcon = bmp.GetHicon();
            Icon icon = Icon.FromHandle(hIcon);
            bmp.Dispose();
            return icon;
        }
    }

    internal sealed class DarkMenuRenderer : ToolStripProfessionalRenderer
    {
        public DarkMenuRenderer()
            : base(new DarkColorTable())
        {
            this.RoundedEdges = false;
        }

        protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
        {
            e.TextColor = e.Item.Selected ? Color.White : Color.FromArgb(222, 227, 237);
            base.OnRenderItemText(e);
        }
    }

    internal sealed class DarkColorTable : ProfessionalColorTable
    {
        public override Color ToolStripDropDownBackground { get { return Color.FromArgb(32, 35, 42); } }
        public override Color ImageMarginGradientBegin { get { return Color.FromArgb(32, 35, 42); } }
        public override Color ImageMarginGradientMiddle { get { return Color.FromArgb(32, 35, 42); } }
        public override Color ImageMarginGradientEnd { get { return Color.FromArgb(32, 35, 42); } }
        public override Color MenuBorder { get { return Color.FromArgb(52, 58, 70); } }
        public override Color MenuItemSelected { get { return Color.FromArgb(45, 51, 64); } }
        public override Color MenuItemBorder { get { return Color.FromArgb(45, 51, 64); } }
        public override Color SeparatorDark { get { return Color.FromArgb(50, 55, 66); } }
        public override Color SeparatorLight { get { return Color.FromArgb(50, 55, 66); } }
    }

    internal static class LastState
    {
        private static string FilePath()
        {
            string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DeviceBatteryTray");
            Directory.CreateDirectory(dir);
            return Path.Combine(dir, "last-real-mouse.txt");
        }

        public static int LoadMousePercent()
        {
            try
            {
                string path = FilePath();
                if (!File.Exists(path)) return -1;
                string[] parts = File.ReadAllText(path).Trim().Split('|');
                int percent;
                if (!int.TryParse(parts[0], out percent) || percent < 0 || percent > 100) return -1;
                if (parts.Length > 1)
                {
                    DateTime when;
                    if (DateTime.TryParse(parts[1], out when) && (DateTime.Now - when).TotalDays > 7) return -1;
                }
                return percent;
            }
            catch { return -1; }
        }

        public static void SaveMousePercent(int percent)
        {
            try
            {
                File.WriteAllText(FilePath(), percent.ToString() + "|" + DateTime.Now.ToString("o"));
            }
            catch { }
        }

        private static string SettingsPath()
        {
            string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DeviceBatteryTray");
            Directory.CreateDirectory(dir);
            return Path.Combine(dir, "settings.txt");
        }

        public static Appearance LoadAppearance()
        {
            Appearance appearance = Appearance.CreateDefault();
            try
            {
                string path = SettingsPath();
                if (!File.Exists(path))
                {
                    MigrateGlassLevel(appearance);
                    return appearance;
                }
                string[] lines = File.ReadAllLines(path);
                for (int i = 0; i < lines.Length; i++)
                {
                    int eq = lines[i].IndexOf('=');
                    if (eq <= 0) continue;
                    string key = lines[i].Substring(0, eq).Trim();
                    string value = lines[i].Substring(eq + 1).Trim();
                    int number;
                    if (key == "transparency" && int.TryParse(value, out number))
                        appearance.Transparency = Math.Max(0, Math.Min(100, number));
                    else if (key == "panel" && int.TryParse(value, out number))
                        appearance.PanelPreset = Math.Max(0, Math.Min(Appearance.CustomPanelIndex, number));
                    else if (key == "text" && int.TryParse(value, out number))
                        appearance.TextPreset = Math.Max(0, Math.Min(Appearance.CustomTextIndex, number));
                    else if (key == "panelCustom") appearance.CustomPanel = ParseColor(value, appearance.CustomPanel);
                    else if (key == "textCustom") appearance.CustomText = ParseColor(value, appearance.CustomText);
                }
            }
            catch { }
            return appearance;
        }

        public static void SaveAppearance(Appearance appearance)
        {
            try
            {
                StringBuilder sb = new StringBuilder();
                sb.AppendLine("transparency=" + appearance.Transparency);
                sb.AppendLine("panel=" + appearance.PanelPreset);
                sb.AppendLine("panelCustom=" + FormatColor(appearance.CustomPanel));
                sb.AppendLine("text=" + appearance.TextPreset);
                sb.AppendLine("textCustom=" + FormatColor(appearance.CustomText));
                File.WriteAllText(SettingsPath(), sb.ToString());
            }
            catch { }
        }

        private static string FormatColor(Color c)
        {
            return c.R + "," + c.G + "," + c.B;
        }

        private static Color ParseColor(string text, Color fallback)
        {
            string[] parts = text.Split(',');
            if (parts.Length != 3) return fallback;
            int r, g, b;
            if (!int.TryParse(parts[0].Trim(), out r) ||
                !int.TryParse(parts[1].Trim(), out g) ||
                !int.TryParse(parts[2].Trim(), out b)) return fallback;
            if (r < 0 || r > 255 || g < 0 || g > 255 || b < 0 || b > 255) return fallback;
            return Color.FromArgb(r, g, b);
        }

        private static void MigrateGlassLevel(Appearance appearance)
        {
            try
            {
                string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DeviceBatteryTray");
                string oldPath = Path.Combine(dir, "glass-level.txt");
                if (!File.Exists(oldPath)) return;
                int level;
                if (int.TryParse(File.ReadAllText(oldPath).Trim(), out level) && level >= 0 && level <= 3)
                {
                    int[] mapped = { 61, 43, 22, 8 };
                    appearance.Transparency = mapped[level];
                    SaveAppearance(appearance);
                }
                File.Delete(oldPath);
            }
            catch { }
        }
    }

    internal static class Log
    {
        private const long MaxBytes = 2 * 1024 * 1024;
        private static readonly object Sync = new object();

        public static void Write(string message)
        {
            try
            {
                string path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "DeviceBatteryTray.log");
                lock (Sync)
                {
                    try
                    {
                        FileInfo current = new FileInfo(path);
                        if (current.Exists && current.Length >= MaxBytes) Rotate(path);
                    }
                    catch { }

                    File.AppendAllText(path, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + " " + message + Environment.NewLine);
                }
            }
            catch { }
        }

        private static void Rotate(string path)
        {
            string backup = Path.Combine(Path.GetDirectoryName(path), "DeviceBatteryTray.1.log");
            if (File.Exists(backup)) File.Delete(backup);
            File.Move(path, backup);
        }
    }

    internal static class Native
    {
        public const uint GENERIC_READ = 0x80000000;
        public const uint GENERIC_WRITE = 0x40000000;
        public const uint FILE_SHARE_READ = 0x00000001;
        public const uint FILE_SHARE_WRITE = 0x00000002;
        public const uint OPEN_EXISTING = 3;
        public const uint FILE_FLAG_OVERLAPPED = 0x40000000;
        public const int ERROR_IO_PENDING = 997;
        public const uint WAIT_OBJECT_0 = 0;
        public const uint DIGCF_PRESENT = 0x02;
        public const uint DIGCF_DEVICEINTERFACE = 0x10;
        public const int HIDP_STATUS_SUCCESS = 0x00110000;
        public static readonly IntPtr INVALID_HANDLE_VALUE = new IntPtr(-1);

        [StructLayout(LayoutKind.Sequential)]
        public struct HIDD_ATTRIBUTES
        {
            public int Size;
            public ushort VendorID;
            public ushort ProductID;
            public ushort VersionNumber;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct HIDP_CAPS
        {
            public ushort Usage;
            public ushort UsagePage;
            public ushort InputReportByteLength;
            public ushort OutputReportByteLength;
            public ushort FeatureReportByteLength;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 17)]
            public ushort[] Reserved;
            public ushort NumberLinkCollectionNodes;
            public ushort NumberInputButtonCaps;
            public ushort NumberInputValueCaps;
            public ushort NumberInputDataIndices;
            public ushort NumberOutputButtonCaps;
            public ushort NumberOutputValueCaps;
            public ushort NumberOutputDataIndices;
            public ushort NumberFeatureButtonCaps;
            public ushort NumberFeatureValueCaps;
            public ushort NumberFeatureDataIndices;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct SP_DEVICE_INTERFACE_DATA
        {
            public int cbSize;
            public Guid InterfaceClassGuid;
            public int Flags;
            public IntPtr Reserved;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct OVERLAPPED
        {
            public IntPtr Internal;
            public IntPtr InternalHigh;
            public uint Offset;
            public uint OffsetHigh;
            public IntPtr hEvent;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct BLENDFUNCTION
        {
            public byte BlendOp;
            public byte BlendFlags;
            public byte SourceConstantAlpha;
            public byte AlphaFormat;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct BITMAPINFOHEADER
        {
            public uint biSize;
            public int biWidth;
            public int biHeight;
            public ushort biPlanes;
            public ushort biBitCount;
            public uint biCompression;
            public uint biSizeImage;
            public int biXPelsPerMeter;
            public int biYPelsPerMeter;
            public uint biClrUsed;
            public uint biClrImportant;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct BITMAPINFO
        {
            public BITMAPINFOHEADER bmiHeader;
            public uint bmiColors;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct WindowCompositionAttributeData
        {
            public int Attribute;
            public IntPtr Data;
            public int SizeOfData;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct AccentPolicy
        {
            public int AccentState;
            public int AccentFlags;
            public uint GradientColor;
            public int AnimationId;
        }

        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool UpdateLayeredWindow(IntPtr hwnd, IntPtr hdcDst, ref Point pptDst, ref Size psize,
            IntPtr hdcSrc, ref Point pprSrc, int crKey, ref BLENDFUNCTION pblend, int dwFlags);

        [DllImport("user32.dll")]
        public static extern IntPtr GetDC(IntPtr hWnd);

        [DllImport("user32.dll")]
        public static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

        [DllImport("user32.dll")]
        public static extern int SetWindowCompositionAttribute(IntPtr hwnd, ref WindowCompositionAttributeData data);

        [DllImport("dwmapi.dll")]
        public static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y,
            int cx, int cy, uint flags);

        [DllImport("gdi32.dll")]
        public static extern IntPtr CreateCompatibleDC(IntPtr hdc);

        [DllImport("gdi32.dll")]
        public static extern bool DeleteDC(IntPtr hdc);

        [DllImport("gdi32.dll")]
        public static extern IntPtr SelectObject(IntPtr hdc, IntPtr obj);

        [DllImport("gdi32.dll")]
        public static extern bool DeleteObject(IntPtr obj);

        [DllImport("gdi32.dll")]
        public static extern IntPtr CreateDIBSection(IntPtr hdc, ref BITMAPINFO pbmi, uint usage,
            out IntPtr bits, IntPtr hSection, uint offset);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        public static extern IntPtr CreateFileW(string lpFileName, uint dwDesiredAccess, uint dwShareMode,
            IntPtr lpSecurityAttributes, uint dwCreationDisposition, uint dwFlagsAndAttributes, IntPtr hTemplateFile);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool ReadFile(IntPtr hFile, IntPtr lpBuffer, uint nNumberOfBytesToRead,
            out uint lpNumberOfBytesRead, ref OVERLAPPED lpOverlapped);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool WriteFile(IntPtr hFile, IntPtr lpBuffer, uint nNumberOfBytesToWrite,
            out uint lpNumberOfBytesWritten, ref OVERLAPPED lpOverlapped);

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        public static extern IntPtr CreateEventW(IntPtr lpEventAttributes, bool bManualReset, bool bInitialState, string lpName);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern uint WaitForSingleObject(IntPtr hHandle, uint dwMilliseconds);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool GetOverlappedResult(IntPtr hFile, ref OVERLAPPED lpOverlapped,
            out uint lpNumberOfBytesTransferred, bool bWait);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool CancelIoEx(IntPtr hFile, ref OVERLAPPED lpOverlapped);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool CloseHandle(IntPtr hObject);

        [DllImport("hid.dll")]
        public static extern void HidD_GetHidGuid(out Guid guid);

        [DllImport("hid.dll")]
        public static extern bool HidD_GetAttributes(IntPtr h, ref HIDD_ATTRIBUTES attributes);

        [DllImport("hid.dll")]
        public static extern bool HidD_GetPreparsedData(IntPtr h, out IntPtr preparsedData);

        [DllImport("hid.dll")]
        public static extern bool HidD_FreePreparsedData(IntPtr preparsedData);

        [DllImport("hid.dll")]
        public static extern int HidP_GetCaps(IntPtr preparsedData, ref HIDP_CAPS capabilities);

        [DllImport("hid.dll")]
        public static extern bool HidD_SetFeature(IntPtr h, byte[] buffer, int length);

        [DllImport("hid.dll")]
        public static extern bool HidD_GetFeature(IntPtr h, byte[] buffer, int length);

        [DllImport("user32.dll")]
        public static extern bool SetProcessDPIAware();

        [DllImport("user32.dll")]
        public static extern bool DestroyIcon(IntPtr hIcon);

        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern IntPtr SetupDiGetClassDevs(ref Guid classGuid, IntPtr enumerator, IntPtr hwndParent, uint flags);

        [DllImport("setupapi.dll", SetLastError = true)]
        public static extern bool SetupDiEnumDeviceInterfaces(IntPtr deviceInfoSet, IntPtr deviceInfoData,
            ref Guid interfaceClassGuid, uint memberIndex, ref SP_DEVICE_INTERFACE_DATA deviceInterfaceData);

        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern bool SetupDiGetDeviceInterfaceDetail(IntPtr deviceInfoSet,
            ref SP_DEVICE_INTERFACE_DATA deviceInterfaceData, IntPtr deviceInterfaceDetailData,
            uint deviceInterfaceDetailDataSize, out uint requiredSize, IntPtr deviceInfoData);

        [DllImport("setupapi.dll", SetLastError = true)]
        public static extern bool SetupDiDestroyDeviceInfoList(IntPtr deviceInfoSet);
    }
}
