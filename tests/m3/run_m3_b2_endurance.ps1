param(
    [ValidateSet("All", "Light", "Heavy")]
    [string]$Tier = "All",
    [double]$Minutes = 30.0,
    [double]$IdleAfterSeconds = 15.0,
    [double]$StallTimeoutSeconds = 120.0,
    [int]$Seed = 20261205,
    [int]$ControlPort = 34930,
    [int]$HostPort = 33771,
    [int]$BaseProxyPort = 34300,
    [string]$GameDir = ""
)

$ErrorActionPreference = "Stop"
. (Join-Path $PSScriptRoot "m3_acceptance_checks.ps1")
if ($Minutes -le 0 -or $IdleAfterSeconds -le 0 -or $StallTimeoutSeconds -lt $IdleAfterSeconds) {
    throw "Minutes and IdleAfterSeconds must be positive, and StallTimeoutSeconds must be at least IdleAfterSeconds."
}
$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot "..\..")).Path
if ([string]::IsNullOrWhiteSpace($GameDir)) {
    $GameDir = Join-Path $repoRoot "out\m0-live\game"
}
$gameExe = Join-Path $GameDir "SlayTheSpire2.exe"
$netSimExe = Join-Path $repoRoot "tests\BetterConnection.M3.NetSim\bin\Release\net8.0\BetterConnection.M3.NetSim.exe"
$settingsTemplate = Join-Path $repoRoot "out\m0-live\verify-m1_restart-100037\host\appdata\SlayTheSpire2\default\1\settings.save"
$progressTemplate = Join-Path $repoRoot "out\m0-live\verify-m1_restart-100037\host\appdata\SlayTheSpire2\default\1\modded\profile1\saves\progress.save"

$stamp = Get-Date -Format "yyyyMMdd_HHmmss"
$runRoot = Join-Path $repoRoot "out\m0-live\m3-b2-endurance-$Tier-$stamp"
New-Item -ItemType Directory -Path $runRoot -Force | Out-Null

function Start-Role {
    param([string]$SubDir, [string]$Name, [string]$Role, [int]$UserId, [string]$ExtraArgs, [hashtable]$Procs)
    $instDir = Join-Path $SubDir $Name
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
    $psi.WorkingDirectory = $GameDir
    $psi.EnvironmentVariables["APPDATA"] = $appDir
    $psi.EnvironmentVariables["LOCALAPPDATA"] = $appDir
    $psi.EnvironmentVariables["BC_M0_DATA_DIR"] = $dataDir
    $psi.UseShellExecute = $false
    $p = [System.Diagnostics.Process]::Start($psi)
    $Procs[$Name] = $p
    return [pscustomobject]@{
        Name = $Name; Role = $Role; UserId = $UserId
        DataDir = $dataDir; AppDir = $appDir
        CmdFile = Join-Path $ctrlDir "$Role.cmd"; LogDir = $logDir; Pid = $p.Id
    }
}

function Send-Cmd($Inst, [string]$Cmd) {
    $utf8NoBom = [System.Text.UTF8Encoding]::new($false)
    for ($attempt = 0; $attempt -lt 20; $attempt++) {
        try {
            [System.IO.File]::AppendAllText($Inst.CmdFile, "$Cmd`n", $utf8NoBom)
            return
        }
        catch {
            if ($attempt -eq 19) { return }
            Start-Sleep -Milliseconds 40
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
                return [pscustomobject]@{ Line = $lines[$i]; Index = $i }
            }
        }
        Start-Sleep -Milliseconds 120
    }
    throw "$($Inst.Name) timed out (${TimeoutSec}s) waiting for '$Pattern'"
}

function Invoke-Proxy($Method, $Path, $BodyObj = $null) {
    $uri = "http://127.0.0.1:${ControlPort}${Path}"
    if ($null -eq $BodyObj) { return Invoke-RestMethod -Method $Method -Uri $uri -TimeoutSec 5 }
    return Invoke-RestMethod -Method $Method -Uri $uri -ContentType "application/json" -Body ($BodyObj | ConvertTo-Json -Depth 5) -TimeoutSec 5
}

function Get-LastProgressLine($Inst) {
    $lines = Read-ModLines $Inst
    for ($i = $lines.Count - 1; $i -ge 0; $i--) {
        if ($lines[$i] -match "Run\.Progress\s+(.+)$") {
            return $Matches[1]
        }
    }
    return ""
}

function Get-Percentile($SortedValues, [double]$Pct) {
    if ($SortedValues.Count -eq 0) { return 0.0 }
    $idx = [int][Math]::Floor(($SortedValues.Count - 1) * $Pct)
    return [Math]::Round([double]$SortedValues[$idx], 2)
}

