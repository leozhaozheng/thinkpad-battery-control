# ThinkPad Battery Control

[中文](#中文) | [English](#english)

<p align="center">
  <img src="docs/screenshot-zh.png" alt="中文界面 / Chinese UI" width="280" />
  &nbsp;&nbsp;&nbsp;&nbsp;
  <img src="docs/screenshot-en.png" alt="英文界面 / English UI" width="280" />
</p>

---

## 中文

无需安装 **Lenovo Vantage**、**Commercial Vantage** 或 **Lenovo Power and Battery Driver（PowerMgr）** 的轻量 ThinkPad 电池充电阈值工具，直接通过 Windows 上已有的 `Lenovo PM Device` 驱动（`ibmpmdrv.sys` / `\\.\IBMPmDrv`）读写主板 EC 固件阈值。

> [!WARNING]
> **测试范围声明**：本项目目前**仅在 ThinkPad P14s Gen 5 AMD**（Machine Type `21ME`，BIOS `R2LET42W 1.23` / ECP `1.16`，`Lenovo PM Device 1.69.132.0`，Windows 10/11 x64）上实测验证过，**尚未在其他 ThinkPad 机型或不同代际 EC 固件上测试**。
>
> 其他机型使用前请先通过只读查询（打开 GUI 查看，或运行 CLI `-Status`）确认驱动与读值正常；修改 EC 阈值的风险请自行承担。

### 特性

- **零额外依赖**：不依赖 Vantage、Store 应用、`PowerMgr.exe`、.NET SDK 或第三方运行库，亦无需管理员权限。
- **中英双语支持**：
  - GUI 点击右上角 `EN` / `中文` 按钮实时切换（自动记忆到 `HKCU\Software\ThinkPadBatteryControl\Language`），也支持命令行 `--lang zh|en`；
  - PowerShell 脚本支持 `-Lang auto|zh|en`（默认跟随系统界面语言）；
  - 源码注释全部为中英双语。
- **双形态提供**：
  1. **原生 GUI（`ThinkPadBatteryControl.exe`，约 33 KB）**：紧凑竖向卡片布局、高 DPI 自适应、**无托盘图标、无后台常驻**，打开即用，点「关闭」/ `×` 或按 `Esc` 立即彻底退出；
  2. **PowerShell CLI（`ThinkPad-BatteryThreshold.ps1`）**：适合脚本化或命令行快速切换。
- **状态一目了然**：显示电量、实时充放电功率（`W`）、容量（`mWh`）、电压（`V`）、EC 寄存器原始值（`raw`）以及整行彩色模式徽章。
- **一键快捷切换**：
  - `护电模式（60% 开始 / 80% 停止）`
  - `临时充满（95% 开始 / 99% 停止）`
  - 自定义阈值（`开始 < 停止`，范围 `0–98` / `1–99`）与 `EC 自动默认`
- **写入安全校验**：自动按区间方向决定写入顺序并立即回读校验，防止被 EC 静默忽略。

### 前置条件

- Windows 10 / 11 x64
- 已安装并运行 **`Lenovo PM Device`** 驱动（服务名 `IBMPMDRV`，提供 `\\.\IBMPmDrv` 接口；通常随 Windows Update 自动安装）

### 快速开始

#### 方式一：直接下载（推荐）

前往 [Releases](https://github.com/leozhaozheng/thinkpad-battery-control/releases) 下载：

- `ThinkPadBatteryControl.exe`（双击即用，无需安装）
- `ThinkPad-BatteryThreshold.ps1`（命令行脚本，可选）

#### 方式二：从源码编译（无需安装任何 SDK）

调用 Windows 自带的 `.NET Framework 4.x x64` 编译器（`csc.exe`）直接构建：

```powershell
# 编译 ThinkPadBatteryControl.exe，自动生成图标并创建开始菜单快捷方式
pwsh.exe -NoProfile -ExecutionPolicy Bypass -File .\build.ps1

# 仅编译，不创建开始菜单快捷方式，并指定输出语言
pwsh.exe -NoProfile -ExecutionPolicy Bypass -File .\build.ps1 -NoShortcut -Lang zh
```

### CLI 用法示例

```powershell
# 查询当前 EC 充电阈值（默认跟随系统语言，可加 -Lang zh / -Lang en）
pwsh.exe -NoProfile -ExecutionPolicy Bypass -File .\ThinkPad-BatteryThreshold.ps1 -Status

# 设置 60% 开始充电、80% 停止充电
pwsh.exe -NoProfile -ExecutionPolicy Bypass -File .\ThinkPad-BatteryThreshold.ps1 -Start 60 -Stop 80

# 临时解除 80% 上限（显式设为 95% 开始 / 99% 停止）
pwsh.exe -NoProfile -ExecutionPolicy Bypass -File .\ThinkPad-BatteryThreshold.ps1 -Disable

# 清零阈值并切回 EC 自动模式（本机 P14s Gen 5 AMD 在该模式下常仍限 80%）
pwsh.exe -NoProfile -ExecutionPolicy Bypass -File .\ThinkPad-BatteryThreshold.ps1 -Auto
```

### GUI 启动参数（可选）

```powershell
# 指定启动语言（不覆盖已保存的注册表偏好）
.\ThinkPadBatteryControl.exe --lang zh
.\ThinkPadBatteryControl.exe --lang en

# 只读自检（不显示窗口、不修改 EC）
.\ThinkPadBatteryControl.exe --self-test report.txt --lang zh
```

### 在 ThinkPad P14s Gen 5 AMD 上的实测说明

1. **为什么「临时充满」是 `95% / 99%` 而不是清零 `0 / 0`？**  
   实测该机型将阈值清零并切回 EC 自动模式（`0x22261C = 0`）后，EC 自身的自动护电策略仍常把充电停在 **80%**；显式写入 `95% 开始 / 99% 停止` 才能稳定突破 80% 充满。同时驱动拒绝直接传入 `100`（返回 `0x80000000`），因此上限取 `99`。

2. **写入顺序保护与回读校验**  
   EC 要求任意时刻都满足 `Start < Stop`：
   - 当新 `Stop` ≤ 旧 `Start`（例如 `95/99` → `60/80`）时，先降 `Start` 再降 `Stop`；
   - 否则（例如 `60/80` → `95/99`），先升 `Stop` 再升 `Start`。  
   写入后立即回读 `BCTG` / `BCSG` 断言，不一致直接报错。

3. **切换后未立刻起充怎么办？**  
   写入 `95/99` 后 EC 通常在数秒内起充；若仍保持 `已插电 · 未充电`，可重新插拔 Type-C 电源线让 PD 重新握手。

---

## English

A lightweight ThinkPad battery charge threshold utility that talks directly to the existing **`Lenovo PM Device`** kernel driver (`ibmpmdrv.sys` / `\\.\IBMPmDrv`) on Windows—**no Lenovo Vantage, Commercial Vantage, or Lenovo Power and Battery Driver (`PowerMgr.exe`) required**.

> [!WARNING]
> **Test Scope Disclaimer**: This project has been **tested ONLY on a ThinkPad P14s Gen 5 AMD** (Machine Type `21ME`, BIOS `R2LET42W 1.23` / ECP `1.16`, `Lenovo PM Device 1.69.132.0`, Windows 10/11 x64). It has **not** been tested on other ThinkPad models or EC firmware generations.
>
> On other models, start with a read-only check (open the GUI or run CLI `-Status`) to verify driver access and values before writing thresholds. Use at your own risk.

### Features

- **Zero Extra Dependencies**: No Vantage, Microsoft Store app, `PowerMgr.exe`, .NET SDK, third-party runtime, or administrator privileges required.
- **Full Bilingual Support (EN / 中文)**:
  - Toggle between English and Chinese live inside the GUI via the `中文` / `EN` button (persisted in `HKCU\Software\ThinkPadBatteryControl\Language`), or pass `--lang en|zh`;
  - PowerShell CLI supports `-Lang auto|zh|en` (follows OS UI culture by default);
  - All source code comments are bilingual.
- **Two Front Ends**:
  1. **Native WinForms GUI (`ThinkPadBatteryControl.exe`, ~33 KB)**: Compact vertical card layout, per-monitor high-DPI aware, **no system tray icon and no background daemon**—closes completely on `Close` / `×` / `Esc`;
  2. **PowerShell CLI (`ThinkPad-BatteryThreshold.ps1`)**: Ideal for scripting and quick command-line toggles.
- **Clear Live Status**: Displays charge percentage, real-time charge/discharge rate (`W`), capacity (`mWh`), voltage (`V`), raw EC register values, and a full-width color-coded mode badge.
- **One-Click Presets & Custom Limits**:
  - `Battery Saver (Start 60% / Stop 80%)`
  - `Temp Full Charge (Start 95% / Stop 99%)`
  - Custom range (`Start < Stop`, `0–98` / `1–99`) and `EC Auto Default`
- **Safe Order-Aware Writes**: Automatically picks the right write order for the EC constraint and performs immediate read-back verification.

### Requirements

- Windows 10 / 11 x64
- **`Lenovo PM Device`** driver installed and running (service `IBMPMDRV`, exposing `\\.\IBMPmDrv`; typically installed automatically by Windows Update)

### Quick Start

#### Option 1: Download Prebuilt Binary (Recommended)

Grab the latest files from [Releases](https://github.com/leozhaozheng/thinkpad-battery-control/releases):

- `ThinkPadBatteryControl.exe` (standalone, portable)
- `ThinkPad-BatteryThreshold.ps1` (optional CLI script)

#### Option 2: Build from Source (No SDK Required)

Uses the built-in Windows `.NET Framework 4.x x64` compiler (`csc.exe`):

```powershell
# Compile ThinkPadBatteryControl.exe, embed icon, and create Start Menu shortcut
pwsh.exe -NoProfile -ExecutionPolicy Bypass -File .\build.ps1

# Compile only (skip Start Menu shortcut) with English build output
pwsh.exe -NoProfile -ExecutionPolicy Bypass -File .\build.ps1 -NoShortcut -Lang en
```

### CLI Usage

```powershell
# Read current EC charge thresholds (-Lang auto|zh|en)
pwsh.exe -NoProfile -ExecutionPolicy Bypass -File .\ThinkPad-BatteryThreshold.ps1 -Status -Lang en

# Set 60% start / 80% stop thresholds
pwsh.exe -NoProfile -ExecutionPolicy Bypass -File .\ThinkPad-BatteryThreshold.ps1 -Start 60 -Stop 80 -Lang en

# Temporarily bypass the 80% cap (explicitly sets 95% start / 99% stop)
pwsh.exe -NoProfile -ExecutionPolicy Bypass -File .\ThinkPad-BatteryThreshold.ps1 -Disable -Lang en

# Clear thresholds and return to EC auto mode (P14s Gen 5 AMD may still cap at 80%)
pwsh.exe -NoProfile -ExecutionPolicy Bypass -File .\ThinkPad-BatteryThreshold.ps1 -Auto -Lang en
```

### GUI Command-Line Flags (Optional)

```powershell
# Override startup language without overwriting saved registry preference
.\ThinkPadBatteryControl.exe --lang en
.\ThinkPadBatteryControl.exe --lang zh

# Read-only self-test (no window, no EC writes)
.\ThinkPadBatteryControl.exe --self-test report.txt --lang en
```

### Notes from Testing on ThinkPad P14s Gen 5 AMD

1. **Why `95% / 99%` instead of clearing to `0 / 0` for Temp Full Charge?**  
   On the tested P14s Gen 5 AMD, clearing thresholds and switching back to EC auto mode (`0x22261C = 0`) often still stops charging at **80%** due to the EC's built-in auto-conservation behavior. Explicitly writing `95% start / 99% stop` reliably charges past 80%. The driver rejects `100` (`0x80000000`), so `99` is the max stop value.

2. **Order-Aware Writes & Read-Back Verification**  
   The EC enforces `Start < Stop` at all times:
   - When new `Stop` ≤ old `Start` (e.g. `95/99` → `60/80`), lower `Start` first, then `Stop`;
   - Otherwise (e.g. `60/80` → `95/99`), raise `Stop` first, then `Start`.  
   Every write is immediately verified via `BCTG` / `BCSG`.

3. **If charging doesn't start immediately after switching**  
   The EC usually begins charging within ~10 seconds. If it stays at `AC · Not Charging`, replug the USB-C charger to renegotiate PD.

---

## 底层协议 / Underlying Protocol (`\\.\IBMPmDrv`)

| IOCTL | ACPI Method | Description / 作用 | Payload (DWORD) |
| --- | --- | --- | --- |
| `0x0022261C` | `PSSS` | Set charge mode / 切换充电模式 | `0x00000000` auto / `0x00000101` battery #1 threshold mode |
| `0x0022262C` | `BCTG` | Get start threshold / 读取开始阈值 | `1` (battery index) |
| `0x00222630` | `BCCS` | Set start threshold / 设置开始阈值 | `0x00000100 \| start` |
| `0x00222634` | `BCSG` | Get stop threshold / 读取停止阈值 | `1` (battery index) |
| `0x00222638` | `BCSS` | Set stop threshold / 设置停止阈值 | `0x00000100 \| stop` |

> Reference / 协议参考: [wesmar/lbm](https://github.com/wesmar/lbm) and local inspection of `ibmpmdrv.sys`.

## License

[MIT](./LICENSE)
