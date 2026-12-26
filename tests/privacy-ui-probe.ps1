# Hidden UI probe for the Settings "Remove private information" switch and the filter status line.
# Runs a COPY of the built app in a throwaway root (fake engine, unused shortcuts, microphone and voice off), moves its window off-screen without
# taking focus, drives the real Settings menu through UI Automation, and reads the status label. No audio, no microphone, no live-app contact.
# Usage: powershell -NoProfile -File tests\privacy-ui-probe.ps1   (build first)
$ErrorActionPreference = "Stop"
$root = Split-Path $PSScriptRoot -Parent
$build = Join-Path $root "bin\Release\net10.0-windows10.0.19041.0\win-x64"
$temp = Join-Path ([IO.Path]::GetTempPath()) ("mydot-uiprobe-" + [Guid]::NewGuid().ToString("N"))
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes
Add-Type @"
using System; using System.Text; using System.Runtime.InteropServices;
public static class Win {
  public delegate bool EnumProc(IntPtr h, IntPtr l);
  [DllImport("user32.dll")] public static extern bool EnumWindows(EnumProc p, IntPtr l);
  [DllImport("user32.dll")] public static extern bool EnumChildWindows(IntPtr w, EnumProc p, IntPtr l);
  [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
  [DllImport("user32.dll")] public static extern int GetWindowTextLength(IntPtr h);
  [DllImport("user32.dll", CharSet=CharSet.Unicode)] public static extern IntPtr SendMessage(IntPtr h, int m, IntPtr w, StringBuilder s);
  [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint f);
  [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr h, int cmd);
  public static string Text(IntPtr h) { var sb = new StringBuilder(512); SendMessage(h, 0xD, (IntPtr)512, sb); return sb.ToString(); }
  public static IntPtr Top(uint pid) { IntPtr found = IntPtr.Zero; EnumWindows((h, l) => { uint p; GetWindowThreadProcessId(h, out p); if (p == pid && Text(h).StartsWith("myDot - ")) { found = h; return false; } return true; }, IntPtr.Zero); return found; }
  public static string Status(IntPtr top) { string s = ""; EnumChildWindows(top, (h, l) => { var t = Text(h); if (t.StartsWith("Private-information filter:")) { s = t; return false; } return true; }, IntPtr.Zero); return s; }
}
"@
$results = [ordered]@{}
$proc = $null
try {
  New-Item -ItemType Directory -Path $temp | Out-Null
  Copy-Item $build (Join-Path $temp "app") -Recurse
  foreach ($d in "runtime", "engine") { Copy-Item (Join-Path $root $d) (Join-Path $temp $d) -Recurse }
  Copy-Item (Join-Path $root "package.json") $temp
  New-Item -ItemType Junction -Path (Join-Path $temp "node_modules") -Target (Join-Path $root "node_modules") | Out-Null
  $emptyLive = Join-Path $temp "no-live-data"; New-Item -ItemType Directory $emptyLive | Out-Null
  $prep = "import('file:///" + ((Join-Path $root "runtime\launch-proof.mjs") -replace '\\', '/') + "').then(m=>m.prepareProofRoot(process.argv[1], process.argv[2]))"
  node -e $prep $temp $emptyLive
  if ($LASTEXITCODE -ne 0) { throw "could not prepare the probe root" }
  $info = New-Object Diagnostics.ProcessStartInfo (Join-Path $temp "app\myDot.exe")
  $info.Arguments = "--root `"$temp`" --tray"; $info.UseShellExecute = $false; $info.CreateNoWindow = $true
  $info.EnvironmentVariables["MYDOT_ENGINE"] = "fake"
  $proc = [Diagnostics.Process]::Start($info)
  $top = [IntPtr]::Zero
  for ($i = 0; $i -lt 60 -and $top -eq [IntPtr]::Zero; $i++) { Start-Sleep -Milliseconds 500; $top = [Win]::Top($proc.Id) }
  if ($top -eq [IntPtr]::Zero) { throw "the probe app window was not found" }
  [Win]::SetWindowPos($top, [IntPtr]::Zero, -32000, -32000, 0, 0, 0x0015) | Out-Null   # keep size, no z-order change, no activation
  [Win]::ShowWindow($top, 4) | Out-Null                                                  # SW_SHOWNOACTIVATE
  Start-Sleep -Seconds 2
  $form = [Windows.Automation.AutomationElement]::FromHandle($top)
  $name = [Windows.Automation.AutomationElement]::NameProperty
  $find = { param($scope, $n, $depth) $scope.FindFirst($depth, (New-Object Windows.Automation.PropertyCondition($name, $n))) }
  $desc = [Windows.Automation.TreeScope]::Descendants
  $results["status before"] = [Win]::Status($top)
  $privacyPath = Join-Path $temp "data\privacy-settings.json"
  function ClickSettingsItem {
    $button = & $find $form "Settings" $desc
    if (-not $button) { throw "Settings button not found" }
    $button.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
    Start-Sleep -Milliseconds 600
    $desktop = [Windows.Automation.AutomationElement]::RootElement
    $item = $null
    for ($i = 0; $i -lt 10 -and -not $item; $i++) {
      $item = $desktop.FindFirst($desc, (New-Object Windows.Automation.PropertyCondition($name, "Remove private information before sending (local model)")))
      if (-not $item) { Start-Sleep -Milliseconds 300 }
    }
    if (-not $item) { throw "privacy menu item not found" }
    $item.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
    Start-Sleep -Milliseconds 800
  }
  ClickSettingsItem
  $results["status after first click"] = [Win]::Status($top)
  $results["settings file after first click"] = if (Test-Path $privacyPath) { (Get-Content $privacyPath -Raw).Trim() } else { "(missing)" }
  ClickSettingsItem
  $results["status after second click"] = [Win]::Status($top)
  $results["settings file after second click"] = if (Test-Path $privacyPath) { (Get-Content $privacyPath -Raw).Trim() } else { "(missing)" }
} finally {
  if ($proc -and -not $proc.HasExited) { & taskkill /PID $proc.Id /T /F | Out-Null }
  Start-Sleep -Seconds 1
  if (Test-Path (Join-Path $temp "node_modules")) { (Get-Item (Join-Path $temp "node_modules")).Delete() }
  Remove-Item $temp -Recurse -Force -ErrorAction SilentlyContinue
}
$results.GetEnumerator() | ForEach-Object { "{0}: {1}" -f $_.Key, $_.Value }
