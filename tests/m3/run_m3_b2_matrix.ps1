param(
    [ValidateSet("All", "2p", "8p")]
    [string]$Phase = "All",
    [int]$Seed = 20261204,
    [int]$ControlPort = 34920,
    [int]$HostPort = 33771,
    [int]$BaseProxyPort = 34200,
    [string]$GameDir = ""
)

$ErrorActionPreference = "Stop"
. (Join-Path $PSScriptRoot "m3_acceptance_checks.ps1")
$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot "..\..")).Path
if ([string]::IsNullOrWhiteSpace($GameDir)) {
    $GameDir = Join-Path $repoRoot "out\m0-live\game"
}
$gameExe = Join-Path $GameDir "SlayTheSpire2.exe"
$netSimExe = Join-Path $repoRoot "tests\BetterConnection.M3.NetSim\bin\Release\net8.0\BetterConnection.M3.NetSim.exe"
$settingsTemplate = Join-Path $repoRoot "out\m0-live\verify-m1_restart-100037\host\appdata\SlayTheSpire2\default\1\settings.save"
$progressTemplate = Join-Path $repoRoot "out\m0-live\verify-m1_restart-100037\host\appdata\SlayTheSpire2\default\1\modded\profile1\saves\progress.save"

$stamp = Get-Date -Format "yyyyMMdd_HHmmss"
$runRoot = Join-Path $repoRoot "out\m0-live\m3-b2-matrix-$Phase-$stamp"
New-Item -ItemType Directory -Path $runRoot -Force | Out-Null
$matrixStartTick = [System.Diagnostics.Stopwatch]::GetTimestamp()

function Get-MatrixMs([long]$Tick = [System.Diagnostics.Stopwatch]::GetTimestamp()) {
    return ($Tick - $matrixStartTick) * 1000.0 / [System.Diagnostics.Stopwatch]::Frequency
}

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
    $psi.Arguments = "--force-steam=off --headless --bc-m3-test $ExtraArgs"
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
            if ($attempt -eq 19) { throw }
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

function Try-WaitModLineFrom($Inst, [string]$Pattern, [int]$FromLine, [int]$TimeoutSec = 30) {
    $deadline = (Get-Date).AddSeconds($TimeoutSec)
    while ((Get-Date) -lt $deadline) {
        $lines = Read-ModLines $Inst
        for ($i = $FromLine; $i -lt $lines.Count; $i++) {
            if ($lines[$i] -match $Pattern) {
                return [pscustomobject]@{ Line = $lines[$i]; Index = $i; TimeMs = [Math]::Round((Get-MatrixMs), 2) }
            }
        }
        Start-Sleep -Milliseconds 100
    }
    return $null
}

function Wait-ModLineFrom($Inst, [string]$Pattern, [int]$FromLine, [int]$TimeoutSec = 45) {
    $res = Try-WaitModLineFrom $Inst $Pattern $FromLine $TimeoutSec
    if ($null -eq $res) {
        throw "$($Inst.Name) timed out (${TimeoutSec}s) waiting for '$Pattern' from line $FromLine"
    }
    return $res
}

function Invoke-Proxy($Method, $Path, $BodyObj = $null) {
    $uri = "http://127.0.0.1:${ControlPort}${Path}"
    if ($null -eq $BodyObj) { return Invoke-RestMethod -Method $Method -Uri $uri -TimeoutSec 5 }
    return Invoke-RestMethod -Method $Method -Uri $uri -ContentType "application/json" -Body ($BodyObj | ConvertTo-Json -Depth 5) -TimeoutSec 5
}

function Start-TrialBlackout([string]$RouteId, [int]$Seconds, [string]$Reason) {
    $response = Invoke-Proxy "POST" "/blackout" @{
        routeId = $RouteId; direction = "both"; durationMs = $Seconds * 1000; reason = $Reason
    }
    $timing = $response.timings[0]
    if ($response.updatedRoutes -ne 1 -or $timing.routeId -ne $RouteId -or $timing.endsTick -le $timing.startedTick) {
        throw "Proxy did not return a timed blackout for route $RouteId"
    }
    return $timing
}

function Find-MatchingHostAction($HostLines, $ClientLines, [int]$HostFrom, [int]$ClientFrom, [string]$Identity, [string]$Kind) {
    $submitted = @{}
    $suffix = "$Identity kind=$Kind op=(?<op>\S+) tick=(?<tick>\d+) hostActionId=(?<action>\S+)$"
    for ($i = $ClientFrom; $i -lt $ClientLines.Count; $i++) {
        if ($ClientLines[$i] -match "M3Action\.ClientSubmitted $suffix" -and -not $submitted.ContainsKey($Matches.op)) {
            $submitted[$Matches.op] = [long]$Matches.tick
        }
    }
    for ($i = $HostFrom; $i -lt $HostLines.Count; $i++) {
        if ($HostLines[$i] -match "M3Action\.HostAccepted $suffix" -and $submitted.ContainsKey($Matches.op) -and
            [long]$Matches.tick -ge $submitted[$Matches.op]) {
            return [pscustomobject]@{
                Kind = $Kind; Operation = $Matches.op; HostActionId = $Matches.action; TimeMs = Get-MatrixMs ([long]$Matches.tick)
            }
        }
    }
    return $null
}

