# Shows the threat alerts on the real ICP without DCS: a pretend Hornet, then a radar lock, then a missile launch,
# over and over. ICP Bridge must be running and DCS must not be in a mission.   threat-demo.ps1 [minutes]
param([double]$Minutes = 3)
$here = Split-Path -Parent $MyInvocation.MyCommand.Path
$file = Join-Path $env:TEMP 'icpbridge-threat-demo.txt'
Remove-Item $file -ErrorAction SilentlyContinue
$fake = Start-Process powershell -ArgumentList '-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', "`"$here\fake-dcs.ps1`"", $Minutes, 'FA-18C_hornet', '""', "`"$file`"" -WindowStyle Hidden -PassThru
$end = (Get-Date).AddMinutes($Minutes)
while ((Get-Date) -lt $end -and -not $fake.HasExited) {
    Remove-Item $file -ErrorAction SilentlyContinue; Start-Sleep 5          # normal screen
    'lock' | Set-Content $file -Encoding ascii; Start-Sleep 6               # a radar locks on
    'launch' | Set-Content $file -Encoding ascii; Start-Sleep 8             # it fires
}
Remove-Item $file -ErrorAction SilentlyContinue
if (-not $fake.HasExited) { Stop-Process -Id $fake.Id -Force }
'threat demo done'