function Run-Endurance-Tier {
    param(
        [string]$TierName,
        [int]$PlayerCount,
        [int]$BaseDelayPerDirMs,
        [int]$JitterMs,
        [double]$LossRate,
        [double]$TargetMinutes
    )

    $tierDir = Join-Path $runRoot $TierName
    New-Item -ItemType Directory -Path $tierDir -Force | Out-Null
    $targetActiveSec = $TargetMinutes * 60.0
    $accumulatedActiveSec = 0.0
    $segment = 0
    $segmentReports = @()
    $chars = @("SILENT", "IRONCLAD", "DEFECT", "SILENT", "IRONCLAD", "DEFECT", "SILENT")

    $allNativePings = @()
    $totalDisconnects = 0
    $totalAutoRecoveries = 0
    $totalActionEnqueued = 0
    $totalActionAck = 0
    $totalDuplicateBlocked = 0
    $totalRoomMoves = 0
    $totalRewardEvents = 0
    $longestStallSec = 0.0
    $stallIntervals = @()
    $failedOnStall = $false
    $finalParities = @()
    $modErrors = 0
    $stateDivergence = 0
    $nativeGodotErrors = 0

    Write-Host ("=== Starting Endurance Tier={0}: {1}p base={2}+-{3}ms/dir loss={4} target={5}m ===" -f `
        $TierName, $PlayerCount, $BaseDelayPerDirMs, $JitterMs, $LossRate, $TargetMinutes)

    while ($accumulatedActiveSec -lt $targetActiveSec -and -not $failedOnStall) {
        $segment++
        $segDir = Join-Path $tierDir ("seg_{0}" -f $segment)
        New-Item -ItemType Directory -Path $segDir -Force | Out-Null
        $metricsPath = Join-Path $segDir "proxy_metrics.json"
        $procs = @{}
        $netSimProc = $null
        $segSeed = $Seed + $segment

        try {
            $routes = @()
            for ($i = 1; $i -lt $PlayerCount; $i++) {
                $uid = $i * 1000
                $pp = $BaseProxyPort + $i
                $routes += "--route=${uid}:${pp}"
            }
            $netSimProc = Start-Process -FilePath $netSimExe `
                -ArgumentList "--host-port=$HostPort --control-port=$ControlPort --seed=$segSeed $($routes -join ' ') --metrics-out=`"$metricsPath`"" `
                -PassThru -NoNewWindow

            $dead = (Get-Date).AddSeconds(10)
            while ((Get-Date) -lt $dead) {
                try { if ((Invoke-Proxy "GET" "/health").ok) { break } } catch { Start-Sleep -Milliseconds 150 }
            }

            $hostInst = Start-Role -SubDir $segDir -Name "host" -Role "host" -UserId 1 `
                -ExtraArgs "--fastmp=host_standard --bc-max-players=$PlayerCount --bc-role=host" -Procs $procs
            Wait-ModLineFrom $hostInst "NCharacterSelectScreen\.Opened" 0 45 | Out-Null

            $clients = @()
            for ($i = 1; $i -lt $PlayerCount; $i++) {
                $uid = $i * 1000
                $pp = $BaseProxyPort + $i
                $c = Start-Role -SubDir $segDir -Name "client$i" -Role "client" -UserId $uid `
                    -ExtraArgs "--fastmp=join --clientId=$uid --bc-role=client --bc-enet-port=$pp" -Procs $procs
                $clients += $c
                Start-Sleep -Milliseconds 350
            }
            foreach ($c in $clients) {
                Wait-ModLineFrom $c "NCharacterSelectScreen\.Opened" 0 60 | Out-Null
            }

            Send-Cmd $hostInst "lobby_seed M3END${TierName}${segment}"
            Send-Cmd $hostInst "lobby_ready IRONCLAD"
            for ($i = 0; $i -lt $clients.Count; $i++) {
                Send-Cmd $clients[$i] ("lobby_ready " + $chars[$i])
            }

            for ($k = 0; $k -lt 50; $k++) {
                Send-Cmd $hostInst "dump_lobby"; Send-Cmd $clients[0] "dump_lobby"
                Start-Sleep -Milliseconds 600
                if (((Read-ModLines $hostInst) -join "`n") -match "Run\.Roster count=$PlayerCount room=Map" -and
                    ((Read-ModLines $clients[0]) -join "`n") -match "Run\.Roster count=$PlayerCount room=Map") { break }
            }

            # Apply weak network faults across all routes NOW that run has started
            for ($i = 1; $i -lt $PlayerCount; $i++) {
                $uid = [string]($i * 1000)
                Invoke-Proxy "POST" "/fault" @{
                    routeId = $uid
                    clientToHost = @{ baseDelayMs = $BaseDelayPerDirMs; jitterMs = $JitterMs; lossRate = $LossRate }
                    hostToClient = @{ baseDelayMs = $BaseDelayPerDirMs; jitterMs = $JitterMs; lossRate = $LossRate }
                } | Out-Null
            }

            $all = @($hostInst) + $clients
            $lastProgressSig = ""
            $tickSw = [System.Diagnostics.Stopwatch]::StartNew()
            $lastChangeSec = 0.0
            $nextDumpSec = 0.0

            while ($accumulatedActiveSec -lt $targetActiveSec) {
                foreach ($inst in $all) {
                    Send-Cmd $inst "advance_step"
                }

                $elapsedSec = $tickSw.Elapsed.TotalSeconds
                if ($elapsedSec -ge $nextDumpSec) {
                    Send-Cmd $hostInst "dump_run_progress"
                    Send-Cmd $clients[0] "dump_run_progress"
                    if ($clients.Count -gt 1) { Send-Cmd $clients[-1] "dump_run_progress" }
                    $nextDumpSec = $elapsedSec + 4.0
                }

                Start-Sleep -Milliseconds 750
                $hProg = Get-LastProgressLine $hostInst
                $curSec = $tickSw.Elapsed.TotalSeconds
                $gapSec = $curSec - $lastChangeSec
                $advanced = $hProg -ne "" -and $hProg -ne $lastProgressSig
                $timedOut = $gapSec -ge $StallTimeoutSeconds
                if ($timedOut -or ($advanced -and $gapSec -ge $IdleAfterSeconds)) {
                    $longestStallSec = [Math]::Max($longestStallSec, $gapSec)
                    $stallIntervals += [pscustomobject]@{
                        Segment = $segment
                        StartSec = [Math]::Round($lastChangeSec, 2)
                        DurationSec = [Math]::Round($gapSec, 2)
                        TimedOut = $timedOut
                        LastProgress = $lastProgressSig
                    }
                    Write-Warning ("[{0} seg {1}] No new host progress for {2:F1}s (timed out={3})" -f $TierName, $segment, $gapSec, $timedOut)
                }
                elseif ($advanced -and $lastProgressSig -ne "") {
                    $accumulatedActiveSec += $gapSec
                }

                if ($timedOut) {
                    $failedOnStall = $true
                    break
                }
                if ($advanced) {
                    $lastProgressSig = $hProg
                    $lastChangeSec = $curSec
                }
                if ($hProg -match "gameOver=True") {
                    Write-Host ("[{0} seg {1}] GameOver reached at active={2:F1}s; starting next continuous segment..." -f $TierName, $segment, $accumulatedActiveSec)
                    break
                }
            }

            # End-of-segment parity check across Host and clients
            Start-Sleep -Milliseconds 1500
            foreach ($inst in $all) { Send-Cmd $inst "dump_run_progress" }
            Start-Sleep -Milliseconds 900
            $hFinal = Get-LastProgressLine $hostInst
            $hCoord = if ($hFinal -match "act=(\d+)\s+totalFloor=(\d+).*coord=([^\s]+)\s+room=([^\s]+)") { "$($Matches[1])/$($Matches[2])/$($Matches[3])/$($Matches[4])" } else { $hFinal }
            $clientMismatches = 0
            foreach ($c in $clients) {
                $cp = Get-LastProgressLine $c
                $cCoord = if ($cp -match "act=(\d+)\s+totalFloor=(\d+).*coord=([^\s]+)\s+room=([^\s]+)") { "$($Matches[1])/$($Matches[2])/$($Matches[3])/$($Matches[4])" } else { $cp }
                if ($cCoord -ne $hCoord) { $clientMismatches++ }
            }
            $finalParities += [pscustomobject]@{
                Segment = $segment
                HostCoordRoom = $hCoord
                ClientMismatches = $clientMismatches
            }

            Invoke-Proxy "POST" "/shutdown" | Out-Null
            Start-Sleep -Milliseconds 300
        }
        finally {
            foreach ($k in @($procs.Keys)) {
                try { if ($procs[$k] -and -not $procs[$k].HasExited) { $procs[$k].Kill(); $procs[$k].WaitForExit() } } catch {}
            }
            if ($netSimProc -and -not $netSimProc.HasExited) {
                try { $netSimProc.Kill(); $netSimProc.WaitForExit() } catch {}
            }
        }

        # Aggregate segment telemetry
        if (Test-Path -LiteralPath $metricsPath) {
            $pm = Get-Content $metricsPath -Raw | ConvertFrom-Json
            $segmentReports += [pscustomobject]@{ Segment = $segment; ProxyMetrics = $pm }
        }
        foreach ($f in (Get-ChildItem $segDir -Recurse -Filter "m0_*.log")) {
            foreach ($line in (Get-Content $f.FullName)) {
                if ($line -match "\[ERROR\]") { $modErrors++ }
                if ($line -match "StateDivergence") { $stateDivergence++ }
                if ($line -match "Client\.TransportDisconnected") { $totalDisconnects++ }
                if ($line -match "Client\.RecoveryReady") { $totalAutoRecoveries++ }
                if ($line -match "Client\.ActionEnqueued") { $totalActionEnqueued++ }
                if ($line -match "Client\.ReceivedActionAck") { $totalActionAck++ }
                if ($line -match "Host\.IdempotentDuplicateBlocked") { $totalDuplicateBlocked++ }
                if ($line -match "Control\.MapNextVoted") { $totalRoomMoves++ }
                if ($line -match "Run\.Step (rewardClick|cardRewardPicked|rewardsProceed|bossRelicPicked)") { $totalRewardEvents++ }
            }
        }
        foreach ($f in (Get-ChildItem $segDir -Recurse -Filter "godot.log")) {
            $txt = Get-Content $f.FullName -Raw
            if ($f.FullName -match "[\\/]host[\\/]") {
                foreach ($m in [regex]::Matches($txt, "Ping:\s*([0-9]+(?:\.[0-9]+)?)", "None")) {
                    $allNativePings += [double]$m.Groups[1].Value
                }
            }
            foreach ($line in ($txt -split "`r?`n")) {
                if ($line -match "^\s*ERROR:") { $nativeGodotErrors++ }
            }
        }
        Write-Host ("[{0} seg {1}] Active={2:F1}/{3:F0}s Actions={4}/{5} Moves={6} Disc={7} Rec={8} Div={9}" -f `
            $TierName, $segment, $accumulatedActiveSec, $targetActiveSec, $totalActionEnqueued, $totalActionAck, `
            $totalRoomMoves, $totalDisconnects, $totalAutoRecoveries, $stateDivergence)
    }

    $sortedPings = @($allNativePings | Sort-Object)
    $pingStats = [pscustomobject]@{
        SampleCount = $sortedPings.Count
        MinMs = if ($sortedPings.Count -gt 0) { [Math]::Round($sortedPings[0], 2) } else { 0 }
        MeanMs = if ($sortedPings.Count -gt 0) { [Math]::Round(($sortedPings | Measure-Object -Average).Average, 2) } else { 0 }
        P50Ms = Get-Percentile $sortedPings 0.50
        P95Ms = Get-Percentile $sortedPings 0.95
        MaxMs = if ($sortedPings.Count -gt 0) { [Math]::Round($sortedPings[-1], 2) } else { 0 }
    }

    $failureReasons = @(Get-M3EnduranceFailureReasons -ActiveSeconds $accumulatedActiveSec -TargetSeconds $targetActiveSec `
        -Stalled $failedOnStall -StateDivergence $stateDivergence -SegmentParities $finalParities)

    return [pscustomobject]@{
        Tier = $TierName
        PlayerCount = $PlayerCount
        TargetBaseDelayPerDirMs = $BaseDelayPerDirMs
        JitterMs = $JitterMs
        LossRate = $LossRate
        ActiveInputSeconds = [Math]::Round($accumulatedActiveSec, 2)
        Segments = $segment
        NativeRttPingStats = $pingStats
        DisconnectCount = $totalDisconnects
        AutoRecoveryCount = $totalAutoRecoveries
        Passed = ($failureReasons.Count -eq 0)
        FailureReason = if ($failureReasons.Count -gt 0) { $failureReasons[0] } else { $null }
        FailureReasons = $failureReasons
        LongestStallSec = [Math]::Round($longestStallSec, 2)
        StallIntervals = $stallIntervals
        ActionsEnqueued = $totalActionEnqueued
        ActionsAcked = $totalActionAck
        IdempotentDupBlocked = $totalDuplicateBlocked
        MapVotes = $totalRoomMoves
        RewardActions = $totalRewardEvents
        SegmentParities = $finalParities
        ModErrors = $modErrors
        StateDivergence = $stateDivergence
        NativeGodotErrors = $nativeGodotErrors
        SegmentDetails = $segmentReports
    }
}

$tierResults = @()
if ($Tier -eq "All" -or $Tier -eq "Light") {
    $tierResults += Run-Endurance-Tier -TierName "Light" -PlayerCount 2 -BaseDelayPerDirMs 60 -JitterMs 50 -LossRate 0.01 -TargetMinutes $Minutes
}
if ($Tier -eq "All" -or $Tier -eq "Heavy") {
    $tierResults += Run-Endurance-Tier -TierName "Heavy" -PlayerCount 8 -BaseDelayPerDirMs 130 -JitterMs 50 -LossRate 0.03 -TargetMinutes $Minutes
}

$reportPath = Join-Path $runRoot "m3_b2_endurance_report.json"
$tierResults | ConvertTo-Json -Depth 8 | Set-Content -Path $reportPath -Encoding UTF8
Write-Host "M3-B2 Endurance ($Tier) complete -> $reportPath"
if ($tierResults.Passed -contains $false) { exit 1 }