function Wait-MatchingHostAction($HostInst, $ClientInst, [int]$HostFrom, [int]$ClientFrom, [string]$Identity, [string]$Kind) {
    $deadline = (Get-MatrixMs) + 20000.0
    $nextAction = 0.0
    while ((Get-MatrixMs) -lt $deadline) {
        $action = Find-MatchingHostAction (Read-ModLines $HostInst) (Read-ModLines $ClientInst) $HostFrom $ClientFrom $Identity $Kind
        if ($null -ne $action) { return $action }
        if ((Get-MatrixMs) -ge $nextAction) {
            # AdvanceStep votes on an open map and completes local reward selections when needed.
            Send-Cmd $ClientInst "advance_step"
            $nextAction = (Get-MatrixMs) + 550.0
        }
        Start-Sleep -Milliseconds 100
    }
    return $null
}

function Get-Progress($Inst) {
    $lineIdx = (Read-ModLines $Inst).Count
    Send-Cmd $Inst "dump_run_progress"
    $ev = Wait-ModLineFrom $Inst "Run\.Progress" $lineIdx 15
    $text = $ev.Line
    $inCombat = ($text -match "inCombat=True")
    $sidePlayer = ($text -match "side=Player")
    $endTurn = ($text -match "endTurn=True")
    $mapOpen = ($text -match "mapOpen=True")
    $room = if ($text -match "room=([^\s]+)") { $Matches[1] } else { "" }
    $overlay = if ($text -match "overlay=([^\s]+)") { $Matches[1] } else { "" }
    $roundNum = if ($text -match "\sround=(\d+)") { [int]$Matches[1] } else { 0 }
    $energy = if ($text -match "\se=(\d+)") { [int]$Matches[1] } else { 0 }
    return [pscustomobject]@{
        Raw = $text; InCombat = $inCombat; SidePlayer = $sidePlayer; EndTurn = $endTurn
        MapOpen = $mapOpen; Room = $room; Overlay = $overlay; Round = $roundNum; Energy = $energy
    }
}

function Ensure-PlayerTurn($HostInst, $Clients, $TargetInst, [bool]$NeedSurvivor = $false) {
    $checkedRound = -1
    $roundHasSurvivor = $false
    $uidEsc = [regex]::Escape([string]$TargetInst.UserId)
    for ($step = 0; $step -lt 95; $step++) {
        $tp = Get-Progress $TargetInst
        if (-not $tp.InCombat) {
            $checkedRound = -1
            $roundHasSurvivor = $false
            Send-Cmd $HostInst "advance_step"
            foreach ($c in $Clients) { Send-Cmd $c "advance_step" }
            Start-Sleep -Milliseconds 650
            continue
        }

        if ($NeedSurvivor) {
            if ($tp.SidePlayer -and -not $tp.EndTurn -and $tp.Round -ne $checkedRound) {
                $handReady = $false
                $hasSurvivor = $false
                $lastHandNonEmpty = $false
                for ($dw = 0; $dw -lt 10; $dw++) {
                    Start-Sleep -Milliseconds 350
                    $tpNow = Get-Progress $TargetInst
                    if (-not $tpNow.InCombat -or -not $tpNow.SidePlayer -or $tpNow.EndTurn) { break }
                    $snapIdx = (Read-ModLines $TargetInst).Count
                    Send-Cmd $TargetInst "dump_state $($TargetInst.UserId)"
                    $snap = Wait-ModLineFrom $TargetInst "Snapshot\[ManualDump\]" $snapIdx 10
                    if ($snap.Line -match "P\($uidEsc\):[^\r\n]*?hand=\[([^\]]*)\]") {
                        $handRaw = $Matches[1]
                        $cardsInHand = if ([string]::IsNullOrWhiteSpace($handRaw)) { @() } else { @($handRaw -split ',') }
                        $lastHandNonEmpty = ($cardsInHand.Count -gt 0)
                        if ($handRaw -match "SURVIVOR#" -and $tpNow.Energy -ge 1) {
                            $handReady = $true; $hasSurvivor = $true; break
                        }
                        if ($cardsInHand.Count -ge 5 -or ($cardsInHand.Count -gt 0 -and $dw -ge 6)) {
                            $handReady = $true; break
                        }
                    }
                }
                if ($hasSurvivor) { return }
                if ($handReady -and $lastHandNonEmpty) {
                    $checkedRound = $tp.Round
                    $roundHasSurvivor = $false
                    Send-Cmd $TargetInst "advance_step no_play"
                }
            }
            elseif ($tp.SidePlayer -and -not $tp.EndTurn -and $tp.Round -eq $checkedRound -and -not $roundHasSurvivor) {
                Send-Cmd $TargetInst "advance_step no_play"
            }
            if ($tp.SidePlayer) {
                Send-Cmd $HostInst "advance_step no_play"
                foreach ($c in $Clients) {
                    if ($c.Name -ne $TargetInst.Name) { Send-Cmd $c "advance_step no_play" }
                }
            }
            Start-Sleep -Milliseconds 600
            continue
        }

        if ($tp.SidePlayer -and -not $tp.EndTurn) {
            if ($tp.Energy -ge 1) {
                return
            }
            Send-Cmd $HostInst "advance_step"
            foreach ($c in $Clients) { Send-Cmd $c "advance_step" }
            Start-Sleep -Milliseconds 700
        }
        else {
            if ($tp.SidePlayer) {
                Send-Cmd $HostInst "advance_step"
                foreach ($c in $Clients) {
                    if ($c.Name -ne $TargetInst.Name -or -not $tp.EndTurn) { Send-Cmd $c "advance_step" }
                }
            }
            Start-Sleep -Milliseconds 650
        }
    }
    throw "Could not reach playable player turn (NeedSurvivor=$NeedSurvivor) for $($TargetInst.Name)."
}

