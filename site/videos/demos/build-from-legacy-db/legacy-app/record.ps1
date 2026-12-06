# record.ps1: record the sample app running, for the film's opening.
#
# Runs in the signed-in desktop session (a scheduled task with /it), because a
# GUI needs a desktop. It starts the app, puts its window on top in the middle
# of the screen, records exactly that region with ffmpeg gdigrab (the cursor
# drawn), and drives the app with real mouse and keyboard input: open the
# first Cleveland row, try to change Reorder Pt, and get the hard-coded refusal.
#
#   record.ps1 -Exe <HartwellInventory.exe> -ConnFile <file with the connection string> -Out <clip.mkv> [-Probe]
param(
    [Parameter(Mandatory)] [string] $Exe,
    [Parameter(Mandatory)] [string] $ConnFile,
    [Parameter(Mandatory)] [string] $Out,
    [string] $Ffmpeg = 'ffmpeg',
    [switch] $Probe
)
$ErrorActionPreference = 'Stop'
$log = [IO.Path]::ChangeExtension($Out, '.log')
function Log($m) { "$(Get-Date -Format HH:mm:ss.fff) $m" | Out-File -Append -Encoding utf8 $log }
Remove-Item -ErrorAction SilentlyContinue $log, $Out

Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes, System.Windows.Forms
Add-Type @"
using System; using System.Runtime.InteropServices;
public static class W {
  [StructLayout(LayoutKind.Sequential)] public struct RECT { public int L, T, R, B; }
  [DllImport("user32.dll")] public static extern bool SetProcessDpiAwarenessContext(IntPtr v);
  [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
  [DllImport("user32.dll")] public static extern bool GetCursorPos(out POINT p);
  [StructLayout(LayoutKind.Sequential)] public struct POINT { public int X, Y; }
  [DllImport("user32.dll")] public static extern void mouse_event(uint f, int x, int y, uint d, UIntPtr e);
  [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr h, IntPtr a, int x, int y, int cx, int cy, uint f);
  [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
  [DllImport("dwmapi.dll")] public static extern int DwmGetWindowAttribute(IntPtr h, int a, out RECT r, int s);
  [DllImport("user32.dll")] public static extern int GetSystemMetrics(int i);
  [DllImport("user32.dll")] public static extern uint GetDpiForWindow(IntPtr h);
}
"@
[W]::SetProcessDpiAwarenessContext([IntPtr]-4) | Out-Null   # per-monitor v2: physical pixels everywhere

function Rect($h) { $r = New-Object W+RECT; [W]::DwmGetWindowAttribute($h, 9, [ref]$r, 16) | Out-Null; $r }
function Glide($x, $y, $ms = 600) {
    $p = New-Object W+POINT; [W]::GetCursorPos([ref]$p) | Out-Null
    $n = [Math]::Max(1, [int]($ms / 15))
    for ($i = 1; $i -le $n; $i++) {
        $t = $i / $n; $e = $t * $t * (3 - 2 * $t)
        [W]::SetCursorPos([int]($p.X + ($x - $p.X) * $e), [int]($p.Y + ($y - $p.Y) * $e)) | Out-Null
        Start-Sleep -Milliseconds 15
    }
}
function Click([switch]$Double) {
    [W]::mouse_event(2, 0, 0, 0, [UIntPtr]::Zero); Start-Sleep -Milliseconds 60; [W]::mouse_event(4, 0, 0, 0, [UIntPtr]::Zero)
    if ($Double) { Start-Sleep -Milliseconds 90; [W]::mouse_event(2, 0, 0, 0, [UIntPtr]::Zero); Start-Sleep -Milliseconds 60; [W]::mouse_event(4, 0, 0, 0, [UIntPtr]::Zero) }
}
$AE = [Windows.Automation.AutomationElement]
$TS = [Windows.Automation.TreeScope]
function Find($root, $name, $timeoutMs = 8000) {
    $cond = New-Object Windows.Automation.PropertyCondition($AE::NameProperty, $name)
    $sw = [Diagnostics.Stopwatch]::StartNew()
    while ($sw.ElapsedMilliseconds -lt $timeoutMs) {
        $el = $root.FindFirst($TS::Descendants, $cond)
        if ($el) { return $el }
        Start-Sleep -Milliseconds 100
    }
    throw "UI element '$name' not found"
}
function Center($el) { $b = $el.Current.BoundingRectangle; @([int]($b.X + $b.Width / 2), [int]($b.Y + $b.Height / 2)) }
function TopWindow($title, $timeoutMs = 8000) {
    $cond = New-Object Windows.Automation.PropertyCondition($AE::NameProperty, $title)
    $sw = [Diagnostics.Stopwatch]::StartNew()
    while ($sw.ElapsedMilliseconds -lt $timeoutMs) {
        $el = $AE::RootElement.FindFirst($TS::Children, $cond)
        if (-not $el -and $script:main) { $el = $script:main.FindFirst($TS::Descendants, $cond) }
        if ($el) { return $el }
        Start-Sleep -Milliseconds 100
    }
    throw "window '$title' not found"
}

$conn = (Get-Content -Raw $ConnFile).Trim()
$env:HARTWELL_UI_SCALE = '1.3333'   # large fonts: 4K at 150% scaling lays the app out at 2x
$app = Start-Process -FilePath $Exe -ArgumentList "`"$conn`"" -PassThru
try {
    $sw = [Diagnostics.Stopwatch]::StartNew()
    while ($app.MainWindowHandle -eq 0 -and $sw.ElapsedMilliseconds -lt 15000) { Start-Sleep -Milliseconds 100; $app.Refresh() }
    $h = $app.MainWindowHandle
    if ($h -eq 0) { throw 'the app never showed a window' }
    $script:main = $AE::FromHandle($h); $main = $script:main
    Log "dpi=$([W]::GetDpiForWindow($h))"
    if ($Probe) {
        Start-Sleep -Milliseconds 2500
        $all = $main.FindAll($TS::Descendants, [Windows.Automation.Condition]::TrueCondition)
        foreach ($e in $all) { Log "ui '$($e.Current.Name)' $($e.Current.ControlType.ProgrammaticName) $($e.Current.BoundingRectangle)" }
    }
    $null = Find $main 'Item No Row 1, Not sorted.' 15000    # the grid has loaded

    # Topmost, centred on the screen.
    $r = Rect $h; $w = $r.R - $r.L; $ht = $r.B - $r.T
    $sx = [W]::GetSystemMetrics(0); $sy = [W]::GetSystemMetrics(1)
    $x = [int](($sx - $w) / 2); $y = [int](($sy - $ht) / 2)
    # Raise it above everything once (topmost, then not), so its own dialogs can open over it.
    [W]::SetWindowPos($h, [IntPtr]-1, $x, $y, 0, 0, 0x0001 -bor 0x0040) | Out-Null
    [W]::SetWindowPos($h, [IntPtr]-2, 0, 0, 0, 0, 0x0001 -bor 0x0002 -bor 0x0040) | Out-Null
    [W]::SetForegroundWindow($h) | Out-Null
    Start-Sleep -Milliseconds 400
    $r = Rect $h; $w = ($r.R - $r.L) -band -2; $ht = ($r.B - $r.T) -band -2
    Log "window $($r.L),$($r.T) ${w}x$ht screen ${sx}x$sy"
    [W]::SetCursorPos($r.L + [int](($r.R - $r.L) * 0.62), $r.T + [int](($r.B - $r.T) * 0.45)) | Out-Null

    $ff = New-Object Diagnostics.ProcessStartInfo $Ffmpeg
    $ff.Arguments = "-hide_banner -loglevel error -y -f gdigrab -framerate 30 -draw_mouse 1 -offset_x $($r.L) -offset_y $($r.T) -video_size ${w}x$ht -i desktop -c:v libx264 -preset ultrafast -crf 8 -pix_fmt yuv444p `"$Out`""
    $ff.UseShellExecute = $false; $ff.RedirectStandardInput = $true; $ff.CreateNoWindow = $true
    $rec = [Diagnostics.Process]::Start($ff)
    Start-Sleep -Milliseconds 700
    Log 'recording'

    # Open the first Cleveland row (AB-15329): double-click its On Hand cell.
    $c = Center (Find $main 'On Hand Row 1, Not sorted.')
    Glide $c[0] $c[1] 520; Start-Sleep -Milliseconds 80; Click -Double
    $dlg = TopWindow 'Edit Stock Item'
    $reorder = Find $dlg 'Reorder Pt'
    Start-Sleep -Milliseconds 200
    # Try to change the reorder point.
    $c = Center $reorder
    Glide ($c[0] + 20) $c[1] 420; Start-Sleep -Milliseconds 80; Click
    [Windows.Forms.SendKeys]::SendWait('{END}+{HOME}'); Start-Sleep -Milliseconds 150
    foreach ($k in '5', '0') { [Windows.Forms.SendKeys]::SendWait($k); Start-Sleep -Milliseconds 140 }
    Start-Sleep -Milliseconds 200
    $c = Center (Find $dlg 'OK')
    Glide $c[0] $c[1] 400; Start-Sleep -Milliseconds 80; Click
    # The hard-coded refusal.
    $box = TopWindow 'Hartwell Inventory'
    Log 'refused'
    Start-Sleep -Milliseconds 4200
    $c = Center (Find $box 'OK')
    Glide $c[0] $c[1] 500; Start-Sleep -Milliseconds 120; Click
    Start-Sleep -Milliseconds 900
    $c = Center (Find $dlg 'Cancel')
    Glide $c[0] $c[1] 450; Start-Sleep -Milliseconds 120; Click
    Start-Sleep -Milliseconds 900
    $rec.StandardInput.Write('q'); $rec.StandardInput.Close()
    $rec.WaitForExit(15000) | Out-Null
    Log "done exit=$($rec.ExitCode)"
}
catch { Log "FAILED: $_ $($_.ScriptStackTrace)"; foreach ($e in $AE::RootElement.FindAll($TS::Children, [Windows.Automation.Condition]::TrueCondition)) { Log "top: $($e.Current.Name) pid=$($e.Current.ProcessId)" }; foreach ($e in $script:main.FindAll($TS::Children, [Windows.Automation.Condition]::TrueCondition)) { Log "child: $($e.Current.Name) $($e.Current.ControlType.ProgrammaticName)" }; if ($rec -and -not $rec.HasExited) { $rec.StandardInput.Write('q'); $rec.StandardInput.Close(); $rec.WaitForExit(5000) | Out-Null } }
finally { if (-not $app.HasExited) { $app.Kill() } }
