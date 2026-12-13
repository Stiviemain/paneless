#Requires -Version 5.1
<#
  Generates the Microsoft Store / MSIX PNG visual assets from the Paneless vector logo:
    packaging/msix/Assets/*.png          MSIX tiles, app icon, unplated taskbar/Start icons, splash screen
    packaging/store/StoreIcon-300x300.png  Partner Center 300x300 store listing icon
#>

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing
$root = Split-Path $PSScriptRoot -Parent

function Hex([string]$h) { [System.Drawing.ColorTranslator]::FromHtml($h) }
$Tile = Hex '#17181c'
$Edge = Hex '#30323a'
$Stem = Hex '#8db4ff'
$Bowl = Hex '#4f8cff'

function New-RoundRect([double]$x, [double]$y, [double]$w, [double]$h, [double]$r) {
    $p = New-Object System.Drawing.Drawing2D.GraphicsPath
    $d = [float](2 * $r)
    $p.AddArc([float]$x, [float]$y, $d, $d, 180, 90)
    $p.AddArc([float]($x + $w - $d), [float]$y, $d, $d, 270, 90)
    $p.AddArc([float]($x + $w - $d), [float]($y + $h - $d), $d, $d, 0, 90)
    $p.AddArc([float]$x, [float]($y + $h - $d), $d, $d, 90, 90)
    $p.CloseFigure()
    $p
}

function Draw-PanelessLogo([System.Drawing.Graphics]$g, [int]$size) {
    $k = $size / 112.0
    $g.ScaleTransform([float]$k, [float]$k)

    $tileBrush = New-Object System.Drawing.SolidBrush($Tile)
    $stemBrush = New-Object System.Drawing.SolidBrush($Stem)
    $bowlBrush = New-Object System.Drawing.SolidBrush($Bowl)
    $tileShape = New-RoundRect 0.5 0.5 111 111 26
    $stemShape = $null
    $bowlShape = $null
    $cutShape = $null
    $edgePen = $null

    try {
        $g.FillPath($tileBrush, $tileShape)
        if ($size -ge 32) {
            $edgePen = New-Object System.Drawing.Pen($Edge, [float](1.0 / $k))
            $g.DrawPath($edgePen, $tileShape)
        }

        $grow = if ($size -le 24) { 1.18 } elseif ($size -le 48) { 1.08 } else { 1.0 }
        if ($grow -ne 1.0) {
            $g.TranslateTransform(56, 56)
            $g.ScaleTransform([float]$grow, [float]$grow)
            $g.TranslateTransform(-56, -56)
        }

        $stemShape = New-RoundRect 30 24 15 66 7
        $bowlShape = New-RoundRect 36 24 50 46 12
        $cutShape = New-RoundRect 47 34 28 26 6
        $g.FillPath($stemBrush, $stemShape)
        $g.FillPath($bowlBrush, $bowlShape)
        $g.FillPath($tileBrush, $cutShape)
    }
    finally {
        foreach ($d in @($tileBrush, $stemBrush, $bowlBrush, $tileShape, $stemShape, $bowlShape, $cutShape, $edgePen)) {
            if ($null -ne $d) { $d.Dispose() }
        }
    }
}

function Write-AssetPng([string]$path, [int]$w, [int]$h, [int]$logoSize, [bool]$opaqueBg) {
    $dir = Split-Path $path -Parent
    New-Item -ItemType Directory -Path $dir -Force | Out-Null

    $bmp = New-Object System.Drawing.Bitmap($w, $h, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    try {
        $g.SmoothingMode = 'AntiAlias'
        $g.PixelOffsetMode = 'HighQuality'
        $g.CompositingQuality = 'HighQuality'
        $g.Clear($(if ($opaqueBg) { $Tile } else { [System.Drawing.Color]::Transparent }))

        $ox = [float](($w - $logoSize) / 2.0)
        $oy = [float](($h - $logoSize) / 2.0)
        $g.TranslateTransform($ox, $oy)
        Draw-PanelessLogo $g $logoSize

        $bmp.Save($path, [System.Drawing.Imaging.ImageFormat]::Png)
    }
    finally {
        $g.Dispose()
        $bmp.Dispose()
    }
    Write-Host ("Wrote {0} ({1}x{2})" -f $path, $w, $h)
}

$msixAssets = Join-Path $root 'packaging\msix\Assets'
$storeDir = Join-Path $root 'packaging\store'

$specs = @(
    @{ Path = (Join-Path $msixAssets 'StoreLogo.png');                                        W = 50;  H = 50;  Logo = 50;  Opaque = $false },
    @{ Path = (Join-Path $msixAssets 'StoreLogo.scale-200.png');                              W = 100; H = 100; Logo = 100; Opaque = $false },
    @{ Path = (Join-Path $msixAssets 'StoreLogo.scale-400.png');                              W = 200; H = 200; Logo = 200; Opaque = $false },
    @{ Path = (Join-Path $msixAssets 'Square44x44Logo.png');                                  W = 44;  H = 44;  Logo = 44;  Opaque = $false },
    @{ Path = (Join-Path $msixAssets 'Square44x44Logo.scale-200.png');                        W = 88;  H = 88;  Logo = 88;  Opaque = $false },
    @{ Path = (Join-Path $msixAssets 'Square44x44Logo.targetsize-24_altform-unplated.png');  W = 24;  H = 24;  Logo = 24;  Opaque = $false },
    @{ Path = (Join-Path $msixAssets 'Square44x44Logo.targetsize-48_altform-unplated.png');  W = 48;  H = 48;  Logo = 48;  Opaque = $false },
    @{ Path = (Join-Path $msixAssets 'Square44x44Logo.targetsize-256_altform-unplated.png'); W = 256; H = 256; Logo = 256; Opaque = $false },
    @{ Path = (Join-Path $msixAssets 'Square150x150Logo.png');                                W = 150; H = 150; Logo = 96;  Opaque = $false },
    @{ Path = (Join-Path $msixAssets 'Square150x150Logo.scale-200.png');                      W = 300; H = 300; Logo = 192; Opaque = $false },
    @{ Path = (Join-Path $msixAssets 'Wide310x150Logo.png');                                  W = 310; H = 150; Logo = 96;  Opaque = $false },
    @{ Path = (Join-Path $msixAssets 'Wide310x150Logo.scale-200.png');                        W = 620; H = 300; Logo = 192; Opaque = $false },
    @{ Path = (Join-Path $msixAssets 'SplashScreen.png');                                     W = 620; H = 300; Logo = 160; Opaque = $true  },
    @{ Path = (Join-Path $storeDir   'StoreIcon-300x300.png');                                W = 300; H = 300; Logo = 260; Opaque = $true  }
)

foreach ($s in $specs) {
    Write-AssetPng $s.Path $s.W $s.H $s.Logo $s.Opaque
}
