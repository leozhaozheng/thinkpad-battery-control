# 编译 ThinkPadBatteryControl.exe，生成原生图标，并可选创建开始菜单快捷方式
param(
    [switch]$NoShortcut
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [Text.Encoding]::UTF8

$scriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$srcPath   = Join-Path $scriptDir 'ThinkPadBatteryControl.cs'
$icoPath   = Join-Path $scriptDir 'ThinkPadBatteryControl.ico'
$outPath   = Join-Path $scriptDir 'ThinkPadBatteryControl.exe'
$cscPath   = 'C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe'

if (-not (Test-Path $cscPath)) {
    throw "未找到 C# 编译器: $cscPath"
}
if (-not (Test-Path $srcPath)) {
    throw "未找到源码文件: $srcPath"
}

# 生成 48x48 现代电池图标（PNG-in-ICO，Windows Vista+ 原生支持）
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

    # 背景圆角矩形（青蓝色渐变）
    $bgPath = New-RoundedPath 2 2 44 44 10
    $bgBrush = New-Object System.Drawing.Drawing2D.LinearGradientBrush(
        (New-Object System.Drawing.Point(0, 0)),
        (New-Object System.Drawing.Point(48, 48)),
        [System.Drawing.Color]::FromArgb(20, 158, 174),
        [System.Drawing.Color]::FromArgb(12, 108, 130)
    )
    $g.FillPath($bgBrush, $bgPath)

    # 白色电池外框
    $bodyPath = New-RoundedPath 9 15 26 18 3
    $borderPen = New-Object System.Drawing.Pen([System.Drawing.Color]::White, 2.4)
    $g.DrawPath($borderPen, $bodyPath)

    # 电池正极凸起
    $capPath = New-RoundedPath 36.5 20.5 3.5 7 1.2
    $whiteBrush = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::White)
    $g.FillPath($whiteBrush, $capPath)

    # 内部 80% 电量条（柔和亮青白）
    $fillPath = New-RoundedPath 12.5 18.5 15.5 11 1.5
    $fillBrush = New-Object System.Drawing.SolidBrush([System.Drawing.Color]::FromArgb(230, 255, 255, 255))
    $g.FillPath($fillBrush, $fillPath)

    # 80% 刻度小竖线（琥珀色护电标记）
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
    # ICONDIR (6 bytes)
    $bw.Write([uint16]0)   # reserved
    $bw.Write([uint16]1)   # type: icon
    $bw.Write([uint16]1)   # count: 1 image
    # ICONDIRENTRY (16 bytes)
    $bw.Write([byte]48)    # width
    $bw.Write([byte]48)    # height
    $bw.Write([byte]0)     # color count
    $bw.Write([byte]0)     # reserved
    $bw.Write([uint16]1)   # planes
    $bw.Write([uint16]32)  # bit count
    $bw.Write([uint32]$pngBytes.Length)
    $bw.Write([uint32]22)  # offset = 6 + 16
    # PNG payload
    $bw.Write($pngBytes)
} finally {
    $bw.Dispose()
    $fs.Dispose()
}
Write-Output ("已生成图标: {0} ({1:N0} 字节)" -f $icoPath, (Get-Item $icoPath).Length)

# 如有正在运行的旧实例先关闭以覆盖编译
$running = @(Get-Process -Name 'ThinkPadBatteryControl' -ErrorAction SilentlyContinue)
if ($running.Count -gt 0) {
    Write-Output "检测到 $($running.Count) 个 ThinkPadBatteryControl 正在运行，正在关闭以覆盖编译..."
    $running | Stop-Process -Force
    Start-Sleep -Milliseconds 400
}

Write-Output "正在编译 $outPath ..."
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
    throw "编译失败 (ExitCode=$LASTEXITCODE)"
}

$fi = Get-Item $outPath
Write-Output ("编译成功: {0} ({1:N0} 字节)" -f $fi.FullName, $fi.Length)

if (-not $NoShortcut) {
    # 创建/刷新开始菜单快捷方式
    $programsDir = [Environment]::GetFolderPath('Programs')
    $lnkPath = Join-Path $programsDir 'ThinkPad 电池充电阈值.lnk'
    $shell = New-Object -ComObject WScript.Shell
    $shortcut = $shell.CreateShortcut($lnkPath)
    $shortcut.TargetPath = $outPath
    $shortcut.WorkingDirectory = $scriptDir
    $shortcut.IconLocation = "$outPath,0"
    $shortcut.Description = 'ThinkPad 电池充电阈值查看与快速切换'
    $shortcut.Save()
    Write-Output "已创建开始菜单快捷方式: $lnkPath"
} else {
    Write-Output "已跳过创建开始菜单快捷方式 (-NoShortcut)。"
}
