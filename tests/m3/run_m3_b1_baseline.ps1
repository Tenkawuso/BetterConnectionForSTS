param(
    [int]$Seed = 20261202,
    [int]$ControlPort = 34900,
    [int]$HostPort = 33771,
    [int]$ProxyPort1 = 34101,
    [int]$ProxyPort2 = 34102
)

$ErrorActionPreference = "Stop"
$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot "..\..")).Path
$gameDir = Join-Path $repoRoot "out\m0-live\game"
$gameExe = Join-Path $gameDir "SlayTheSpire2.exe"
$netSimExe = Join-Path $repoRoot "tests\BetterConnection.M3.NetSim\bin\Release\net8.0\BetterConnection.M3.NetSim.exe"
$settingsTemplate = Join-Path $repoRoot "out\m0-live\verify-m1_restart-100037\host\appdata\SlayTheSpire2\default\1\settings.save"
$progressTemplate = Join-Path $repoRoot "out\m0-live\verify-m1_restart-100037\host\appdata\SlayTheSpire2\default\1\modded\profile1\saves\progress.save"

if (-not (Test-Path $netSimExe)) {
    throw "NetSim binary not found at $netSimExe. Build Release first."
}

$stamp = Get-Date -Format "yyyyMMdd_HHmmss"
$runRoot = Join-Path $repoRoot "out\m0-live\m3-b1-baseline-$stamp"
New-Item -ItemType Directory -Path $runRoot -Force | Out-Null
$metricsPath = Join-Path $runRoot "proxy_metrics.json"
$summaryPath = Join-Path $runRoot "b1_summary.json"
$proxyOutLog = Join-Path $runRoot "netsim_stdout.log"
$proxyErrLog = Join-Path $runRoot "netsim_stderr.log"

$activeProcs = @{}
$sw = [System.Diagnostics.Stopwatch]::StartNew()

function Start-Role {
    param(
        [string]$Name,
        [string]$Role,
        [int]$UserId,
        [string]$ExtraArgs,
        [bool]$Headless = $true
    )

    $instDir = Join-Path $runRoot $Name
    $appDir = Join-Path $instDir "appdata"
    $dataDir = Join-Path $instDir "mod-data"
    $ctrlDir = Join-Path $dataDir "control"
    $logDir = Join-Path $dataDir "logs"
    New-Item -ItemType Directory -Path (Join-Path $appDir "SlayTheSpire2\default\$UserId\modded\profile1\saves") -Force | Out-Null
    New-Item -ItemType Directory -Path $ctrlDir -Force | Out-Null
    New-Item -ItemType Directory -Path $logDir -Force | Out-Null
    Copy-Item $settingsTemplate (Join-Path $appDir "SlayTheSpire2\default\$UserId\settings.save") -Force
    Copy-Item $progressTemplate (Join-Path $appDir "SlayTheSpire2\default\$UserId\modded\profile1\saves\progress.save") -Force

    $modeArg = if ($Headless) { "--headless" } else { "--resolution 800x450" }
    $psi = New-Object System.Diagnostics.ProcessStartInfo
    $psi.FileName = $gameExe
    $psi.Arguments = "--force-steam=off $modeArg $ExtraArgs"
    $psi.WorkingDirectory = $gameDir
    $psi.EnvironmentVariables["APPDATA"] = $appDir
    $psi.EnvironmentVariables["LOCALAPPDATA"] = $appDir
    $psi.EnvironmentVariables["BC_M0_DATA_DIR"] = $dataDir
    $psi.UseShellExecute = $false

    $p = [System.Diagnostics.Process]::Start($psi)
    $activeProcs[$Name] = $p
    return [pscustomobject]@{
        Name    = $Name
        Role    = $Role
        UserId  = $UserId
        DataDir = $dataDir
        AppDir  = $appDir
        CmdFile = Join-Path $ctrlDir "$Role.cmd"
        LogDir  = $logDir
        Pid     = $p.Id
    }
}

function Send-Cmd($Inst, [string]$Cmd) {
    for ($attempt = 0; $attempt -lt 10; $attempt++) {
        try {
            Add-Content -Path $Inst.CmdFile -Value $Cmd -Encoding UTF8 -ErrorAction Stop
            return
        }
        catch {
            if ($attempt -eq 9) { throw }
            Start-Sleep -Milliseconds 60
        }
    }
}

