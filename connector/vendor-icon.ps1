# Extract the real application icon of locally installed software for connector
# registration (vendor icon as the agent avatar in the AgentDock tower).
# Search order: Uninstall registry DisplayIcon -> Start Menu shortcuts -> common install dirs.
# Tries SHDefExtractIcon for large sizes (256/96/64/48), falls back to ExtractAssociatedIcon (32).
# Prints the output PNG path and exits 0 on success; exits non-zero when nothing is found.
# Note: run with pwsh (PowerShell 7); comments are ASCII-only so any host parses it safely.
param(
    [Parameter(Mandatory = $true)][string]$Keyword,
    [Parameter(Mandatory = $true)][string]$OutPng,
    [int]$IconIndex = 0,
    [string]$ExePath = ""
)
$ErrorActionPreference = 'SilentlyContinue'

# When -ExePath is provided, extract the icon of that exact executable and skip
# the installed-software search entirely (caller supplies the main program path).

Add-Type -AssemblyName System.Drawing
Add-Type -Namespace Native -Name Shell32 -MemberDefinition @'
[DllImport("shell32.dll", CharSet = CharSet.Unicode)]
public static extern int SHDefExtractIcon(string pszIconFile, int iIconIndex, uint pwFlags, out IntPtr hiconLarge, out IntPtr hiconSmall, uint nIconSize);
[DllImport("user32.dll")]
public static extern bool DestroyIcon(IntPtr hIcon);
'@

function Get-LargeIcon([string]$exePath, [int]$edge) {
    $large = [IntPtr]::Zero
    $small = [IntPtr]::Zero
    # nIconSize = MAKELONG(small, large): low word = large icon edge, high word = small
    $sizeParam = [uint32](($edge -band 0xFFFF) -bor (16 -shl 16))
    $hr = [Native.Shell32]::SHDefExtractIcon($exePath, $IconIndex, 0, [ref]$large, [ref]$small, $sizeParam)
    if ($hr -ne 0 -or $large -eq [IntPtr]::Zero) { return $null }
    try {
        $icon = [System.Drawing.Icon]::FromHandle($large)
        if (-not $icon) { return $null }
        $bmp = $icon.ToBitmap()
        if (-not $bmp) { return $null }
        $bmp.Save($OutPng, [System.Drawing.Imaging.ImageFormat]::Png)
        $bmp.Dispose()
        return $true
    } finally {
        if ($icon) { $icon.Dispose() }
        [Native.Shell32]::DestroyIcon($large) | Out-Null
    }
}

$pattern = [regex]::Escape($Keyword)
$candidates = New-Object System.Collections.Generic.List[string]

if ($ExePath) {
    $exe = $ExePath.Trim('"')
    if ($exe -match ',') { $exe = ($exe -split ',')[0] }
    if ((Test-Path $exe) -and $exe.EndsWith('.exe', [System.StringComparison]::OrdinalIgnoreCase)) {
        $candidates.Add($exe)
    } else {
        Write-Error "Explicit exe not found: $ExePath"
        exit 1
    }
}

# 1) Uninstall registry (HKLM 64/32 + HKCU); DisplayIcon may carry a ",0" icon index
if (-not $ExePath) {
$roots = @(
    'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\*',
    'HKLM:\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\*',
    'HKCU:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\*'
)
foreach ($entry in Get-ItemProperty $roots) {
    if ($entry.DisplayName -match $pattern -and $entry.DisplayIcon) {
        $candidates.Add(($entry.DisplayIcon -split ',')[0].Trim())
    }
}

# 2) Start Menu shortcuts (current user + all users)
$shell = New-Object -ComObject WScript.Shell
$startDirs = @(
    (Join-Path $env:APPDATA 'Microsoft\Windows\Start Menu\Programs'),
    (Join-Path $env:ProgramData 'Microsoft\Windows\Start Menu\Programs')
)
foreach ($dir in $startDirs) {
    Get-ChildItem $dir -Recurse -Filter '*.lnk' -ErrorAction SilentlyContinue | ForEach-Object {
        if ($_.BaseName -match $pattern) {
            $lnk = $shell.CreateShortcut($_.FullName)
            if ($lnk.TargetPath) { $candidates.Add($lnk.TargetPath) }
            if ($lnk.IconLocation) { $candidates.Add(($lnk.IconLocation -split ',')[0].Trim()) }
        }
    }
}

# 3) well-known install dirs, exe basename matches
$programDirs = @(
    (Join-Path $env:LOCALAPPDATA 'Programs'),
    $env:ProgramFiles,
    ${env:ProgramFiles(x86)}
)
foreach ($dir in $programDirs) {
    if (-not $dir -or -not (Test-Path $dir)) { continue }
    Get-ChildItem $dir -Recurse -Filter '*.exe' -ErrorAction SilentlyContinue -Depth 2 | ForEach-Object {
        if ($_.BaseName -match $pattern) { $candidates.Add($_.FullName) }
    }
}
}

foreach ($raw in $candidates) {
    if (-not $raw) { continue }
    $exe = $raw.Trim('"')
    if ($exe -match ',') { $exe = ($exe -split ',')[0] }
    if (-not $exe -or -not (Test-Path $exe)) { continue }
    if (-not $exe.EndsWith('.exe', [System.StringComparison]::OrdinalIgnoreCase)) { continue }

    foreach ($edge in 256, 96, 64, 48) {
        if (Get-LargeIcon $exe $edge) { Write-Output $OutPng; exit 0 }
    }
    try {
        $icon = [System.Drawing.Icon]::ExtractAssociatedIcon($exe)
        if ($icon) {
            $bmp = $icon.ToBitmap()
            if ($bmp) {
                $bmp.Save($OutPng, [System.Drawing.Imaging.ImageFormat]::Png)
                $bmp.Dispose()
                Write-Output $OutPng
                exit 0
            }
        }
    } catch { }
}

exit 1
