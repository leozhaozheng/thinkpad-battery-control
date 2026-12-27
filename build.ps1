# 编译 ThinkPadBatteryControl.exe，生成原生图标，并可选创建开始菜单快捷方式
# Compile ThinkPadBatteryControl.exe, generate embedded icon, and optionally create Start Menu shortcut
param(
    [switch]$NoShortcut,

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

$scriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$srcPath   = Join-Path $scriptDir 'ThinkPadBatteryControl.cs'
$icoPath   = Join-Path $scriptDir 'ThinkPadBatteryControl.ico'
$outPath   = Join-Path $scriptDir 'ThinkPadBatteryControl.exe'
$cscPath   = 'C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe'

if (-not (Test-Path $cscPath)) {
    throw (Get-Msg "未找到 C# 编译器: $cscPath" "C# compiler not found: $cscPath")
}
if (-not (Test-Path $srcPath)) {
    throw (Get-Msg "未找到源码文件: $srcPath" "Source file not found: $srcPath")
}

# 生成 48x48 现代电池图标（PNG-in-ICO，Windows Vista+ 原生支持）
# Generate a 48x48 modern battery icon (PNG-in-ICO, natively supported on Windows Vista+)
Add-Type -AssemblyName System.Drawing
$bmp = New-Object System.Drawing.Bitmap(48, 48)
$g = [System.Drawing.Graphics]::FromImage($bmp)
try {
    $g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
    $g.Clear([System.Drawing.Color]::Transparent)

    function New-RoundedPath([float]$x, [float]$y, [float]$w, [float]$h, [float]$r) {
        $d = $r * 2
        $p = New-Object System.Drawing.Drawing2D.GraphicsPath
        $p.AddArc($x, $y, $d, $d, 180, 90)
        $p.AddArc($x + $w - $d, $y, $d, $d, 270, 90)
        $p.AddArc($x + $w - $d, $y + $h - $d, $d, $d, 0, 90)
        $p.AddArc($x, $y + $h - $d, $d, $d, 90, 90)
        $p.CloseFigure()
        return $p
    }

    # 背景圆角矩形（青蓝色渐变）/ Rounded background rectangle (teal gradient)
    $bgPath = New-RoundedPath 2 2 44 44 10
    $bgBrush = New-Object System.Drawing.Drawing2D.LinearGradientBrush(
        (New-Object System.Drawing.Point(0, 0)),
        (New-Object System.Drawing.Point(48, 48)),
        [System.Drawing.Color]::FromArgb(20, 158, 174),
        [System.Drawing.Color]::FromArgb(12, 108, 130)
    )
    $g.FillPath($bgBrush, $bgPath)

    # 白色电池外框 / White battery outline
    $bodyPath = New-RoundedPath 9 15 26 18 3
    $borderPen = New-Object System.Drawing.Pen([System.Drawing.Color]::White, 2.4)
    $g.DrawPath($borderPen, $bodyPath)

    # 电池正极凸起 / Battery positive terminal cap
    $capPath = New-RoundedPath 36.5 20.5 3.5 7 1.2
    $whiteBrush = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::White)
    $g.FillPath($whiteBrush, $capPath)

    # 内部 80% 电量条 / Inner 80% charge bar
    $fillPath = New-RoundedPath 12.5 18.5 15.5 11 1.5
    $fillBrush = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(230, 255, 255, 255))
    $g.FillPath($fillBrush, $fillPath)

    # 80% 刻度竖线（琥珀色护电标记）/ Amber 80% threshold marker line
    $tickPen = New-Object System.Drawing.Pen([System.Drawing.Color]::FromArgb(255, 251, 191, 36), 2.0)
    $g.DrawLine($tickPen, 30.2, 18.2, 30.2, 29.8)

    $bgBrush.Dispose(); $bgPath.Dispose()
    $borderPen.Dispose(); $bodyPath.Dispose()
    $whiteBrush.Dispose(); $capPath.Dispose()
    $fillBrush.Dispose(); $fillPath.Dispose()
    $tickPen.Dispose()
} finally {
    $g.Dispose()
}

