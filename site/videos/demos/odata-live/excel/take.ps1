# take.ps1: the film's three clips of the real Excel. Dot-sourced after lib.ps1.
#
# Excel must be open, maximized on a 3840x2160 screen at 250 %, with nothing of
# its own over it. Only Excel below its title bar is recorded (the title bar
# shows the account's name). Power Query draws its dialogs itself, so their
# buttons have no names to find: they are clicked where they open, centred on
# the window. What a clip claims is read back from the workbook, and a clip
# whose orders differ throws.
$REGION = @{x = 0; y = 92; w = 3818; h = 1948}
$FEED = 'http://localhost:5000/odata'

function At($x, $y, $ms = 420) { Glide $x $y $ms; Start-Sleep -Milliseconds 90; Press }
function Mark($name) { Log "mark $name $([Math]::Round($script:clock.Elapsed.TotalSeconds, 2))" }
function Com { [Runtime.InteropServices.Marshal]::GetActiveObject('Excel.Application') }
# The order ids the active sheet's table holds.
function Ids { $s = (Com).ActiveSheet; $r = 2; $ids = @(); while ($s.Cells.Item($r, 1).Value2) { $ids += [int]$s.Cells.Item($r, 1).Value2; $r++ }; $ids -join ',' }
function WaitIds($want, $timeoutMs = 20000) {
    $sw = [Diagnostics.Stopwatch]::StartNew(); $got = ''
    while ($sw.ElapsedMilliseconds -lt $timeoutMs) { try { $got = Ids } catch { }; if ($got -eq $want) { return }; Start-Sleep -Milliseconds 150 }
    throw "the sheet holds orders '$got', expected '$want'"
}
function WaitDialog($name, $timeoutMs = 20000) {
    $sw = [Diagnostics.Stopwatch]::StartNew(); $c = Cond $name 'Window'
    while ($sw.ElapsedMilliseconds -lt $timeoutMs) { $d = (Excel).FindFirst($TS::Children, $c); if ($d -and $d.Current.BoundingRectangle.X -lt 3800) { return }; Start-Sleep -Milliseconds 100 }
    throw "dialog '$name' did not open"
}
# Wait until the screen shows a colour at a point (Power Query's own pages have no names).
function WaitColour($x, $y, $r, $g, $b, $timeoutMs = 20000) {
    $sw = [Diagnostics.Stopwatch]::StartNew(); $bmp = New-Object Drawing.Bitmap 1, 1; $gr = [Drawing.Graphics]::FromImage($bmp)
    while ($sw.ElapsedMilliseconds -lt $timeoutMs) {
        $gr.CopyFromScreen($x, $y, 0, 0, $bmp.Size); $p = $bmp.GetPixel(0, 0)
        if ([Math]::Abs($p.R - $r) + [Math]::Abs($p.G - $g) + [Math]::Abs($p.B - $b) -lt 24) { return }
        Start-Sleep -Milliseconds 80
    }
    throw "no colour $r,$g,$b at $x,$y (last $($p.R),$($p.G),$($p.B))"
}
function Record($out, [scriptblock] $body) {
    Remove-Item $out -ErrorAction SilentlyContinue
    $ff = New-Object Diagnostics.ProcessStartInfo 'ffmpeg'
    $ff.Arguments = "-hide_banner -loglevel error -y -f gdigrab -framerate 30 -draw_mouse 1 -offset_x $($REGION.x) -offset_y $($REGION.y) -video_size $($REGION.w)x$($REGION.h) -i desktop -c:v h264_nvenc -preset p4 -rc constqp -qp 14 -pix_fmt yuv420p `"$out`""
    $ff.UseShellExecute = $false; $ff.RedirectStandardInput = $true; $ff.CreateNoWindow = $true
    $rec = [Diagnostics.Process]::Start($ff)
    # The clock starts when the file does, so marks are clip times (to about 0.2 s).
    while (-not (Test-Path $out)) { if ($rec.HasExited) { throw 'ffmpeg ended at once' }; Start-Sleep -Milliseconds 20 }
    $script:clock = [Diagnostics.Stopwatch]::StartNew()
    try { Start-Sleep -Milliseconds 900; & $body }
    finally { $rec.StandardInput.Write('q'); $rec.StandardInput.Close(); if (-not $rec.WaitForExit(20000)) { throw 'ffmpeg did not finish' }; Log "recorded exit=$($rec.ExitCode)" }
}
# A new blank workbook in the maximized window, Home tab, pointer parked.
function FreshBook {
    (Com).Workbooks.Add() | Out-Null; Start-Sleep 2
    $x = Excel; [W]::SetForegroundWindow([IntPtr]$x.Current.NativeWindowHandle) | Out-Null; Start-Sleep -Milliseconds 600
    Glide 2000 1300 300
}
# From a blank workbook to the login's loaded orders.
function LoadOrders($login, $ids) {
    $pw = (Get-Content "$dir\logins.json" -Raw | ConvertFrom-Json).$login
    $x = Excel
    Click (Find $x 'Data' 'TabItem') 700; Mark 'data-tab'; Start-Sleep -Milliseconds 500
    At 70 290; Mark 'get-data'; $m = Find $x 'From Other Sources' 'MenuItem'; Start-Sleep -Milliseconds 400
    Click $m; $m = Find $x 'From OData Feed' 'MenuItem'; Start-Sleep -Milliseconds 400
    Click $m; WaitDialog 'OData feed'; Start-Sleep -Milliseconds 900; Mark 'dialog'
    At 1680 1038; TypeText $FEED; Mark 'url'; Start-Sleep -Milliseconds 400
    At 2460 1193; WaitColour 1070 1300 33 115 70; Start-Sleep -Milliseconds 900; Mark 'sign-in'
    At 1128 996; Start-Sleep -Milliseconds 900; Mark 'basic'
    At 1846 1018; TypeText $login; At 1846 1147 300; TypeText $pw 12; Mark 'typed'; Start-Sleep -Milliseconds 300
    At 2460 1433; Mark 'connect'
    WaitDialog 'Navigator' 30000; Start-Sleep 3; Mark 'navigator'
    At 1059 750; Start-Sleep 4; Mark 'preview'
    At 2390 1822; Mark 'load'
    WaitIds $ids; Mark 'loaded'; Start-Sleep 4
}
# Press Refresh All and wait for the table to hold $ids.
function RefreshOrders($ids) { At 872 210 900; Mark 'refresh'; WaitIds $ids; Mark 'refreshed'; Start-Sleep 4 }
# Forget the login Excel stored for the feed (Data Source Settings, this workbook's only source).
function ForgetLogin {
    $x = Excel; Click (Find $x 'Data' 'TabItem'); Start-Sleep 1; Glide 2000 1300 200; At 70 290
    Click (Find $x 'Data Source Settings...' 'MenuItem'); WaitDialog 'Data source settings'; Start-Sleep 3
    At 1670 1541; Start-Sleep 2; At 2160 1145; Start-Sleep 2; At 2767 1646; Start-Sleep 1
}