function Read-LatestModLog($Inst, [int]$FileIndex = -1) {
    $files = @(Get-ChildItem $Inst.LogDir -Filter "m0_*.log" -ErrorAction SilentlyContinue | Sort-Object CreationTime)
    if ($files.Count -eq 0) { return "" }
    $f = if ($FileIndex -ge 0 -and $FileIndex -lt $files.Count) { $files[$FileIndex] } else { $files[-1] }
    $stream = [IO.File]::Open($f.FullName, 'Open', 'Read', 'ReadWrite')
    $reader = [IO.StreamReader]::new($stream)
    try { return $reader.ReadToEnd() } finally { $reader.Dispose() }
}

function Read-GodotLog($Inst) {
    $f = Join-Path $Inst.AppDir "SlayTheSpire2\logs\godot.log"
    if (-not (Test-Path -LiteralPath $f)) { return "" }
    $stream = [IO.File]::Open($f, 'Open', 'Read', 'ReadWrite')
    $reader = [IO.StreamReader]::new($stream)
    try { return $reader.ReadToEnd() } finally { $reader.Dispose() }
}

function Wait-ModLog($Inst, [string]$Pattern, [int]$TimeoutSec = 45) {
    $deadline = (Get-Date).AddSeconds($TimeoutSec)
    while ((Get-Date) -lt $deadline) {
        if ((Read-LatestModLog $Inst) -match $Pattern) { return $Matches[0] }
        Start-Sleep -Milliseconds 250
    }
    throw "$($Inst.Name) timed out (${TimeoutSec}s) waiting for mod log pattern: $Pattern"
}

function Wait-GodotLog($Inst, [string]$Pattern, [int]$TimeoutSec = 45) {
    $deadline = (Get-Date).AddSeconds($TimeoutSec)
    while ((Get-Date) -lt $deadline) {
        if ((Read-GodotLog $Inst) -match $Pattern) { return $Matches[0] }
        Start-Sleep -Milliseconds 250
    }
    throw "$($Inst.Name) timed out (${TimeoutSec}s) waiting for godot log pattern: $Pattern"
}

function Invoke-Proxy($Method, $Path, $BodyObj = $null) {
    $uri = "http://127.0.0.1:${ControlPort}${Path}"
    if ($null -eq $BodyObj) {
        return Invoke-RestMethod -Method $Method -Uri $uri -TimeoutSec 5
    }
    $json = $BodyObj | ConvertTo-Json -Depth 5
    return Invoke-RestMethod -Method $Method -Uri $uri -ContentType "application/json" -Body $json -TimeoutSec 5
}