$ms = New-Object System.IO.MemoryStream
try {
    $bmp.Save($ms, [System.Drawing.Imaging.ImageFormat]::Png)
    $pngBytes = $ms.ToArray()
} finally {
    $ms.Dispose()
    $bmp.Dispose()
}

$fs = [System.IO.File]::Create($icoPath)
$bw = New-Object System.IO.BinaryWriter($fs)
try {
    # ICO 文件头（6 字节）/ ICONDIR header (6 bytes)
    $bw.Write([uint16]0)   # 保留 / reserved
    $bw.Write([uint16]1)   # 类型：图标 / type: icon
    $bw.Write([uint16]1)   # 图像数量 / count: 1 image
    # ICO 目录项（16 字节）/ ICONDIRENTRY (16 bytes)
    $bw.Write([byte]48)    # 宽度 / width
    $bw.Write([byte]48)    # 高度 / height
    $bw.Write([byte]0)     # 调色板数 / color count
    $bw.Write([byte]0)     # 保留 / reserved
    $bw.Write([uint16]1)   # 色彩平面 / planes
    $bw.Write([uint16]32)  # 位深度 / bit count
    $bw.Write([uint32]$pngBytes.Length)
    $bw.Write([uint32]22)  # 偏移 = 6 + 16 / offset = 6 + 16
    # PNG 数据体 / PNG payload
    $bw.Write($pngBytes)
} finally {
    $bw.Dispose()
    $fs.Dispose()
}
Write-Output ((Get-Msg "已生成图标: {0} ({1:N0} 字节)" "Icon generated: {0} ({1:N0} bytes)") -f $icoPath, (Get-Item $icoPath).Length)

# 如有正在运行的旧实例先关闭以覆盖编译 / Stop running instances before overwriting executable
$running = @(Get-Process -Name 'ThinkPadBatteryControl' -ErrorAction SilentlyContinue)
if ($running.Count -gt 0) {
    Write-Output (Get-Msg `
        "检测到 $($running.Count) 个 ThinkPadBatteryControl 正在运行，正在关闭以覆盖编译..." `
        "Stopping $($running.Count) running ThinkPadBatteryControl instance(s) before rebuild...")
    $running | Stop-Process -Force
    Start-Sleep -Milliseconds 400
}

Write-Output (Get-Msg "正在编译 $outPath ..." "Compiling $outPath ...")
& $cscPath `
    /nologo `
    /target:winexe `
    /platform:x64 `
    /optimize+ `
    /codepage:65001 `
    /utf8output `
    "/win32icon:$icoPath" `
    /r:System.dll `
    /r:System.Drawing.dll `
    /r:System.Windows.Forms.dll `
    /r:System.Management.dll `
    "/out:$outPath" `
    "$srcPath"

if ($LASTEXITCODE -ne 0) {
    throw (Get-Msg "编译失败 (ExitCode=$LASTEXITCODE)" "Build failed (ExitCode=$LASTEXITCODE)")
}

$fi = Get-Item $outPath
Write-Output ((Get-Msg "编译成功: {0} ({1:N0} 字节)" "Build succeeded: {0} ({1:N0} bytes)") -f $fi.FullName, $fi.Length)

if (-not $NoShortcut) {
    # 创建/刷新开始菜单快捷方式 / Create or refresh Start Menu shortcut
    $programsDir = [Environment]::GetFolderPath('Programs')
    $lnkPath = Join-Path $programsDir (Get-Msg 'ThinkPad 电池充电阈值.lnk' 'ThinkPad Battery Threshold.lnk')
    $shell = New-Object -ComObject WScript.Shell
    $shortcut = $shell.CreateShortcut($lnkPath)
    $shortcut.TargetPath = $outPath
    $shortcut.WorkingDirectory = $scriptDir
    $shortcut.IconLocation = "$outPath,0"
    $shortcut.Description = Get-Msg 'ThinkPad 电池充电阈值查看与快速切换' 'View and quickly switch ThinkPad battery charge thresholds'
    $shortcut.Save()
    Write-Output (Get-Msg "已创建开始菜单快捷方式: $lnkPath" "Start Menu shortcut created: $lnkPath")
} else {
    Write-Output (Get-Msg "已跳过创建开始菜单快捷方式 (-NoShortcut)。" "Skipped Start Menu shortcut creation (-NoShortcut).")
}
