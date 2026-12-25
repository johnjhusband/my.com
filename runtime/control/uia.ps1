param(
    [Parameter(Mandatory)][ValidateSet('open', 'read', 'describe', 'invoke', 'type')][string]$Action,
    [Parameter(Mandatory)][ValidatePattern('^[A-Za-z0-9][A-Za-z0-9 ._-]{0,59}$')][string]$Process,
    [string]$Name = '',
    [string]$Text = '',
    [int]$Max = 150
)
# Windows UI Automation for ONE named application window. No screen capture, no input injection: it reads the accessibility tree
# of that process's main window and uses UI Automation patterns (Invoke, Toggle, SelectionItem, Value). Password elements are
# refused. Output is a single JSON line.
$ErrorActionPreference = 'Stop'
function Done($o) { $o | ConvertTo-Json -Depth 6 -Compress; exit 0 }
if ($Action -eq 'open') {
    # Launch only a program that resolves (via PATH, never the current folder) into Windows, Program Files or the Store app aliases.
    $found = Get-Command -Name $Process -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
    $roots = @($env:windir, $env:ProgramFiles, ${env:ProgramFiles(x86)}, (Join-Path $env:LOCALAPPDATA 'Microsoft\WindowsApps')) | Where-Object { $_ }
    $allowed = $found -and ($roots | Where-Object { $found.Source.StartsWith($_.TrimEnd('\') + '\', [System.StringComparison]::OrdinalIgnoreCase) })
    if (-not $allowed) { Done @{ ok = $false; code = 'not-found'; message = "$Process is not an installed program that can be opened." } }
    Start-Process -FilePath $found.Source
    Done @{ ok = $true; opened = $Process }
}
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes
$AE = [System.Windows.Automation.AutomationElement]
$proc = Get-Process -Name ($Process -replace '\.exe$', '') -ErrorAction SilentlyContinue | Where-Object { $_.MainWindowHandle -ne 0 } | Select-Object -First 1
if (-not $proc) { Done @{ ok = $false; code = 'no-window'; message = "No open window for $Process." } }
$window = $AE::FromHandle($proc.MainWindowHandle)

function Describe($el) {
    $c = $el.Current
    @{ name = $c.Name; controlType = ($c.ControlType.ProgrammaticName -replace '^ControlType\.', ''); automationId = $c.AutomationId; isPassword = [bool]$c.IsPassword; enabled = [bool]$c.IsEnabled }
}
function Find($n) {
    $cond = New-Object System.Windows.Automation.PropertyCondition($AE::NameProperty, $n)
    $window.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $cond)
}

switch ($Action) {
    'read' {
        $items = @()
        $all = $window.FindAll([System.Windows.Automation.TreeScope]::Descendants, [System.Windows.Automation.Condition]::TrueCondition)
        for ($i = 0; $i -lt $all.Count -and $items.Count -lt $Max; $i++) {
            $d = Describe $all[$i]
            if (-not $d.name -and $d.controlType -notin 'Edit', 'Document') { continue }
            if (-not $d.isPassword -and $d.controlType -in 'Edit', 'Document') {
                $pattern = $null
                if ($all[$i].TryGetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern, [ref]$pattern)) { $d.value = ([string]$pattern.Current.Value).Substring(0, [Math]::Min(500, ([string]$pattern.Current.Value).Length)) }
            }
            $items += $d
        }
        Done @{ ok = $true; window = $window.Current.Name; elements = $items }
    }
    'describe' {
        $el = Find $Name
        if (-not $el) { Done @{ ok = $false; code = 'not-found'; message = "No element named '$Name' in the $Process window." } }
        Done @{ ok = $true; element = (Describe $el) }
    }
    'invoke' {
        $el = Find $Name
        if (-not $el) { Done @{ ok = $false; code = 'not-found'; message = "No element named '$Name' in the $Process window." } }
        if ($el.Current.IsPassword) { Done @{ ok = $false; code = 'credential'; message = 'Password elements are never operated.' } }
        $pattern = $null
        if ($el.TryGetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern, [ref]$pattern)) { $pattern.Invoke(); Done @{ ok = $true; via = 'invoke' } }
        if ($el.TryGetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern, [ref]$pattern)) { $pattern.Toggle(); Done @{ ok = $true; via = 'toggle' } }
        if ($el.TryGetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern, [ref]$pattern)) { $pattern.Select(); Done @{ ok = $true; via = 'select' } }
        Done @{ ok = $false; code = 'unsupported'; message = 'The element cannot be invoked.' }
    }
    'type' {
        $el = Find $Name
        if (-not $el) { Done @{ ok = $false; code = 'not-found'; message = "No element named '$Name' in the $Process window." } }
        if ($el.Current.IsPassword) { Done @{ ok = $false; code = 'credential'; message = 'Password elements are never operated.' } }
        $pattern = $null
        if ($el.TryGetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern, [ref]$pattern) -and -not $pattern.Current.IsReadOnly) { $pattern.SetValue($Text); Done @{ ok = $true } }
        Done @{ ok = $false; code = 'unsupported'; message = 'The element does not accept text.' }
    }
}
