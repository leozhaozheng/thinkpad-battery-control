<#
.SYNOPSIS
    通过本机已有的 Lenovo PM Device 驱动 (\\.\IBMPmDrv) 直接读写 ThinkPad EC 电池充电阈值。
    无需安装 Lenovo Vantage / Commercial Vantage 或 PowerMgr。

.EXAMPLE
    # 查询当前 EC 充电阈值
    pwsh.exe -NoProfile -ExecutionPolicy Bypass -File .\ThinkPad-BatteryThreshold.ps1 -Status

.EXAMPLE
    # 设置 60% 开始充电、80% 停止充电
    pwsh.exe -NoProfile -ExecutionPolicy Bypass -File .\ThinkPad-BatteryThreshold.ps1 -Start 60 -Stop 80

.EXAMPLE
    # 临时取消 80% 上限、充满电（显式设为 95% 开始 / 99% 停止，避免本机 EC 自动模式回落到 80%）
    pwsh.exe -NoProfile -ExecutionPolicy Bypass -File .\ThinkPad-BatteryThreshold.ps1 -Disable

.EXAMPLE
    # 清零阈值并切回 EC 自动模式（本机 P14s Gen 5 AMD 在自动模式下可能会自动限制在 80%）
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
    [int]$Battery = 1
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [Text.Encoding]::UTF8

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

# Lenovo IBMPmDrv (ibmpmdrv.sys) -> ThinkPad ACPI methods:
#   0x22261C = PSSS (Set Charge Mode: 0=Auto, 0x101=Threshold)
#   0x22262C = BCTG (Get Start Threshold)
#   0x222630 = BCCS (Set Start Threshold)
#   0x222634 = BCSG (Get Stop Threshold)
#   0x222638 = BCSS (Set Stop Threshold)
$IOCTL_SET_CHARGE_MODE = [uint32]0x0022261Cu
$IOCTL_BCTG_GET_START  = [uint32]0x0022262Cu
$IOCTL_BCCS_SET_START  = [uint32]0x00222630u
$IOCTL_BCSG_GET_STOP   = [uint32]0x00222634u
$IOCTL_BCSS_SET_STOP   = [uint32]0x00222638u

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
        throw "$Label 失败 (Win32 Error $err)"
    }
    if ($retBytes -ne 4u) {
        throw "$Label 返回字节数异常 ($retBytes)"
    }
    if (($outBuf -band 0x80000000u) -ne 0u) {
        throw "$Label 被驱动/EC 拒绝 (返回 0x$($outBuf.ToString('X8')))"
    }
    return $outBuf
}

function Set-ThresholdPair {
    param(
        [IntPtr]$Handle,
        [int]$Bat,
        [int]$NewStart,
        [int]$NewStop
    )
    $batMask = [uint32]($Bat -shl 8)
    $curStartRaw = Invoke-PmIoctl -Handle $Handle -Ioctl $IOCTL_BCTG_GET_START -Payload ([uint32]$Bat) -Label 'BCTG (读取当前开始阈值)'
    $curStart = [int]($curStartRaw -band 0xFFu)

    $null = Invoke-PmIoctl -Handle $Handle -Ioctl $IOCTL_SET_CHARGE_MODE -Payload ($batMask -bor 1u) -Label 'PSSS (启用自定义阈值模式)'

    # ThinkPad EC 要求任意时刻都满足 Start < Stop：
    # - 若新 Stop <= 旧 Start（例如 95/99 -> 60/80），必须先降低 Start 再降低 Stop；
    # - 否则（例如 60/80 -> 95/99），必须先提高 Stop 再提高 Start。
    if ($curStart -gt 0 -and $NewStop -le $curStart) {
        $null = Invoke-PmIoctl -Handle $Handle -Ioctl $IOCTL_BCCS_SET_START -Payload ($batMask -bor [uint32]$NewStart) -Label "BCCS (设置开始阈值 $NewStart%)"
        $null = Invoke-PmIoctl -Handle $Handle -Ioctl $IOCTL_BCSS_SET_STOP  -Payload ($batMask -bor [uint32]$NewStop)  -Label "BCSS (设置停止阈值 $NewStop%)"
    } else {
        $null = Invoke-PmIoctl -Handle $Handle -Ioctl $IOCTL_BCSS_SET_STOP  -Payload ($batMask -bor [uint32]$NewStop)  -Label "BCSS (设置停止阈值 $NewStop%)"
        $null = Invoke-PmIoctl -Handle $Handle -Ioctl $IOCTL_BCCS_SET_START -Payload ($batMask -bor [uint32]$NewStart) -Label "BCCS (设置开始阈值 $NewStart%)"
    }

    # 回读校验，防止 EC 静默忽略
    $verifyStart = [int]((Invoke-PmIoctl -Handle $Handle -Ioctl $IOCTL_BCTG_GET_START -Payload ([uint32]$Bat) -Label 'BCTG (校验开始阈值)') -band 0xFFu)
    $verifyStop  = [int]((Invoke-PmIoctl -Handle $Handle -Ioctl $IOCTL_BCSG_GET_STOP  -Payload ([uint32]$Bat) -Label 'BCSG (校验停止阈值)') -band 0xFFu)
    if ($verifyStart -ne $NewStart -or $verifyStop -ne $NewStop) {
        throw "EC 回读校验不一致：期望 Start=$NewStart%/Stop=$NewStop%，实际 Start=$verifyStart%/Stop=$verifyStop%。"
    }
}

