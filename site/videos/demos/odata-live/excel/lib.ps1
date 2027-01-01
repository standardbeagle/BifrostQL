# lib.ps1: drive the real Excel in the signed-in desktop session, with real
# mouse and keyboard input, and find things on screen through UI Automation.
$ErrorActionPreference = 'Stop'
$dir = Split-Path -Parent $MyInvocation.MyCommand.Path
function Log($m) { "$(Get-Date -Format HH:mm:ss.fff) $m" | Out-File -Append -Encoding utf8 "$dir\log.txt" }
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes, System.Windows.Forms, System.Drawing
Add-Type @"
using System; using System.Runtime.InteropServices;
public static class W {
  [StructLayout(LayoutKind.Sequential)] public struct RECT { public int L, T, R, B; }
  [StructLayout(LayoutKind.Sequential)] public struct POINT { public int X, Y; }
  [DllImport("user32.dll")] public static extern bool SetProcessDpiAwarenessContext(IntPtr v);
  [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
  [DllImport("user32.dll")] public static extern bool GetCursorPos(out POINT p);
  [DllImport("user32.dll")] public static extern void mouse_event(uint f, int x, int y, uint d, UIntPtr e);
  [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr h, IntPtr a, int x, int y, int cx, int cy, uint f);
  [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr h, int c);
  [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
  [DllImport("user32.dll")] public static extern uint GetDpiForWindow(IntPtr h);
  [DllImport("dwmapi.dll")] public static extern int DwmGetWindowAttribute(IntPtr h, int a, out RECT r, int s);
  [DllImport("kernel32.dll")] public static extern uint SetThreadExecutionState(uint f);
}
"@
[W]::SetProcessDpiAwarenessContext([IntPtr]-4) | Out-Null # physical pixels everywhere
$AE = [Windows.Automation.AutomationElement]; $TS = [Windows.Automation.TreeScope]
$ALL = [Windows.Automation.Condition]::TrueCondition
function Shot($name) {
    $b = [Windows.Forms.SystemInformation]::VirtualScreen
    $bmp = New-Object Drawing.Bitmap $b.Width, $b.Height
    $g = [Drawing.Graphics]::FromImage($bmp); $g.CopyFromScreen($b.X, $b.Y, 0, 0, $bmp.Size); $g.Dispose()
    $bmp.Save("$dir\$name.png"); $bmp.Dispose()
}
function Glide($x, $y, $ms = 500) {
    $p = New-Object W+POINT; [W]::GetCursorPos([ref]$p) | Out-Null
    $n = [Math]::Max(1, [int]($ms / 15))
    for ($i = 1; $i -le $n; $i++) {
        $t = $i / $n; $e = $t * $t * (3 - 2 * $t)
        [W]::SetCursorPos([int]($p.X + ($x - $p.X) * $e), [int]($p.Y + ($y - $p.Y) * $e)) | Out-Null
        Start-Sleep -Milliseconds 15
    }
}
function Press { [W]::mouse_event(2, 0, 0, 0, [UIntPtr]::Zero); Start-Sleep -Milliseconds 60; [W]::mouse_event(4, 0, 0, 0, [UIntPtr]::Zero) }
function Cond($name, $type) {
    $c = New-Object Windows.Automation.PropertyCondition($AE::NameProperty, $name)
    if ($type) { $c = New-Object Windows.Automation.AndCondition($c, (New-Object Windows.Automation.PropertyCondition($AE::ControlTypeProperty, [Windows.Automation.ControlType]::$type))) }
    $c
}
function Find($root, $name, $type, $timeoutMs = 10000) {
    $sw = [Diagnostics.Stopwatch]::StartNew(); $c = Cond $name $type
    while ($sw.ElapsedMilliseconds -lt $timeoutMs) {
        $el = $root.FindFirst($TS::Descendants, $c)
        if ($el -and -not $el.Current.BoundingRectangle.IsEmpty) { return $el }
        Start-Sleep -Milliseconds 120
    }
    throw "'$name' ($type) not found"
}
function Click($el, $ms = 500) {
    $b = $el.Current.BoundingRectangle
    Glide ([int]($b.X + $b.Width / 2)) ([int]($b.Y + $b.Height / 2)) $ms; Start-Sleep -Milliseconds 90; Press
}
function TypeText($text, $ms = 28) {
    foreach ($ch in $text.ToCharArray()) { $k = [string]$ch; if ('+^%~(){}[]'.Contains($k)) { $k = "{$k}" }; [Windows.Forms.SendKeys]::SendWait($k); Start-Sleep -Milliseconds $ms }
}
function Keys($k) { [Windows.Forms.SendKeys]::SendWait($k) }
function Tree($root, $depth = 4, $pad = '') {
    if ($depth -lt 0) { return }
    foreach ($e in $root.FindAll($TS::Children, $ALL)) {
        try { Log "$pad$($e.Current.ControlType.ProgrammaticName.Substring(12)) '$($e.Current.Name)' id=$($e.Current.AutomationId) $($e.Current.BoundingRectangle)" } catch { continue }
        Tree $e ($depth - 1) "$pad  "
    }
}
function Tops { foreach ($e in $AE::RootElement.FindAll($TS::Children, $ALL)) { Log "top '$($e.Current.Name)' $($e.Current.ClassName) pid=$($e.Current.ProcessId) $($e.Current.BoundingRectangle)" } }
# Excel's own window; its dialogs are children of it or other top windows of the same process.
function Excel($timeoutMs = 30000) {
    $sw = [Diagnostics.Stopwatch]::StartNew()
    while ($sw.ElapsedMilliseconds -lt $timeoutMs) {
        $p = Get-Process excel -ErrorAction SilentlyContinue | Where-Object MainWindowHandle -ne 0 | Select-Object -First 1
        if ($p) { return $AE::FromHandle($p.MainWindowHandle) }
        Start-Sleep -Milliseconds 150
    }
    throw 'Excel never showed a window'
}
