# smoke.ps1 - WorkLog GUI smoke-testing toolkit.
#
# Subcommands:
#   screenshot -Out <png> [-Region x,y,w,h]
#   windowrect -Find <cond>            -> prints "x,y,w,h" (physical pixels)
#   uirect -Find <cond>                -> element BoundingRectangle "x,y,w,h" (any UIA element)
#   pixels -Image <png> -WindowRect x,y,w,h -Points "x,y@assert[; ...]" [-Avg N] [-CardStyle gradient|acrylic] [-BaseImage <baseline.png>] [-JsonOut <json>]
#     -BaseImage: desktop screenshot taken WITHOUT the window; used as the exact
#     local desktop reference at each sample pixel (robust to noisy wallpapers).
#     Default reference = no-shadow band at card-left-24, same Y (plan spec).
#   sendkeys -Text "<payload>"
#   uia -Find <cond> | -Invoke <cond>
#   mouse -Move x,y | -Click [x,y] | -Drag x1,y1,x2,y2
#   zorder -Find <cond>
#   setresolution -Width <w> -Height <h> | -Restore
#
# Conditions: Name:X | AutomationId:X | ClassName:X | ProcessId:N | Focused:true
# Pixel assertions (Unicode operators built from char codes at runtime so THIS
# FILE stays pure ASCII; PowerShell 5.1 reads BOM-less .ps1 as ANSI):
#   alpha[lo,hi]    - derived alpha vs local desktop reference (weighted blend)
#   hex+/-tol       - approx color equality ("~" / "=" also accepted as prefix)
#   |RGB|<=n        - per-channel diff vs same-Y reference (any prefix/suffix junk ok)
#
# Usage: powershell -NoProfile -ExecutionPolicy Bypass -File tools\smoke.ps1 <sub> [args...]

$ErrorActionPreference = 'Stop'

# ---------------- Native P/Invoke ----------------
Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
using System.Text;

public static class SmokeNative
{
    public delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool SetProcessDpiAwarenessContext(IntPtr value);
    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool SetProcessDPIAware();
    [DllImport("shcore.dll", SetLastError = true)]
    public static extern int GetProcessDpiAwareness(IntPtr hprocess, out int awareness);

    [DllImport("user32.dll")]
    public static extern IntPtr GetDC(IntPtr hwnd);
    [DllImport("user32.dll")]
    public static extern int ReleaseDC(IntPtr hwnd, IntPtr hdc);
    [DllImport("gdi32.dll")]
    public static extern int GetDeviceCaps(IntPtr hdc, int index);
    [DllImport("user32.dll")]
    public static extern int GetSystemMetrics(int index);

    [DllImport("user32.dll")]
    public static extern bool GetWindowRect(IntPtr hwnd, out RECT rect);
    [DllImport("user32.dll")]
    public static extern bool IsWindowVisible(IntPtr hWnd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);
    [DllImport("user32.dll")]
    public static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll")]
    public static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")]
    public static extern void mouse_event(uint dwFlags, uint dx, uint dy, uint dwData, UIntPtr dwExtraInfo);
    [DllImport("user32.dll")]
    public static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, UIntPtr dwExtraInfo);

    [DllImport("user32.dll", CharSet = CharSet.Ansi)]
    public static extern int EnumDisplaySettings(string lpszDeviceName, int iModeNum, ref DEVMODE lpDevMode);
    [DllImport("user32.dll", CharSet = CharSet.Ansi)]
    public static extern int ChangeDisplaySettings(ref DEVMODE lpDevMode, int dwFlags);

    [StructLayout(LayoutKind.Sequential)]
    public struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Ansi)]
    public struct DEVMODE
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmDeviceName;
        public short dmSpecVersion;
        public short dmDriverVersion;
        public short dmSize;
        public short dmDriverExtra;
        public int dmFields;
        public int dmPositionX;
        public int dmPositionY;
        public int dmDisplayOrientation;
        public int dmDisplayFixedOutput;
        public short dmColor;
        public short dmDuplex;
        public short dmYResolution;
        public short dmTTOption;
        public short dmCollate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmFormName;
        public short dmLogPixels;
        public int dmBitsPerPel;
        public int dmPelsWidth;
        public int dmPelsHeight;
        public int dmDisplayFlags;
        public int dmDisplayFrequency;
        public int dmICMMethod;
        public int dmICMIntent;
        public int dmMediaType;
        public int dmDitherType;
        public int dmReserved1;
        public int dmReserved2;
        public int dmPanningWidth;
        public int dmPanningHeight;
    }
}

// DEVMODE P/Invoke must live entirely inside C#: PowerShell 5.1's [ref]
// marshaling of this struct (contains ByValTStr strings) fails at the
// native boundary (EnumDisplaySettings returns 0 / ChangeDisplaySettings
// returns BADMODE), so the PS-level SmokeNative+DEVMODE calls never worked.
public static class SmokeRes
{
    [DllImport("user32.dll", CharSet = CharSet.Ansi)]
    private static extern int EnumDisplaySettings(string dev, int mode, ref SmokeNative.DEVMODE dm);
    [DllImport("user32.dll", CharSet = CharSet.Ansi)]
    private static extern int ChangeDisplaySettings(ref SmokeNative.DEVMODE dm, int flags);

