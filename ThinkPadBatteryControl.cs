using System;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Management;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

namespace ThinkPadBatteryControl
{
    // 界面语言枚举 / UI language enum
    internal enum UiLang
    {
        Zh = 0,
        En = 1
    }

    // 语言偏好与文本管理 / Language preference and text helper
    internal static class I18n
    {
        private const string PrefKeyPath = @"Software\ThinkPadBatteryControl";
        private const string LangValueName = "Language";

        public static UiLang Current = UiLang.Zh;

        public static bool IsEn
        {
            get { return Current == UiLang.En; }
        }

        public static string T(string zh, string en)
        {
            return Current == UiLang.En ? en : zh;
        }

        // 解析启动语言：命令行参数 > 注册表偏好 > 系统界面语言
        // Resolve startup language: CLI flag > saved registry preference > OS UI culture
        public static UiLang ResolveInitialLanguage(string cliLang)
        {
            if (!string.IsNullOrEmpty(cliLang))
            {
                if (string.Equals(cliLang, "en", StringComparison.OrdinalIgnoreCase)) return UiLang.En;
                if (string.Equals(cliLang, "zh", StringComparison.OrdinalIgnoreCase)) return UiLang.Zh;
            }

            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(PrefKeyPath, false))
                {
                    if (key != null)
                    {
                        object val = key.GetValue(LangValueName);
                        if (val != null)
                        {
                            string s = val.ToString();
                            if (string.Equals(s, "en", StringComparison.OrdinalIgnoreCase)) return UiLang.En;
                            if (string.Equals(s, "zh", StringComparison.OrdinalIgnoreCase)) return UiLang.Zh;
                        }
                    }
                }
            }
            catch
            {
                // 忽略注册表读取异常并回退系统语言 / Ignore registry read failure and fall back to OS culture
            }

