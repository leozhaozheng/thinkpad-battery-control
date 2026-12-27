<#
.SYNOPSIS
    通过本机已有的 Lenovo PM Device 驱动 (\\.\IBMPmDrv) 直接读写 ThinkPad EC 电池充电阈值。
    无需安装 Lenovo Vantage / Commercial Vantage 或 PowerMgr。
    Read and write ThinkPad EC battery charge thresholds directly via \\.\IBMPmDrv.
    No Lenovo Vantage / Commercial Vantage / PowerMgr required.

.PARAMETER Lang
    提示输出语言：auto（跟随系统）、zh（中文）、en（English）。
    Output message language: auto (follow OS UI culture), zh (Chinese), en (English).

.EXAMPLE
    # 查询当前 EC 充电阈值 / Query current EC charge thresholds
    pwsh.exe -NoProfile -ExecutionPolicy Bypass -File .\ThinkPad-BatteryThreshold.ps1 -Status

.EXAMPLE
    # 以英文输出查询状态 / Query status in English
    pwsh.exe -NoProfile -ExecutionPolicy Bypass -File .\ThinkPad-BatteryThreshold.ps1 -Status -Lang en

.EXAMPLE
    # 设置 60% 开始充电、80% 停止充电 / Set 60% start and 80% stop thresholds
    pwsh.exe -NoProfile -ExecutionPolicy Bypass -File .\ThinkPad-BatteryThreshold.ps1 -Start 60 -Stop 80

.EXAMPLE
    # 临时解除 80% 上限（显式设为 95% 开始 / 99% 停止，避免本机 EC 自动模式回落到 80%）
    # Temporarily bypass the 80% cap (explicitly sets 95% start / 99% stop)
    pwsh.exe -NoProfile -ExecutionPolicy Bypass -File .\ThinkPad-BatteryThreshold.ps1 -Disable

.EXAMPLE
    # 清零阈值并切回 EC 自动模式（本机 P14s Gen 5 AMD 在该模式下常仍限 80%）
    # Clear thresholds and return to EC auto mode (P14s Gen 5 AMD may still cap at 80%)
    pwsh.exe -NoProfile -ExecutionPolicy Bypass -File .\ThinkPad-BatteryThreshold.ps1 -Auto