$netSimProc = $null
try {
    Write-Host "=== M3-B1 Lossless Proxy Baseline & Single-Seat Blackout Isolation -> $runRoot ==="

    $netSimProc = Start-Process -FilePath $netSimExe `
        -ArgumentList "--host-port=$HostPort --control-port=$ControlPort --seed=$Seed --route=1000:$ProxyPort1 --route=2000:$ProxyPort2 --metrics-out=`"$metricsPath`"" `
        -RedirectStandardOutput $proxyOutLog -RedirectStandardError $proxyErrLog `
        -PassThru -NoNewWindow

    $healthDead = (Get-Date).AddSeconds(10)
    $healthy = $false
    while ((Get-Date) -lt $healthDead) {
        try {
            $h = Invoke-Proxy "GET" "/health"
            if ($h.ok) { $healthy = $true; break }
        }
        catch { Start-Sleep -Milliseconds 150 }
    }
    if (-not $healthy) { throw "NetSim proxy control server did not become healthy." }

    # 1. Start 3-player session: Host (port 33771) + Client1 (via 34101) + Client2 (via 34102)
    $hostInst = Start-Role -Name "host" -Role "host" -UserId 1 -ExtraArgs "--fastmp=host_standard --bc-max-players=4 --bc-role=host"
    Wait-ModLog $hostInst "NCharacterSelectScreen\.Opened" 45 | Out-Null

    $c1 = Start-Role -Name "client1" -Role "client" -UserId 1000 -ExtraArgs "--fastmp=join --clientId=1000 --bc-role=client --bc-enet-port=$ProxyPort1"
    Wait-ModLog $c1 "NCharacterSelectScreen\.Opened" 45 | Out-Null

    $c2 = Start-Role -Name "client2" -Role "client" -UserId 2000 -ExtraArgs "--fastmp=join --clientId=2000 --bc-role=client --bc-enet-port=$ProxyPort2"
    Wait-ModLog $c2 "NCharacterSelectScreen\.Opened" 45 | Out-Null

    # Confirm both clients logged proxy route override and bookmark ports matching ProxyPort1/2
    Wait-ModLog $c1 "Client\.ENetRouteSelected netId=1000 port=$ProxyPort1 forced=True" 15 | Out-Null
    Wait-ModLog $c2 "Client\.ENetRouteSelected netId=2000 port=$ProxyPort2 forced=True" 15 | Out-Null

    Send-Cmd $hostInst "lobby_seed M3B1SEED"
    Send-Cmd $hostInst "lobby_ready IRONCLAD"
    Send-Cmd $c1 "lobby_ready SILENT"
    Send-Cmd $c2 "lobby_ready DEFECT"

    $allInsts = @($hostInst, $c1, $c2)
    $mapDead = (Get-Date).AddSeconds(50)
    $allMap = $false
    while ((Get-Date) -lt $mapDead) {
        foreach ($inst in $allInsts) { Send-Cmd $inst "dump_lobby" }
        Start-Sleep -Milliseconds 700
        $ready = 0
        foreach ($inst in $allInsts) {
            if ((Read-LatestModLog $inst) -match "Run\.Roster count=3 room=(Map|Monster|Combat)") { $ready++ }
        }
        if ($ready -eq 3) { $allMap = $true; break }
    }
    if (-not $allMap) { throw "Not all 3 seats entered Map." }

    $combatDead = (Get-Date).AddSeconds(40)
    $inCombat = $false
    while ((Get-Date) -lt $combatDead) {
        foreach ($inst in $allInsts) {
            if ((Read-LatestModLog $inst) -notmatch "Control\.MapVoted") { Send-Cmd $inst "map_pick_combat" }
        }
        Start-Sleep -Seconds 1
        Send-Cmd $hostInst "dump_lobby"
        Start-Sleep -Milliseconds 300
        if ((Read-LatestModLog $hostInst) -match "Run\.Roster count=3 room=(Monster|Combat)") { $inCombat = $true; break }
    }
    if (-not $inCombat) { throw "Did not reach first combat." }

    Wait-GodotLog $c1 "After player turn start action:\s+id: 0" 35 | Out-Null
    Wait-GodotLog $c2 "After player turn start action:\s+id: 0" 35 | Out-Null
    Start-Sleep -Seconds 3 # allow NetQualityTracker lossless ping sample

    # Record lossless baseline telemetry
    $losslessStats = Invoke-Proxy "GET" "/stats"
    $r1Lossless = $losslessStats.routes | Where-Object { $_.routeId -eq "1000" }
    $r2Lossless = $losslessStats.routes | Where-Object { $_.routeId -eq "2000" }
    if ($r1Lossless.clientToHostStats.packetsForwarded -le 0 -or $r2Lossless.clientToHostStats.packetsForwarded -le 0) {
        throw "Expected non-zero lossless proxy traffic on both routes!"
    }
    Write-Host ("Lossless Baseline OK: route1000 c2hFwd={0} h2cFwd={1}; route2000 c2hFwd={2} h2cFwd={3}" -f `
        $r1Lossless.clientToHostStats.packetsForwarded, $r1Lossless.hostToClientStats.packetsForwarded, `
        $r2Lossless.clientToHostStats.packetsForwarded, $r2Lossless.hostToClientStats.packetsForwarded)

    # 2. Blackout route 1000 indefinitely until ENet disconnect & pause barrier engage; verify route 2000 stays live!
    $blackoutStartMs = [Math]::Round($sw.Elapsed.TotalMilliseconds, 2)
    $r2BeforeBlackout = $r2Lossless.clientToHostStats.packetsForwarded
    Invoke-Proxy "POST" "/blackout" @{ routeId = "1000"; direction = "both"; durationMs = 0; reason = "B1SingleSeatDisconnect" } | Out-Null
    Write-Host "Triggered blackout on route 1000 only at t=${blackoutStartMs}ms; waiting for ENet disconnect..."

    Wait-ModLog $hostInst "HostPauseBarrier\.Engaged playerId=1000" 60 | Out-Null
    Wait-ModLog $c1 "Client\.AutoReconnectScheduled attempt=1" 60 | Out-Null

    # While route 1000 is blocked, verify route 2000 is STILL connected & forwarding traffic cleanly!
    Send-Cmd $c2 "add_card_fixture ZAP"
    Wait-ModLog $c2 "Control\.AddCardFixture entry=ZAP" 15 | Out-Null
    Start-Sleep -Milliseconds 600
    $midStats = Invoke-Proxy "GET" "/stats"
    $r1Mid = $midStats.routes | Where-Object { $_.routeId -eq "1000" }
    $r2Mid = $midStats.routes | Where-Object { $_.routeId -eq "2000" }
    if ($r1Mid.clientToHostStats.packetsDroppedBlackout -le 0) {
        throw "Expected route 1000 to record blackout drops!"
    }
    if ($r2Mid.clientToHostStats.packetsForwarded -le $r2BeforeBlackout -or $r2Mid.clientToHostStats.packetsDroppedBlackout -ne 0) {
        throw "Route 2000 failed isolation check during route 1000 blackout!"
    }
    if ((Read-LatestModLog $hostInst) -match "HostPauseBarrier\.Engaged playerId=2000") {
        throw "Route 2000 erroneously triggered pause barrier!"
    }
    Write-Host ("Isolation Check OK: route1000 droppedBlackout={0}, route2000 c2hFwd grew {1}->{2} with 0 drops!" -f `
        $r1Mid.clientToHostStats.packetsDroppedBlackout, $r2BeforeBlackout, $r2Mid.clientToHostStats.packetsForwarded)

    # 3. Restore route 1000 -> measure monotonic recovery -> confirm auto-rejoin uses ProxyPort1 (34101) & completes next action!
    $preRecoverFwd = $r1Mid.clientToHostStats.packetsForwarded
    $networkRecoverMs = [Math]::Round($sw.Elapsed.TotalMilliseconds, 2)
    Invoke-Proxy "POST" "/blackout" @{ routeId = "1000"; direction = "clear"; durationMs = 0; reason = "B1Restore" } | Out-Null
    Write-Host "Restored route 1000 bidirectional link at t=${networkRecoverMs}ms; waiting for automatic rejoin via proxy..."

    Wait-ModLog $hostInst "Host\.SeatClaimVerified sender=1000" 30 | Out-Null
    Wait-ModLog $c1 "Client\.RecoveryReady netId=1000" 30 | Out-Null
    Wait-ModLog $hostInst "HostPauseBarrier\.Released combatPaused=False execPaused=False" 30 | Out-Null
    $barrierReleasedMs = [Math]::Round($sw.Elapsed.TotalMilliseconds, 2)

    # Verify auto-reconnect used ProxyPort1 (34101) and NEVER 33771!
    $c1Text = Read-LatestModLog $c1
    $autoStarts = @($c1Text -split "`r?`n" | Where-Object { $_ -match "Client\.JoinStart source=AutoBackoff#" })
    if ($autoStarts.Count -eq 0) {
        throw "Expected automatic AutoBackoff reconnect log entry on client1!"
    }
    foreach ($line in $autoStarts) {
        if ($line -notmatch "port=$ProxyPort1") {
            throw "INVALID TEST: Auto-reconnect bypassed proxy port ${ProxyPort1}: $line"
        }
    }

    # Immediately execute next legal action across all 3 seats -> verify Round 2 progression & byte-for-byte parity
    Send-Cmd $c1 "end_turn"
    Send-Cmd $hostInst "end_turn"
    Send-Cmd $c2 "end_turn"
    Wait-ModLog $c1 "Client\.ReceivedActionAck[^\r\n]*status=Accepted" 20 | Out-Null
    $nextAckMs = [Math]::Round($sw.Elapsed.TotalMilliseconds, 2)

    foreach ($inst in $allInsts) {
        Wait-GodotLog $inst "After player turn start action:\s+id: [1-9]\d*" 30 | Out-Null
    }
    Start-Sleep -Milliseconds 500
    foreach ($inst in $allInsts) { Send-Cmd $inst "dump_state 1000" }
    Start-Sleep -Milliseconds 600

    $hR2 = (((Read-LatestModLog $hostInst) -split "`r?`n" | Where-Object { $_ -match "Snapshot\[ManualDump\][^\r\n]*focus=1000[^\r\n]*round=2 side=Player" } | Select-Object -Last 1) -replace "^.* round=", "round=").Trim()
    $c1R2 = (((Read-LatestModLog $c1) -split "`r?`n" | Where-Object { $_ -match "Snapshot\[ManualDump\][^\r\n]*focus=1000[^\r\n]*round=2 side=Player" } | Select-Object -Last 1) -replace "^.* round=", "round=").Trim()
    if (-not $hR2 -or $hR2 -ne $c1R2) {
        throw "Round 2 P(1000) parity mismatch:`nHOST: $hR2`nC1: $c1R2"
    }

    $finalStats = Invoke-Proxy "POST" "/shutdown" $null
    $r1Final = $finalStats.routes | Where-Object { $_.routeId -eq "1000" }
    if ($r1Final.clientToHostStats.packetsForwarded -le $preRecoverFwd -or $r1Final.activeClientSockets -lt 2) {
        throw "Expected route 1000 to show recovered proxy traffic and multiple client sockets (initial + reconnect)!"
    }

    $allGodot = Get-ChildItem $runRoot -Recurse -Filter "*godot.log"
    $divHits = @($allGodot | Select-String -Pattern "StateDivergence") + @(Get-ChildItem $runRoot -Recurse -Filter "m0_*.log" | Select-String -Pattern "StateDivergence")
    $modErrors = @($allGodot | Select-String -Pattern "\[ERROR\]")
    $expectedBlackoutErrors = @($modErrors | Where-Object { $_.Line -match "\[ENetClient\] Connection timed out!|Received connection failed exception while joining game" })
    $unexpectedModErrors = @($modErrors | Where-Object { $_.Line -notmatch "\[ENetClient\] Connection timed out!|Received connection failed exception while joining game" })
    $nativeErrors = @($allGodot | Select-String -Pattern "^\s*ERROR:")
    if ($divHits.Count -gt 0 -or $unexpectedModErrors.Count -gt 0) {
        throw "Found unexpected StateDivergence=$($divHits.Count) or UnexpectedModErrors=$($unexpectedModErrors.Count)"
    }

    $losslessPings = @(
        ($allGodot | Select-String -Pattern "Ping:\s*([0-9]+(?:\.[0-9]+)?)") |
            ForEach-Object { [double]$_.Matches[0].Groups[1].Value }
    )

    $summary = [pscustomobject]@{
        Seed = $Seed
        ProxyPort1 = $ProxyPort1
        ProxyPort2 = $ProxyPort2
        BlackoutStartMs = $blackoutStartMs
        NetworkRecoverMs = $networkRecoverMs
        BarrierReleasedMs = $barrierReleasedMs
        NextActionAckMs = $nextAckMs
        RecoveryDurationMs = [Math]::Round($nextAckMs - $networkRecoverMs, 2)
        LosslessPingCount = $losslessPings.Count
        LosslessPingMeanMs = if ($losslessPings.Count -gt 0) { [Math]::Round(($losslessPings | Measure-Object -Average).Average, 2) } else { 0 }
        Route1000ActiveSockets = $r1Final.activeClientSockets
        Route1000PacketsForwarded = $r1Final.clientToHostStats.packetsForwarded
        Route1000PacketsDroppedBlackout = $r1Final.clientToHostStats.packetsDroppedBlackout
        Route2000PacketsForwarded = ($finalStats.routes | Where-Object { $_.routeId -eq "2000" }).clientToHostStats.packetsForwarded
        Route2000PacketsDroppedBlackout = ($finalStats.routes | Where-Object { $_.routeId -eq "2000" }).clientToHostStats.packetsDroppedBlackout
        StateDivergence = $divHits.Count
        ExpectedBlackoutTimeoutErrors = $expectedBlackoutErrors.Count
        UnexpectedModErrors = $unexpectedModErrors.Count
        NativeGodotErrorLines = $nativeErrors.Count
    }
    $summary | ConvertTo-Json -Depth 5 | Set-Content -Path $summaryPath -Encoding UTF8

    Write-Host ("M3-B1 PASSED! RecoverMs={0}ms LosslessMeanPing={1}ms Route1000Sockets={2} Div=0 ExpectedTimeoutErr={3} UnexpectedErr=0 NativeErrors={4}" -f `
        $summary.RecoveryDurationMs, $summary.LosslessPingMeanMs, $summary.Route1000ActiveSockets, $summary.ExpectedBlackoutTimeoutErrors, $summary.NativeGodotErrorLines)
}
finally {
    foreach ($k in @($activeProcs.Keys)) {
        try {
            if ($activeProcs[$k] -and -not $activeProcs[$k].HasExited) {
                $activeProcs[$k].Kill()
                $activeProcs[$k].WaitForExit()
            }
        } catch {}
    }
    if ($netSimProc -and -not $netSimProc.HasExited) {
        try {
            $netSimProc.Kill()
            $netSimProc.WaitForExit()
        } catch {}
    }
}
