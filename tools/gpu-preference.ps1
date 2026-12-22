param(
    [ValidateSet('Show', 'SetHigh', 'SetPowerSaving', 'Remove')]
    [string]$Action = 'Show',
    [string]$ExePath = ''
)
# Explicit, reversible helper for HKCU\Software\Microsoft\DirectX\UserGpuPreferences.
# Show is read-only. SetHigh/SetPowerSaving/Remove require -ExePath and print the Previous value.
$regPath = 'HKCU:\Software\Microsoft\DirectX\UserGpuPreferences'
if (-not (Test-Path -LiteralPath $regPath)) {
    Write-Output "Registry key not found: $regPath"
    exit 0
}
$item = Get-Item -LiteralPath $regPath
if ($Action -eq 'Show') {
    $names = @($item.GetValueNames() | Where-Object { $_ -like '*BiliDesk*' })
    if ($names.Count -eq 0) { Write-Output '(no BiliDesk entries)'; exit 0 }
    foreach ($n in $names) {
        $v = $item.GetValue($n, $null, 'DoNotExpandEnvironmentNames')
        Write-Output ("{0} = {1}" -f $n, $v)
    }
    exit 0
}
if ([string]::IsNullOrWhiteSpace($ExePath)) { throw '-ExePath is required for SetHigh/SetPowerSaving/Remove' }
if ($Action -ne 'Remove' -and -not (Test-Path -LiteralPath $ExePath)) { throw "Exe not found: $ExePath" }
$prev = $null
$existingName = @($item.GetValueNames() | Where-Object { $_ -ieq $ExePath }) | Select-Object -First 1
if ($existingName) { $prev = $item.GetValue($existingName, $null, 'DoNotExpandEnvironmentNames') }
if ($null -eq $prev) { Write-Output 'Previous: (not set)' } else { Write-Output ("Previous: {0}" -f $prev) }
switch ($Action) {
    'SetHigh'        { Set-ItemProperty -LiteralPath $regPath -Name $ExePath -Value 'GpuPreference=2;' }
    'SetPowerSaving' { Set-ItemProperty -LiteralPath $regPath -Name $ExePath -Value 'GpuPreference=1;' }
    'Remove'         { if ($existingName) { Remove-ItemProperty -LiteralPath $regPath -Name $existingName } }
}
Write-Output "Done: $Action ($ExePath). Restore with the Previous value shown above (Remove = delete value)."
