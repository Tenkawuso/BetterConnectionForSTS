param(
    [int]$Seed = 20261203,
    [int]$ControlPort = 34910,
    [int]$HostPort = 33771,
    [int]$ProxyPort1 = 34111
)

$ErrorActionPreference = "Stop"
$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot "..\..")).Path
$gameDir = Join-Path $repoRoot "out\m0-live\game"
$gameExe = Join-Path $gameDir "SlayTheSpire2.exe"
$netSimExe = Join-Path $repoRoot "tests\BetterConnection.M3.NetSim\bin\Release\net8.0\BetterConnection.M3.NetSim.exe"
$settingsTemplate = Join-Path $repoRoot "out\m0-live\verify-m1_restart-100037\host\appdata\SlayTheSpire2\default\1\settings.save"
$progressTemplate = Join-Path $repoRoot "out\m0-live\verify-m1_restart-100037\host\appdata\SlayTheSpire2\default\1\modded\profile1\saves\progress.save"

$stamp = Get-Date -Format "yyyyMMdd_HHmmss"
$runRoot = Join-Path $repoRoot "out\m0-live\m3-b2-explore-$stamp"
New-Item -ItemType Directory -Path $runRoot -Force | Out-Null
$metricsPath = Join-Path $runRoot "proxy_metrics.json"
$reportPath = Join-Path $runRoot "explore_report.json"

$activeProcs = @{}
$sw = [System.Diagnostics.Stopwatch]::StartNew()