function Show-CurrentThreshold {
    param([IntPtr]$Handle, [int]$Bat)
    $startRaw = Invoke-PmIoctl -Handle $Handle -Ioctl $IOCTL_BCTG_GET_START -Payload ([uint32]$Bat) -Label 'BCTG (读取开始阈值)'
    $stopRaw  = Invoke-PmIoctl -Handle $Handle -Ioctl $IOCTL_BCSG_GET_STOP  -Payload ([uint32]$Bat) -Label 'BCSG (读取停止阈值)'

    $startPct = [int]($startRaw -band 0xFFu)
    $stopPct  = [int]($stopRaw  -band 0xFFu)
    $startText = if ($startPct -eq 0) { '默认(未限制)' } else { "$startPct%" }
    $stopText  = if ($stopPct -eq 0)  { '默认(100%)' }   else { "$stopPct%" }

    Write-Output ("电池 #{0} 当前 EC 充电阈值: 开始={1} (raw=0x{2:X8}), 停止={3} (raw=0x{4:X8})" -f $Bat, $startText, $startRaw, $stopText, $stopRaw)
}

if ($PSCmdlet.ParameterSetName -eq 'Set' -and $Start -ge $Stop) {
    throw "开始充电阈值 ($Start%) 必须小于停止充电阈值 ($Stop%)。"
}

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
    throw "无法打开 \\.\IBMPmDrv (Win32 Error $err)，请确认 Lenovo PM Device (IBMPMDRV) 驱动正在运行。"
}

try {
    $batMask = [uint32]($Battery -shl 8)

    switch ($PSCmdlet.ParameterSetName) {
        'Set' {
            Set-ThresholdPair -Handle $handle -Bat $Battery -NewStart $Start -NewStop $Stop
            Write-Output "已写入 EC 并校验通过：开始充电 $Start%，停止充电 $Stop%。"
        }
        'Disable' {
            # 实测 ThinkPad P14s Gen 5 AMD 在清零 (0/0) + 自动模式下仍会被 EC 限在 80%；
            # 因此 -Disable 改为显式设置 95% 开始 / 99% 停止，确保能真正充满电（约 10 秒内 EC 响应起充）。
            Set-ThresholdPair -Handle $handle -Bat $Battery -NewStart 95 -NewStop 99
            Write-Output "已解除 80% 上限并校验通过（显式设为 95% 开始 / 99% 停止，约 10 秒内开始充满）。"
        }
        'Auto' {
            $null = Invoke-PmIoctl -Handle $handle -Ioctl $IOCTL_BCSS_SET_STOP   -Payload ($batMask -bor 0u) -Label 'BCSS (清除停止阈值)'
            $null = Invoke-PmIoctl -Handle $handle -Ioctl $IOCTL_BCCS_SET_START  -Payload ($batMask -bor 0u) -Label 'BCCS (清除开始阈值)'
            $null = Invoke-PmIoctl -Handle $handle -Ioctl $IOCTL_SET_CHARGE_MODE -Payload 0u                -Label 'PSSS (切回 EC 自动模式)'
            Write-Output "已清除 EC 自定义阈值并切回自动模式（注意：本机 EC 自动模式可能会限制在 80%）。"
        }
    }

    Show-CurrentThreshold -Handle $handle -Bat $Battery
} finally {
    [void][ThinkPadIbmPmDrv]::CloseHandle($handle)
}