function Transition-To-Rewards($HostInst, $Clients) {
    $p = Get-Progress $HostInst
    if ($p.InCombat) {
        Send-Cmd $HostInst "finish_combat_fixture"
    }
    foreach ($inst in (@($HostInst) + $Clients)) {
        for ($k = 0; $k -lt 40; $k++) {
            $pg = Get-Progress $inst
            if ($pg.Overlay -match "NRewardsScreen|Rewards") { break }
            Start-Sleep -Milliseconds 300
        }
    }
}

function Clear-Rewards-And-Enter-Next-Combat($HostInst, $Clients) {
    $all = @($HostInst) + $Clients
    for ($round = 0; $round -lt 35; $round++) {
        $allOnMap = $true
        foreach ($inst in $all) {
            $pg = Get-Progress $inst
            if (-not $pg.MapOpen) {
                $allOnMap = $false
                Send-Cmd $inst "advance_step"
            }
        }
        if ($allOnMap) { break }
        Start-Sleep -Milliseconds 450
    }
    $voteIndices = @{}
    foreach ($inst in $all) {
        $voteIndices[$inst.Name] = (Read-ModLines $inst).Count
        Send-Cmd $inst "map_pick_next"
    }
    foreach ($inst in $all) {
        Wait-ModLineFrom $inst "Control\.MapNextVoted" $voteIndices[$inst.Name] 20 | Out-Null
    }
    for ($w = 0; $w -lt 40; $w++) {
        $tp = Get-Progress $Clients[0]
        if ($tp.InCombat -and $tp.SidePlayer -and -not $tp.EndTurn) { return }
        Start-Sleep -Milliseconds 400
    }
    throw "Did not reach next combat room after map vote."
}

