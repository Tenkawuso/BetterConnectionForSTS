$ErrorActionPreference = "Stop"
. (Join-Path $PSScriptRoot "m3_acceptance_checks.ps1")

function Assert-Equal($Expected, $Actual, [string]$Scenario) {
    if ($Expected -cne $Actual) {
        throw "$Scenario expected '$Expected' but got '$Actual'"
    }
}

$activeTarget = 1800.0
$cleanParities = @([pscustomobject]@{ ClientMismatches = 0 })
$oneMismatch = @([pscustomobject]@{ ClientMismatches = 1 }, $cleanParities[0])

Assert-Equal "" (@(Get-M3EnduranceFailureReasons $activeTarget $activeTarget $false 0 $cleanParities) -join ",") "Healthy endurance"
Assert-Equal "StateDivergence" (@(Get-M3EnduranceFailureReasons $activeTarget $activeTarget $false 1 $cleanParities) -join ",") "Divergence despite enough active time"
Assert-Equal "ClientStateMismatch" (@(Get-M3EnduranceFailureReasons $activeTarget $activeTarget $false 0 $oneMismatch) -join ",") "Earlier segment disagreed"
Assert-Equal "HostProgressStalled,StateDivergence,ClientStateMismatch" (@(Get-M3EnduranceFailureReasons 0 $activeTarget $true 1 $oneMismatch) -join ",") "All observed failures"

$seat1 = "sender=1000 seat=1 gen=2"
$seat7 = "sender=7000 seat=7 gen=3"
$expectedSeats = @($seat1, $seat7)
$release = "00:00:10 [BC] HostPauseBarrier.Released combatPaused=False execPaused=False"
$verified1 = "00:00:08 [BC] Host.CombatReconciled $seat1"
$verified7 = "00:00:07 [BC] Host.CombatReconciled $seat7"
$oldVerification7 = "00:00:04 [BC] Host.CombatReconciled sender=7000 seat=7 gen=2"
$claim1 = "00:00:06 [BC] Host.SeatClaimVerified $seat1"
$clientReady7 = "00:00:06 [BC] Client.RecoveryReady netId=7000 gen=3"
$additionalDisconnect7 = "00:00:09 [BC] HostPauseBarrier.Engaged playerId=7000 reason=Timeout"

Assert-Equal $true (Test-M3FirstReleaseAfterReconciliation @($release, $oldVerification7, $verified7, $verified1, $release) 1 $expectedSeats) "Legal first release within the fault window"
Assert-Equal $false (Test-M3FirstReleaseAfterReconciliation @($verified7, $claim1, $release, $verified1, $release) 0 $expectedSeats) "Later correct release cannot hide early release"
Assert-Equal $false (Test-M3FirstReleaseAfterReconciliation @($oldVerification7, $verified1, $clientReady7, $release) 0 $expectedSeats) "Old host verification and client readiness cannot satisfy latest generation"
Assert-Equal $false (Test-M3FirstReleaseAfterReconciliation @($verified7, $verified1, $additionalDisconnect7, $release) 0 $expectedSeats) "Later disconnect invalidates previous verification"
Assert-Equal $false (Test-M3FirstReleaseAfterReconciliation @($verified7, $verified1) 0 $expectedSeats) "No release"

Write-Host "M3 acceptance checks passed."
