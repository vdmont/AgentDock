# 托盘弹窗验证：点击 → 枚举窗口矩形 → 截图 → 像素分析 → 再点切换
Add-Type -MemberDefinition @'
[DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
[DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
[DllImport("user32.dll")] public static extern void mouse_event(uint f, uint dx, uint dy, uint d, UIntPtr e);
[DllImport("user32.dll")] public static extern bool EnumWindows(EnumProc cb, IntPtr lp);
[DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr h);
[DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
[DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
public struct RECT { public int L, T, R, B; }
public delegate bool EnumProc(IntPtr h, IntPtr lp);
'@ -Name W -Namespace TX
Add-Type -AssemblyName System.Drawing
Add-Type -AssemblyName System.Windows.Forms
[TX.W]::SetProcessDPIAware() | Out-Null

$TaskbarTop = 1528   # 150% DPI，实测任务栏上沿
$TrayX = 2168; $TrayY = 1564

function ClickTray {
    [TX.W]::SetCursorPos($TrayX, $TrayY)
    Start-Sleep -Milliseconds 250
    [TX.W]::mouse_event(2,0,0,0,[UIntPtr]::Zero)
    [TX.W]::mouse_event(4,0,0,0,[UIntPtr]::Zero)
}

function Shot($path) {
    $b = [System.Windows.Forms.Screen]::PrimaryScreen.Bounds
    $bmp = New-Object System.Drawing.Bitmap($b.Width, $b.Height)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.CopyFromScreen(0,0,0,0,$bmp.Size)
    $g.Dispose(); $bmp.Save($path); $bmp.Dispose()
}

function Get-Popups {
    $appPid = (Get-Process AgentDock.App -ErrorAction SilentlyContinue).Id
    if (-not $appPid) { return @() }
    $list = New-Object System.Collections.ArrayList
    $cb = [TX.W+EnumProc]{
        param($h, $lp)
        $p = 0
        [TX.W]::GetWindowThreadProcessId($h, [ref]$p) | Out-Null
        if ($p -eq $appPid -and [TX.W]::IsWindowVisible($h)) {
            $r = New-Object TX.W+RECT
            [TX.W]::GetWindowRect($h, [ref]$r) | Out-Null
            $w = $r.R - $r.L; $ht = $r.B - $r.T
            if ($w -gt 20 -and $ht -gt 20) {
                $list.Add([pscustomobject]@{ L=$r.L; T=$r.T; R=$r.R; B=$r.B; W=$w; H=$ht })
            }
        }
        return $true
    }
    [TX.W]::EnumWindows($cb, [IntPtr]::Zero) | Out-Null
    return $list
}

$report = [ordered]@{}

# --- 第 1 次点击：应弹出 ---
ClickTray
Start-Sleep -Seconds 2
$popups1 = Get-Popups
$flyout1 = $popups1 | Where-Object { $_.W -gt 300 -and $_.W -lt 900 -and $_.H -lt 800 } | Select-Object -First 1
if ($flyout1) {
    $report['open1'] = [ordered]@{
        rect = "$($flyout1.L),$($flyout1.T) $($flyout1.W)x$($flyout1.H)"
        gap_px = $TaskbarTop - $flyout1.B
        gap_dip = [math]::Round(($TaskbarTop - $flyout1.B) / 1.5, 1)
        width_dip = [math]::Round($flyout1.W / 1.5, 0)
    }
    # 等首帧渲染完成再截图，否则会抓到一个空白窗口。
    Start-Sleep -Milliseconds 1500
    Shot "C:\Users\Vale_de_Mont\Workspace\OpenSourceDev\AgentDock\artifacts\tray-open.png"
    $report['open1'].screenshot = 'artifacts/tray-open.png'
} else {
    $report['open1'] = 'NO FLYOUT'
}

# --- 第 2 次点击：应关闭 ---
ClickTray
Start-Sleep -Seconds 2
$popups2 = Get-Popups
$flyout2 = $popups2 | Where-Object { $_.W -gt 300 -and $_.W -lt 900 -and $_.H -lt 800 } | Select-Object -First 1
$report['close_after_second_click'] = if ($flyout2) { "STILL OPEN ($($flyout2.W)x$($flyout2.H))" } else { 'CLOSED OK' }

# --- 第 3 次点击：应重新弹出 ---
ClickTray
Start-Sleep -Seconds 2
$popups3 = Get-Popups
$flyout3 = $popups3 | Where-Object { $_.W -gt 300 -and $_.W -lt 900 -and $_.H -lt 800 } | Select-Object -First 1
if ($flyout3) {
    $report['reopen3'] = [ordered]@{
        rect = "$($flyout3.L),$($flyout3.T) $($flyout3.W)x$($flyout3.H)"
        gap_px = $TaskbarTop - $flyout3.B
        gap_dip = [math]::Round(($TaskbarTop - $flyout3.B) / 1.5, 1)
    }
    Shot "C:\Users\Vale_de_Mont\Workspace\OpenSourceDev\AgentDock\artifacts\tray-reopen.png"
} else {
    $report['reopen3'] = 'NO FLYOUT'
}

$report | ConvertTo-Json -Depth 5