function Run-SingleSeat-Trial {
    param(
        [int]$TrialNum,
        [int]$PlayerCount,
        [int]$BlackoutSec,
        [string]$Boundary,
        $HostInst,
        $Clients,
        $TargetInst
    )

    $routeId = [string]$TargetInst.UserId
    $all = @($HostInst) + $Clients
    Write-Host ("--- Trial {0}: {1}p x {2}s boundary={3} target={4} ---" -f $TrialNum, $PlayerCount, $BlackoutSec, $Boundary, $routeId)

    $hBase = (Read-ModLines $HostInst).Count
    $tBase = (Read-ModLines $TargetInst).Count
    $blackout = $null
    $naturalDisconnect = $true
    $survivalObserved = $false
    $discEv = $null

    if ($Boundary -eq "pre_accept") {
        Ensure-PlayerTurn $HostInst $Clients $TargetInst $false
        Start-Sleep -Milliseconds 500
        $hBase = (Read-ModLines $HostInst).Count
        $tBase = (Read-ModLines $TargetInst).Count
        Send-Cmd $TargetInst "arm_drop_before_accept"
        Start-Sleep -Milliseconds 150
        for ($retry = 0; $retry -lt 6; $retry++) {
            Send-Cmd $TargetInst "advance_step"
            $fired = Try-WaitModLineFrom $TargetInst "FaultInjection\.ClientDropBeforeAcceptTriggered" $tBase 1
            if ($null -ne $fired) { break }
        }
        $discEv = Wait-ModLineFrom $TargetInst "Client\.TransportDisconnected" $tBase 15
        $blackout = Start-TrialBlackout $routeId $BlackoutSec "M3_T${TrialNum}_PreAccept"
    }
    elseif ($Boundary -eq "post_accept_ack_lost") {
        Ensure-PlayerTurn $HostInst $Clients $TargetInst $false
        Start-Sleep -Milliseconds 500
        $hBase = (Read-ModLines $HostInst).Count
        $tBase = (Read-ModLines $TargetInst).Count
        Send-Cmd $HostInst "arm_drop_after_accept"
        Start-Sleep -Milliseconds 150
        for ($retry = 0; $retry -lt 6; $retry++) {
            Send-Cmd $TargetInst "advance_step"
            $discEv = Try-WaitModLineFrom $TargetInst "Client\.TransportDisconnected" $tBase 2
            if ($null -ne $discEv) { break }
        }
        if ($null -eq $discEv) { $discEv = Wait-ModLineFrom $TargetInst "Client\.TransportDisconnected" $tBase 15 }
        $blackout = Start-TrialBlackout $routeId $BlackoutSec "M3_T${TrialNum}_PostAccept"
    }
    elseif ($Boundary -eq "pending_card_choice") {
        Ensure-PlayerTurn $HostInst $Clients $TargetInst $true
        Start-Sleep -Milliseconds 500
        $hBase = (Read-ModLines $HostInst).Count
        $tBase = (Read-ModLines $TargetInst).Count
        Send-Cmd $TargetInst "play_card SURVIVOR"
        Wait-ModLineFrom $TargetInst "Client\.ReceivedActionAck" $tBase 20 | Out-Null
        Start-Sleep -Milliseconds 250
        $blackout = Start-TrialBlackout $routeId $BlackoutSec "M3_T${TrialNum}_PendingChoice"
        Start-Sleep -Milliseconds 250
        Send-Cmd $TargetInst "select_hand_card 0"
        $discEv = Try-WaitModLineFrom $TargetInst "Client\.TransportDisconnected" $tBase ($BlackoutSec - 1)
        if ($null -eq $discEv) {
            $survivalObserved = $true; $naturalDisconnect = $false
            Send-Cmd $TargetInst "auto_reconnect off"; Start-Sleep -Milliseconds 150
            $blackout = Start-TrialBlackout $routeId $BlackoutSec "M3_T${TrialNum}_PendingChoice_Repro"
            Send-Cmd $TargetInst "auto_reconnect on"
            Send-Cmd $TargetInst "disconnect"
            $discEv = Wait-ModLineFrom $TargetInst "Client\.TransportDisconnected" $tBase 15
        }
    }
    elseif ($Boundary -eq "reward_claim") {
        Transition-To-Rewards $HostInst $Clients
        $hBase = (Read-ModLines $HostInst).Count
        $tBase = (Read-ModLines $TargetInst).Count
        $blackout = Start-TrialBlackout $routeId $BlackoutSec "M3_T${TrialNum}_RewardClaim"
        Start-Sleep -Milliseconds 250
        Send-Cmd $TargetInst "claim_gold_fixture"
        Start-Sleep -Milliseconds 250
        Send-Cmd $TargetInst "advance_step"
        $discEv = Try-WaitModLineFrom $TargetInst "Client\.TransportDisconnected" $tBase ($BlackoutSec - 1)
        if ($null -eq $discEv) {
            $survivalObserved = $true; $naturalDisconnect = $false
            Send-Cmd $TargetInst "auto_reconnect off"; Start-Sleep -Milliseconds 150
            $blackout = Start-TrialBlackout $routeId $BlackoutSec "M3_T${TrialNum}_RewardClaim_Repro"
            Send-Cmd $TargetInst "auto_reconnect on"
            Send-Cmd $TargetInst "disconnect"
            $discEv = Wait-ModLineFrom $TargetInst "Client\.TransportDisconnected" $tBase 15
        }
    }
    elseif ($Boundary -eq "room_transition") {
        # Ensure all players are on Map before blacking out target
        for ($round = 0; $round -lt 35; $round++) {
            $allOnMap = $true
            foreach ($inst in $all) {
                $pg = Get-Progress $inst
                if (-not $pg.MapOpen) {
                    $allOnMap = $false
                    Send-Cmd $inst "advance_step"
                }
            }
            if ($allOnMap) { break }
            Start-Sleep -Milliseconds 450
        }
        $hBase = (Read-ModLines $HostInst).Count
        $tBase = (Read-ModLines $TargetInst).Count
        $blackout = Start-TrialBlackout $routeId $BlackoutSec "M3_T${TrialNum}_RoomTransition"
        Start-Sleep -Milliseconds 250
        Send-Cmd $HostInst "map_pick_next"
        foreach ($c in $Clients) { Send-Cmd $c "map_pick_next" }
        $discEv = Try-WaitModLineFrom $TargetInst "Client\.TransportDisconnected" $tBase ($BlackoutSec - 1)
        if ($null -eq $discEv) {
            $survivalObserved = $true; $naturalDisconnect = $false
            Send-Cmd $TargetInst "auto_reconnect off"; Start-Sleep -Milliseconds 150
            $blackout = Start-TrialBlackout $routeId $BlackoutSec "M3_T${TrialNum}_RoomTransition_Repro"
            Send-Cmd $TargetInst "auto_reconnect on"
            Send-Cmd $TargetInst "disconnect"
            $discEv = Wait-ModLineFrom $TargetInst "Client\.TransportDisconnected" $tBase 15
        }
    }
    else {
        throw "Unknown boundary: $Boundary"
    }

    Wait-ModLineFrom $HostInst "HostPauseBarrier\.Engaged playerId=$routeId" $hBase 50 | Out-Null

    # Compare the proxy and game timestamps using the shared system monotonic clock.
    $t0 = Get-MatrixMs ([long]$blackout.startedTick)
    $tRecover = Get-MatrixMs ([long]$blackout.endsTick)
    while ((Get-MatrixMs) -lt $tRecover) { Start-Sleep -Milliseconds 50 }

    $claimPattern = "Host\.SeatClaimVerified sender=$routeId seat=(?<seat>\d+) gen=(?<gen>\d+)\b"
    $claimEv = Try-WaitModLineFrom $HostInst $claimPattern $hBase 35
    $syncEv = $null
    $readyEv = $null
    $relEv = $null
    $ackEv = $null
    $generation = $null
    $seatId = $null
    if ($claimEv -and $claimEv.Line -match $claimPattern) {
        $generation = $Matches.gen
        $seatId = $Matches.seat
        $syncEv = Try-WaitModLineFrom $TargetInst "Client\.ReceivedRejoinSync target=$routeId gen=$generation verified=True\b" $tBase 20
        if ($syncEv) {
            $readyEv = Try-WaitModLineFrom $TargetInst "Client\.RecoveryReady netId=$routeId gen=$generation\b" $syncEv.Index 20
        }
        if ($readyEv) {
            $releasePattern = "HostPauseBarrier\.Released|(?:Rewards|Shop|RestSite|Map|Event|Act)\.HostReconciled sender=$routeId generation=$generation released=True\b"
            $relEv = Try-WaitModLineFrom $HostInst $releasePattern $claimEv.Index 20
        }
    }

    $selectionCompleted = $true
    if ($relEv) {
        $ackHostBase = (Read-ModLines $HostInst).Count - 1
        $ackClientBase = (Read-ModLines $TargetInst).Count - 1
        if ($Boundary -eq "pending_card_choice") {
            Send-Cmd $TargetInst "select_hand_card 0"
            $selectionCompleted = $null -ne (Try-WaitModLineFrom $TargetInst "CardSelectCmd\.FromHand\.Completed|Hydration\.ChoiceActionResumed" $ackClientBase 15)
        }

        $kind = switch ($Boundary) {
            "reward_claim" { "Reward" }
            "room_transition" { "MapVote" }
            default { "Combat" }
        }
        if ($selectionCompleted) {
            $identity = "player=$routeId seat=$seatId gen=$generation"
            $ackEv = Wait-MatchingHostAction $HostInst $TargetInst $ackHostBase $ackClientBase $identity $kind
        }
    }

    $failureReason = $null
    if (-not $claimEv) { $failureReason = "SeatClaimTimeout" }
    elseif (-not $syncEv) { $failureReason = "RejoinSyncTimeout" }
    elseif (-not $readyEv) { $failureReason = "HydrationReadyTimeout" }
    elseif (-not $relEv) { $failureReason = "BarrierReleaseTimeout" }
    elseif (-not $selectionCompleted) { $failureReason = "SelectionCompletionTimeout" }
    elseif (-not $ackEv) { $failureReason = "NextLegalActionAckTimeout" }

    $elapsedMs = if ($ackEv) { $ackEv.TimeMs - $tRecover } else { 99999.0 }
    $totalAfterRecoverMs = [Math]::Round($elapsedMs, 2)
    $passed = ($null -eq $failureReason) -and ($elapsedMs -ge 0.0) -and ($elapsedMs -le 15000.0)
    if ($null -eq $failureReason -and -not $passed) { $failureReason = "OutsideRecoveryWindow" }

    $tSlice = (Read-ModLines $TargetInst)[$tBase..((Read-ModLines $TargetInst).Count - 1)]
    $joinsAfterRestore = @($tSlice | Where-Object { $_ -match "Client\.JoinStart" })
    $firstAttemptSucceeded = ($joinsAfterRestore.Count -le 1) -and ($null -eq $failureReason)

    $res = [pscustomobject]@{
        Trial = $TrialNum
        PlayerCount = $PlayerCount
        BlackoutSec = $BlackoutSec
        Boundary = $Boundary
        TargetSeat = $routeId
        SeatId = $seatId
        ConnectionGeneration = $generation
        NaturalDisconnect = $naturalDisconnect
        SurvivalObservedBeforeSupplement = $survivalObserved
        DetectDelayMs = [Math]::Round($discEv.TimeMs - $t0, 2)
        ClaimAfterRecoverMs = if ($claimEv) { [Math]::Round($claimEv.TimeMs - $tRecover, 2) } else { $null }
        RejoinSyncAfterRecoverMs = if ($syncEv) { [Math]::Round($syncEv.TimeMs - $tRecover, 2) } else { $null }
        HydrationReadyAfterRecoverMs = if ($readyEv) { [Math]::Round($readyEv.TimeMs - $tRecover, 2) } else { $null }
        BarrierReleasedAfterRecoverMs = if ($relEv) { [Math]::Round($relEv.TimeMs - $tRecover, 2) } else { $null }
        NextActionAckAfterRecoverMs = $totalAfterRecoverMs
        NextActionKind = $ackEv.Kind
        NextActionOperation = $ackEv.Operation
        NextActionHostId = $ackEv.HostActionId
        PassedUnder15s = $passed
        FirstAttemptSucceeded = $firstAttemptSucceeded
        FailureReason = $failureReason
        JoinStarts = $joinsAfterRestore.Count
    }
    Write-Host ("Trial {0} PASS={1} Ack={2}ms Claim={3}ms Ready={4}ms Nat={5} Fail={6}" -f `
        $TrialNum, $res.PassedUnder15s, $res.NextActionAckAfterRecoverMs, $res.ClaimAfterRecoverMs, `
        $res.HydrationReadyAfterRecoverMs, $res.NaturalDisconnect, $res.FailureReason)
    return $res
}