            try
            {
                string twoLetter = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName;
                if (string.Equals(twoLetter, "zh", StringComparison.OrdinalIgnoreCase)) return UiLang.Zh;
                return UiLang.En;
            }
            catch
            {
                return UiLang.Zh;
            }
        }

        // 保存用户手动切换的语言偏好 / Persist user-selected language preference
        public static void SavePreference(UiLang lang)
        {
            try
            {
                using (RegistryKey key = Registry.CurrentUser.CreateSubKey(PrefKeyPath))
                {
                    if (key != null)
                    {
                        key.SetValue(LangValueName, lang == UiLang.En ? "en" : "zh", RegistryValueKind.String);
                    }
                }
            }
            catch
            {
                // 忽略保存失败，仍允许本次会话切换 / Ignore save failure; session switch still applies
            }
        }
    }

    // Win32 原生 API 封装 / Win32 native API interop
    internal static class NativeMethods
    {
        // 每显示器 DPI 感知 V2 / Per-monitor DPI awareness V2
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

    // EC 充电阈值数据结构 / EC charge threshold data model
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

        public string GetModeLabel()
        {
            if (IsProtectMode)
            {
                return I18n.T("护电模式 · 60% 开始 / 80% 停止", "Battery Saver · Start 60% / Stop 80%");
            }
            if (IsFullChargeMode)
            {
                return I18n.T("临时充满 · 95% 开始 / 99% 停止", "Temp Full · Start 95% / Stop 99%");
            }
            if (IsAutoMode)
            {
                return I18n.T("EC 自动默认（本机常限 80%）", "EC Auto Default (Often Caps at 80%)");
            }
            return I18n.IsEn
                ? string.Format("Custom · Start {0}% / Stop {1}%", StartPct, StopPct)
                : string.Format("自定义模式 · {0}% 开始 / {1}% 停止", StartPct, StopPct);
        }
    }

    // ThinkPad 内核驱动通信封装 / ThinkPad kernel driver (\\.\IBMPmDrv) IOCTL wrapper
    internal static class ThinkPadEcDriver
    {
        private const string DevicePath = @"\\.\IBMPmDrv";
        private const uint GENERIC_READ = 0x80000000u;
        private const uint FILE_SHARE_READ = 1u;
        private const uint OPEN_EXISTING = 3u;

        // Lenovo IBMPmDrv (ibmpmdrv.sys) -> ThinkPad ACPI 方法映射：
        // Lenovo IBMPmDrv (ibmpmdrv.sys) -> ThinkPad ACPI method mapping:
        //   0x22261C = PSSS (设置充电模式：0=自动, 0x101=自定义阈值 / Set charge mode: 0=Auto, 0x101=Threshold)
        //   0x22262C = BCTG (读取开始阈值 / Get start threshold)
        //   0x222630 = BCCS (设置开始阈值 / Set start threshold)
        //   0x222634 = BCSG (读取停止阈值 / Get stop threshold)
        //   0x222638 = BCSS (设置停止阈值 / Set stop threshold)
        private const uint IOCTL_SET_CHARGE_MODE = 0x0022261Cu;
        private const uint IOCTL_BCTG_GET_START = 0x0022262Cu;
        private const uint IOCTL_BCCS_SET_START = 0x00222630u;
        private const uint IOCTL_BCSG_GET_STOP = 0x00222634u;
        private const uint IOCTL_BCSS_SET_STOP = 0x00222638u;

        // 打开驱动设备句柄 / Open kernel driver device handle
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
                string msg = I18n.IsEn
                    ? string.Format("Failed to open {0} (Win32 Error {1}). Make sure Lenovo PM Device driver is running.", DevicePath, err)
                    : string.Format("无法打开 {0} (Win32 Error {1})，请确认 Lenovo PM Device 驱动正在运行。", DevicePath, err);
                throw new InvalidOperationException(msg);
            }
            return handle;
        }

        // 发送 4 字节 IOCTL 指令并检查返回值 / Send a 4-byte IOCTL command and validate result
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
                string msg = I18n.IsEn
                    ? string.Format("{0} failed (Win32 Error {1})", label, err)
                    : string.Format("{0} 失败 (Win32 Error {1})", label, err);
                throw new InvalidOperationException(msg);
            }
            if (retBytes != 4u)
            {
                string msg = I18n.IsEn
                    ? string.Format("{0} returned unexpected byte count ({1})", label, retBytes)
                    : string.Format("{0} 返回字节数异常 ({1})", label, retBytes);
                throw new InvalidOperationException(msg);
            }
            // 第 31 位为 1 表示驱动或 EC 拒绝了请求 / Bit 31 set means rejected by driver or EC
            if ((outBuf & 0x80000000u) != 0u)
            {
                string msg = I18n.IsEn
                    ? string.Format("{0} rejected by driver/EC (0x{1:X8})", label, outBuf)
                    : string.Format("{0} 被驱动/EC 拒绝 (0x{1:X8})", label, outBuf);
                throw new InvalidOperationException(msg);
            }
            return outBuf;
        }

        // 读取当前 EC 充电阈值 / Read current EC charge thresholds
        public static EcThresholdInfo ReadThresholds(int battery)
        {
            IntPtr handle = OpenDevice();
            try
            {
                uint startRaw = InvokeIoctl(handle, IOCTL_BCTG_GET_START, (uint)battery,
                    I18n.T("BCTG (读取开始阈值)", "BCTG (read start threshold)"));
                uint stopRaw = InvokeIoctl(handle, IOCTL_BCSG_GET_STOP, (uint)battery,
                    I18n.T("BCSG (读取停止阈值)", "BCSG (read stop threshold)"));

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

        // 设置开始/停止阈值并回读校验 / Set start/stop threshold pair with read-back verification
        public static EcThresholdInfo SetThresholdPair(int newStart, int newStop, int battery)
        {
            if (newStart < 0 || newStart > 98 || newStop < 1 || newStop > 99 || newStart >= newStop)
            {
                string msg = I18n.IsEn
                    ? string.Format("Invalid range: start={0}%, stop={1}% (must satisfy 0 <= start < stop <= 99).", newStart, newStop)
                    : string.Format("阈值无效：开始={0}%，停止={1}%（需满足 0 <= 开始 < 停止 <= 99）。", newStart, newStop);
                throw new ArgumentOutOfRangeException("newStart", msg);
            }

            IntPtr handle = OpenDevice();
            try
            {
                uint batMask = (uint)(battery << 8);
                uint curStartRaw = InvokeIoctl(handle, IOCTL_BCTG_GET_START, (uint)battery,
                    I18n.T("BCTG (读取当前开始阈值)", "BCTG (read current start threshold)"));
                int curStart = (int)(curStartRaw & 0xFFu);

                InvokeIoctl(handle, IOCTL_SET_CHARGE_MODE, batMask | 1u,
                    I18n.T("PSSS (启用自定义阈值模式)", "PSSS (enable custom threshold mode)"));

                // ThinkPad EC 要求任意时刻都满足 Start < Stop：
                // ThinkPad EC requires Start < Stop at all times:
                // - 若新 Stop <= 旧 Start（如 95/99 -> 60/80），先降 Start 再降 Stop。
                //   When lowering into an overlapping range (e.g. 95/99 -> 60/80), lower Start first then Stop.
                // - 否则（如 60/80 -> 95/99），先升 Stop 再升 Start。
                //   Otherwise (e.g. 60/80 -> 95/99), raise Stop first then Start.
                if (curStart > 0 && newStop <= curStart)
                {
                    InvokeIoctl(handle, IOCTL_BCCS_SET_START, batMask | (uint)newStart,
                        I18n.IsEn ? string.Format("BCCS (set start {0}%)", newStart) : string.Format("BCCS (设置开始阈值 {0}%)", newStart));
                    InvokeIoctl(handle, IOCTL_BCSS_SET_STOP, batMask | (uint)newStop,
                        I18n.IsEn ? string.Format("BCSS (set stop {0}%)", newStop) : string.Format("BCSS (设置停止阈值 {0}%)", newStop));
                }
                else
                {
                    InvokeIoctl(handle, IOCTL_BCSS_SET_STOP, batMask | (uint)newStop,
                        I18n.IsEn ? string.Format("BCSS (set stop {0}%)", newStop) : string.Format("BCSS (设置停止阈值 {0}%)", newStop));
                    InvokeIoctl(handle, IOCTL_BCCS_SET_START, batMask | (uint)newStart,
                        I18n.IsEn ? string.Format("BCCS (set start {0}%)", newStart) : string.Format("BCCS (设置开始阈值 {0}%)", newStart));
                }

                // 立即回读校验，防止 EC 静默忽略 / Immediate read-back check to catch silent EC rejection
                uint verifyStartRaw = InvokeIoctl(handle, IOCTL_BCTG_GET_START, (uint)battery,
                    I18n.T("BCTG (校验开始阈值)", "BCTG (verify start threshold)"));
                uint verifyStopRaw = InvokeIoctl(handle, IOCTL_BCSG_GET_STOP, (uint)battery,
                    I18n.T("BCSG (校验停止阈值)", "BCSG (verify stop threshold)"));
                int verifyStart = (int)(verifyStartRaw & 0xFFu);
                int verifyStop = (int)(verifyStopRaw & 0xFFu);

                if (verifyStart != newStart || verifyStop != newStop)
                {
                    string msg = I18n.IsEn
                        ? string.Format("EC read-back mismatch: expected {0}%-{1}%, got {2}%-{3}%.", newStart, newStop, verifyStart, verifyStop)
                        : string.Format("EC 回读校验不一致：期望 {0}%–{1}%，实际 {2}%–{3}%。", newStart, newStop, verifyStart, verifyStop);
                    throw new InvalidOperationException(msg);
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

        // 清零阈值并切回 EC 自动模式 / Clear thresholds and switch back to EC auto mode
        public static EcThresholdInfo SetAutoMode(int battery)
        {
            IntPtr handle = OpenDevice();
            try
            {
                uint batMask = (uint)(battery << 8);
                InvokeIoctl(handle, IOCTL_BCSS_SET_STOP, batMask,
                    I18n.T("BCSS (清除停止阈值)", "BCSS (clear stop threshold)"));
                InvokeIoctl(handle, IOCTL_BCCS_SET_START, batMask,
                    I18n.T("BCCS (清除开始阈值)", "BCCS (clear start threshold)"));
                InvokeIoctl(handle, IOCTL_SET_CHARGE_MODE, 0u,
                    I18n.T("PSSS (切回 EC 自动模式)", "PSSS (switch to EC auto mode)"));

                uint startRaw = InvokeIoctl(handle, IOCTL_BCTG_GET_START, (uint)battery,
                    I18n.T("BCTG (读取开始阈值)", "BCTG (read start threshold)"));
                uint stopRaw = InvokeIoctl(handle, IOCTL_BCSG_GET_STOP, (uint)battery,
                    I18n.T("BCSG (读取停止阈值)", "BCSG (read stop threshold)"));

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

    // 电池实时状态快照 / Live battery telemetry snapshot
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

        public string GetStateSummary()
        {
            if (PowerOnline)
            {
                if (Charging)
                {
                    if (ChargeWatts > 0.05)
                    {
                        return I18n.IsEn
                            ? string.Format("AC · Charging +{0:0.0} W", ChargeWatts)
                            : string.Format("已插电 · 充电中 +{0:0.0} W", ChargeWatts);
                    }
                    return I18n.T("已插电 · 充电中", "AC · Charging");
                }
                return I18n.T("已插电 · 未充电", "AC · Not Charging");
            }
            if (Discharging)
            {
                if (DischargeWatts > 0.05)
                {
                    return I18n.IsEn
                        ? string.Format("Battery · -{0:0.0} W", DischargeWatts)
                        : string.Format("电池供电 · -{0:0.0} W", DischargeWatts);
                }
                return I18n.T("电池供电", "On Battery");
            }
            return I18n.T("电池供电", "On Battery");
        }

        public string BuildDetailLine()
        {
            string capPart;
            if (FullChargedMwh > 0u)
            {
                capPart = I18n.IsEn
                    ? string.Format("{0} / {1} mWh", RemainingMwh, FullChargedMwh)
                    : string.Format("容量 {0} / {1} mWh", RemainingMwh, FullChargedMwh);
            }
            else if (RemainingMwh > 0u)
            {
                capPart = I18n.IsEn
                    ? string.Format("{0} mWh", RemainingMwh)
                    : string.Format("容量 {0} mWh", RemainingMwh);
            }
            else
            {
                capPart = I18n.T("容量 读取中…", "Capacity Loading…");
            }

            string voltPart;
            if (VoltageMv > 0u)
            {
                voltPart = I18n.IsEn
                    ? string.Format("{0:0.00} V", VoltageMv / 1000.0)
                    : string.Format("电压 {0:0.00} V", VoltageMv / 1000.0);
            }
            else
            {
                voltPart = UsedWmi
                    ? I18n.T("电压 --", "Voltage --")
                    : I18n.T("电压 读取中…", "Voltage Loading…");
            }

            return capPart + "  ·  " + voltPart;
        }
    }

    // 读取系统基础电源信息与 WMI 遥测 / Read basic OS power status and WMI battery telemetry
    internal static class BatteryTelemetry
    {
        // 快速读取基础电源状态（零阻塞）/ Fast non-blocking basic power status read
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

        // 读取完整 WMI 电池遥测数据（功率/容量/电压）/ Read full WMI telemetry (watts/capacity/voltage)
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

    // 主界面窗体（无托盘、无常驻）/ Main window form (no tray icon, no background daemon)
    internal sealed class MainForm : Form
    {
        private const int BatteryIndex = 1;
        private const int ContentWidth = 296;

        private readonly Label _lblPercent;
        private readonly Label _lblState;
        private readonly ProgressBar _progressBar;
        private readonly Label _lblModeCaption;
        private readonly Button _btnLang;
        private readonly Label _lblModeBadge;
        private readonly Label _lblDetail;
        private readonly Label _lblRaw;

        private readonly Label _lblQuick;
        private readonly Button _btnProtect;
        private readonly Button _btnFull;

        private readonly GroupBox _grpCustom;
        private readonly Label _lblStart;
        private readonly Label _lblStop;
        private readonly NumericUpDown _numStart;
        private readonly NumericUpDown _numStop;
        private readonly Button _btnApply;
        private readonly Button _btnAuto;

        private readonly Button _btnRefresh;
        private readonly Label _lblFeedback;
        private readonly Button _btnClose;

        private EcThresholdInfo _lastEc;
        private BatterySnapshot _lastBattery;
        private string _lastEcError;
        private string _customFeedbackZh;
        private string _customFeedbackEn;
        private bool _feedbackIsError;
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

            // 从可执行文件加载内嵌图标 / Load embedded icon from executable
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

            // 根部竖向流式布局 / Root vertical layout
            TableLayoutPanel root = new TableLayoutPanel();
            root.AutoSize = true;
            root.AutoSizeMode = AutoSizeMode.GrowAndShrink;
            root.ColumnCount = 1;
            root.RowCount = 5;
            root.Padding = new Padding(14, 14, 14, 14);
            root.BackColor = BgWindow;
            root.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

            // --- 第 0 行：状态卡片 / Row 0: Status card ---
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
            _progressBar.Margin = new Padding(0, 4, 0, 8);

            // 当前模式标题与语言切换按钮同行 / Mode caption + compact language switch button
            _lblModeCaption = new Label();
            _lblModeCaption.AutoSize = true;
            _lblModeCaption.Font = new Font("Microsoft YaHei UI", 8f, FontStyle.Regular, GraphicsUnit.Point);
            _lblModeCaption.ForeColor = TextSecondary;
            _lblModeCaption.Anchor = AnchorStyles.Left;
            _lblModeCaption.Margin = new Padding(0, 2, 4, 4);

            _btnLang = new Button();
            _btnLang.AutoSize = false;
            _btnLang.Size = new Size(52, 22);
            _btnLang.Font = new Font("Microsoft YaHei UI", 7.8f, FontStyle.Bold, GraphicsUnit.Point);
            _btnLang.ForeColor = TextSecondary;
            _btnLang.BackColor = BgWindow;
            _btnLang.FlatStyle = FlatStyle.Flat;
            _btnLang.FlatAppearance.BorderSize = 1;
            _btnLang.FlatAppearance.BorderColor = BorderSubtle;
            _btnLang.Cursor = Cursors.Hand;
            _btnLang.Anchor = AnchorStyles.Right;
            _btnLang.Margin = new Padding(0, 0, 0, 4);
            _btnLang.TabStop = false;
            _btnLang.Click += new EventHandler(OnLangToggleClicked);

            _lblModeBadge = new Label();
            _lblModeBadge.AutoSize = false;
            _lblModeBadge.Size = new Size(ContentWidth, 32);
            _lblModeBadge.MinimumSize = new Size(ContentWidth, 32);
            _lblModeBadge.Dock = DockStyle.Fill;
            _lblModeBadge.Font = new Font("Microsoft YaHei UI", 8.4f, FontStyle.Bold, GraphicsUnit.Point);
            _lblModeBadge.ForeColor = Color.White;
            _lblModeBadge.BackColor = AccentSlate;
            _lblModeBadge.TextAlign = ContentAlignment.MiddleCenter;
            _lblModeBadge.Margin = new Padding(0, 0, 0, 8);

            _lblDetail = new Label();
            _lblDetail.AutoSize = true;
            _lblDetail.MaximumSize = new Size(ContentWidth, 0);
            _lblDetail.Font = new Font("Microsoft YaHei UI", 8.2f, FontStyle.Regular, GraphicsUnit.Point);
            _lblDetail.ForeColor = TextSecondary;
            _lblDetail.Margin = new Padding(0, 0, 0, 2);

            _lblRaw = new Label();
            _lblRaw.AutoSize = true;
            _lblRaw.MaximumSize = new Size(ContentWidth, 0);
            _lblRaw.Font = new Font("Consolas", 8f, FontStyle.Regular, GraphicsUnit.Point);
            _lblRaw.ForeColor = TextSecondary;
            _lblRaw.Margin = new Padding(0, 0, 0, 0);

            cardLayout.Controls.Add(_lblPercent, 0, 0);
            cardLayout.Controls.Add(_lblState, 1, 0);
            cardLayout.Controls.Add(_progressBar, 0, 1);
            cardLayout.SetColumnSpan(_progressBar, 2);
            cardLayout.Controls.Add(_lblModeCaption, 0, 2);
            cardLayout.Controls.Add(_btnLang, 1, 2);
            cardLayout.Controls.Add(_lblModeBadge, 0, 3);
            cardLayout.SetColumnSpan(_lblModeBadge, 2);
            cardLayout.Controls.Add(_lblDetail, 0, 4);
            cardLayout.SetColumnSpan(_lblDetail, 2);
            cardLayout.Controls.Add(_lblRaw, 0, 5);
            cardLayout.SetColumnSpan(_lblRaw, 2);
            card.Controls.Add(cardLayout);

            // --- 第 1 行：快捷切换标题 / Row 1: Quick switch caption ---
            _lblQuick = new Label();
            _lblQuick.AutoSize = true;
            _lblQuick.Font = new Font("Microsoft YaHei UI", 8.5f, FontStyle.Bold, GraphicsUnit.Point);
            _lblQuick.ForeColor = TextSecondary;
            _lblQuick.Margin = new Padding(2, 0, 0, 6);

            // --- 第 2 行：快捷切换按钮（上下两行）/ Row 2: Stacked quick switch buttons ---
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
            _btnProtect.Font = new Font("Microsoft YaHei UI", 9f, FontStyle.Bold, GraphicsUnit.Point);
            _btnProtect.Cursor = Cursors.Hand;
            _btnProtect.Margin = new Padding(0, 0, 0, 8);
            _btnProtect.Click += new EventHandler(OnProtectClicked);

            _btnFull = new Button();
            _btnFull.Dock = DockStyle.Fill;
            _btnFull.MinimumSize = new Size(ContentWidth, 42);
            _btnFull.FlatStyle = FlatStyle.Flat;
            _btnFull.FlatAppearance.BorderSize = 1;
            _btnFull.FlatAppearance.BorderColor = BorderSubtle;
            _btnFull.BackColor = BgCard;
            _btnFull.Font = new Font("Microsoft YaHei UI", 9f, FontStyle.Bold, GraphicsUnit.Point);
            _btnFull.Cursor = Cursors.Hand;
            _btnFull.Margin = new Padding(0, 0, 0, 0);
            _btnFull.Click += new EventHandler(OnFullClicked);

            quickPanel.Controls.Add(_btnProtect, 0, 0);
            quickPanel.Controls.Add(_btnFull, 0, 1);

            // --- 第 3 行：自定义阈值组（2 行）/ Row 3: Custom threshold group (2 rows) ---
            _grpCustom = new GroupBox();
            _grpCustom.AutoSize = true;
            _grpCustom.AutoSizeMode = AutoSizeMode.GrowAndShrink;
            _grpCustom.Dock = DockStyle.Fill;
            _grpCustom.ForeColor = TextSecondary;
            _grpCustom.Font = new Font("Microsoft YaHei UI", 8.5f, FontStyle.Regular, GraphicsUnit.Point);
            _grpCustom.Padding = new Padding(12, 8, 12, 12);
            _grpCustom.Margin = new Padding(0, 0, 0, 12);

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

            _lblStart = new Label();
            _lblStart.AutoSize = true;
            _lblStart.ForeColor = TextPrimary;
            _lblStart.Anchor = AnchorStyles.Left;
            _lblStart.Margin = new Padding(0, 0, 6, 0);

            _numStart = new NumericUpDown();
            _numStart.Size = new Size(58, 26);
            _numStart.Minimum = 0;
            _numStart.Maximum = 98;
            _numStart.Value = 60;
            _numStart.Anchor = AnchorStyles.Left;
            _numStart.Margin = new Padding(0, 0, 18, 0);

            _lblStop = new Label();
            _lblStop.AutoSize = true;
            _lblStop.ForeColor = TextPrimary;
            _lblStop.Anchor = AnchorStyles.Left;
            _lblStop.Margin = new Padding(0, 0, 6, 0);

            _numStop = new NumericUpDown();
            _numStop.Size = new Size(58, 26);
            _numStop.Minimum = 1;
            _numStop.Maximum = 99;
            _numStop.Value = 80;
            _numStop.Anchor = AnchorStyles.Left;
            _numStop.Margin = new Padding(0, 0, 0, 0);

            numRow.Controls.Add(_lblStart);
            numRow.Controls.Add(_numStart);
            numRow.Controls.Add(_lblStop);
            numRow.Controls.Add(_numStop);

            _btnApply = new Button();
            _btnApply.Dock = DockStyle.Fill;
            _btnApply.MinimumSize = new Size(134, 34);
            _btnApply.ForeColor = TextPrimary;
            _btnApply.BackColor = BgCard;
            _btnApply.FlatStyle = FlatStyle.Flat;
            _btnApply.FlatAppearance.BorderColor = BorderSubtle;
            _btnApply.Cursor = Cursors.Hand;
            _btnApply.Margin = new Padding(0, 0, 5, 0);
            _btnApply.Click += new EventHandler(OnApplyClicked);

            _btnAuto = new Button();
            _btnAuto.Dock = DockStyle.Fill;
            _btnAuto.MinimumSize = new Size(134, 34);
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
            _grpCustom.Controls.Add(customLayout);

            // --- 第 4 行：底部操作栏（2 行）/ Row 4: Footer actions (2 rows) ---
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

            _btnRefresh = new Button();
            _btnRefresh.Dock = DockStyle.Fill;
            _btnRefresh.MinimumSize = new Size(134, 34);
            _btnRefresh.ForeColor = TextPrimary;
            _btnRefresh.BackColor = BgCard;
            _btnRefresh.FlatStyle = FlatStyle.Flat;
            _btnRefresh.FlatAppearance.BorderColor = BorderSubtle;
            _btnRefresh.Cursor = Cursors.Hand;
            _btnRefresh.Margin = new Padding(0, 0, 5, 0);
            _btnRefresh.Click += new EventHandler(OnRefreshClicked);

            _btnClose = new Button();
            _btnClose.Dock = DockStyle.Fill;
            _btnClose.MinimumSize = new Size(134, 34);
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
            root.Controls.Add(_lblQuick, 0, 1);
            root.Controls.Add(quickPanel, 0, 2);
            root.Controls.Add(_grpCustom, 0, 3);
            root.Controls.Add(footer, 0, 4);
            Controls.Add(root);

            CancelButton = _btnClose;

            ResumeLayout(true);

            Shown += new EventHandler(OnMainFormShown);
            FormClosed += new FormClosedEventHandler(OnMainFormClosed);

            ApplyStaticLanguage();
            RefreshImmediate(true, null, null, false);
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

        // 切换中英文界面并保存偏好 / Toggle Chinese/English UI and persist preference
        private void OnLangToggleClicked(object sender, EventArgs e)
        {
            I18n.Current = I18n.IsEn ? UiLang.Zh : UiLang.En;
            I18n.SavePreference(I18n.Current);
            ApplyStaticLanguage();
            RenderAllUi();
        }

        private void OnProtectClicked(object sender, EventArgs e)
        {
            ApplyThresholdPreset(
                60, 80,
                "已切换为护电模式 (60%–80%) 并通过 EC 校验。",
                "Switched to Battery Saver (60%–80%) and verified.");
        }

        private void OnFullClicked(object sender, EventArgs e)
        {
            ApplyThresholdPreset(
                95, 99,
                "已解除 80% 上限 (95%–99%)：约 10 秒内 EC 起充，若未起充请重插 Type-C 电源。",
                "Temp full charge enabled (95%–99%). Charging starts in ~10s; replug USB-C if idle.");
        }

        private void OnApplyClicked(object sender, EventArgs e)
        {
            int start = (int)_numStart.Value;
            int stop = (int)_numStop.Value;
            if (start >= stop)
            {
                _customFeedbackZh = "开始阈值必须小于停止阈值。";
                _customFeedbackEn = "Start threshold must be less than stop threshold.";
                _feedbackIsError = true;
                RenderFeedback();
                return;
            }
            string zh = string.Format("已应用自定义阈值 ({0}%–{1}%) 并通过 EC 校验。", start, stop);
            string en = string.Format("Applied custom threshold ({0}%–{1}%) and verified.", start, stop);
            ApplyThresholdPreset(start, stop, zh, en);
        }

        private void OnAutoClicked(object sender, EventArgs e)
        {
            try
            {
                _lastEc = ThinkPadEcDriver.SetAutoMode(BatteryIndex);
                _lastEcError = null;
                RefreshImmediate(
                    true,
                    "已切回 EC 自动模式（本机 P14s Gen 5 AMD 在该模式下可能仍限 80%）。",
                    "Switched to EC auto mode (P14s Gen 5 AMD may still cap at 80%).",
                    false);
                StartAsyncTelemetryRefresh();
            }
            catch (Exception ex)
            {
                _customFeedbackZh = "切换失败：" + ex.Message;
                _customFeedbackEn = "Switch failed: " + ex.Message;
                _feedbackIsError = true;
                RenderFeedback();
            }
        }

        private void OnRefreshClicked(object sender, EventArgs e)
        {
            string ts = DateTime.Now.ToString("HH:mm:ss");
            RefreshImmediate(true, "已刷新 · " + ts, "Refreshed · " + ts, false);
            StartAsyncTelemetryRefresh();
        }

        private void OnCloseClicked(object sender, EventArgs e)
        {
            Close();
        }

        private void ApplyThresholdPreset(int start, int stop, string successZh, string successEn)
        {
            try
            {
                _lastEc = ThinkPadEcDriver.SetThresholdPair(start, stop, BatteryIndex);
                _lastEcError = null;
                RefreshImmediate(true, successZh, successEn, false);
                StartAsyncTelemetryRefresh();
            }
            catch (Exception ex)
            {
                RefreshImmediate(
                    false,
                    "写入 EC 失败：" + ex.Message,
                    "EC write failed: " + ex.Message,
                    true);
            }
        }

        private void ApplyStaticLanguage()
        {
            Text = I18n.T("ThinkPad 电池充电阈值", "ThinkPad Battery Threshold");
            _lblModeCaption.Text = I18n.T("当前充电模式", "Current Charge Mode");
            _btnLang.Text = I18n.IsEn ? "中文" : "EN";
            _lblQuick.Text = I18n.T("一键快捷切换", "Quick Switch");
            _grpCustom.Text = I18n.T("自定义阈值（需满足 开始 < 停止）", "Custom Thresholds (Start < Stop)");
            _lblStart.Text = I18n.T("开始 %", "Start %");
            _lblStop.Text = I18n.T("停止 %", "Stop %");
            _btnApply.Text = I18n.T("应用自定义", "Apply Custom");
            _btnRefresh.Text = I18n.T("刷新状态", "Refresh");
            _btnClose.Text = I18n.T("关闭 (Esc)", "Close (Esc)");
        }

        private void RefreshImmediate(bool syncNumericInputs, string msgZh, string msgEn, bool isError)
        {
            BatterySnapshot basic = BatteryTelemetry.ReadBasic();
            if (_lastBattery != null && _lastBattery.UsedWmi)
            {
                // 保留上次 WMI 数值，等待异步刷新覆盖 / Keep previous WMI values until async refresh finishes
                basic.ChargeWatts = _lastBattery.ChargeWatts;
                basic.DischargeWatts = _lastBattery.DischargeWatts;
                basic.RemainingMwh = _lastBattery.RemainingMwh;
                basic.FullChargedMwh = _lastBattery.FullChargedMwh;
                basic.VoltageMv = _lastBattery.VoltageMv;
                basic.UsedWmi = true;
            }
            _lastBattery = basic;

            try
            {
                _lastEc = ThinkPadEcDriver.ReadThresholds(BatteryIndex);
                _lastEcError = null;
            }
            catch (Exception ex)
            {
                _lastEc = null;
                _lastEcError = ex.Message;
            }

            if (_lastEc != null && (syncNumericInputs || !_initialNumericSynced) && !_lastEc.IsAutoMode)
            {
                decimal safeStart = Math.Max(_numStart.Minimum, Math.Min(_numStart.Maximum, (decimal)_lastEc.StartPct));
                decimal safeStop = Math.Max(_numStop.Minimum, Math.Min(_numStop.Maximum, (decimal)_lastEc.StopPct));
                _numStart.Value = safeStart;
                _numStop.Value = safeStop;
                _initialNumericSynced = true;
            }

            if (_lastEcError != null)
            {
                _customFeedbackZh = "EC 错误：" + _lastEcError;
                _customFeedbackEn = "EC error: " + _lastEcError;
                _feedbackIsError = true;
            }
            else if (msgZh != null || msgEn != null)
            {
                _customFeedbackZh = msgZh;
                _customFeedbackEn = msgEn;
                _feedbackIsError = isError;
            }
            else
            {
                string ts = DateTime.Now.ToString("HH:mm:ss");
                _customFeedbackZh = "更新于 " + ts + " · 用完点关闭即退出，无后台常驻。";
                _customFeedbackEn = "Updated " + ts + " · Exits completely when closed.";
                _feedbackIsError = false;
            }

            RenderAllUi();
        }

        // 在后台线程异步读取 WMI 遥测，避免阻塞窗口显示 / Query WMI off the UI thread for instant startup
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

        private void RenderAllUi()
        {
            if (_lastBattery != null)
            {
                RenderBatteryInfo(_lastBattery, _lastEc);
            }

            if (_lastEc != null)
            {
                _lblModeBadge.Text = _lastEc.GetModeLabel();
                _lblModeBadge.BackColor = GetModeColor(_lastEc);
            }
            else
            {
                _lblModeBadge.Text = I18n.T("EC 读取失败", "EC Read Failed");
                _lblModeBadge.BackColor = AccentError;
            }

            bool isProtect = _lastEc != null && _lastEc.IsProtectMode;
            bool isFull = _lastEc != null && _lastEc.IsFullChargeMode;
            bool isAuto = _lastEc != null && _lastEc.IsAutoMode;

            StylePresetButton(
                _btnProtect, isProtect,
                I18n.T("护电模式（60% 开始 / 80% 停止）", "Battery Saver (Start 60% / Stop 80%)"),
                AccentTeal, AccentTealSoft);
            StylePresetButton(
                _btnFull, isFull,
                I18n.T("临时充满（95% 开始 / 99% 停止）", "Temp Full Charge (Start 95% / Stop 99%)"),
                AccentAmber, AccentAmberSoft);
            StylePresetButton(
                _btnAuto, isAuto,
                I18n.T("EC 自动默认", "EC Auto Default"),
                AccentSlate, AccentSlateSoft);

            RenderFeedback();
        }

        private void RenderBatteryInfo(BatterySnapshot bat, EcThresholdInfo ec)
        {
            _lblPercent.Text = string.Format("{0}%", bat.Percent);
            _progressBar.Value = Math.Max(0, Math.Min(100, bat.Percent));
            _lblState.Text = bat.GetStateSummary();
            _lblDetail.Text = bat.BuildDetailLine();
            _lblRaw.Text = ec != null
                ? string.Format(
                    I18n.T("EC 寄存器：Start 0x{0:X4} / Stop 0x{1:X4}", "EC Reg: Start 0x{0:X4} / Stop 0x{1:X4}"),
                    ec.StartRaw, ec.StopRaw)
                : I18n.T("EC 寄存器：Start -- / Stop --", "EC Reg: Start -- / Stop --");
        }

        private void RenderFeedback()
        {
            _lblFeedback.Text = I18n.IsEn ? _customFeedbackEn : _customFeedbackZh;
            _lblFeedback.ForeColor = _feedbackIsError ? AccentError : TextSecondary;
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
    }

    internal static class Program
    {
        [STAThread]
        private static int Main(string[] args)
        {
            EnableHighDpi();

            string selfTestPath = null;
            string cliLang = null;

            for (int i = 0; i < args.Length; i++)
            {
                if (string.Equals(args[i], "--self-test", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                {
                    selfTestPath = args[i + 1];
                    i++;
                }
                else if (string.Equals(args[i], "--lang", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                {
                    cliLang = args[i + 1];
                    i++;
                }
            }

            I18n.Current = I18n.ResolveInitialLanguage(cliLang);

            if (!string.IsNullOrEmpty(selfTestPath))
            {
                return RunSelfTest(selfTestPath);
            }

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new MainForm());
            return 0;
        }

        // 启用高 DPI 缩放适配 / Enable high-DPI scaling awareness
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

        // 只读自检模式（不改写 EC、不启动窗口）/ Read-only self-test mode (no EC writes, no GUI)
        private static int RunSelfTest(string outputPath)
        {
            StringBuilder sb = new StringBuilder();
            try
            {
                EcThresholdInfo ec = ThinkPadEcDriver.ReadThresholds(1);
                BatterySnapshot bat = BatteryTelemetry.ReadFull();

                sb.AppendLine("SELF_TEST=OK");
                sb.AppendLine(string.Format("LANG={0}", I18n.IsEn ? "en" : "zh"));
                sb.AppendLine(string.Format("EC_START={0}", ec.StartPct));
                sb.AppendLine(string.Format("EC_STOP={0}", ec.StopPct));
                sb.AppendLine(string.Format("EC_START_RAW=0x{0:X8}", ec.StartRaw));
                sb.AppendLine(string.Format("EC_STOP_RAW=0x{0:X8}", ec.StopRaw));
                sb.AppendLine(string.Format("EC_MODE={0}", ec.GetModeLabel()));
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
                sb.AppendLine(string.Format("BAT_SUMMARY={0}", bat.GetStateSummary()));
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
