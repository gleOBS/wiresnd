# Opens every page of the real window on a clean machine (CI) and saves pictures of them. The settings of the current
# user are replaced, so it refuses to run outside CI. No audio device is needed: Home Cinema must survive without one.
param([string] $Exe, [string] $Out)
$ErrorActionPreference = 'Stop'
if (-not $env:CI) { throw 'This script replaces the WireSnd settings of the current user; it runs only in CI.' }
Add-Type -AssemblyName System.Drawing, UIAutomationClient, UIAutomationTypes
Add-Type @'
using System; using System.Runtime.InteropServices;
public static class Win {
  [StructLayout(LayoutKind.Sequential)] public struct Rect { public int L, T, R, B; }
  [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out Rect r);
  [DllImport("user32.dll")] public static extern bool PostMessage(IntPtr h, uint m, IntPtr w, IntPtr l);
  [DllImport("user32.dll")] public static extern IntPtr SendMessage(IntPtr h, uint m, IntPtr w, IntPtr l);
  [DllImport("user32.dll")] public static extern IntPtr GetParent(IntPtr h);
  [DllImport("user32.dll")] public static extern bool PrintWindow(IntPtr h, IntPtr dc, uint flags);
}
'@
Add-Type -Path (Join-Path $PSScriptRoot 'Wheel.cs')
$data = Join-Path $env:APPDATA 'WireSnd'
New-Item -ItemType Directory -Force $data, $Out | Out-Null
$pages = @(
  @{ Name = 'rooms';      Page = 0; Cinema = 0; Dark = 0 }
  @{ Name = 'sending';    Page = 1; Cinema = 0; Dark = 0 }
  @{ Name = 'receiving';  Page = 2; Cinema = 0; Dark = 0 }
  @{ Name = 'phones';     Page = 3; Cinema = 0; Dark = 0 }
  @{ Name = 'cinema';     Page = 4; Cinema = 1; Dark = 0 }
  @{ Name = 'cinema-dark';Page = 4; Cinema = 1; Dark = 1 }
  @{ Name = 'cinema-more';Page = 4; Cinema = 1; Dark = 0; Click = 'pl.advanced'; Down = $true }
  @{ Name = 'cinema-more-dark';Page = 4; Cinema = 1; Dark = 1; Click = 'pl.advanced'; Down = $true }
  @{ Name = 'cinema-delays';Page = 4; Cinema = 1; Dark = 0; Click = 'hc.measure'; Down = $true }
  @{ Name = 'cinema-setup';Page = 4; Cinema = 1; Dark = 1; Auto = 0; Click = 'hc.setup' }
  @{ Name = 'program';    Page = 5; Cinema = 0; Dark = 0 }
  @{ Name = 'log';        Page = 6; Cinema = 0; Dark = 0 }
)
$bad = @()
$strings = Join-Path $PSScriptRoot '../../src/WireSnd.Core/Localization'
function Find-Control($window, $language, $key) {
  $line = Get-Content (Join-Path $strings "Strings.$language.txt") -Encoding utf8 | Where-Object { $_.StartsWith("$key=") } | Select-Object -First 1
  $text = $line.Substring($key.Length + 1)
  $named = New-Object Windows.Automation.PropertyCondition ([Windows.Automation.AutomationElement]::NameProperty), $text
  $found = $window.FindAll([Windows.Automation.TreeScope]::Descendants, $named) | Where-Object { $_.Current.ControlType.ProgrammaticName -ne 'ControlType.Text' }
  if (-not $found) { throw "no control named '$text'" }
  return @($found)[0]
}
foreach ($language in 'en', 'ru') {
  foreach ($p in $pages) {
    $name = "$($p.Name)-$language"
    $handle = [IntPtr]::Zero
    Get-ChildItem $data | Remove-Item -Recurse -Force
    Copy-Item (Join-Path $PSScriptRoot 'homecinema.json') $data
    @("LastPage=$($p.Page)", "CinemaMode=$($p.Cinema)", "CinemaAutoPlay=$(if ($p.ContainsKey('Auto')) { $p.Auto } else { 1 })", "DarkTheme=$($p.Dark)", 'WizardDone=1',
      'CloseToTray=0', "Language=$language") | Set-Content (Join-Path $data 'settings.ini') -Encoding utf8
    $app = Start-Process $Exe '--no-firewall' -PassThru
    for ($i = 0; $i -lt 60 -and -not $app.HasExited -and $app.MainWindowHandle -eq 0; $i++) { Start-Sleep -Milliseconds 250; $app.Refresh() }
    Start-Sleep -Seconds 3   # Home Cinema has tried to start and waits for its devices
    if ($app.HasExited -or $app.MainWindowHandle -eq 0) { $bad += "$name`: no window"; if (-not $app.HasExited) { $app.Kill() }; continue }
    if (-not $app.Responding) { $bad += "$name`: does not respond" }
    try {
      $window = [Windows.Automation.AutomationElement]::FromHandle($app.MainWindowHandle)
      if ($p.Click) {
        $control = Find-Control $window $language $p.Click
        $handle = [IntPtr]$control.Current.NativeWindowHandle
        [void][Win]::PostMessage($handle, 0xF5, [IntPtr]::Zero, [IntPtr]::Zero)   # BM_CLICK
        Start-Sleep -Milliseconds 700
      }
      if ($p.Down) {
        $problem = [Wheel]::Check($app.MainWindowHandle, $handle)
        if ($problem) { $bad += "$name`: $problem" } else { Write-Host "$name`: the wheel scrolls" }
      }
      for ($h = $handle; $p.Down -and $h -ne [IntPtr]::Zero; $h = [Win]::GetParent($h)) {
        [void][Win]::SendMessage($h, 0x115, [IntPtr]7, [IntPtr]::Zero)   # WM_VSCROLL, SB_BOTTOM
      }
      if ($p.Down) { Start-Sleep -Milliseconds 700 }
    } catch { $bad += "$name`: $_" }
    $r = New-Object Win+Rect
    [void][Win]::GetWindowRect($app.MainWindowHandle, [ref]$r)
    $bmp = New-Object Drawing.Bitmap ($r.R - $r.L), ($r.B - $r.T)
    $g = [Drawing.Graphics]::FromImage($bmp)
    $dc = $g.GetHdc(); [void][Win]::PrintWindow($app.MainWindowHandle, $dc, 2); $g.ReleaseHdc($dc)
    $bmp.Save((Join-Path $Out "$name.png")); $g.Dispose(); $bmp.Dispose()
    Write-Host "$name`: $($app.MainWindowTitle) $($r.R - $r.L)x$($r.B - $r.T)"
    [void]$app.CloseMainWindow()
    if (-not $app.WaitForExit(10000)) { $bad += "$name`: does not close"; $app.Kill() }
    elseif ($app.ExitCode -ne 0) { $bad += "$name`: exit code $($app.ExitCode)" }
    $crash = Get-ChildItem $data -Recurse -Filter *.log | Select-String -Pattern 'Unhandled|NullReference|ObjectDisposed|InvalidOperation'
    if ($crash) { $bad += "$name`: $($crash[0].Line)" }
  }
}
Get-ChildItem $data -Recurse -Filter *.log | Select-Object -First 1 | ForEach-Object { Get-Content $_.FullName -Tail 30 }
if ($bad) { throw ($bad -join "`n") }