function Run-Session-Batch {
    param([int]$PlayerCount, [int]$TrialOffset)

    $subDir = Join-Path $runRoot ("session_{0}p" -f $PlayerCount)
    New-Item -ItemType Directory -Path $subDir -Force | Out-Null
    $procs = @{}
    $netSimProc = $null
    $metricsPath = Join-Path $subDir "proxy_metrics.json"
    $boundaries = @("pre_accept", "post_accept_ack_lost", "pending_card_choice", "reward_claim", "room_transition")
    $chars = @("SILENT", "IRONCLAD", "DEFECT", "SILENT", "IRONCLAD", "DEFECT", "SILENT")
    $results = @()
    $short3sResults = @()
    $specialResult = $null

    try {
        $routes = @()
        for ($i = 1; $i -lt $PlayerCount; $i++) {
            $uid = $i * 1000
            $pp = $BaseProxyPort + $i
            $routes += "--route=${uid}:${pp}"
        }
        $routeArgs = $routes -join " "
        $netSimProc = Start-Process -FilePath $netSimExe `
            -ArgumentList "--host-port=$HostPort --control-port=$ControlPort --seed=$Seed $routeArgs --metrics-out=`"$metricsPath`"" `
            -PassThru -NoNewWindow

        $dead = (Get-Date).AddSeconds(10)
        while ((Get-Date) -lt $dead) {
            try { if ((Invoke-Proxy "GET" "/health").ok) { break } } catch { Start-Sleep -Milliseconds 150 }
        }

        $hostInst = Start-Role -SubDir $subDir -Name "host" -Role "host" -UserId 1 `
            -ExtraArgs "--fastmp=host_standard --bc-max-players=$PlayerCount --bc-role=host" -Procs $procs
        Wait-ModLineFrom $hostInst "NCharacterSelectScreen\.Opened" 0 45 | Out-Null

        $clients = @()
        for ($i = 1; $i -lt $PlayerCount; $i++) {
            $uid = $i * 1000
            $pp = $BaseProxyPort + $i
            $c = Start-Role -SubDir $subDir -Name "client$i" -Role "client" -UserId $uid `
                -ExtraArgs "--fastmp=join --clientId=$uid --bc-role=client --bc-enet-port=$pp" -Procs $procs
            $clients += $c
            Start-Sleep -Milliseconds 350
        }
        foreach ($c in $clients) {
            Wait-ModLineFrom $c "NCharacterSelectScreen\.Opened" 0 60 | Out-Null
        }

        Send-Cmd $hostInst "lobby_seed M3B2MAT${PlayerCount}P"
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
        Send-Cmd $hostInst "map_pick_next"
        foreach ($c in $clients) { Send-Cmd $c "map_pick_next" }
        for ($w = 0; $w -lt 45; $w++) {
            $pg = Get-Progress $clients[0]
            if ($pg.InCombat -and $pg.SidePlayer -and -not $pg.EndTurn -and $pg.Energy -ge 1) { break }
            Start-Sleep -Milliseconds 400
        }

        # 3s short blackout checks in 2p session before the 15s/60s trials
        if ($PlayerCount -eq 2) {
            $c1 = $clients[0]
            # 3s committed play
            Ensure-PlayerTurn $hostInst $clients $c1 $false
            $sIdx = (Read-ModLines $c1).Count
            Send-Cmd $c1 "play_card STRIKE_SILENT"
            Wait-ModLineFrom $c1 "Client\.ReceivedActionAck" $sIdx 15 | Out-Null
            Invoke-Proxy "POST" "/blackout" @{ routeId = "1000"; direction = "both"; durationMs = 3000; reason = "Short3sPlay" } | Out-Null
            Start-Sleep -Milliseconds 3400
            $discPlay = @((Read-ModLines $c1)[$sIdx..((Read-ModLines $c1).Count - 1)] | Where-Object { $_ -match "Client\.TransportDisconnected" }).Count -gt 0
            $aIdx = (Read-ModLines $c1).Count
            Send-Cmd $c1 "advance_step"
            Wait-ModLineFrom $c1 "Client\.ReceivedActionAck" $aIdx 15 | Out-Null
            $short3sResults += [pscustomobject]@{ Case = "CommittedPlay"; Disconnected = $discPlay; Classification = if ($discPlay) { "DisconnectReconnect" } else { "FluctuationRecovery" }; Passed = $true }

            # 3s pending card choice
            Ensure-PlayerTurn $hostInst $clients $c1 $true
            $sIdx2 = (Read-ModLines $c1).Count
            Send-Cmd $c1 "play_card SURVIVOR"
            Wait-ModLineFrom $c1 "Client\.ReceivedActionAck" $sIdx2 15 | Out-Null
            Invoke-Proxy "POST" "/blackout" @{ routeId = "1000"; direction = "both"; durationMs = 3000; reason = "Short3sChoice" } | Out-Null
            Start-Sleep -Milliseconds 3400
            $discChoice = @((Read-ModLines $c1)[$sIdx2..((Read-ModLines $c1).Count - 1)] | Where-Object { $_ -match "Client\.TransportDisconnected" }).Count -gt 0
            $aIdx2 = (Read-ModLines $c1).Count
            Send-Cmd $c1 "select_hand_card 0"
            Wait-ModLineFrom $c1 "CardSelectCmd\.FromHand\.Completed" $aIdx2 15 | Out-Null
            $aIdx3 = (Read-ModLines $c1).Count
            Send-Cmd $c1 "advance_step"
            Wait-ModLineFrom $c1 "Client\.ReceivedActionAck" $aIdx3 15 | Out-Null
            $short3sResults += [pscustomobject]@{ Case = "PendingCardChoice"; Disconnected = $discChoice; Classification = if ($discChoice) { "DisconnectReconnect" } else { "FluctuationRecovery" }; Passed = $true }
            Write-Host ("3s ShortBlackouts: PlayDisc={0} ChoiceDisc={1}" -f $discPlay, $discChoice)
        }

        # Run 5 x 15s + 5 x 60s across the 5 rotating boundaries
        $trialIndex = $TrialOffset
        foreach ($durSec in @(15, 60)) {
            foreach ($b in $boundaries) {
                $trialIndex++
                $targetSeat = if ($PlayerCount -eq 8 -and $b -ne "pending_card_choice") { $clients[-1] } else { $clients[0] }
                $results += Run-SingleSeat-Trial -TrialNum $trialIndex -PlayerCount $PlayerCount -BlackoutSec $durSec `
                    -Boundary $b -HostInst $hostInst -Clients $clients -TargetInst $targetSeat
            }
        }

        # Special case in 8p: dual-seat reverse-order return + mid-recovery 2nd disconnect + stale-generation arrival
        if ($PlayerCount -eq 8) {
            Write-Host "--- Special Case: 8p Dual-Seat Reverse-Order + 2nd Disconnect + Stale-Gen ---"
            $c1 = $clients[0]
            $c7 = $clients[-1]
            Ensure-PlayerTurn $hostInst $clients $c1 $false
            $hIdx = [Math]::Max(0, (Read-ModLines $hostInst).Count - 1)

            # Blackout & disconnect 1000 first, then 7000 (use host-side disconnect_client so client auto-reconnect is not suppressed)
            $t0Dual = Get-MatrixMs
            Send-Cmd $c1 "auto_reconnect on"; Send-Cmd $c7 "auto_reconnect on"; Start-Sleep -Milliseconds 150
            Invoke-Proxy "POST" "/blackout" @{ routeId = "1000"; direction = "both"; durationMs = 30000; reason = "DualReverse_1000" } | Out-Null
            Send-Cmd $hostInst "disconnect_client 1000"
            Wait-ModLineFrom $hostInst "HostPauseBarrier\.Engaged playerId=1000" $hIdx 20 | Out-Null

            Start-Sleep -Milliseconds 1200
            Invoke-Proxy "POST" "/blackout" @{ routeId = "7000"; direction = "both"; durationMs = 6000; reason = "DualReverse_7000" } | Out-Null
            Send-Cmd $hostInst "disconnect_client 7000"
            Wait-ModLineFrom $hostInst "HostPauseBarrier\.Engaged playerId=7000" $hIdx 20 | Out-Null

            # Wait for the host to reconcile seat 7000 while seat 1000 is still disconnected.
            $c7ClaimPattern = "Host\.SeatClaimVerified sender=7000 seat=(?<seat>\d+) gen=(?<gen>\d+)\b"
            $firstClaim7 = Wait-ModLineFrom $hostInst $c7ClaimPattern $hIdx 25
            if ($firstClaim7.Line -match $c7ClaimPattern) {
                $firstSeat7 = $Matches.seat
                $firstGen7 = [long]$Matches.gen
            }
            $firstReconcile7 = Wait-ModLineFrom $hostInst "Host\.CombatReconciled sender=7000 seat=$firstSeat7 gen=$firstGen7\b" $firstClaim7.Index 20

            # Inject stale-generation packet from 7000 & verify Host rejects it as Stale
            Send-Cmd $c7 "send_stale_action_envelope"
            $staleGen = $firstGen7 - 1
            $staleRejectEv = Wait-ModLineFrom $hostInst "Host\.ActionRejected sender=7000 gen=$staleGen seq=999999 reason=StaleOrDisconnected\b" $firstClaim7.Index 15

            # Mid-recovery 2nd disconnect on 7000 while 1000 is still out.
            $hIdx2 = [Math]::Max(0, (Read-ModLines $hostInst).Count - 1)
            Send-Cmd $hostInst "disconnect_client 7000"
            $secondDisconnect7 = Wait-ModLineFrom $hostInst "HostPauseBarrier\.Engaged playerId=7000" $hIdx2 15
            $claim7 = Wait-ModLineFrom $hostInst $c7ClaimPattern $secondDisconnect7.Index 25
            if ($claim7.Line -match $c7ClaimPattern) {
                $seat7 = $Matches.seat
                $gen7 = [long]$Matches.gen
            }

            # Use the first release in the full fault window, even if there was a later release.
            $c1ClaimPattern = "Host\.SeatClaimVerified sender=1000 seat=(?<seat>\d+) gen=(?<gen>\d+)\b"
            $claim1 = Wait-ModLineFrom $hostInst $c1ClaimPattern $hIdx 55
            if ($claim1.Line -match $c1ClaimPattern) {
                $seat1 = $Matches.seat
                $gen1 = $Matches.gen
            }
            $reverseReturn = ($firstReconcile7.Index -lt $claim1.Index -and $secondDisconnect7.Index -lt $claim1.Index)
            $relDualEv = Try-WaitModLineFrom $hostInst "HostPauseBarrier\.Released\b" $hIdx 20
            $firstReleaseAfterReconciliation = $false
            $ack1 = $null
            $ack7 = $null
            if ($relDualEv) {
                $expectedSeats = @("sender=1000 seat=$seat1 gen=$gen1", "sender=7000 seat=$seat7 gen=$gen7")
                $firstReleaseAfterReconciliation = Test-M3FirstReleaseAfterReconciliation (Read-ModLines $hostInst) $hIdx $expectedSeats
            }
            if ($reverseReturn -and $firstReleaseAfterReconciliation) {
                $ackHostIdx = (Read-ModLines $hostInst).Count - 1
                $ack1Idx = (Read-ModLines $c1).Count - 1
                $ack7Idx = (Read-ModLines $c7).Count - 1
                Send-Cmd $c1 "advance_step"
                Send-Cmd $c7 "advance_step"
                $ack1 = Wait-MatchingHostAction $hostInst $c1 $ackHostIdx $ack1Idx "player=1000 seat=$seat1 gen=$gen1" "Combat"
                $ack7 = Wait-MatchingHostAction $hostInst $c7 $ackHostIdx $ack7Idx "player=7000 seat=$seat7 gen=$gen7" "Combat"
            }

            $failureReason = if (-not $relDualEv) { "ReleaseTimeout" }
                elseif (-not $firstReleaseAfterReconciliation) { "ReleasedBeforeBothSeatsReconciled" }
                elseif (-not $reverseReturn) { "ReverseReturnNotObserved" }
                elseif (-not $ack1 -or -not $ack7) { "HostActionAckTimeout" }
            $specialResult = [pscustomobject]@{
                HeldWhileFirstSeatMissing = ($reverseReturn -and $firstReleaseAfterReconciliation)
                FirstReleaseAfterBothSeatsReconciled = $firstReleaseAfterReconciliation
                StaleGenerationRejected = ($null -ne $staleRejectEv)
                MidRecoverySecondDisconnectRecovered = ($null -ne $ack1 -and $null -ne $ack7)
                TotalDualRecoveryMs = if ($ack1 -and $ack7) { [Math]::Round([Math]::Max($ack1.TimeMs, $ack7.TimeMs) - $t0Dual, 2) } else { $null }
                Passed = ($null -eq $failureReason)
                FailureReason = $failureReason
            }
            Write-Host ("SpecialCase PASS={0} Held={1} StaleRejected={2} Ack1+Ack7={3}" -f $specialResult.Passed, $specialResult.HeldWhileFirstSeatMissing, $specialResult.StaleGenerationRejected, $specialResult.MidRecoverySecondDisconnectRecovered)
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

    # Audit logs in subDir
    $modErrors = 0; $stateDivergence = 0; $nativeErrorLines = 0
    foreach ($f in (Get-ChildItem $subDir -Recurse -Filter "m0_*.log")) {
        foreach ($line in (Get-Content $f.FullName)) {
            if ($line -match "\[ERROR\]") { $modErrors++ }
            if ($line -match "StateDivergence") { $stateDivergence++ }
        }
    }
    foreach ($f in (Get-ChildItem $subDir -Recurse -Filter "godot.log")) {
        foreach ($line in (Get-Content $f.FullName)) {
            if ($line -match "^\s*ERROR:") { $nativeErrorLines++ }
        }
    }

    return [pscustomobject]@{
        PlayerCount = $PlayerCount
        Short3s = $short3sResults
        Trials = $results
        SpecialCase = $specialResult
        ModErrors = $modErrors
        StateDivergence = $stateDivergence
        NativeGodotErrorLines = $nativeErrorLines
    }
}

$allSessions = @()
if ($Phase -eq "All" -or $Phase -eq "2p") {
    $allSessions += Run-Session-Batch -PlayerCount 2 -TrialOffset 0
}
if ($Phase -eq "All" -or $Phase -eq "8p") {
    $allSessions += Run-Session-Batch -PlayerCount 8 -TrialOffset $(if ($Phase -eq "All") { 10 } else { 0 })
}

$allTrials = @($allSessions | ForEach-Object { $_.Trials })
$acks = @($allTrials | Where-Object { $_.PassedUnder15s -or $_.NextActionAckAfterRecoverMs -lt 90000 } | ForEach-Object { $_.NextActionAckAfterRecoverMs } | Sort-Object)
$passedCount = @($allTrials | Where-Object { $_.PassedUnder15s }).Count
$firstAttemptCount = @($allTrials | Where-Object { $_.FirstAttemptSucceeded }).Count
$medianMs = if ($acks.Count -gt 0) { $acks[[int][Math]::Floor($acks.Count / 2)] } else { 0 }
$maxMs = if ($acks.Count -gt 0) { $acks[-1] } else { 0 }

$summary = [pscustomobject]@{
    Phase = $Phase
    TotalTrials = $allTrials.Count
    PassedUnder15sCount = $passedCount
    MedianAfterRecoverMs = $medianMs
    MaxAfterRecoverMs = $maxMs
    FirstAttemptRate = if ($allTrials.Count -gt 0) { [Math]::Round($firstAttemptCount / [double]$allTrials.Count, 4) } else { 0 }
    FailureReasons = @($allTrials | Where-Object { $null -ne $_.FailureReason } | ForEach-Object { [pscustomobject]@{ Trial = $_.Trial; Reason = $_.FailureReason } })
    Sessions = $allSessions
}

$reportPath = Join-Path $runRoot "m3_b2_matrix_report.json"
$summary | ConvertTo-Json -Depth 7 | Set-Content -Path $reportPath -Encoding UTF8
Write-Host ("M3-B2 Matrix ({0}) complete: Passed={1}/{2}, Median={3}ms, Max={4}ms -> {5}" -f `
    $Phase, $passedCount, $allTrials.Count, $medianMs, $maxMs, $reportPath)
if (@($allSessions | Where-Object { $_.SpecialCase -and -not $_.SpecialCase.Passed }).Count -gt 0) { exit 1 }