#>
[CmdletBinding(DefaultParameterSetName = 'Status')]
param(
    [Parameter(ParameterSetName = 'Status')]
    [switch]$Status,

    [Parameter(ParameterSetName = 'Set', Mandatory)]
    [ValidateRange(0, 99)]
    [int]$Start,

    [Parameter(ParameterSetName = 'Set', Mandatory)]
    [ValidateRange(1, 99)]
    [int]$Stop,

    [Parameter(ParameterSetName = 'Disable', Mandatory)]
    [switch]$Disable,

    [Parameter(ParameterSetName = 'Auto', Mandatory)]
    [switch]$Auto,

    [ValidateRange(1, 2)]
    [int]$Battery = 1,

    [ValidateSet('auto', 'zh', 'en')]
    [string]$Lang = 'auto'
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [Text.Encoding]::UTF8

# 解析输出语言 / Resolve output language
$useEn = if ($Lang -eq 'en') {
    $true
} elseif ($Lang -eq 'zh') {
    $false
} else {
    -not ([Globalization.CultureInfo]::CurrentUICulture.TwoLetterISOLanguageName -eq 'zh')
}

function Get-Msg {
    param([string]$Zh, [string]$En)
    if ($useEn) { return $En }
    return $Zh
}

# 注册 Win32 API P/Invoke 封装 / Register Win32 P/Invoke wrapper
Add-Type -TypeDefinition @"
using System;
using System.Runtime.InteropServices;

public static class ThinkPadIbmPmDrv {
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
"@

# Lenovo IBMPmDrv (ibmpmdrv.sys) -> ThinkPad ACPI 方法映射：
# Lenovo IBMPmDrv (ibmpmdrv.sys) -> ThinkPad ACPI method mapping:
#   0x22261C = PSSS (设置充电模式：0=自动, 0x101=自定义阈值 / Set charge mode: 0=Auto, 0x101=Threshold)
#   0x22262C = BCTG (读取开始阈值 / Get start threshold)
#   0x222630 = BCCS (设置开始阈值 / Set start threshold)
#   0x222634 = BCSG (读取停止阈值 / Get stop threshold)
#   0x222638 = BCSS (设置停止阈值 / Set stop threshold)
$IOCTL_SET_CHARGE_MODE = [uint32]0x0022261Cu
$IOCTL_BCTG_GET_START  = [uint32]0x0022262Cu
$IOCTL_BCCS_SET_START  = [uint32]0x00222630u
$IOCTL_BCSG_GET_STOP   = [uint32]0x00222634u
$IOCTL_BCSS_SET_STOP   = [uint32]0x00222638u

# 发送 4 字节 IOCTL 并校验结果 / Send a 4-byte IOCTL and validate driver/EC response
function Invoke-PmIoctl {
    param(
        [IntPtr]$Handle,
        [uint32]$Ioctl,
        [uint32]$Payload,
        [string]$Label
    )
    [uint32]$inBuf = $Payload
    [uint32]$outBuf = 0u
    [uint32]$retBytes = 0u
    $ok = [ThinkPadIbmPmDrv]::DeviceIoControl(
        $Handle, $Ioctl, [ref]$inBuf, 4u, [ref]$outBuf, 4u, [ref]$retBytes, [IntPtr]::Zero
    )
    if (-not $ok) {
        $err = [Runtime.InteropServices.Marshal]::GetLastWin32Error()
        throw (Get-Msg "$Label 失败 (Win32 Error $err)" "$Label failed (Win32 Error $err)")
    }
    if ($retBytes -ne 4u) {
        throw (Get-Msg "$Label 返回字节数异常 ($retBytes)" "$Label returned unexpected byte count ($retBytes)")
    }
    # 第 31 位为 1 表示驱动或 EC 拒绝 / Bit 31 set indicates rejection by driver or EC
    if (($outBuf -band 0x80000000u) -ne 0u) {
        throw (Get-Msg "$Label 被驱动/EC 拒绝 (返回 0x$($outBuf.ToString('X8')))" "$Label rejected by driver/EC (0x$($outBuf.ToString('X8')))")
    }
    return $outBuf
}

# 按区间方向写入阈值并回读校验 / Write threshold pair in EC-safe order and verify read-back
function Set-ThresholdPair {
    param(
        [IntPtr]$Handle,
        [int]$Bat,
        [int]$NewStart,
        [int]$NewStop
    )
    $batMask = [uint32]($Bat -shl 8)
    $curStartRaw = Invoke-PmIoctl -Handle $Handle -Ioctl $IOCTL_BCTG_GET_START -Payload ([uint32]$Bat) `
        -Label (Get-Msg 'BCTG (读取当前开始阈值)' 'BCTG (read current start threshold)')
    $curStart = [int]($curStartRaw -band 0xFFu)

    $null = Invoke-PmIoctl -Handle $Handle -Ioctl $IOCTL_SET_CHARGE_MODE -Payload ($batMask -bor 1u) `
        -Label (Get-Msg 'PSSS (启用自定义阈值模式)' 'PSSS (enable custom threshold mode)')

    # ThinkPad EC 要求任意时刻都满足 Start < Stop：
    # ThinkPad EC requires Start < Stop at all times:
    # - 若新 Stop <= 旧 Start（例如 95/99 -> 60/80），必须先降低 Start 再降低 Stop；
    #   If new Stop <= old Start (e.g. 95/99 -> 60/80), lower Start first then Stop;
    # - 否则（例如 60/80 -> 95/99），必须先提高 Stop 再提高 Start。
    #   Otherwise (e.g. 60/80 -> 95/99), raise Stop first then Start.
    if ($curStart -gt 0 -and $NewStop -le $curStart) {
        $null = Invoke-PmIoctl -Handle $Handle -Ioctl $IOCTL_BCCS_SET_START -Payload ($batMask -bor [uint32]$NewStart) `
            -Label (Get-Msg "BCCS (设置开始阈值 $NewStart%)" "BCCS (set start $NewStart%)")
        $null = Invoke-PmIoctl -Handle $Handle -Ioctl $IOCTL_BCSS_SET_STOP  -Payload ($batMask -bor [uint32]$NewStop) `
            -Label (Get-Msg "BCSS (设置停止阈值 $NewStop%)" "BCSS (set stop $NewStop%)")
    } else {
        $null = Invoke-PmIoctl -Handle $Handle -Ioctl $IOCTL_BCSS_SET_STOP  -Payload ($batMask -bor [uint32]$NewStop) `
            -Label (Get-Msg "BCSS (设置停止阈值 $NewStop%)" "BCSS (set stop $NewStop%)")
        $null = Invoke-PmIoctl -Handle $Handle -Ioctl $IOCTL_BCCS_SET_START -Payload ($batMask -bor [uint32]$NewStart) `
            -Label (Get-Msg "BCCS (设置开始阈值 $NewStart%)" "BCCS (set start $NewStart%)")
    }

    # 回读校验，防止 EC 静默忽略 / Read back to catch silent EC rejection
    $verifyStart = [int]((Invoke-PmIoctl -Handle $Handle -Ioctl $IOCTL_BCTG_GET_START -Payload ([uint32]$Bat) `
        -Label (Get-Msg 'BCTG (校验开始阈值)' 'BCTG (verify start threshold)')) -band 0xFFu)
    $verifyStop  = [int]((Invoke-PmIoctl -Handle $Handle -Ioctl $IOCTL_BCSG_GET_STOP  -Payload ([uint32]$Bat) `
        -Label (Get-Msg 'BCSG (校验停止阈值)' 'BCSG (verify stop threshold)')) -band 0xFFu)
    if ($verifyStart -ne $NewStart -or $verifyStop -ne $NewStop) {
        throw (Get-Msg `
            "EC 回读校验不一致：期望 Start=$NewStart%/Stop=$NewStop%，实际 Start=$verifyStart%/Stop=$verifyStop%。" `
            "EC read-back mismatch: expected Start=$NewStart%/Stop=$NewStop%, got Start=$verifyStart%/Stop=$verifyStop%.")
    }
}

# 显示当前 EC 充电阈值 / Print current EC charge thresholds
function Show-CurrentThreshold {
    param([IntPtr]$Handle, [int]$Bat)
    $startRaw = Invoke-PmIoctl -Handle $Handle -Ioctl $IOCTL_BCTG_GET_START -Payload ([uint32]$Bat) `
        -Label (Get-Msg 'BCTG (读取开始阈值)' 'BCTG (read start threshold)')
    $stopRaw  = Invoke-PmIoctl -Handle $Handle -Ioctl $IOCTL_BCSG_GET_STOP  -Payload ([uint32]$Bat) `
        -Label (Get-Msg 'BCSG (读取停止阈值)' 'BCSG (read stop threshold)')

    $startPct = [int]($startRaw -band 0xFFu)
    $stopPct  = [int]($stopRaw  -band 0xFFu)
    $startText = if ($startPct -eq 0) { Get-Msg '默认(未限制)' 'Default (unlimited)' } else { "$startPct%" }
    $stopText  = if ($stopPct -eq 0)  { Get-Msg '默认(100%)'   'Default (100%)' }      else { "$stopPct%" }

    if ($useEn) {
        Write-Output ("Battery #{0} EC charge thresholds: Start={1} (raw=0x{2:X8}), Stop={3} (raw=0x{4:X8})" -f $Bat, $startText, $startRaw, $stopText, $stopRaw)
    } else {
        Write-Output ("电池 #{0} 当前 EC 充电阈值: 开始={1} (raw=0x{2:X8}), 停止={3} (raw=0x{4:X8})" -f $Bat, $startText, $startRaw, $stopText, $stopRaw)
    }
}

# 校验开始/停止阈值区间 / Validate start/stop threshold range
if ($PSCmdlet.ParameterSetName -eq 'Set' -and $Start -ge $Stop) {
    throw (Get-Msg `
        "开始充电阈值 ($Start%) 必须小于停止充电阈值 ($Stop%)。" `
        "Start threshold ($Start%) must be less than stop threshold ($Stop%).")
}

# 打开 \\.\IBMPmDrv 设备句柄 / Open \\.\IBMPmDrv device handle
$handle = [ThinkPadIbmPmDrv]::CreateFileW(
    '\\.\IBMPmDrv',
    0x80000000u, # GENERIC_READ
    1u,          # FILE_SHARE_READ
    [IntPtr]::Zero,
    3u,          # OPEN_EXISTING
    0u,
    [IntPtr]::Zero
)

if ($handle -eq [IntPtr](-1) -or $handle -eq [IntPtr]::Zero) {
    $err = [Runtime.InteropServices.Marshal]::GetLastWin32Error()
    throw (Get-Msg `
        "无法打开 \\.\IBMPmDrv (Win32 Error $err)，请确认 Lenovo PM Device (IBMPMDRV) 驱动正在运行。" `
        "Failed to open \\.\IBMPmDrv (Win32 Error $err). Make sure Lenovo PM Device (IBMPMDRV) driver is running.")
}

try {
    $batMask = [uint32]($Battery -shl 8)

    switch ($PSCmdlet.ParameterSetName) {
        'Set' {
            Set-ThresholdPair -Handle $handle -Bat $Battery -NewStart $Start -NewStop $Stop
            Write-Output (Get-Msg `
                "已写入 EC 并校验通过：开始充电 $Start%，停止充电 $Stop%。" `
                "Written to EC and verified: Start $Start%, Stop $Stop%.")
        }
        'Disable' {
            # 实测 ThinkPad P14s Gen 5 AMD 在清零 (0/0) + 自动模式下仍会被 EC 限在 80%；
            # Therefore -Disable explicitly sets 95% start / 99% stop so the battery actually charges full.
            Set-ThresholdPair -Handle $handle -Bat $Battery -NewStart 95 -NewStop 99
            Write-Output (Get-Msg `
                "已解除 80% 上限并校验通过（显式设为 95% 开始 / 99% 停止，约 10 秒内开始充满）。" `
                "Bypassed 80% cap and verified (explicitly set to 95% start / 99% stop; charging starts in ~10s).")
        }
        'Auto' {
            $null = Invoke-PmIoctl -Handle $handle -Ioctl $IOCTL_BCSS_SET_STOP   -Payload ($batMask -bor 0u) `
                -Label (Get-Msg 'BCSS (清除停止阈值)' 'BCSS (clear stop threshold)')
            $null = Invoke-PmIoctl -Handle $handle -Ioctl $IOCTL_BCCS_SET_START  -Payload ($batMask -bor 0u) `
                -Label (Get-Msg 'BCCS (清除开始阈值)' 'BCCS (clear start threshold)')
            $null = Invoke-PmIoctl -Handle $handle -Ioctl $IOCTL_SET_CHARGE_MODE -Payload 0u `
                -Label (Get-Msg 'PSSS (切回 EC 自动模式)' 'PSSS (switch to EC auto mode)')
            Write-Output (Get-Msg `
                "已清除 EC 自定义阈值并切回自动模式（注意：本机 EC 自动模式可能会限制在 80%）。" `
                "Cleared custom EC thresholds and switched to auto mode (note: P14s Gen 5 AMD may still cap at 80%).")
        }
    }

    Show-CurrentThreshold -Handle $handle -Bat $Battery
} finally {
    # 释放设备句柄 / Release device handle
    [void][ThinkPadIbmPmDrv]::CloseHandle($handle)
}