function Start-Role {
    param([string]$Name, [string]$Role, [int]$UserId, [string]$ExtraArgs)
    $instDir = Join-Path $runRoot $Name
    $appDir = Join-Path $instDir "appdata"
    $dataDir = Join-Path $instDir "mod-data"
    $ctrlDir = Join-Path $dataDir "control"
    $logDir = Join-Path $dataDir "logs"
    New-Item -ItemType Directory -Path (Join-Path $appDir "SlayTheSpire2\default\$UserId\modded\profile1\saves") -Force | Out-Null
    New-Item -ItemType Directory -Path $ctrlDir,$logDir -Force | Out-Null
    Copy-Item $settingsTemplate (Join-Path $appDir "SlayTheSpire2\default\$UserId\settings.save") -Force
    Copy-Item $progressTemplate (Join-Path $appDir "SlayTheSpire2\default\$UserId\modded\profile1\saves\progress.save") -Force

    $psi = New-Object System.Diagnostics.ProcessStartInfo
    $psi.FileName = $gameExe
    $psi.Arguments = "--force-steam=off --headless $ExtraArgs"
    $psi.WorkingDirectory = $gameDir
    $psi.EnvironmentVariables["APPDATA"] = $appDir
    $psi.EnvironmentVariables["LOCALAPPDATA"] = $appDir
    $psi.EnvironmentVariables["BC_M0_DATA_DIR"] = $dataDir
    $psi.UseShellExecute = $false
    $p = [System.Diagnostics.Process]::Start($psi)
    $activeProcs[$Name] = $p
    return [pscustomobject]@{
        Name = $Name; Role = $Role; UserId = $UserId
        DataDir = $dataDir; AppDir = $appDir
        CmdFile = Join-Path $ctrlDir "$Role.cmd"; LogDir = $logDir; Pid = $p.Id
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

function Read-ModLines($Inst) {
    $files = @(Get-ChildItem $Inst.LogDir -Filter "m0_*.log" -ErrorAction SilentlyContinue | Sort-Object CreationTime)
    if ($files.Count -eq 0) { return @() }
    $stream = [IO.File]::Open($files[-1].FullName, 'Open', 'Read', 'ReadWrite')
    $reader = [IO.StreamReader]::new($stream)
    try { return ($reader.ReadToEnd() -split "`r?`n") } finally { $reader.Dispose() }
}

function Read-GodotText($Inst) {
    $f = Join-Path $Inst.AppDir "SlayTheSpire2\logs\godot.log"
    if (-not (Test-Path -LiteralPath $f)) { return "" }
    $stream = [IO.File]::Open($f, 'Open', 'Read', 'ReadWrite')
    $reader = [IO.StreamReader]::new($stream)
    try { return $reader.ReadToEnd() } finally { $reader.Dispose() }
}

function Wait-ModLineFrom($Inst, [string]$Pattern, [int]$FromLine, [int]$TimeoutSec = 45) {
    $deadline = (Get-Date).AddSeconds($TimeoutSec)
    while ((Get-Date) -lt $deadline) {
        $lines = Read-ModLines $Inst
        for ($i = $FromLine; $i -lt $lines.Count; $i++) {
            if ($lines[$i] -match $Pattern) {
                return [pscustomobject]@{ Line = $lines[$i]; Index = $i; TimeMs = [Math]::Round($sw.Elapsed.TotalMilliseconds, 2) }
            }
        }
        Start-Sleep -Milliseconds 100
    }
    throw "$($Inst.Name) timed out (${TimeoutSec}s) waiting for '$Pattern' from line $FromLine"
}

function Invoke-Proxy($Method, $Path, $BodyObj = $null) {
    $uri = "http://127.0.0.1:${ControlPort}${Path}"
    if ($null -eq $BodyObj) { return Invoke-RestMethod -Method $Method -Uri $uri -TimeoutSec 5 }
    return Invoke-RestMethod -Method $Method -Uri $uri -ContentType "application/json" -Body ($BodyObj | ConvertTo-Json -Depth 5) -TimeoutSec 5
}

$netSimProc = $null
try {
    Write-Host "=== M3-B2 Exploratory Baseline & Calibration -> $runRoot ==="
    $netSimProc = Start-Process -FilePath $netSimExe `
        -ArgumentList "--host-port=$HostPort --control-port=$ControlPort --seed=$Seed --route=1000:$ProxyPort1 --metrics-out=`"$metricsPath`"" `
        -PassThru -NoNewWindow

    $dead = (Get-Date).AddSeconds(10)
    while ((Get-Date) -lt $dead) {
        try { if ((Invoke-Proxy "GET" "/health").ok) { break } } catch { Start-Sleep -Milliseconds 150 }
    }

    $hostInst = Start-Role -Name "host" -Role "host" -UserId 1 -ExtraArgs "--fastmp=host_standard --bc-max-players=4 --bc-role=host"
    Wait-ModLineFrom $hostInst "NCharacterSelectScreen\.Opened" 0 45 | Out-Null

    $c1 = Start-Role -Name "client1" -Role "client" -UserId 1000 -ExtraArgs "--fastmp=join --clientId=1000 --bc-role=client --bc-enet-port=$ProxyPort1"
    Wait-ModLineFrom $c1 "NCharacterSelectScreen\.Opened" 0 45 | Out-Null

    Send-Cmd $hostInst "lobby_seed M3B2EXPLORE"
    Send-Cmd $hostInst "lobby_ready IRONCLAD"
    Send-Cmd $c1 "lobby_ready SILENT"

    # Wait Map then vote Monster
    for ($k = 0; $k -lt 40; $k++) {
        Send-Cmd $hostInst "dump_lobby"; Send-Cmd $c1 "dump_lobby"
        Start-Sleep -Milliseconds 600
        if (((Read-ModLines $hostInst) -join "`n") -match "Run\.Roster count=2 room=Map" -and
            ((Read-ModLines $c1) -join "`n") -match "Run\.Roster count=2 room=Map") { break }
    }
    Send-Cmd $hostInst "map_pick_next"; Send-Cmd $c1 "map_pick_next"
    Wait-ModLineFrom $c1 "Control\.MapNextVoted" 0 15 | Out-Null
    while ((Read-GodotText $c1) -notmatch "After player turn start action:\s+id: 0") { Start-Sleep -Milliseconds 300 }

    $lightBasePerDir = 65
    $heavyBasePerDir = 136

    # 1. Calibrate Light RTT (~150ms => +65ms/dir +-50ms jitter, 1% loss) for 25s
    Invoke-Proxy "POST" "/fault" @{
        routeId = "1000"
        clientToHost = @{ baseDelayMs = $lightBasePerDir; jitterMs = 50; lossRate = 0.01 }
        hostToClient = @{ baseDelayMs = $lightBasePerDir; jitterMs = 50; lossRate = 0.01 }
    } | Out-Null
    $gPreLight = (Read-GodotText $hostInst).Length
    Start-Sleep -Seconds 25
    $lightText = (Read-GodotText $hostInst).Substring($gPreLight)
    $lightPings = @([regex]::Matches($lightText, "1000 - Ping:\s*([0-9]+(?:\.[0-9]+)?)") | ForEach-Object { [double]$_.Groups[1].Value })

    # 2. Calibrate Heavy RTT (~300ms => +136ms/dir +-50ms jitter, 3% loss) for 25s
    Invoke-Proxy "POST" "/fault" @{
        routeId = "1000"
        clientToHost = @{ baseDelayMs = $heavyBasePerDir; jitterMs = 50; lossRate = 0.03 }
        hostToClient = @{ baseDelayMs = $heavyBasePerDir; jitterMs = 50; lossRate = 0.03 }
    } | Out-Null
    $gPreHeavy = (Read-GodotText $hostInst).Length
    Start-Sleep -Seconds 25
    $heavyText = (Read-GodotText $hostInst).Substring($gPreHeavy)
    $heavyPings = @([regex]::Matches($heavyText, "1000 - Ping:\s*([0-9]+(?:\.[0-9]+)?)") | ForEach-Object { [double]$_.Groups[1].Value })

    # Reset lossless before blackout experiments
    Invoke-Proxy "POST" "/fault" @{
        routeId = "1000"
        clientToHost = @{ baseDelayMs = 0; jitterMs = 0; lossRate = 0.0 }
        hostToClient = @{ baseDelayMs = 0; jitterMs = 0; lossRate = 0.0 }
    } | Out-Null
    Start-Sleep -Seconds 2

    # 3. 3-second short blackout while playing SURVIVOR (discard selection)
    $hLine3 = (Read-ModLines $hostInst).Count
    $cLine3 = (Read-ModLines $c1).Count
    Send-Cmd $c1 "play_card SURVIVOR"
    Wait-ModLineFrom $c1 "Client\.ReceivedActionAck" $cLine3 15 | Out-Null
    Invoke-Proxy "POST" "/blackout" @{ routeId = "1000"; direction = "both"; durationMs = 3000; reason = "Explore3sBlackout" } | Out-Null
    Start-Sleep -Milliseconds 3400
    $cAfter3 = (Read-ModLines $c1)[$cLine3..((Read-ModLines $c1).Count - 1)]
    $disconnectedDuring3s = @($cAfter3 | Where-Object { $_ -match "Client\.TransportDisconnected" }).Count -gt 0
    Send-Cmd $c1 "select_hand_card 0"
    $ack3 = Wait-ModLineFrom $c1 "Client\.ReceivedActionAck" ($cLine3 + 1) 15
    Write-Host ("3s Blackout: disconnected={0}, choiceCompletedAt={1}ms" -f $disconnectedDuring3s, $ack3.TimeMs)

    # 4. Run 3 exploratory 15s-blackout & 1 exploratory 60s-blackout recovery trials measuring 5 stages!
    $trials = @()
    foreach ($durSec in @(15, 15, 15, 60)) {
        $t = $trials.Count + 1
        # Ensure we are on active player turn in combat (advance round if needed)
        for ($adv = 0; $adv -lt 8; $adv++) {
            $pgLine = (Read-ModLines $c1).Count
            Send-Cmd $c1 "dump_run_progress"
            $pgEv = Wait-ModLineFrom $c1 "Run\.Progress" $pgLine 10
            if ($pgEv.Line -match "inCombat=True side=Player endTurn=False") { break }
            Send-Cmd $hostInst "advance_step"; Send-Cmd $c1 "advance_step"
            Start-Sleep -Milliseconds 700
        }

        $hIdx = (Read-ModLines $hostInst).Count
        $cIdx = (Read-ModLines $c1).Count
        $t0 = [Math]::Round($sw.Elapsed.TotalMilliseconds, 2)
        Invoke-Proxy "POST" "/blackout" @{ routeId = "1000"; direction = "both"; durationMs = ($durSec * 1000); reason = "Explore${durSec}s_$t" } | Out-Null
        Start-Sleep -Milliseconds 250
        # Active user action during blackout triggers native ENet retransmit timeout when unacked
        Send-Cmd $c1 "advance_step"

        # Wait up to durSec + 2s to see if blackout triggers native disconnect; if not, keep result and force reproducible disconnect
        $discEv = $null
        $waitDead = (Get-Date).AddSeconds($durSec - 1)
        while ((Get-Date) -lt $waitDead) {
            $lines = Read-ModLines $c1
            for ($i = $cIdx; $i -lt $lines.Count; $i++) {
                if ($lines[$i] -match "Client\.TransportDisconnected") {
                    $discEv = [pscustomobject]@{ Line = $lines[$i]; Index = $i; TimeMs = [Math]::Round($sw.Elapsed.TotalMilliseconds, 2) }
                    break
                }
            }
            if ($discEv -ne $null) { break }
            Start-Sleep -Milliseconds 150
        }

        $naturalDisconnect = ($discEv -ne $null)
        if (-not $naturalDisconnect) {
            Write-Host "Trial $t (${durSec}s): ENet survived silently; keeping result & adding reproducible disconnect..."
            Send-Cmd $c1 "auto_reconnect off"
            Start-Sleep -Milliseconds 200
            Invoke-Proxy "POST" "/blackout" @{ routeId = "1000"; direction = "both"; durationMs = ($durSec * 1000); reason = "Repro${durSec}s_$t" } | Out-Null
            Send-Cmd $c1 "auto_reconnect on"
            Send-Cmd $c1 "disconnect"
            $discEv = Wait-ModLineFrom $c1 "Client\.TransportDisconnected" $cIdx 15
            $t0 = [Math]::Round($sw.Elapsed.TotalMilliseconds, 2)
        }

        Wait-ModLineFrom $hostInst "HostPauseBarrier\.Engaged playerId=1000" $hIdx 35 | Out-Null

        # Wait until timed blackout naturally expires
        while ((($sw.Elapsed.TotalMilliseconds) - $t0) -lt ($durSec * 1000 + 100)) { Start-Sleep -Milliseconds 50 }
        $tRecover = $t0 + ($durSec * 1000.0)

        $claimEv = Wait-ModLineFrom $hostInst "Host\.SeatClaimVerified sender=1000" $hIdx 45
        $syncEv = Wait-ModLineFrom $c1 "Client\.ReceivedRejoinSync" $cIdx 25
        $readyEv = Wait-ModLineFrom $c1 "Client\.RecoveryReady" $cIdx 25
        $relEv = Wait-ModLineFrom $hostInst "HostPauseBarrier\.Released" $hIdx 25

        $cSlice = (Read-ModLines $c1)[$cIdx..((Read-ModLines $c1).Count - 1)]
        $joinLines = @($cSlice | Where-Object { $_ -match "Client\.JoinStart" })
        $skippedLines = @($cSlice | Where-Object { $_ -match "Client\.JoinSkippedInFlight" })

        $ackBase = (Read-ModLines $c1).Count
        Send-Cmd $c1 "advance_step"
        $ackEv = Wait-ModLineFrom $c1 "Client\.ReceivedActionAck" $ackBase 20
        $totalAfterRecoverMs = [Math]::Round($ackEv.TimeMs - $tRecover, 2)

        $trials += [pscustomobject]@{
            Trial = $t
            BlackoutSec = $durSec
            NaturalDisconnect = $naturalDisconnect
            DetectDelayMs = [Math]::Round($discEv.TimeMs - $t0, 2)
            SeatClaimAfterRecoverMs = [Math]::Round($claimEv.TimeMs - $tRecover, 2)
            RejoinSyncAfterRecoverMs = [Math]::Round($syncEv.TimeMs - $tRecover, 2)
            HydrationReadyAfterRecoverMs = [Math]::Round($readyEv.TimeMs - $tRecover, 2)
            BarrierReleasedAfterRecoverMs = [Math]::Round($relEv.TimeMs - $tRecover, 2)
            NextActionAckAfterRecoverMs = $totalAfterRecoverMs
            PassedUnder15s = ($totalAfterRecoverMs -le 15000.0)
            JoinStartCount = $joinLines.Count
            SkippedInFlightCount = $skippedLines.Count
            JoinLines = $joinLines
        }
        Write-Host ("Trial {0} ({1}s nat={2}): Detect={3}ms Claim={4}ms Ready={5}ms Rel={6}ms Ack={7}ms Pass15s={8} Skipped={9}" -f `
            $t, $durSec, $naturalDisconnect, $trials[-1].DetectDelayMs, $trials[-1].SeatClaimAfterRecoverMs, `
            $trials[-1].HydrationReadyAfterRecoverMs, $trials[-1].BarrierReleasedAfterRecoverMs, `
            $totalAfterRecoverMs, $trials[-1].PassedUnder15s, $trials[-1].SkippedInFlightCount)
    }

    Invoke-Proxy "POST" "/shutdown" | Out-Null
    $report = [pscustomobject]@{
        Seed = $Seed
        LightCalibration = [pscustomobject]@{ BaseDelayPerDirMs = $lightBasePerDir; JitterMs = 50; LossRate = 0.01; SampleCount = $lightPings.Count; MeanPingMs = if ($lightPings.Count -gt 0) { [Math]::Round(($lightPings | Measure-Object -Average).Average, 2) } else { 0 }; Pings = $lightPings }
        HeavyCalibration = [pscustomobject]@{ BaseDelayPerDirMs = $heavyBasePerDir; JitterMs = 50; LossRate = 0.03; SampleCount = $heavyPings.Count; MeanPingMs = if ($heavyPings.Count -gt 0) { [Math]::Round(($heavyPings | Measure-Object -Average).Average, 2) } else { 0 }; Pings = $heavyPings }
        ShortBlackout3s = [pscustomobject]@{ Disconnected = $disconnectedDuring3s; Classification = if ($disconnectedDuring3s) { "DisconnectReconnect" } else { "FluctuationRecovery" } }
        Trials15s = $trials
    }
    $report | ConvertTo-Json -Depth 6 | Set-Content -Path $reportPath -Encoding UTF8
    Write-Host "M3-B2 Exploratory Baseline complete -> $reportPath"
}
finally {
    foreach ($k in @($activeProcs.Keys)) {
        try { if ($activeProcs[$k] -and -not $activeProcs[$k].HasExited) { $activeProcs[$k].Kill(); $activeProcs[$k].WaitForExit() } } catch {}
    }
    if ($netSimProc -and -not $netSimProc.HasExited) {
        try { $netSimProc.Kill(); $netSimProc.WaitForExit() } catch {}
    }
}
