# ThinkPad Battery Control

无需安装 **Lenovo Vantage**、**Commercial Vantage** 或 **Lenovo Power and Battery Driver（PowerMgr）** 的轻量 ThinkPad 电池充电阈值工具，直接通过 Windows 上已有的 `Lenovo PM Device` 驱动（`ibmpmdrv.sys` / `\\.\IBMPmDrv`）读写主板 EC 固件阈值。

> [!WARNING]
> **测试范围声明**：本项目目前**仅在 ThinkPad P14s Gen 5 AMD**（Machine Type `21ME`，BIOS `R2LET42W 1.23` / ECP `1.16`，`Lenovo PM Device 1.69.132.0`，Windows 10/11 x64）上实测验证过，**尚未在其他 ThinkPad 机型或不同代际 EC 固件上测试**。
>
> 其他机型使用前请先通过只读查询（GUI 直接打开查看，或 CLI `-Status`）确认驱动与读值正常；修改 EC 阈值的风险请自行承担。

## 特性

- **零额外依赖**：不依赖 Vantage、Store 应用、`PowerMgr.exe`、.NET SDK 或第三方运行库，亦无需管理员权限。
- **双形态提供**：
  1. **原生 GUI（`ThinkPadBatteryControl.exe`，约 27 KB）**：紧凑竖向卡片布局、高 DPI 自适应、**无托盘图标、无后台常驻**，打开即用，点「关闭」/ `×` 或按 `Esc` 立即彻底退出；
  2. **PowerShell CLI（`ThinkPad-BatteryThreshold.ps1`）**：适合脚本化或命令行快速切换。
- **状态一目了然**：显示当前电量、实时充放电功率（`W`）、容量（`mWh`）、电压（`V`）、EC 寄存器原始值（`raw`）以及醒目的整行彩色模式徽章。
- **一键快捷切换**：
  - `护电模式（60% 开始 / 80% 停止）`
  - `临时充满（95% 开始 / 99% 停止）`
  - 自定义阈值（`开始 < 停止`，范围 `0–98` / `1–99`）与 `EC 自动默认`
- **写入安全校验**：自动处理 EC 区间顺序要求并立即回读断言，防止被 EC 静默忽略。

## 前置条件

- Windows 10 / 11 x64
- 已安装并运行 **`Lenovo PM Device`** 驱动（服务名 `IBMPMDRV`，提供 `\\.\IBMPmDrv` 接口；通常随 Windows Update 自动安装）

## 快速开始

### 方式一：直接下载（推荐）

前往 [Releases](https://github.com/leozhaozheng/thinkpad-battery-control/releases) 下载：

- `ThinkPadBatteryControl.exe`（双击即用，无需安装）
- `ThinkPad-BatteryThreshold.ps1`（命令行脚本，可选）

### 方式二：从源码编译（无需安装任何 SDK）

本项目使用 Windows 自带的 `.NET Framework 4.x x64` 编译器（`csc.exe`）直接构建：

```powershell
# 编译 ThinkPadBatteryControl.exe，自动生成图标并创建开始菜单快捷方式
pwsh.exe -NoProfile -ExecutionPolicy Bypass -File .\build.ps1

# 仅编译，不创建开始菜单快捷方式
pwsh.exe -NoProfile -ExecutionPolicy Bypass -File .\build.ps1 -NoShortcut
```

### CLI 用法示例

```powershell
# 查询当前 EC 充电阈值
pwsh.exe -NoProfile -ExecutionPolicy Bypass -File .\ThinkPad-BatteryThreshold.ps1 -Status

# 设置 60% 开始充电、80% 停止充电
pwsh.exe -NoProfile -ExecutionPolicy Bypass -File .\ThinkPad-BatteryThreshold.ps1 -Start 60 -Stop 80

# 临时解除 80% 上限（显式设为 95% 开始 / 99% 停止）
pwsh.exe -NoProfile -ExecutionPolicy Bypass -File .\ThinkPad-BatteryThreshold.ps1 -Disable

# 清零阈值并切回 EC 自动模式（本机 P14s Gen 5 AMD 在该模式下常仍限 80%）
pwsh.exe -NoProfile -ExecutionPolicy Bypass -File .\ThinkPad-BatteryThreshold.ps1 -Auto
```

### 自检参数（只读）

```powershell
.\ThinkPadBatteryControl.exe --self-test report.txt
```

不显示窗口、不修改 EC，仅读取当前 EC 阈值与 WMI 电池遥测并写入 UTF-8 报告。

## 在 ThinkPad P14s Gen 5 AMD 上的实测说明

1. **为什么「临时充满」是 `95% / 99%` 而不是清零 `0 / 0`？**  
   在 ThinkPad P14s Gen 5 AMD 上实测，将阈值清零并切回 EC 自动模式（`0x22261C = 0`）后，EC 自身的自动护电策略仍可能把充电停在 **80%**；显式写入 `95% 开始 / 99% 停止` 才能稳定突破 80% 充满。  
   另外，ThinkPad 驱动拒绝直接传入 `100`（会返回 `0x80000000`），因此上限取 `99`。

2. **写入顺序保护与回读校验**  
   EC 要求任意时刻都满足 `Start < Stop`：
   - 当新 `Stop` ≤ 旧 `Start`（例如 `95/99` → `60/80`）时，必须**先降 Start 再降 Stop**；
   - 否则（例如 `60/80` → `95/99`），必须**先升 Stop 再升 Start**。  
   每次写入后工具都会立即回读 `BCTG` / `BCSG` 校验，不一致时直接报错提示。

3. **切换后未立刻起充怎么办？**  
   写入 `95/99` 后 EC 通常在数秒内开始充电；若长时间保持 `已插电 · 未充电`，可尝试重新插拔 Type-C 电源线让 PD 重新握手。

## 底层协议（`\\.\IBMPmDrv`）

| IOCTL | 对应 ACPI 方法 | 作用 | Payload（DWORD） |
| --- | --- | --- | --- |
| `0x0022261C` | `PSSS` | 切换充电模式 | `0x00000000` 自动 / `0x00000101` 电池 #1 自定义阈值模式 |
| `0x0022262C` | `BCTG` | 读取开始阈值 | `1`（电池编号） |
| `0x00222630` | `BCCS` | 设置开始阈值 | `0x00000100 \| start` |
| `0x00222634` | `BCSG` | 读取停止阈值 | `1`（电池编号） |
| `0x00222638` | `BCSS` | 设置停止阈值 | `0x00000100 \| stop` |

> 上述 IOCTL 参考了社区逆向实践（如 [wesmar/lbm](https://github.com/wesmar/lbm)）及对本机 `ibmpmdrv.sys` 的核验。

## License

[MIT](./LICENSE)
