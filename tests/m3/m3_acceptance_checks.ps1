function Get-M3EnduranceFailureReasons {
    param(
        [double]$ActiveSeconds,
        [double]$TargetSeconds,
        [bool]$Stalled,
        [int]$StateDivergence,
        [object[]]$SegmentParities
    )

    if ($Stalled) {
        "HostProgressStalled"
    }
    elseif ($ActiveSeconds -lt $TargetSeconds) {
        "InsufficientActiveTime"
    }
    if ($StateDivergence -gt 0) {
        "StateDivergence"
    }
    if (@($SegmentParities | Where-Object { $_.ClientMismatches -gt 0 }).Count -gt 0) {
        "ClientStateMismatch"
    }
}

function Test-M3FirstReleaseAfterReconciliation {
    param([string[]]$HostLines, [int]$FromLine, [string[]]$ExpectedSeats)

    $verified = @{}
    for ($i = $FromLine; $i -lt $HostLines.Count; $i++) {
        $line = $HostLines[$i]
        if ($line -match "HostPauseBarrier\.Released\b") {
            foreach ($identity in $ExpectedSeats) {
                $sender = ($identity -split " ", 2)[0]
                if ($verified[$sender] -ne $identity) { return $false }
            }
            return $true
        }
        if ($line -match "Host\.CombatReconciled (?<identity>(?<sender>sender=\d+) seat=\d+ gen=\d+)\b") {
            $verified[$Matches.sender] = $Matches.identity
        }
        elseif ($line -match "(?:HostPauseBarrier\.Engaged playerId|Host\.SeatClaimVerified sender)=(?<id>\d+)\b") {
            $verified.Remove("sender=$($Matches.id)")
        }
    }
    return $false
}