    public static SmokeNative.DEVMODE GetCurrent()
    {
        var dm = new SmokeNative.DEVMODE();
        dm.dmSize = (short)System.Runtime.InteropServices.Marshal.SizeOf(typeof(SmokeNative.DEVMODE));
        EnumDisplaySettings(null, -1, ref dm);
        return dm;
    }

    public static int SetMode(int width, int height)
    {
        var dm = new SmokeNative.DEVMODE();
        dm.dmSize = (short)System.Runtime.InteropServices.Marshal.SizeOf(typeof(SmokeNative.DEVMODE));
        dm.dmDeviceName = "";
        dm.dmFormName = "";
        dm.dmPelsWidth = width;
        dm.dmPelsHeight = height;
        dm.dmFields = 0x00080000 | 0x00100000;   // DM_PELSWIDTH | DM_PELSHEIGHT
        return ChangeDisplaySettings(ref dm, 0);
    }

    public static int Restore(SmokeNative.DEVMODE dm)
    {
        return ChangeDisplaySettings(ref dm, 0);
    }
}
'@

# ---------------- DPI preamble ----------------
# Single coordinate space for UIA / GetWindowRect / CopyFromScreen.
# Ask for PER_MONITOR_AWARE_V2, fall back to system-aware, then verify.
# Windows PowerShell 5.1's CLR often pre-sets system-aware so the first two
# calls return ERROR_ACCESS_DENIED; in that case require 100% scaling.
$dpiCtxOk = [SmokeNative]::SetProcessDpiAwarenessContext([IntPtr]0xFFFFFFFE)   # PER_MONITOR_AWARE_V2 = -4
if (-not $dpiCtxOk) { $null = [SmokeNative]::SetProcessDPIAware() }
[int]$dpiAwareness = -1
$null = [SmokeNative]::GetProcessDpiAwareness([System.Diagnostics.Process]::GetCurrentProcess().Handle, [ref]$dpiAwareness)
if ($dpiAwareness -ne 2 -and $dpiAwareness -ne 3) {
    # 2 = PER_MONITOR, 3 = PER_MONITOR_V2; CLR preset is usually 1 (system-aware).
    $hdc = [SmokeNative]::GetDC([IntPtr]::Zero)
    $logPixelsX = [SmokeNative]::GetDeviceCaps($hdc, 88)   # LOGPIXELSX
    $null = [SmokeNative]::ReleaseDC([IntPtr]::Zero, $hdc)
    if ($logPixelsX -ne 96) {
        Write-Warning "DPI awareness not PER_MONITOR and LOGPIXELSX=$logPixelsX (!=96): coordinate spaces may mismatch."
    }
}

# ---------------- Unicode assertion operators (file stays ASCII) ----------------
$script:OpIn     = [string][char]0x2208   # element-of
$script:OpApprox = [string][char]0x2248   # approximately equal
$script:OpPM     = [string][char]0x00B1   # plus-minus
$script:OpLE     = [string][char]0x2264   # less-than-or-equal
$script:OpDelta  = [string][char]0x0394   # Greek Delta

Add-Type -AssemblyName System.Drawing
Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes

# ---------------- Helpers ----------------

function Get-NamedArgs {
    param([string[]]$Rest)
    $map = @{}
    $valueKeys = @('out','region','image','baseimage','points','find','text','move','click','drag',
                   'width','height','avg','windowrect','cardstyle','jsonout')
    for ($i = 0; $i -lt $Rest.Count; $i++) {
        if ($Rest[$i] -like '-*') {
            $name = $Rest[$i].TrimStart('-').ToLowerInvariant()
            if ($name -in $valueKeys) {
                if ($i + 1 -lt $Rest.Count) { $map[$name] = $Rest[$i + 1]; $i++ }
            } else {
                $map[$name] = $true
            }
        }
    }
    return $map
}

function ConvertTo-Rect {
    param([string]$Rect)
    $p = $Rect -split ','
    if ($p.Count -ne 4) { throw "Rect must be x,y,w,h: $Rect" }
    return @{ X = [int]$p[0]; Y = [int]$p[1]; W = [int]$p[2]; H = [int]$p[3] }
}

function Find-UiaElement {
    param([string]$Condition)
    if ($Condition -eq 'Focused:true') {
        try { return [System.Windows.Automation.AutomationElement]::FocusedElement } catch { return $null }
    }
    $idx = $Condition.IndexOf(':')
    if ($idx -le 0) { throw "Condition must be Key:Value (Name:/AutomationId:/ClassName:/ProcessId:), got: $Condition" }
    $key = $Condition.Substring(0, $idx)
    $val = $Condition.Substring($idx + 1)
    $root = [System.Windows.Automation.AutomationElement]::RootElement
    $prop = $null
    switch ($key) {
        'Name'         { $prop = [System.Windows.Automation.AutomationElement]::NameProperty }
        'AutomationId' { $prop = [System.Windows.Automation.AutomationElement]::AutomationIdProperty }
        'ClassName'    { $prop = [System.Windows.Automation.AutomationElement]::ClassNameProperty }
        'ProcessId'    { $prop = [System.Windows.Automation.AutomationElement]::ProcessIdProperty }
        default        { throw "Unknown condition key: $key" }
    }
    $valueObj = if ($key -eq 'ProcessId') { [int]$val } else { [string]$val }
    $cond = New-Object System.Windows.Automation.PropertyCondition($prop, $valueObj)
    return $root.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $cond)
}

