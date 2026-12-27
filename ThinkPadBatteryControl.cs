using System;
using System.Drawing;
using System.IO;
using System.Management;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace ThinkPadBatteryControl
{
    internal static class NativeMethods
    {
        public static readonly IntPtr DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2 = new IntPtr(-4);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool SetProcessDpiAwarenessContext(IntPtr dpiContext);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool SetProcessDPIAware();

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern IntPtr CreateFileW(
            string lpFileName,
            uint dwDesiredAccess,
            uint dwShareMode,
            IntPtr lpSecurityAttributes,
            uint dwCreationDisposition,
            uint dwFlagsAndAttributes,
            IntPtr hTemplateFile);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool CloseHandle(IntPtr hObject);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool DeviceIoControl(
            IntPtr hDevice,
            uint dwIoControlCode,
            ref uint lpInBuffer,
            uint nInBufferSize,
            out uint lpOutBuffer,
            uint nOutBufferSize,
            out uint lpBytesReturned,
            IntPtr lpOverlapped);
    }

    internal sealed class EcThresholdInfo
    {
        public int StartPct;
        public int StopPct;
        public uint StartRaw;
        public uint StopRaw;

        public bool IsProtectMode
        {
            get { return StartPct == 60 && StopPct == 80; }
        }

        public bool IsFullChargeMode
        {
            get { return StartPct == 95 && StopPct == 99; }
        }

        public bool IsAutoMode
        {
            get { return StartPct == 0 && StopPct == 0; }
        }

        public string ModeLabel
        {
            get
            {
                if (IsProtectMode) return "护电模式 · 60% 开始 / 80% 停止";
                if (IsFullChargeMode) return "临时充满 · 95% 开始 / 99% 停止";
                if (IsAutoMode) return "EC 自动默认（未自定义，本机常限 80%）";
                return string.Format("自定义模式 · {0}% 开始 / {1}% 停止", StartPct, StopPct);
            }
        }
    }

    internal static class ThinkPadEcDriver
    {
        private const string DevicePath = @"\\.\IBMPmDrv";
        private const uint GENERIC_READ = 0x80000000u;
        private const uint FILE_SHARE_READ = 1u;
        private const uint OPEN_EXISTING = 3u;

        // Lenovo IBMPmDrv (ibmpmdrv.sys) -> ThinkPad ACPI methods:
        //   0x22261C = PSSS (Set Charge Mode: 0=Auto, 0x101=Threshold)
        //   0x22262C = BCTG (Get Start Threshold)
        //   0x222630 = BCCS (Set Start Threshold)
        //   0x222634 = BCSG (Get Stop Threshold)
        //   0x222638 = BCSS (Set Stop Threshold)
        private const uint IOCTL_SET_CHARGE_MODE = 0x0022261Cu;
        private const uint IOCTL_BCTG_GET_START = 0x0022262Cu;
        private const uint IOCTL_BCCS_SET_START = 0x00222630u;
        private const uint IOCTL_BCSG_GET_STOP = 0x00222634u;
        private const uint IOCTL_BCSS_SET_STOP = 0x00222638u;

        private static IntPtr OpenDevice()
        {
            IntPtr handle = NativeMethods.CreateFileW(
                DevicePath,
                GENERIC_READ,
                FILE_SHARE_READ,
                IntPtr.Zero,
                OPEN_EXISTING,
                0u,
                IntPtr.Zero);

            if (handle == IntPtr.Zero || handle == new IntPtr(-1))
            {
                int err = Marshal.GetLastWin32Error();
                throw new InvalidOperationException(
                    string.Format("无法打开 {0} (Win32 Error {1})，请确认 Lenovo PM Device 驱动正在运行。", DevicePath, err));
            }
            return handle;
        }

        private static uint InvokeIoctl(IntPtr handle, uint ioctl, uint payload, string label)
        {
            uint inBuf = payload;
            uint outBuf = 0u;
            uint retBytes = 0u;
            bool ok = NativeMethods.DeviceIoControl(
                handle,
                ioctl,
                ref inBuf,
                4u,
                out outBuf,
                4u,
                out retBytes,
                IntPtr.Zero);

            if (!ok)
            {
                int err = Marshal.GetLastWin32Error();
                throw new InvalidOperationException(string.Format("{0} 失败 (Win32 Error {1})", label, err));
            }
            if (retBytes != 4u)
            {
                throw new InvalidOperationException(string.Format("{0} 返回字节数异常 ({1})", label, retBytes));
            }
            if ((outBuf & 0x80000000u) != 0u)
            {
                throw new InvalidOperationException(string.Format("{0} 被驱动/EC 拒绝 (0x{1:X8})", label, outBuf));
            }
            return outBuf;
        }

        public static EcThresholdInfo ReadThresholds(int battery)
        {
            IntPtr handle = OpenDevice();
            try
            {
                uint startRaw = InvokeIoctl(handle, IOCTL_BCTG_GET_START, (uint)battery, "BCTG (读取开始阈值)");
                uint stopRaw = InvokeIoctl(handle, IOCTL_BCSG_GET_STOP, (uint)battery, "BCSG (读取停止阈值)");

                EcThresholdInfo info = new EcThresholdInfo();
                info.StartRaw = startRaw;
                info.StopRaw = stopRaw;
                info.StartPct = (int)(startRaw & 0xFFu);
                info.StopPct = (int)(stopRaw & 0xFFu);
                return info;
            }
            finally
            {
                NativeMethods.CloseHandle(handle);
            }
        }

        public static EcThresholdInfo SetThresholdPair(int newStart, int newStop, int battery)
        {
            if (newStart < 0 || newStart > 98 || newStop < 1 || newStop > 99 || newStart >= newStop)
            {
                throw new ArgumentOutOfRangeException("newStart",
                    string.Format("阈值无效：开始={0}%，停止={1}%（需满足 0 <= 开始 < 停止 <= 99）。", newStart, newStop));
            }

            IntPtr handle = OpenDevice();
            try
            {
                uint batMask = (uint)(battery << 8);
                uint curStartRaw = InvokeIoctl(handle, IOCTL_BCTG_GET_START, (uint)battery, "BCTG (读取当前开始阈值)");
                int curStart = (int)(curStartRaw & 0xFFu);

                InvokeIoctl(handle, IOCTL_SET_CHARGE_MODE, batMask | 1u, "PSSS (启用自定义阈值模式)");

                // ThinkPad EC requires Start < Stop at all times:
                // - When lowering into an overlapping range (e.g. 95/99 -> 60/80), lower Start first then Stop.
                // - Otherwise (e.g. 60/80 -> 95/99), raise Stop first then Start.
                if (curStart > 0 && newStop <= curStart)
                {
                    InvokeIoctl(handle, IOCTL_BCCS_SET_START, batMask | (uint)newStart,
                        string.Format("BCCS (设置开始阈值 {0}%)", newStart));
                    InvokeIoctl(handle, IOCTL_BCSS_SET_STOP, batMask | (uint)newStop,
                        string.Format("BCSS (设置停止阈值 {0}%)", newStop));
                }
                else
                {
                    InvokeIoctl(handle, IOCTL_BCSS_SET_STOP, batMask | (uint)newStop,
                        string.Format("BCSS (设置停止阈值 {0}%)", newStop));
                    InvokeIoctl(handle, IOCTL_BCCS_SET_START, batMask | (uint)newStart,
                        string.Format("BCCS (设置开始阈值 {0}%)", newStart));
                }

                uint verifyStartRaw = InvokeIoctl(handle, IOCTL_BCTG_GET_START, (uint)battery, "BCTG (校验开始阈值)");
                uint verifyStopRaw = InvokeIoctl(handle, IOCTL_BCSG_GET_STOP, (uint)battery, "BCSG (校验停止阈值)");
                int verifyStart = (int)(verifyStartRaw & 0xFFu);
                int verifyStop = (int)(verifyStopRaw & 0xFFu);

                if (verifyStart != newStart || verifyStop != newStop)
                {
                    throw new InvalidOperationException(string.Format(
                        "EC 回读校验不一致：期望 {0}%–{1}%，实际 {2}%–{3}%。",
                        newStart, newStop, verifyStart, verifyStop));
                }

                EcThresholdInfo info = new EcThresholdInfo();
                info.StartRaw = verifyStartRaw;
                info.StopRaw = verifyStopRaw;
                info.StartPct = verifyStart;
                info.StopPct = verifyStop;
                return info;
            }
            finally
            {
                NativeMethods.CloseHandle(handle);
            }
        }

        public static EcThresholdInfo SetAutoMode(int battery)
        {
            IntPtr handle = OpenDevice();
            try
            {
                uint batMask = (uint)(battery << 8);
                InvokeIoctl(handle, IOCTL_BCSS_SET_STOP, batMask, "BCSS (清除停止阈值)");
                InvokeIoctl(handle, IOCTL_BCCS_SET_START, batMask, "BCCS (清除开始阈值)");
                InvokeIoctl(handle, IOCTL_SET_CHARGE_MODE, 0u, "PSSS (切回 EC 自动模式)");

                uint startRaw = InvokeIoctl(handle, IOCTL_BCTG_GET_START, (uint)battery, "BCTG (读取开始阈值)");
                uint stopRaw = InvokeIoctl(handle, IOCTL_BCSG_GET_STOP, (uint)battery, "BCSG (读取停止阈值)");

                EcThresholdInfo info = new EcThresholdInfo();
                info.StartRaw = startRaw;
                info.StopRaw = stopRaw;
                info.StartPct = (int)(startRaw & 0xFFu);
                info.StopPct = (int)(stopRaw & 0xFFu);
                return info;
            }
            finally
            {
                NativeMethods.CloseHandle(handle);
            }
        }
    }

    internal sealed class BatterySnapshot
    {
        public int Percent = -1;
        public bool PowerOnline;
        public bool Charging;
        public bool Discharging;
        public double ChargeWatts;
        public double DischargeWatts;
        public uint RemainingMwh;
        public uint FullChargedMwh;
        public uint VoltageMv;
        public bool UsedWmi;
        public string WmiError;

        public string StateSummary
        {
            get
            {
                if (PowerOnline)
                {
                    if (Charging)
                    {
                        return ChargeWatts > 0.05
                            ? string.Format("已插电 · 充电中 +{0:0.0} W", ChargeWatts)
                            : "已插电 · 充电中";
                    }
                    return "已插电 · 未充电";
                }
                if (Discharging)
                {
                    return DischargeWatts > 0.05
                        ? string.Format("电池供电 · -{0:0.0} W", DischargeWatts)
                        : "电池供电";
                }
                return "电池供电";
            }
        }

        public string BuildDetailLine()
        {
            string capPart;
            if (FullChargedMwh > 0u)
            {
                capPart = string.Format("容量 {0} / {1} mWh", RemainingMwh, FullChargedMwh);
            }
            else if (RemainingMwh > 0u)
            {
                capPart = string.Format("容量 {0} mWh", RemainingMwh);
            }
            else
            {
                capPart = "容量 读取中…";
            }

            string voltPart = VoltageMv > 0u
                ? string.Format("电压 {0:0.00} V", VoltageMv / 1000.0)
                : (UsedWmi ? "电压 --" : "电压 读取中…");

            return capPart + "  ·  " + voltPart;
        }
    }

    internal static class BatteryTelemetry
    {
        public static BatterySnapshot ReadBasic()
        {
            BatterySnapshot snap = new BatterySnapshot();
            PowerStatus ps = SystemInformation.PowerStatus;

            if (ps.BatteryLifePercent >= 0f && ps.BatteryLifePercent <= 1f)
            {
                snap.Percent = (int)Math.Round(ps.BatteryLifePercent * 100.0);
            }
            snap.PowerOnline = (ps.PowerLineStatus == PowerLineStatus.Online);
            snap.Charging = ((ps.BatteryChargeStatus & BatteryChargeStatus.Charging) != 0);
            snap.Discharging = !snap.PowerOnline;

            if (snap.Percent < 0) snap.Percent = 0;
            if (snap.Percent > 100) snap.Percent = 100;
            return snap;
        }

        public static BatterySnapshot ReadFull()
        {
            BatterySnapshot snap = ReadBasic();
            try
            {
                using (ManagementObjectSearcher s1 = new ManagementObjectSearcher(
                    @"root\wmi",
                    "SELECT PowerOnline, Charging, Discharging, ChargeRate, DischargeRate, RemainingCapacity, Voltage FROM BatteryStatus"))
                {
                    foreach (ManagementObject obj in s1.Get())
                    {
                        using (obj)
                        {
                            snap.PowerOnline = ReadBool(obj["PowerOnline"], snap.PowerOnline);
                            snap.Charging = ReadBool(obj["Charging"], snap.Charging);
                            snap.Discharging = ReadBool(obj["Discharging"], snap.Discharging);
                            snap.ChargeWatts = ReadUInt(obj["ChargeRate"]) / 1000.0;
                            snap.DischargeWatts = ReadUInt(obj["DischargeRate"]) / 1000.0;
                            snap.RemainingMwh = ReadUInt(obj["RemainingCapacity"]);
                            snap.VoltageMv = ReadUInt(obj["Voltage"]);
                            snap.UsedWmi = true;
                            break;
                        }
                    }
                }

                using (ManagementObjectSearcher s2 = new ManagementObjectSearcher(
                    @"root\wmi",
                    "SELECT FullChargedCapacity FROM BatteryFullChargedCapacity"))
                {
                    foreach (ManagementObject obj in s2.Get())
                    {
                        using (obj)
                        {
                            snap.FullChargedMwh = ReadUInt(obj["FullChargedCapacity"]);
                            break;
                        }
                    }
                }

                if (snap.Percent <= 0 && snap.FullChargedMwh > 0u && snap.RemainingMwh > 0u)
                {
                    int calc = (int)Math.Round(snap.RemainingMwh * 100.0 / snap.FullChargedMwh);
                    if (calc < 0) calc = 0;
                    if (calc > 100) calc = 100;
                    snap.Percent = calc;
                }
            }
            catch (Exception ex)
            {
                snap.WmiError = ex.Message;
            }

            if (snap.Percent < 0) snap.Percent = 0;
            if (snap.Percent > 100) snap.Percent = 100;
            return snap;
        }

        private static bool ReadBool(object val, bool fallback)
        {
            if (val == null || val == DBNull.Value) return fallback;
            return Convert.ToBoolean(val);
        }

        private static uint ReadUInt(object val)
        {
            if (val == null || val == DBNull.Value) return 0u;
            long v = Convert.ToInt64(val);
            if (v < 0) return 0u;
            return (uint)v;
        }
    }

    internal sealed class MainForm : Form
    {
        private const int BatteryIndex = 1;
        private const int ContentWidth = 284;

        private readonly Label _lblPercent;
        private readonly Label _lblState;
        private readonly ProgressBar _progressBar;
        private readonly Label _lblModeBadge;
        private readonly Label _lblDetail;
        private readonly Label _lblRaw;

        private readonly Button _btnProtect;
        private readonly Button _btnFull;

        private readonly NumericUpDown _numStart;
        private readonly NumericUpDown _numStop;
        private readonly Button _btnApply;
        private readonly Button _btnAuto;

        private readonly Button _btnRefresh;
        private readonly Label _lblFeedback;
        private readonly Button _btnClose;

        private EcThresholdInfo _lastEc;
        private BatterySnapshot _lastBattery;
        private int _telemetrySeq;
        private bool _initialNumericSynced;
        private Icon _appIcon;

        private static readonly Color BgWindow = Color.FromArgb(245, 247, 250);
        private static readonly Color BgCard = Color.White;
        private static readonly Color BorderSubtle = Color.FromArgb(218, 224, 232);
        private static readonly Color TextPrimary = Color.FromArgb(24, 32, 44);
        private static readonly Color TextSecondary = Color.FromArgb(95, 107, 122);
        private static readonly Color AccentTeal = Color.FromArgb(15, 138, 152);
        private static readonly Color AccentTealSoft = Color.FromArgb(230, 246, 248);
        private static readonly Color AccentAmber = Color.FromArgb(217, 119, 6);
        private static readonly Color AccentAmberSoft = Color.FromArgb(254, 243, 225);
        private static readonly Color AccentPurple = Color.FromArgb(124, 58, 237);
        private static readonly Color AccentSlate = Color.FromArgb(90, 110, 130);
        private static readonly Color AccentSlateSoft = Color.FromArgb(233, 238, 244);
        private static readonly Color AccentError = Color.FromArgb(185, 48, 48);

        public MainForm()
        {
            SuspendLayout();

            Text = "ThinkPad 电池充电阈值";
            Font = new Font("Microsoft YaHei UI", 9f, FontStyle.Regular, GraphicsUnit.Point);
            BackColor = BgWindow;
            ForeColor = TextPrimary;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = true;
            StartPosition = FormStartPosition.CenterScreen;
            AutoScaleDimensions = new SizeF(96f, 96f);
            AutoScaleMode = AutoScaleMode.Dpi;
            AutoSize = true;
            AutoSizeMode = AutoSizeMode.GrowAndShrink;

            try
            {
                _appIcon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
                if (_appIcon != null)
                {
                    Icon = _appIcon;
                }
            }
            catch
            {
            }

            // Root vertical layout
            TableLayoutPanel root = new TableLayoutPanel();
            root.AutoSize = true;
            root.AutoSizeMode = AutoSizeMode.GrowAndShrink;
            root.ColumnCount = 1;
            root.RowCount = 5;
            root.Padding = new Padding(14, 14, 14, 14);
            root.BackColor = BgWindow;
            root.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

            // --- Row 0: Status Card ---
            Panel card = new Panel();
            card.AutoSize = true;
            card.AutoSizeMode = AutoSizeMode.GrowAndShrink;
            card.BackColor = BgCard;
            card.Padding = new Padding(14, 12, 14, 12);
            card.Margin = new Padding(0, 0, 0, 12);
            card.Dock = DockStyle.Fill;
            card.Paint += new PaintEventHandler(OnCardPaint);

            TableLayoutPanel cardLayout = new TableLayoutPanel();
            cardLayout.AutoSize = true;
            cardLayout.AutoSizeMode = AutoSizeMode.GrowAndShrink;
            cardLayout.ColumnCount = 2;
            cardLayout.RowCount = 6;
            cardLayout.Dock = DockStyle.Fill;
            cardLayout.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            cardLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));

            _lblPercent = new Label();
            _lblPercent.AutoSize = true;
            _lblPercent.Font = new Font("Segoe UI", 24f, FontStyle.Bold, GraphicsUnit.Point);
            _lblPercent.ForeColor = TextPrimary;
            _lblPercent.Text = "--%";
            _lblPercent.Anchor = AnchorStyles.Left;
            _lblPercent.Margin = new Padding(0, 0, 8, 2);

            _lblState = new Label();
            _lblState.AutoSize = true;
            _lblState.Font = new Font("Microsoft YaHei UI", 8.8f, FontStyle.Bold, GraphicsUnit.Point);
            _lblState.ForeColor = TextPrimary;
            _lblState.Text = "读取电源状态…";
            _lblState.TextAlign = ContentAlignment.MiddleRight;
            _lblState.Anchor = AnchorStyles.Right;
            _lblState.Margin = new Padding(4, 0, 0, 2);

            _progressBar = new ProgressBar();
            _progressBar.Size = new Size(ContentWidth, 12);
            _progressBar.MinimumSize = new Size(ContentWidth, 12);
            _progressBar.Minimum = 0;
            _progressBar.Maximum = 100;
            _progressBar.Value = 0;
            _progressBar.Dock = DockStyle.Fill;
            _progressBar.Margin = new Padding(0, 4, 0, 10);

            Label lblModeCaption = new Label();
            lblModeCaption.AutoSize = true;
            lblModeCaption.Font = new Font("Microsoft YaHei UI", 8f, FontStyle.Regular, GraphicsUnit.Point);
            lblModeCaption.ForeColor = TextSecondary;
            lblModeCaption.Text = "当前充电模式";
            lblModeCaption.Margin = new Padding(0, 0, 0, 4);

            _lblModeBadge = new Label();
            _lblModeBadge.AutoSize = false;
            _lblModeBadge.Size = new Size(ContentWidth, 32);
            _lblModeBadge.MinimumSize = new Size(ContentWidth, 32);
            _lblModeBadge.Dock = DockStyle.Fill;
            _lblModeBadge.Font = new Font("Microsoft YaHei UI", 8.5f, FontStyle.Bold, GraphicsUnit.Point);
            _lblModeBadge.ForeColor = Color.White;
            _lblModeBadge.BackColor = AccentSlate;
            _lblModeBadge.Text = "读取中…";
            _lblModeBadge.TextAlign = ContentAlignment.MiddleCenter;
            _lblModeBadge.Margin = new Padding(0, 0, 0, 8);

            _lblDetail = new Label();
            _lblDetail.AutoSize = true;
            _lblDetail.MaximumSize = new Size(ContentWidth, 0);
            _lblDetail.Font = new Font("Microsoft YaHei UI", 8.2f, FontStyle.Regular, GraphicsUnit.Point);
            _lblDetail.ForeColor = TextSecondary;
            _lblDetail.Text = "容量 读取中…  ·  电压 读取中…";
            _lblDetail.Margin = new Padding(0, 0, 0, 2);

            _lblRaw = new Label();
            _lblRaw.AutoSize = true;
            _lblRaw.MaximumSize = new Size(ContentWidth, 0);
            _lblRaw.Font = new Font("Consolas", 8f, FontStyle.Regular, GraphicsUnit.Point);
            _lblRaw.ForeColor = TextSecondary;
            _lblRaw.Text = "EC 寄存器：Start -- / Stop --";
            _lblRaw.Margin = new Padding(0, 0, 0, 0);

            cardLayout.Controls.Add(_lblPercent, 0, 0);
            cardLayout.Controls.Add(_lblState, 1, 0);
            cardLayout.Controls.Add(_progressBar, 0, 1);
            cardLayout.SetColumnSpan(_progressBar, 2);
            cardLayout.Controls.Add(lblModeCaption, 0, 2);
            cardLayout.SetColumnSpan(lblModeCaption, 2);
            cardLayout.Controls.Add(_lblModeBadge, 0, 3);
            cardLayout.SetColumnSpan(_lblModeBadge, 2);
            cardLayout.Controls.Add(_lblDetail, 0, 4);
            cardLayout.SetColumnSpan(_lblDetail, 2);
            cardLayout.Controls.Add(_lblRaw, 0, 5);
            cardLayout.SetColumnSpan(_lblRaw, 2);
            card.Controls.Add(cardLayout);

            // --- Row 1: Quick Section Title ---
            Label lblQuick = new Label();
            lblQuick.AutoSize = true;
            lblQuick.Font = new Font("Microsoft YaHei UI", 8.5f, FontStyle.Bold, GraphicsUnit.Point);
            lblQuick.ForeColor = TextSecondary;
            lblQuick.Text = "一键快捷切换";
            lblQuick.Margin = new Padding(2, 0, 0, 6);

            // --- Row 2: Quick Switch Buttons (Stacked Vertically) ---
            TableLayoutPanel quickPanel = new TableLayoutPanel();
            quickPanel.AutoSize = true;
            quickPanel.AutoSizeMode = AutoSizeMode.GrowAndShrink;
            quickPanel.ColumnCount = 1;
            quickPanel.RowCount = 2;
            quickPanel.Dock = DockStyle.Fill;
            quickPanel.Margin = new Padding(0, 0, 0, 12);
            quickPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));

            _btnProtect = new Button();
            _btnProtect.Dock = DockStyle.Fill;
            _btnProtect.MinimumSize = new Size(ContentWidth, 42);
            _btnProtect.FlatStyle = FlatStyle.Flat;
            _btnProtect.FlatAppearance.BorderSize = 1;
            _btnProtect.FlatAppearance.BorderColor = BorderSubtle;
            _btnProtect.BackColor = BgCard;
            _btnProtect.Font = new Font("Microsoft YaHei UI", 9.2f, FontStyle.Bold, GraphicsUnit.Point);
            _btnProtect.Cursor = Cursors.Hand;
            _btnProtect.Text = "护电模式（60% 开始 / 80% 停止）";
            _btnProtect.Margin = new Padding(0, 0, 0, 8);
            _btnProtect.Click += new EventHandler(OnProtectClicked);

            _btnFull = new Button();
            _btnFull.Dock = DockStyle.Fill;
            _btnFull.MinimumSize = new Size(ContentWidth, 42);
            _btnFull.FlatStyle = FlatStyle.Flat;
            _btnFull.FlatAppearance.BorderSize = 1;
            _btnFull.FlatAppearance.BorderColor = BorderSubtle;
            _btnFull.BackColor = BgCard;
            _btnFull.Font = new Font("Microsoft YaHei UI", 9.2f, FontStyle.Bold, GraphicsUnit.Point);
            _btnFull.Cursor = Cursors.Hand;
            _btnFull.Text = "临时充满（95% 开始 / 99% 停止）";
            _btnFull.Margin = new Padding(0, 0, 0, 0);
            _btnFull.Click += new EventHandler(OnFullClicked);

            quickPanel.Controls.Add(_btnProtect, 0, 0);
            quickPanel.Controls.Add(_btnFull, 0, 1);

            // --- Row 3: Custom Threshold Group (2 Rows) ---
            GroupBox grpCustom = new GroupBox();
            grpCustom.AutoSize = true;
            grpCustom.AutoSizeMode = AutoSizeMode.GrowAndShrink;
            grpCustom.Dock = DockStyle.Fill;
            grpCustom.Text = "自定义阈值（需满足 开始 < 停止）";
            grpCustom.ForeColor = TextSecondary;
            grpCustom.Font = new Font("Microsoft YaHei UI", 8.5f, FontStyle.Regular, GraphicsUnit.Point);
            grpCustom.Padding = new Padding(12, 8, 12, 12);
            grpCustom.Margin = new Padding(0, 0, 0, 12);

            TableLayoutPanel customLayout = new TableLayoutPanel();
            customLayout.AutoSize = true;
            customLayout.AutoSizeMode = AutoSizeMode.GrowAndShrink;
            customLayout.ColumnCount = 2;
            customLayout.RowCount = 2;
            customLayout.Dock = DockStyle.Fill;
            customLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50f));
            customLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50f));

            FlowLayoutPanel numRow = new FlowLayoutPanel();
            numRow.AutoSize = true;
            numRow.AutoSizeMode = AutoSizeMode.GrowAndShrink;
            numRow.FlowDirection = FlowDirection.LeftToRight;
            numRow.WrapContents = false;
            numRow.Anchor = AnchorStyles.None;
            numRow.Margin = new Padding(0, 2, 0, 10);

            Label lblStart = new Label();
            lblStart.AutoSize = true;
            lblStart.ForeColor = TextPrimary;
            lblStart.Text = "开始 %";
            lblStart.Anchor = AnchorStyles.Left;
            lblStart.Margin = new Padding(0, 0, 6, 0);

            _numStart = new NumericUpDown();
            _numStart.Size = new Size(58, 26);
            _numStart.Minimum = 0;
            _numStart.Maximum = 98;
            _numStart.Value = 60;
            _numStart.Anchor = AnchorStyles.Left;
            _numStart.Margin = new Padding(0, 0, 18, 0);

            Label lblStop = new Label();
            lblStop.AutoSize = true;
            lblStop.ForeColor = TextPrimary;
            lblStop.Text = "停止 %";
            lblStop.Anchor = AnchorStyles.Left;
            lblStop.Margin = new Padding(0, 0, 6, 0);

            _numStop = new NumericUpDown();
            _numStop.Size = new Size(58, 26);
            _numStop.Minimum = 1;
            _numStop.Maximum = 99;
            _numStop.Value = 80;
            _numStop.Anchor = AnchorStyles.Left;
            _numStop.Margin = new Padding(0, 0, 0, 0);

            numRow.Controls.Add(lblStart);
            numRow.Controls.Add(_numStart);
            numRow.Controls.Add(lblStop);
            numRow.Controls.Add(_numStop);

            _btnApply = new Button();
            _btnApply.Dock = DockStyle.Fill;
            _btnApply.MinimumSize = new Size(128, 34);
            _btnApply.Text = "应用自定义";
            _btnApply.ForeColor = TextPrimary;
            _btnApply.BackColor = BgCard;
            _btnApply.FlatStyle = FlatStyle.Flat;
            _btnApply.FlatAppearance.BorderColor = BorderSubtle;
            _btnApply.Cursor = Cursors.Hand;
            _btnApply.Margin = new Padding(0, 0, 5, 0);
            _btnApply.Click += new EventHandler(OnApplyClicked);

            _btnAuto = new Button();
            _btnAuto.Dock = DockStyle.Fill;
            _btnAuto.MinimumSize = new Size(128, 34);
            _btnAuto.Text = "EC 自动默认";
            _btnAuto.ForeColor = TextPrimary;
            _btnAuto.BackColor = BgCard;
            _btnAuto.FlatStyle = FlatStyle.Flat;
            _btnAuto.FlatAppearance.BorderColor = BorderSubtle;
            _btnAuto.Cursor = Cursors.Hand;
            _btnAuto.Margin = new Padding(5, 0, 0, 0);
            _btnAuto.Click += new EventHandler(OnAutoClicked);

            customLayout.Controls.Add(numRow, 0, 0);
            customLayout.SetColumnSpan(numRow, 2);
            customLayout.Controls.Add(_btnApply, 0, 1);
            customLayout.Controls.Add(_btnAuto, 1, 1);
            grpCustom.Controls.Add(customLayout);

            // --- Row 4: Footer (2 Rows) ---
            TableLayoutPanel footer = new TableLayoutPanel();
            footer.AutoSize = true;
            footer.AutoSizeMode = AutoSizeMode.GrowAndShrink;
            footer.ColumnCount = 2;
            footer.RowCount = 2;
            footer.Dock = DockStyle.Fill;
            footer.Margin = new Padding(0, 0, 0, 0);
            footer.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50f));
            footer.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50f));

            _lblFeedback = new Label();
            _lblFeedback.AutoSize = true;
            _lblFeedback.MaximumSize = new Size(ContentWidth, 0);
            _lblFeedback.Font = new Font("Microsoft YaHei UI", 8f, FontStyle.Regular, GraphicsUnit.Point);
            _lblFeedback.ForeColor = TextSecondary;
            _lblFeedback.Margin = new Padding(2, 0, 2, 10);
            _lblFeedback.Text = "设置直接写入 EC，用完点关闭即可退出。";

            _btnRefresh = new Button();
            _btnRefresh.Dock = DockStyle.Fill;
            _btnRefresh.MinimumSize = new Size(128, 34);
            _btnRefresh.Text = "刷新状态";
            _btnRefresh.ForeColor = TextPrimary;
            _btnRefresh.BackColor = BgCard;
            _btnRefresh.FlatStyle = FlatStyle.Flat;
            _btnRefresh.FlatAppearance.BorderColor = BorderSubtle;
            _btnRefresh.Cursor = Cursors.Hand;
            _btnRefresh.Margin = new Padding(0, 0, 5, 0);
            _btnRefresh.Click += new EventHandler(OnRefreshClicked);

            _btnClose = new Button();
            _btnClose.Dock = DockStyle.Fill;
            _btnClose.MinimumSize = new Size(128, 34);
            _btnClose.Text = "关闭 (Esc)";
            _btnClose.ForeColor = TextPrimary;
            _btnClose.BackColor = BgCard;
            _btnClose.FlatStyle = FlatStyle.Flat;
            _btnClose.FlatAppearance.BorderColor = BorderSubtle;
            _btnClose.Cursor = Cursors.Hand;
            _btnClose.Margin = new Padding(5, 0, 0, 0);
            _btnClose.Click += new EventHandler(OnCloseClicked);

            footer.Controls.Add(_lblFeedback, 0, 0);
            footer.SetColumnSpan(_lblFeedback, 2);
            footer.Controls.Add(_btnRefresh, 0, 1);
            footer.Controls.Add(_btnClose, 1, 1);

            root.Controls.Add(card, 0, 0);
            root.Controls.Add(lblQuick, 0, 1);
            root.Controls.Add(quickPanel, 0, 2);
            root.Controls.Add(grpCustom, 0, 3);
            root.Controls.Add(footer, 0, 4);
            Controls.Add(root);

            CancelButton = _btnClose;

            ResumeLayout(true);

            Shown += new EventHandler(OnMainFormShown);
            FormClosed += new FormClosedEventHandler(OnMainFormClosed);

            RefreshImmediate(true, null);
        }

        private void OnMainFormShown(object sender, EventArgs e)
        {
            StartAsyncTelemetryRefresh();
        }

        private void OnMainFormClosed(object sender, FormClosedEventArgs e)
        {
            if (_appIcon != null)
            {
                _appIcon.Dispose();
                _appIcon = null;
            }
        }

        private void OnCardPaint(object sender, PaintEventArgs e)
        {
            Panel p = (Panel)sender;
            using (Pen pen = new Pen(BorderSubtle, 1f))
            {
                e.Graphics.DrawRectangle(pen, 0, 0, p.Width - 1, p.Height - 1);
            }
        }

        private void OnProtectClicked(object sender, EventArgs e)
        {
            ApplyThresholdPreset(60, 80, "已切换为护电模式 (60%–80%) 并通过 EC 校验。");
        }

        private void OnFullClicked(object sender, EventArgs e)
        {
            ApplyThresholdPreset(95, 99, "已解除 80% 上限 (95%–99%)：约 10 秒内 EC 起充，若未起充请重插 Type-C 电源。");
        }

        private void OnApplyClicked(object sender, EventArgs e)
        {
            int start = (int)_numStart.Value;
            int stop = (int)_numStop.Value;
            if (start >= stop)
            {
                SetFeedback("开始阈值必须小于停止阈值。", true);
                return;
            }
            string msg = string.Format("已应用自定义阈值 ({0}%–{1}%) 并通过 EC 校验。", start, stop);
            ApplyThresholdPreset(start, stop, msg);
        }

        private void OnAutoClicked(object sender, EventArgs e)
        {
            try
            {
                _lastEc = ThinkPadEcDriver.SetAutoMode(BatteryIndex);
                RefreshImmediate(true, "已切回 EC 自动模式（本机 P14s Gen 5 AMD 在该模式下可能仍限 80%）。");
                StartAsyncTelemetryRefresh();
            }
            catch (Exception ex)
            {
                SetFeedback("切换失败：" + ex.Message, true);
            }
        }

        private void OnRefreshClicked(object sender, EventArgs e)
        {
            RefreshImmediate(true, "已刷新 · " + DateTime.Now.ToString("HH:mm:ss"));
            StartAsyncTelemetryRefresh();
        }

        private void OnCloseClicked(object sender, EventArgs e)
        {
            Close();
        }

        private void ApplyThresholdPreset(int start, int stop, string successMessage)
        {
            try
            {
                _lastEc = ThinkPadEcDriver.SetThresholdPair(start, stop, BatteryIndex);
                RefreshImmediate(true, successMessage);
                StartAsyncTelemetryRefresh();
            }
            catch (Exception ex)
            {
                SetFeedback("写入 EC 失败：" + ex.Message, true);
                RefreshImmediate(false, null);
            }
        }

        private void RefreshImmediate(bool syncNumericInputs, string explicitFeedback)
        {
            BatterySnapshot basic = BatteryTelemetry.ReadBasic();
            if (_lastBattery != null && _lastBattery.UsedWmi)
            {
                // Preserve last known WMI metrics while async refresh updates them
                basic.ChargeWatts = _lastBattery.ChargeWatts;
                basic.DischargeWatts = _lastBattery.DischargeWatts;
                basic.RemainingMwh = _lastBattery.RemainingMwh;
                basic.FullChargedMwh = _lastBattery.FullChargedMwh;
                basic.VoltageMv = _lastBattery.VoltageMv;
                basic.UsedWmi = true;
            }
            _lastBattery = basic;

            EcThresholdInfo ec = null;
            string ecError = null;
            try
            {
                ec = ThinkPadEcDriver.ReadThresholds(BatteryIndex);
                _lastEc = ec;
            }
            catch (Exception ex)
            {
                ecError = ex.Message;
            }

            RenderBatteryInfo(basic, ec);

            if (ec != null)
            {
                _lblModeBadge.Text = ec.ModeLabel;
                _lblModeBadge.BackColor = GetModeColor(ec);

                if ((syncNumericInputs || !_initialNumericSynced) && !ec.IsAutoMode)
                {
                    decimal safeStart = Math.Max(_numStart.Minimum, Math.Min(_numStart.Maximum, (decimal)ec.StartPct));
                    decimal safeStop = Math.Max(_numStop.Minimum, Math.Min(_numStop.Maximum, (decimal)ec.StopPct));
                    _numStart.Value = safeStart;
                    _numStop.Value = safeStop;
                    _initialNumericSynced = true;
                }
            }
            else
            {
                _lblModeBadge.Text = "EC 错误";
                _lblModeBadge.BackColor = AccentError;
            }

            bool isProtect = ec != null && ec.IsProtectMode;
            bool isFull = ec != null && ec.IsFullChargeMode;
            bool isAuto = ec != null && ec.IsAutoMode;
            StylePresetButton(_btnProtect, isProtect, "护电模式（60% 开始 / 80% 停止）", AccentTeal, AccentTealSoft);
            StylePresetButton(_btnFull, isFull, "临时充满（95% 开始 / 99% 停止）", AccentAmber, AccentAmberSoft);
            StylePresetButton(_btnAuto, isAuto, "EC 自动默认", AccentSlate, AccentSlateSoft);

            if (ecError != null)
            {
                SetFeedback("EC 错误：" + ecError, true);
            }
            else if (explicitFeedback != null)
            {
                SetFeedback(explicitFeedback, false);
            }
            else
            {
                SetFeedback("更新于 " + DateTime.Now.ToString("HH:mm:ss") + " · 用完点关闭即退出，无后台常驻。", false);
            }
        }

        private void StartAsyncTelemetryRefresh()
        {
            int seq = Interlocked.Increment(ref _telemetrySeq);
            ThreadPool.QueueUserWorkItem(new WaitCallback(delegate(object state)
            {
                BatterySnapshot full = BatteryTelemetry.ReadFull();
                if (IsDisposed || !IsHandleCreated) return;
                try
                {
                    BeginInvoke(new MethodInvoker(delegate
                    {
                        if (IsDisposed || seq != _telemetrySeq) return;
                        _lastBattery = full;
                        RenderBatteryInfo(full, _lastEc);
                    }));
                }
                catch
                {
                }
            }));
        }

        private void RenderBatteryInfo(BatterySnapshot bat, EcThresholdInfo ec)
        {
            _lblPercent.Text = string.Format("{0}%", bat.Percent);
            _progressBar.Value = Math.Max(0, Math.Min(100, bat.Percent));
            _lblState.Text = bat.StateSummary;
            _lblDetail.Text = bat.BuildDetailLine();
            _lblRaw.Text = ec != null
                ? string.Format("EC 寄存器：Start 0x{0:X4} / Stop 0x{1:X4}", ec.StartRaw, ec.StopRaw)
                : "EC 寄存器：Start -- / Stop --";
        }

        private static Color GetModeColor(EcThresholdInfo ec)
        {
            if (ec.IsProtectMode) return AccentTeal;
            if (ec.IsFullChargeMode) return AccentAmber;
            if (ec.IsAutoMode) return AccentSlate;
            return AccentPurple;
        }

        private static void StylePresetButton(Button btn, bool active, string baseText, Color accent, Color softBg)
        {
            if (active)
            {
                btn.Text = "✓ " + baseText;
                btn.BackColor = softBg;
                btn.ForeColor = accent;
                btn.FlatAppearance.BorderColor = accent;
                btn.FlatAppearance.BorderSize = 2;
            }
            else
            {
                btn.Text = baseText;
                btn.BackColor = BgCard;
                btn.ForeColor = TextPrimary;
                btn.FlatAppearance.BorderColor = BorderSubtle;
                btn.FlatAppearance.BorderSize = 1;
            }
        }

        private void SetFeedback(string message, bool isError)
        {
            _lblFeedback.Text = message;
            _lblFeedback.ForeColor = isError ? AccentError : TextSecondary;
        }
    }

    internal static class Program
    {
        [STAThread]
        private static int Main(string[] args)
        {
            EnableHighDpi();

            string selfTestPath = null;
            for (int i = 0; i < args.Length; i++)
            {
                if (string.Equals(args[i], "--self-test", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                {
                    selfTestPath = args[i + 1];
                    i++;
                }
            }

            if (!string.IsNullOrEmpty(selfTestPath))
            {
                return RunSelfTest(selfTestPath);
            }

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new MainForm());
            return 0;
        }

        private static void EnableHighDpi()
        {
            try
            {
                if (NativeMethods.SetProcessDpiAwarenessContext(NativeMethods.DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2))
                {
                    return;
                }
            }
            catch
            {
            }

            try
            {
                NativeMethods.SetProcessDPIAware();
            }
            catch
            {
            }
        }

        private static int RunSelfTest(string outputPath)
        {
            StringBuilder sb = new StringBuilder();
            try
            {
                EcThresholdInfo ec = ThinkPadEcDriver.ReadThresholds(1);
                BatterySnapshot bat = BatteryTelemetry.ReadFull();

                sb.AppendLine("SELF_TEST=OK");
                sb.AppendLine(string.Format("EC_START={0}", ec.StartPct));
                sb.AppendLine(string.Format("EC_STOP={0}", ec.StopPct));
                sb.AppendLine(string.Format("EC_START_RAW=0x{0:X8}", ec.StartRaw));
                sb.AppendLine(string.Format("EC_STOP_RAW=0x{0:X8}", ec.StopRaw));
                sb.AppendLine(string.Format("EC_MODE={0}", ec.ModeLabel));
                sb.AppendLine(string.Format("BAT_PERCENT={0}", bat.Percent));
                sb.AppendLine(string.Format("BAT_ONLINE={0}", bat.PowerOnline));
                sb.AppendLine(string.Format("BAT_CHARGING={0}", bat.Charging));
                sb.AppendLine(string.Format("BAT_DISCHARGING={0}", bat.Discharging));
                sb.AppendLine(string.Format("BAT_CHARGE_W={0:0.00}", bat.ChargeWatts));
                sb.AppendLine(string.Format("BAT_DISCHARGE_W={0:0.00}", bat.DischargeWatts));
                sb.AppendLine(string.Format("BAT_REMAINING_MWH={0}", bat.RemainingMwh));
                sb.AppendLine(string.Format("BAT_FULL_MWH={0}", bat.FullChargedMwh));
                sb.AppendLine(string.Format("BAT_VOLTAGE_MV={0}", bat.VoltageMv));
                sb.AppendLine(string.Format("BAT_USED_WMI={0}", bat.UsedWmi));
                sb.AppendLine(string.Format("BAT_SUMMARY={0}", bat.StateSummary));
                sb.AppendLine(string.Format("BAT_DETAIL={0}", bat.BuildDetailLine()));
                sb.AppendLine(string.Format("EC_RAW=Start 0x{0:X4} / Stop 0x{1:X4}", ec.StartRaw, ec.StopRaw));
                if (!string.IsNullOrEmpty(bat.WmiError))
                {
                    sb.AppendLine(string.Format("BAT_WMI_ERR={0}", bat.WmiError));
                }

                string dir = Path.GetDirectoryName(Path.GetFullPath(outputPath));
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                {
                    Directory.CreateDirectory(dir);
                }
                File.WriteAllText(outputPath, sb.ToString(), new UTF8Encoding(false));
                return 0;
            }
            catch (Exception ex)
            {
                sb.AppendLine("SELF_TEST=FAIL");
                sb.AppendLine("ERROR=" + ex.ToString());
                try
                {
                    File.WriteAllText(outputPath, sb.ToString(), new UTF8Encoding(false));
                }
                catch
                {
                }
                return 1;
            }
        }
    }
}
