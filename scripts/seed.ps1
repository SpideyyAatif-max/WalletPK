<#
.SYNOPSIS
    Fills a running WalletPK (Development) with demo data (M16.3): virtual customers, shopkeepers and agents,
    a stretch of everyday payments, and one of each story the operations screens are for.

.DESCRIPTION
    Runs the simulator's "Demo data" scenario through the gateway, as the Control Center's Scenarios page would,
    and prints its progress. To get an admin token it signs up a staff user of its own through the development
    tools (the SMS inbox and the role switch), so the platform must run in Development (docker compose does).
    Run it again to add more. Works with Windows PowerShell 5.1 and PowerShell 7.

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File .\scripts\seed.ps1

.EXAMPLE
    pwsh ./scripts/seed.ps1 -Customers 200 -TrafficSeconds 300 -Tps 10
#>
[CmdletBinding()]
param(
    # Where the gateway listens.
    [string]$ApiUrl = "http://localhost:5000",

    # Virtual users in the pool (students, salaried, shopkeepers and agents).
    [ValidateRange(10, 1000)]
    [int]$Customers = 50,

    # Customers who never verify their CNIC (L0).
    [ValidateRange(0, 50)]
    [int]$Unverified = 4,

    # Seconds of everyday payments.
    [ValidateRange(0, 1800)]
    [int]$TrafficSeconds = 90,

    # Payments per second meanwhile.
    [ValidateRange(1, 100)]
    [double]$Tps = 6
)

$ErrorActionPreference = "Stop"
$ApiUrl = $ApiUrl.TrimEnd("/")
$mpin = "48261"
$script:tokens = $null

function Invoke-Api {
    param([string]$Method, [string]$Path, $Body = $null, [switch]$Anonymous)
    $headers = @{}
    if (-not $Anonymous -and $script:tokens) { $headers["Authorization"] = "Bearer $($script:tokens.accessToken)" }
    $arguments = @{ Method = $Method; Uri = "$ApiUrl$Path"; Headers = $headers; ContentType = "application/json" }
    if ($null -ne $Body) { $arguments["Body"] = ($Body | ConvertTo-Json -Depth 5 -Compress) }
    try {
        return Invoke-RestMethod @arguments
    }
    catch {
        $status = $_.Exception.Response.StatusCode.value__
        if ($status -eq 401 -and -not $Anonymous -and $script:tokens) {
            # The access token expired during a long seed: refresh it once and try again.
            $script:tokens = Invoke-RestMethod -Method Post -Uri "$ApiUrl/api/identity/auth/refresh" -ContentType "application/json" `
                -Body (@{ refreshToken = $script:tokens.refreshToken } | ConvertTo-Json)
            $headers["Authorization"] = "Bearer $($script:tokens.accessToken)"
            return Invoke-RestMethod @arguments
        }
        $detail = $_.ErrorDetails.Message
        throw "$Method $Path failed ($status): $detail"
    }
}

# The newest code texted to the number after $after (the development SMS inbox).
function Get-Code {
    param([string]$Phone, [datetime]$After)
    for ($try = 0; $try -lt 30; $try++) {
        # No @(...): PowerShell 7 returns a JSON array as one object, and wrapping it would nest it.
        $messages = Invoke-Api GET "/api/identity/dev/sms?phoneNumber=$Phone" -Anonymous
        foreach ($message in $messages) {
            if ([datetime]$message.sentAt -gt $After -and $message.message -match "\b(\d{6})\b") { return $Matches[1] }
        }
        Start-Sleep -Milliseconds 500
    }
    throw "No code reached the development SMS inbox for $Phone. Is the platform running in Development?"
}

Write-Host "WalletPK demo data -> $ApiUrl" -ForegroundColor Cyan
try {
    Invoke-RestMethod -Uri "$ApiUrl/api/simulation/scenarios" -TimeoutSec 10 | Out-Null
}
catch {
    if ($_.Exception.Response.StatusCode.value__ -ne 401) {
        throw "The gateway at $ApiUrl does not answer. Start the platform first: docker compose --profile apps up -d"
    }
}

# ---- A staff user of the script's own, made an admin ----
$phone = "0300" + (Get-Random -Minimum 1000000 -Maximum 9999999)
$started = (Get-Date).ToUniversalTime().AddSeconds(-5)
Invoke-Api POST "/api/identity/auth/register" @{ phoneNumber = $phone } -Anonymous | Out-Null
$code = Get-Code $phone $started
$ticket = Invoke-Api POST "/api/identity/auth/register/verify-otp" @{ phoneNumber = $phone; code = $code } -Anonymous
Invoke-Api POST "/api/identity/auth/register/set-mpin" @{ registrationToken = $ticket.registrationToken; mpin = $mpin; confirmMpin = $mpin } -Anonymous | Out-Null

$loginAt = (Get-Date).ToUniversalTime().AddSeconds(-1)
$challenge = Invoke-Api POST "/api/identity/auth/login" @{ phoneNumber = $phone; mpin = $mpin; installationId = [guid]::NewGuid().ToString(); deviceName = "Seed script" } -Anonymous
$code = Get-Code $phone $loginAt
$script:tokens = Invoke-Api POST "/api/identity/auth/login/verify-device" @{ challengeId = $challenge.challengeId; code = $code } -Anonymous
Invoke-Api PUT "/api/identity/dev/role" @{ role = "admin" } | Out-Null
$script:tokens = Invoke-Api POST "/api/identity/auth/refresh" @{ refreshToken = $script:tokens.refreshToken } -Anonymous
Write-Host "Signed in as a staff admin ($phone)."

# ---- Run the Demo data scenario and follow it ----
$parameters = @{ customers = $Customers; unverified = $Unverified; trafficSeconds = $TrafficSeconds; tps = $Tps }
$run = Invoke-Api POST "/api/simulation/scenarios/DEMO/run" @{ parameters = $parameters }
Write-Host "Started run $($run.id). Watch it live at http://localhost:3000/sim/runs/$($run.id)" -ForegroundColor Cyan

$lastStage = ""
do {
    Start-Sleep -Seconds 3
    $run = Invoke-Api GET "/api/simulation/runs/$($run.id)"
    if ($run.stage -ne $lastStage) {
        Write-Host ("[{0,3}%] {1}" -f $run.progress, $run.stage)
        $lastStage = $run.stage
    }
} while ($run.status -eq "Running")

Write-Host ""
foreach ($check in $run.checks) {
    $mark = if ($check.passed) { "ok  " } else { "FAIL" }
    $colour = if ($check.passed) { "Green" } else { "Red" }
    Write-Host ("{0} {1}: {2} (expected {3})" -f $mark, $check.name, $check.actual, $check.expected) -ForegroundColor $colour
}
if ($run.error) { Write-Host $run.error -ForegroundColor Red }

Write-Host ""
if ($run.status -eq "Passed") {
    Write-Host "Done. Open http://localhost:3000/ops (Customers, Fraud alerts, Dead letters, Reconciliation) and http://localhost:3000/sim." -ForegroundColor Green
    Write-Host "The stuck K-Electric bill appears under Dead letters about 10 minutes from now."
    exit 0
}

Write-Host "The demo data run ended $($run.status). Its report: http://localhost:3000/sim/runs/$($run.id)" -ForegroundColor Yellow
exit 1