function Get-WindowRectString {
    param([string]$Condition)
    $el = Find-UiaElement $Condition
    if ($null -eq $el) { throw "No element found for condition: $Condition" }
    $hwnd = [IntPtr]$el.Current.NativeWindowHandle
    if ($hwnd -ne [IntPtr]::Zero) {
        $r = New-Object SmokeNative+RECT
        if ([SmokeNative]::GetWindowRect($hwnd, [ref]$r)) {
            return "$($r.Left),$($r.Top),$($r.Right - $r.Left),$($r.Bottom - $r.Top)"
        }
    }
    $br = $el.Current.BoundingRectangle
    return "$([int]$br.X),$([int]$br.Y),$([int]$br.Width),$([int]$br.Height)"
}

function Take-Screenshot {
    param([string]$Out, [string]$Region)
    $x = [SmokeNative]::GetSystemMetrics(76)   # SM_XVIRTUALSCREEN
    $y = [SmokeNative]::GetSystemMetrics(77)   # SM_YVIRTUALSCREEN
    $w = [SmokeNative]::GetSystemMetrics(78)   # SM_CXVIRTUALSCREEN
    $h = [SmokeNative]::GetSystemMetrics(79)   # SM_CYVIRTUALSCREEN
    if ($Region) {
        $p = $Region -split ','
        if ($p.Count -ne 4) { throw "Region must be x,y,w,h: $Region" }
        $x = [int]$p[0]; $y = [int]$p[1]; $w = [int]$p[2]; $h = [int]$p[3]
    }
    $bmp = New-Object System.Drawing.Bitmap($w, $h, [System.Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.CopyFromScreen($x, $y, 0, 0, (New-Object System.Drawing.Size($w, $h)))
    $g.Dispose()
    $bmp.Save($Out, [System.Drawing.Imaging.ImageFormat]::Png)
    $bmp.Dispose()
    Write-Output "OK screenshot: $Out ($w x $h at $x,$y)"
}

function Get-MeanColor {
    param($bmp, [int]$x, [int]$y, [int]$n)
    $half = [Math]::Floor($n / 2)
    $r = 0.0; $g = 0.0; $b = 0.0; $cnt = 0
    for ($dy = -$half; $dy -le $half; $dy++) {
        for ($dx = -$half; $dx -le $half; $dx++) {
            $px = $bmp.GetPixel([Math]::Max(0, [Math]::Min($bmp.Width - 1, $x + $dx)),
                                [Math]::Max(0, [Math]::Min($bmp.Height - 1, $y + $dy)))
            $r += $px.R; $g += $px.G; $b += $px.B
            $cnt++
        }
    }
    return @{ R = $r / $cnt; G = $g / $cnt; B = $b / $cnt }
}

function Get-LumVariance {
    param($bmp, [int]$x, [int]$y)
    $vals = @()
    for ($dy = -1; $dy -le 1; $dy++) {
        for ($dx = -1; $dx -le 1; $dx++) {
            $px = $bmp.GetPixel([Math]::Max(0, [Math]::Min($bmp.Width - 1, $x + $dx)),
                                [Math]::Max(0, [Math]::Min($bmp.Height - 1, $y + $dy)))
            $vals += (0.299 * $px.R + 0.587 * $px.G + 0.114 * $px.B) / 255.0
        }
    }
    $mean = ($vals | Measure-Object -Average).Average
    $v = 0.0
    foreach ($l in $vals) { $v += ($l - $mean) * ($l - $mean) }
    return $v / $vals.Count
}

function Get-ReferenceColor {
    param($bmp, $rect, [int]$y, [int]$n)
    # Card left edge = window.X + Margin(32). Reference = cardLeft - 24 (no-shadow band,
    # inside the window's transparent ring, beyond the ~22px shadow reach).
    $refX = $rect.X + 32 - 24
    if ((Get-LumVariance $bmp $refX $y) -lt (2.0 / 255.0)) {
        return (Get-MeanColor $bmp $refX $y $n)
    }
    # Fallback: scan left within 16px for a flat (shadow-free) 3x3 neighborhood.
    for ($dx = 1; $dx -le 16; $dx++) {
        $x = $refX - $dx
        if ($x -lt 0) { break }
        if ((Get-LumVariance $bmp $x $y) -lt (2.0 / 255.0)) {
            return (Get-MeanColor $bmp $x $y $n)
        }
    }
    return (Get-MeanColor $bmp $refX $y $n)
}

function Get-CardColorAt {
    param([int]$y, $rect, [string]$style)
    # Card occupies the window rect inset by Margin 32 on every side.
    $cardTop = $rect.Y + 32
    $cardH = $rect.H - 64
    $t = 0.0
    if ($cardH -gt 0) { $t = ($y - $cardTop) / $cardH }
    if ($t -lt 0) { $t = 0 }
    if ($t -gt 1) { $t = 1 }
    if ($style -eq 'acrylic') {
        # #33000000 tint over acrylic: opaque RGB 0, alpha 0x33 = 0.20
        return @{ R = 0.0; G = 0.0; B = 0.0; A = 0.20 }
    }
    # Vertical gradient #CC212B36 -> #B31A222B (alpha 0.80 -> 0.70)
    $r = 33 + (26 - 33) * $t
    $g = 43 + (34 - 43) * $t
    $b = 54 + (43 - 54) * $t
    $a = 0.80 - 0.10 * $t
    return @{ R = $r; G = $g; B = $b; A = $a }
}

function Get-DerivedAlpha {
    param($sample, $ref, $card)
    # sample = a * card + (1 - a) * ref  =>  a = (ref - sample) / (ref - card)
    $alphas = @()
    foreach ($ch in @('R','G','B')) {
        $den = $ref[$ch] - $card[$ch]
        if ([Math]::Abs($den) -gt 8) {
            $alphas += ($ref[$ch] - $sample[$ch]) / $den
        }
    }
    if ($alphas.Count -eq 0) { return $null }
    return ($alphas | Measure-Object -Average).Average
}

function Invoke-Pixels {
    param([string]$Image, [string[]]$Points, [int]$Avg, [string]$WindowRect, [string]$CardStyle, [string]$JsonOut, [string]$BaseImage)
    if (-not $Image) { throw 'pixels needs -Image <png>' }
    if (-not $WindowRect) { throw 'pixels needs -WindowRect x,y,w,h (alpha / dRGB assertions need card geometry)' }
    if (-not $Points -or $Points.Count -eq 0) { throw 'pixels needs -Points "x,y@assert; ..."' }
    if ($Avg -le 0) { $Avg = 3 }
    if (-not $CardStyle) { $CardStyle = 'gradient' }
    $bmp = [System.Drawing.Bitmap]::FromFile($Image)
    $baseBmp = $null
    if ($BaseImage) { $baseBmp = [System.Drawing.Bitmap]::FromFile($BaseImage) }
    $rect = ConvertTo-Rect $WindowRect
    $results = @()
    $allPass = $true
    foreach ($ptArg in $Points) {
        foreach ($p in ($ptArg -split ';')) {
            $p = $p.Trim()
            if (-not $p) { continue }
            $at = $p.IndexOf('@')
            if ($at -le 0) { throw "Point must be 'x,y@assertion': $p" }
            $xy = ($p.Substring(0, $at)).Split(',')
            $x = [int]$xy[0].Trim(); $y = [int]$xy[1].Trim()
            $assert = $p.Substring($at + 1).Trim()
            $sample = Get-MeanColor $bmp $x $y $Avg
            # Reference: exact baseline pixel when -BaseImage given (desktop captured
            # without the window -> alpha derivation immune to wallpaper non-uniformity).
            # Default (per plan spec): local no-shadow band at card-left-24, same Y.
            $ref = if ($baseBmp) { Get-MeanColor $baseBmp $x $y $Avg } else { Get-ReferenceColor $bmp $rect $y $Avg }
            $ok = $false
            $detail = ''

            # --- alpha assertion: alpha[lo,hi] (any separators between alpha and lo) ---
            $alphaMatch = [regex]::Match($assert, '^alpha[^0-9]*([0-9.]+)[^0-9,]*,[^0-9]*([0-9.]+)[^0-9]*$', 'IgnoreCase')
            if ($alphaMatch.Success) {
                $lo = [double]$alphaMatch.Groups[1].Value
                $hi = [double]$alphaMatch.Groups[2].Value
                $card = Get-CardColorAt $y $rect $CardStyle
                $a = Get-DerivedAlpha $sample $ref $card
                if ($null -eq $a) {
                    $detail = "no informative channel (reference ~= card color)"
                } else {
                    $ok = ($a -ge $lo -and $a -le $hi)
                    $detail = "alpha=$([Math]::Round($a,4)) in [$lo,$hi]"
                }
            }
            # --- approx color: <hex>+/-<tol> (prefix ~ / = / approx) ---
            elseif ($assert.StartsWith($script:OpApprox) -or $assert.StartsWith('~') -or $assert.StartsWith('=') -or $assert.ToLowerInvariant().StartsWith('approx')) {
                $s = $assert
                if ($s.ToLowerInvariant().StartsWith('approx')) { $s = $s.Substring(6) }
                else { $s = $s.Substring(1) }
                $s = $s.Trim()
                $s2 = $s.Replace('+-', $script:OpPM)   # normalize ASCII +- to plus-minus
                $sepIdx = $s2.IndexOf($script:OpPM)
                if ($sepIdx -lt 0) { throw "approx assertion needs <hex>+/-<tol>: $assert" }
                $hex = $s2.Substring(0, $sepIdx).Trim().TrimStart('#')
                $tol = [int]($s2.Substring($sepIdx + 1).Trim())
                if ($hex.Length -ne 6) { throw "approx hex must be 6 digits: $assert" }
                $er = [Convert]::ToInt32($hex.Substring(0, 2), 16)
                $eg = [Convert]::ToInt32($hex.Substring(2, 2), 16)
                $eb = [Convert]::ToInt32($hex.Substring(4, 2), 16)
                $dr = [Math]::Abs($sample.R - $er); $dg = [Math]::Abs($sample.G - $eg); $db = [Math]::Abs($sample.B - $eb)
                $ok = ($dr -le $tol -and $dg -le $tol -and $db -le $tol)
                $detail = "sample=$([Math]::Round($sample.R)),$([Math]::Round($sample.G)),$([Math]::Round($sample.B)) vs #$hex +-$tol (dR=$([Math]::Round($dr,1)),dG=$([Math]::Round($dg,1)),dB=$([Math]::Round($db,1)))"
            }
            # --- dRGB vs reference: any prefix/suffix, <= n ---
            else {
                $t = $assert.Replace('|', '').Replace(' ', '')
                if ($t.StartsWith($script:OpDelta)) { $t = $t.Substring(1) }
                elseif ($t.ToLowerInvariant().StartsWith('drgb')) { $t = $t.Substring(4) }
                $t = $t.ToLowerInvariant().Replace('rgb', '')
                $t = $t.Replace($script:OpLE, '').Replace('<=', '').Replace('<=', '').Replace('<', '').Replace('=', '')
                if ($t -match '^[0-9]+$') {
                    $n = [int]$t
                    $dr = [Math]::Abs($sample.R - $ref.R); $dg = [Math]::Abs($sample.G - $ref.G); $db = [Math]::Abs($sample.B - $ref.B)
                    $ok = ($dr -le $n -and $dg -le $n -and $db -le $n)
                    $detail = "dRGB vs ref: dR=$([Math]::Round($dr,1)),dG=$([Math]::Round($dg,1)),dB=$([Math]::Round($db,1)) (tol $n)"
                } else {
                    throw "Unsupported assertion: $assert"
                }
            }

            $res = [ordered]@{
                point     = "$x,$y"
                assertion = $assert
                result    = $(if ($ok) { 'PASS' } else { 'FAIL' })
                sample    = '#{0:X2}{1:X2}{2:X2}' -f ([int][Math]::Round($sample.R)), ([int][Math]::Round($sample.G)), ([int][Math]::Round($sample.B))
                reference = '#{0:X2}{1:X2}{2:X2}' -f ([int][Math]::Round($ref.R)), ([int][Math]::Round($ref.G)), ([int][Math]::Round($ref.B))
                detail    = $detail
            }
            $results += $res
            if (-not $ok) { $allPass = $false }
            Write-Output "$($res.result) $x,$y : $detail"
        }
    }
    $bmp.Dispose()
    if ($baseBmp) { $baseBmp.Dispose() }
    if ($JsonOut) {
        $doc = [ordered]@{ windowRect = $WindowRect; cardStyle = $CardStyle; baseImage = $BaseImage; allPass = $allPass; points = $results }
        $json = $doc | ConvertTo-Json -Depth 5
        [System.IO.File]::WriteAllText($JsonOut, $json, (New-Object System.Text.UTF8Encoding($false)))
        Write-Output "JSON written: $JsonOut"
    }
    if (-not $allPass) { exit 1 }
}

function Get-UiRectString {
    param([string]$Condition)
    $el = Find-UiaElement $Condition
    if ($null -eq $el) { throw "No element found for condition: $Condition" }
    $br = $el.Current.BoundingRectangle
    return "$([int]$br.X),$([int]$br.Y),$([int]$br.Width),$([int]$br.Height)"
}

function Invoke-SendKeys {
    param([string]$Text)
    if (-not $Text) { throw 'sendkeys needs -Text "<payload>"' }
    # Windows-key combos go through keybd_event (WScript.Shell cannot send LWIN/RWIN).
    if ($Text -match '^\{(L|R)WIN\}(.)$') {
        $mod = if ($Matches[1] -eq 'L') { 0x5B } else { 0x5C }
        $vk = [int][char]($Matches[2].ToUpperInvariant())
        [SmokeNative]::keybd_event([byte]$mod, 0, 0, [UIntPtr]::Zero)
        Start-Sleep -Milliseconds 50
        [SmokeNative]::keybd_event([byte]$vk, 0, 0, [UIntPtr]::Zero)
        Start-Sleep -Milliseconds 50
        [SmokeNative]::keybd_event([byte]$vk, 0, 0x0002, [UIntPtr]::Zero)   # KEYUP
        Start-Sleep -Milliseconds 50
        [SmokeNative]::keybd_event([byte]$mod, 0, 0x0002, [UIntPtr]::Zero)  # KEYUP
        Write-Output "OK sendkeys (win-key): $Text"
        return
    }
    # Modifier combos via keybd_event (raw, works in EVERY foreground state -
    # WScript SendKeys ^%l fails to activate the app when the tray overflow
    # panel holds focus). Syntax: {CTRLALT}x / {CTRL}x / {ALT}x / {CTRLSHIFT}x ...
    if ($Text -match '^\{(CTRLALT|CTRLSHIFT|ALTSHIFT|CTRL|ALT|SHIFT|CTRLALTSHIFT)\}(.)$') {
        # capture BEFORE any inner -match (inner -match calls overwrite $Matches!)
        $modStr = $Matches[1]
        $keyChar = $Matches[2].ToUpperInvariant()
        $mods = @()
        if ($modStr -match 'CTRL') { $mods += 0x11 }
        if ($modStr -match 'ALT') { $mods += 0x12 }
        if ($modStr -match 'SHIFT') { $mods += 0x10 }
        $vk = [int][char]$keyChar
        foreach ($m in $mods) { [SmokeNative]::keybd_event([byte]$m, 0, 0, [UIntPtr]::Zero); Start-Sleep -Milliseconds 50 }
        [SmokeNative]::keybd_event([byte]$vk, 0, 0, [UIntPtr]::Zero)
        Start-Sleep -Milliseconds 50
        [SmokeNative]::keybd_event([byte]$vk, 0, 0x0002, [UIntPtr]::Zero)
        foreach ($m in $mods) { [SmokeNative]::keybd_event([byte]$m, 0, 0x0002, [UIntPtr]::Zero); Start-Sleep -Milliseconds 50 }
        Write-Output "OK sendkeys (raw mod combo): $Text"
        return
    }
    $hasNonAscii = $false
    foreach ($c in $Text.ToCharArray()) { if ([int]$c -gt 127) { $hasNonAscii = $true; break } }
    if ($hasNonAscii) {
        # Non-ASCII (CJK): clipboard paste + ^v; SendKeys cannot type CJK reliably.
        $body = $Text
        $enter = $false
        if ($body -match '\{ENTER\}$') { $body = $body -replace '\{ENTER\}$', ''; $enter = $true }
        elseif ($body -match '~$') { $body = $body.Substring(0, $body.Length - 1); $enter = $true }
        Set-Clipboard -Value $body
        $ws = New-Object -ComObject WScript.Shell
        $ws.SendKeys('^v')
        Start-Sleep -Milliseconds 120
        if ($enter) { $ws.SendKeys('{ENTER}') }
        Write-Output "OK sendkeys (clipboard paste): $Text"
        return
    }
    $ws = New-Object -ComObject WScript.Shell
    $ws.SendKeys($Text)
    Write-Output "OK sendkeys: $Text"
}

function Invoke-Mouse {
    param([string]$Action)
    $LD = 0x0002   # MOUSEEVENTF_LEFTDOWN
    $LU = 0x0004   # MOUSEEVENTF_LEFTUP
    $RD = 0x0008   # MOUSEEVENTF_RIGHTDOWN
    $RU = 0x0010   # MOUSEEVENTF_RIGHTUP
    if ($Action -match '^-Move\s+(.+)$') {
        $xy = $Matches[1] -split ','
        $null = [SmokeNative]::SetCursorPos([int]$xy[0], [int]$xy[1])
        Write-Output "OK mouse move: $($xy[0]),$($xy[1])"
    } elseif ($Action -match '^-RightClick\s+(.+)$') {
        $xy = $Matches[1] -split ','
        $null = [SmokeNative]::SetCursorPos([int]$xy[0], [int]$xy[1])
        Start-Sleep -Milliseconds 50
        [SmokeNative]::mouse_event($RD, 0, 0, 0, [UIntPtr]::Zero)
        Start-Sleep -Milliseconds 50
        [SmokeNative]::mouse_event($RU, 0, 0, 0, [UIntPtr]::Zero)
        Write-Output "OK mouse right-click: $($xy[0]),$($xy[1])"
    } elseif ($Action -match '^-Click\s*(.*)$') {
        if ($Matches[1]) {
            $xy = $Matches[1] -split ','
            $null = [SmokeNative]::SetCursorPos([int]$xy[0], [int]$xy[1])
            Start-Sleep -Milliseconds 50
        }
        [SmokeNative]::mouse_event($LD, 0, 0, 0, [UIntPtr]::Zero)
        Start-Sleep -Milliseconds 50
        [SmokeNative]::mouse_event($LU, 0, 0, 0, [UIntPtr]::Zero)
        Write-Output "OK mouse click"
    } elseif ($Action -match '^-Wheel\s+([^,]+),([^,]+),(-?\d+)$') {
        # -Wheel x,y,delta : scroll wheel at screen position (delta in notches, +up/-down)
        $wx = [int]$Matches[1]; $wy = [int]$Matches[2]; $delta = [int]$Matches[3]
        if ($delta -eq 0) { $delta = -1 }
        $null = [SmokeNative]::SetCursorPos($wx, $wy)
        Start-Sleep -Milliseconds 50
        # MOUSEEVENTF_WHEEL: dwData = signed 32-bit delta; PS can't cast negative
        # int to uint, so reinterpret the int32 bits as uint32.
        $signed = [int]($delta * 120)
        $wheelData = [System.BitConverter]::ToUInt32([System.BitConverter]::GetBytes($signed), 0)
        [SmokeNative]::mouse_event(0x0800, 0, 0, $wheelData, [UIntPtr]::Zero)
        Start-Sleep -Milliseconds 50
        Write-Output "OK mouse wheel: $wx,$wy delta=$delta"
    } elseif ($Action -match '^-Drag\s+([^,]+),([^,]+),([^,]+),([^,]+)$') {
        $x1 = [int]$Matches[1]; $y1 = [int]$Matches[2]; $x2 = [int]$Matches[3]; $y2 = [int]$Matches[4]
        $null = [SmokeNative]::SetCursorPos($x1, $y1)
        Start-Sleep -Milliseconds 50
        [SmokeNative]::mouse_event($LD, 0, 0, 0, [UIntPtr]::Zero)
        Start-Sleep -Milliseconds 50
        for ($i = 1; $i -le 10; $i++) {
            $cx = [int]($x1 + ($x2 - $x1) * $i / 10)
            $cy = [int]($y1 + ($y2 - $y1) * $i / 10)
            $null = [SmokeNative]::SetCursorPos($cx, $cy)
            Start-Sleep -Milliseconds 15
        }
        Start-Sleep -Milliseconds 50
        [SmokeNative]::mouse_event($LU, 0, 0, 0, [UIntPtr]::Zero)
        Write-Output "OK mouse drag: $x1,$y1 -> $x2,$y2"
    } else {
        throw 'mouse needs -Move x,y | -Click [x,y] | -Drag x1,y1,x2,y2'
    }
}

function Get-WindowClassName {
    param([IntPtr]$h)
    $sb = New-Object System.Text.StringBuilder 256
    $null = [SmokeNative]::GetClassName($h, $sb, 256)
    return $sb.ToString()
}

function Test-DesktopWindow {
    param([IntPtr]$h)
    $cls = Get-WindowClassName $h
    # Desktop layer + invisible system artifacts that are not real windows for
    # z-order purposes: Progman/WorkerW (desktop), Dwm, DWM listener windows,
    # the pseudo-console host, Edge input strips (4px invisible hit-test bands),
    # the "Windows Input Experience" overlay and ToDesk's remote-desktop frame.
    return ($cls -in @('Progman', 'WorkerW', 'Dwm', 'DummyDWMListenerWindow',
        'PseudoConsoleWindow', 'EdgeUiInputTopWndClass', 'EdgeUiInputWndClass',
        'Windows.UI.Core.CoreWindow', 'H-SMILE-FRAME'))
}

function Invoke-Uia {
    param([string[]]$Params)
    $find = $null; $invoke = $null
    for ($i = 0; $i -lt $Params.Count; $i++) {
        if ($Params[$i] -eq '-Find') { $find = $Params[$i + 1]; $i++ }
        elseif ($Params[$i] -eq '-Invoke') { $invoke = $Params[$i + 1]; $i++ }
    }
    $condition = if ($find) { $find } else { $invoke }
    if (-not $condition) { throw 'uia needs -Find <cond> or -Invoke <cond>' }
    $el = Find-UiaElement $condition
    if ($null -eq $el) { Write-Output "FAIL uia: no element for '$condition'"; exit 1 }
    if ($find) {
        $help = ''
        try { $help = [string]$el.Current.HelpText } catch { }
        Write-Output "OK uia name='$($el.Current.Name)' automationId='$($el.Current.AutomationId)' className='$($el.Current.ClassName)' processId=$($el.Current.ProcessId) helpText='$help'"
        return
    }
    $pattern = $null
    if ($el.TryGetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern, [ref]$pattern)) {
        $pattern.Invoke()
        Write-Output "OK uia invoked: $condition"
        return
    }
    Write-Output "FAIL uia: no InvokePattern for '$condition'"
    exit 1
}

function Invoke-ZOrder {
    param([string]$Condition)
    $el = Find-UiaElement $Condition
    if ($null -eq $el) { Write-Output "FAIL zorder: no element for '$Condition'"; exit 1 }
    $target = [IntPtr]$el.Current.NativeWindowHandle
    $script:zorderList = @()
    $cb = {
        param([IntPtr]$h, [IntPtr]$l)
        $script:zorderList += $h
        return $true
    }
    $null = [SmokeNative]::EnumWindows([SmokeNative+EnumWindowsProc]$cb, [IntPtr]::Zero)
    # Only count windows that are actually on the virtual screen: minimized windows
    # and remote-desktop artifact frames (e.g. ToDesk's H-SMILE-FRAME) sit at
    # (-32000,-32000) yet report IsWindowVisible=true, which would otherwise make
    # them look like the bottom-most "visible" window.
    $vx = [SmokeNative]::GetSystemMetrics(76)   # SM_XVIRTUALSCREEN
    $vy = [SmokeNative]::GetSystemMetrics(77)   # SM_YVIRTUALSCREEN
    $vw = [SmokeNative]::GetSystemMetrics(78)   # SM_CXVIRTUALSCREEN
    $vh = [SmokeNative]::GetSystemMetrics(79)   # SM_CYVIRTUALSCREEN
    $visible = @($script:zorderList | Where-Object {
        if (-not [SmokeNative]::IsWindowVisible($_)) { return $false }
        $r = New-Object SmokeNative+RECT
        if (-not [SmokeNative]::GetWindowRect($_, [ref]$r)) { return $false }
        return -not ($r.Right -le $vx -or $r.Left -ge ($vx + $vw) -or
                     $r.Bottom -le $vy -or $r.Top -ge ($vy + $vh))
    })
    $nonDesktop = @($visible | Where-Object { -not (Test-DesktopWindow $_) })
    if ($nonDesktop.Count -eq 0) { Write-Output "FAIL zorder: no visible non-desktop windows"; exit 1 }
    $last = $nonDesktop[$nonDesktop.Count - 1]
    if ($last -eq $target) {
        Write-Output "OK zorder: target is the last visible non-desktop window"
    } else {
        Write-Output "FAIL zorder: last visible non-desktop is hwnd=$last class='$(Get-WindowClassName $last)' (target hwnd=$target)"
        exit 1
    }
}

$script:savedDisplayMode = $null

function Invoke-SetResolution {
    param([string[]]$Params)
    if ($Params -contains '-Restore') {
        if ($null -eq $script:savedDisplayMode) { Write-Output 'FAIL setresolution: nothing to restore'; exit 1 }
        $r = [SmokeRes]::Restore($script:savedDisplayMode)
        if ($r -eq 0) { Write-Output 'OK setresolution: restored' }
        else { Write-Output "FAIL setresolution: ChangeDisplaySettings=$r"; exit 1 }
        return
    }
    $w = 0; $h = 0
    for ($i = 0; $i -lt $Params.Count; $i++) {
        if ($Params[$i] -eq '-Width') { $w = [int]$Params[$i + 1]; $i++ }
        elseif ($Params[$i] -eq '-Height') { $h = [int]$Params[$i + 1]; $i++ }
    }
    if ($w -le 0 -or $h -le 0) { throw 'setresolution needs -Width <w> -Height <h> (or -Restore)' }
    if ($null -eq $script:savedDisplayMode) { $script:savedDisplayMode = [SmokeRes]::GetCurrent() }
    $r = [SmokeRes]::SetMode($w, $h)
    if ($r -eq 0) { Write-Output "OK setresolution: ${w}x${h}" }
    else { Write-Output "FAIL setresolution: ChangeDisplaySettings=$r"; exit 1 }
}

# ---------------- Dispatch ----------------
$cmd = $args[0]
if (-not $cmd) {
    Write-Output 'smoke.ps1 <screenshot|windowrect|pixels|sendkeys|uia|mouse|zorder|setresolution> [args...]'
    exit 2
}
if ($args.Count -gt 1) { $rest = @($args[1..($args.Count - 1)]) } else { $rest = @() }

switch ($cmd) {
    'screenshot' {
        $m = Get-NamedArgs $rest
        Take-Screenshot -Out $m['out'] -Region $m['region']
    }
    'windowrect' {
        $m = Get-NamedArgs $rest
        Write-Output (Get-WindowRectString $m['find'])
    }
    'uirect' {
        $m = Get-NamedArgs $rest
        Write-Output (Get-UiRectString $m['find'])
    }
    'pixels' {
        $m = Get-NamedArgs $rest
        $avg = 3
        if ($m['avg']) { $avg = [int]$m['avg'] }
        Invoke-Pixels -Image $m['image'] -Points @($m['points']) -Avg $avg `
            -WindowRect $m['windowrect'] -CardStyle $m['cardstyle'] -JsonOut $m['jsonout'] -BaseImage $m['baseimage']
    }
    'sendkeys' {
        $m = Get-NamedArgs $rest
        Invoke-SendKeys -Text $m['text']
    }
    'uia' {
        Invoke-Uia $rest
    }
    'mouse' {
        # mouse -Move x,y | -Click [x,y] | -Drag x1,y1,x2,y2
        # "100,100" arrives as a nested int array; normalize each element to a
        # string and re-join with commas before building the action line.
        $parts = @()
        foreach ($a in $rest) {
            if ($a -is [array]) { $parts += ($a -join ',') }
            else { $parts += [string]$a }
        }
        Invoke-Mouse ($parts -join ' ')
    }
    'zorder' {
        $m = Get-NamedArgs $rest
        Invoke-ZOrder $m['find']
    }
    'setresolution' {
        Invoke-SetResolution $rest
    }
    default {
        Write-Output "Unknown subcommand: $cmd"
        exit 2
    }
}
exit 0
