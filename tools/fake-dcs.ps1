# Stands in for DCS: feeds ICP Bridge a Hornet screen and obeys its "tune", "swap" and "back" commands,
# so the ICP buttons can be tried on the real ICP without flying.   fake-dcs.ps1 [minutes]
param([double]$Minutes = 10, [string]$Aircraft = 'FA-18C_hornet', [string]$ControlLog = '', [string]$ThreatFile = '')
$udp = New-Object System.Net.Sockets.UdpClient
$udp.Connect('127.0.0.1', 42190)
$freq = @{ 1 = 305000; 2 = 127500 }
$before = @{}
$last = 0
$from = New-Object System.Net.IPEndPoint ([Net.IPAddress]::Any), 0
$start = Get-Date
$end = $start.AddMinutes($Minutes)
while ((Get-Date) -lt $end) {
    try {
        while ($udp.Available -gt 0) {
            $text = [Text.Encoding]::ASCII.GetString($udp.Receive([ref]$from))
            if ($text -match '^tune (\d+) (\d+)$') {
                $last = [int]$Matches[1]; $before[$last] = $freq[$last]; $freq[$last] = [int]$Matches[2]
            }
            elseif ($text -match '^back (\d+)$' -and $before.ContainsKey([int]$Matches[1])) {
                $last = [int]$Matches[1]; $now = $freq[$last]; $freq[$last] = $before[$last]; $before[$last] = $now
            }
            elseif ($text -match '^ctl ' -and $ControlLog) { Add-Content $ControlLog $text }
            elseif ($text -eq 'swap' -and $last -gt 0) {
                $now = $freq[$last]; $freq[$last] = $before[$last]; $before[$last] = $now
            }
        }
    } catch { }
    $flown = ((Get-Date) - $start).TotalSeconds
    $fuel = [int](10570 - [Math]::Floor($flown / 6) * 10)     # like the Hornet's gauge: 10 less every 6 seconds
    $left = [int]($fuel / (10 / 6) / 60)
    $lat = 41.620833 + $flown * 0.0003                # drifting north, so a mark moves away
    $lines = @('icpbridge 2', "aircraft $Aircraft", 'r 1 COM1', 'r 2 COM2', 'd var 6.00',
        ('d pos {0:0.000000} 41.600000 3810' -f $lat),
        'w WEATHER', 'w ', 'w WIND 264/15 KT MAG',
        'p eng ENGINES', 'p eng RPM 87 88    EGT 665 670', 'p eng FF 36 36       OIL 80 85', 'p eng ', 'p eng BINGO 3000',
        'p flt FLIGHT', 'p flt SPD 312 KT       HDG 045', 'p flt ALT 12500      AGL 11980', 'p flt CLIMB +500 FPM', 'p flt G 1.0          AOA 5.2',
        'p fuel FUEL', ('p fuel TOTAL {0}' -f $fuel), 'p fuel TIME LEFT 1+46', 'p fuel FLOW 7200 PPH', 'p fuel INT 10570        EXT 0',
        'p caut WARNINGS', 'p caut ', 'p caut ONLY THE AH-64 HAS A', 'p caut LIST THAT CAN BE READ', 'page MAIN',
        ('l COM1 {0:000.000}    {1:HH:mm:ss}' -f ($freq[1] / 1000), (Get-Date)),
        ('l COM2 {0:000.000}' -f ($freq[2] / 1000)),
        'l ',
        ('l FUEL {0}     TIME {1}+{2:00}' -f $fuel, [int][Math]::Floor($left / 60), ($left % 60)),
        'l RPM 87 88    EGT 665 670')
    # a threat for testing: the file holds "launch" or "lock"
    if ($ThreatFile -and (Test-Path $ThreatFile)) { $kind = (Get-Content $ThreatFile -TotalCount 1); if ($kind) { $lines += "t $kind" } }
    $bytes = [Text.Encoding]::ASCII.GetBytes($lines -join "`n")
    try { [void]$udp.Send($bytes, $bytes.Length) } catch { }
    Start-Sleep -Milliseconds 200
}
$udp.Close()
'fake DCS done'
