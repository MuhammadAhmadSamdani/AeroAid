<#
.SYNOPSIS
  One-time setup of an AeroAid Ground Station for the Firebase cloud link.

.DESCRIPTION
  1. Signs in to (or, with -CreateAccount, creates) the Firebase e-mail/password account the Ground Station
     will use. The password is used for this sign-in only and is never written to disk.
  2. Makes that account the owner of the station (/aeroaid/v1/stations/<StationId>/owner). This uses YOUR
     Firebase CLI login (project admin), exactly like the web app's `npm run provision`. No service-account
     key is used or stored. An existing different owner is never replaced unless -Force is given.
  3. Optionally (-WriteConfig) writes aeroaid-cloud.json (no secrets) to the Mission Planner user-data folder
     so the Ground Station picks up the station ID, database URL and website URL on start.

  After this, open the Ground Station > Cloud Connection, sign in with the same e-mail/password and press Connect.

.PARAMETER StationId
  Station ID, default aeroaid-01. Lower-case letters, digits and '-', 3-32 characters.

.PARAMETER Email
  E-mail of the station-owner account.

.PARAMETER CreateAccount
  Create the account if it does not exist yet.

.PARAMETER Force
  Replace an existing, different owner of the station. Only use this if you know the old owner account is gone.

.PARAMETER WebsiteUrl
  URL of the AeroAid web app (written to aeroaid-cloud.json with -WriteConfig). Default: the production deployment.

.EXAMPLE
  .\Setup-AeroAidCloud.ps1 -Email station@example.org -CreateAccount -WriteConfig
#>
[CmdletBinding()]
param(
    [string]$StationId = "aeroaid-01",
    [Parameter(Mandatory = $true)][string]$Email,
    [switch]$CreateAccount,
    # optional, for automation; otherwise the password is prompted for
    [SecureString]$Password,
    [switch]$Force,
    [switch]$WriteConfig,
    [string]$WebsiteUrl = "https://aeroaid-webite.vercel.app",
    [string]$StationName = "AeroAid Ground Station",
    [string]$ProjectId = "aeroaid-6dce2",
    [string]$DatabaseUrl = "https://aeroaid-6dce2-default-rtdb.asia-southeast1.firebasedatabase.app",
    # public Firebase web client key (identifies the project; not a secret)
    [string]$ApiKey = "AIzaSyC74GSeGVESPzO1Yn8x5dJRdmFgSqbjq9Q"
)

$ErrorActionPreference = "Stop"
[Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12

function Fail($msg) { Write-Host "ERROR: $msg" -ForegroundColor Red; exit 1 }
function Step($msg) { Write-Host "==> $msg" -ForegroundColor Yellow }

if ($StationId -notmatch '^[a-z0-9][a-z0-9-]{2,31}$') { Fail "Invalid station ID '$StationId'." }
if ($StationId.StartsWith("sim-")) { Fail "Station IDs starting with 'sim-' are reserved for simulators and tests." }
$DatabaseUrl = $DatabaseUrl.TrimEnd('/')

function Read-RestError($err) {
    try {
        $stream = $err.Exception.Response.GetResponseStream()
        $text = (New-Object IO.StreamReader($stream)).ReadToEnd()
        $j = $text | ConvertFrom-Json
        if ($j.error.message) { return $j.error.message }
        if ($j.error) { return $j.error }
        return $text
    } catch { return $err.Exception.Message }
}

# ---------------------------------------------------------------- 1. Firebase CLI admin session
Step "Checking the Firebase CLI login (project admin)"
if (-not (Get-Command firebase -ErrorAction SilentlyContinue)) {
    Fail "The Firebase CLI is not installed. Install it with: npm install -g firebase-tools   then run: firebase login"
}
# any authenticated CLI call refreshes the cached access token
# (through cmd so the CLI's progress output on stderr is not turned into a PowerShell error)
$projects = & cmd.exe /c "firebase projects:list --json 2>nul" | Out-String
# judge by the JSON, not the exit code: node can crash on exit (0xC0000409) after printing a valid result
$ok = $false
try { $ok = (($projects | ConvertFrom-Json).result | Where-Object { $_.projectId -eq $ProjectId }) -ne $null } catch { }
if (-not $ok) {
    Fail "The Firebase CLI is not logged in with access to project '$ProjectId'. Run: firebase login"
}
$cfgFile = Join-Path $env:USERPROFILE ".config\configstore\firebase-tools.json"
if (-not (Test-Path $cfgFile)) { Fail "Firebase CLI token cache not found ($cfgFile). Run: firebase login" }
$adminToken = (Get-Content $cfgFile -Raw | ConvertFrom-Json).tokens.access_token
if (-not $adminToken) { Fail "No Firebase CLI access token found. Run: firebase login" }

# ---------------------------------------------------------------- 2. station account
$secure = if ($Password) { $Password } else { Read-Host -AsSecureString "Password for $Email" }
$bstr = [Runtime.InteropServices.Marshal]::SecureStringToBSTR($secure)
try { $plain = [Runtime.InteropServices.Marshal]::PtrToStringBSTR($bstr) }
finally { [Runtime.InteropServices.Marshal]::ZeroFreeBSTR($bstr) }
if ($plain.Length -lt 6) { Fail "Firebase requires a password of at least 6 characters." }

$body = @{ email = $Email; password = $plain; returnSecureToken = $true } | ConvertTo-Json
$session = $null
Step "Signing in as $Email"
try {
    $session = Invoke-RestMethod -Method Post -ContentType "application/json" -Body $body `
        -Uri "https://identitytoolkit.googleapis.com/v1/accounts:signInWithPassword?key=$ApiKey"
} catch {
    $why = Read-RestError $_
    if ($CreateAccount -and ($why -match "EMAIL_NOT_FOUND|INVALID_LOGIN_CREDENTIALS")) {
        Step "Creating the account $Email"
        try {
            $session = Invoke-RestMethod -Method Post -ContentType "application/json" -Body $body `
                -Uri "https://identitytoolkit.googleapis.com/v1/accounts:signUp?key=$ApiKey"
        } catch { Fail ("Could not create the account: " + (Read-RestError $_)) }
    } else {
        Fail ("Sign-in failed: $why" + $(if (-not $CreateAccount) { "  (use -CreateAccount to create a new account)" } else { "" }))
    }
}
$plain = $null; $body = $null
$uid = $session.localId
Write-Host "    uid: $uid"

# ---------------------------------------------------------------- 3. ownership
$ownerUrl = "$DatabaseUrl/aeroaid/v1/stations/$StationId/owner.json?access_token=$adminToken"
Step "Provisioning $uid as the owner of station '$StationId'"
# read the raw JSON (Windows PowerShell turns a JSON null into the string "null")
$current = (Invoke-WebRequest -UseBasicParsing -Method Get -Uri $ownerUrl).Content | ConvertFrom-Json
if ($current -and $current -ne $uid) {
    if (-not $Force) { Fail "Station '$StationId' is already owned by uid $current. Re-run with -Force only if that account is no longer used." }
    Write-Host "    replacing previous owner $current (-Force)" -ForegroundColor Magenta
}
if ($current -eq $uid) {
    Write-Host "    already the owner - nothing to change"
} else {
    Invoke-RestMethod -Method Put -Uri $ownerUrl -ContentType "application/json" -Body ('"' + $uid + '"') | Out-Null
}

# verify as the station account itself (the rules let the owner read /owner)
$check = (Invoke-WebRequest -UseBasicParsing -Method Get -Uri "$DatabaseUrl/aeroaid/v1/stations/$StationId/owner.json?auth=$($session.idToken)").Content | ConvertFrom-Json
if ($check -ne $uid) { Fail "Verification failed: the station account cannot read itself as owner." }
Write-Host "    verified: the account owns '$StationId'" -ForegroundColor Green

# ---------------------------------------------------------------- 4. optional config file
if ($WriteConfig) {
    $dir = Join-Path ([Environment]::GetFolderPath("MyDocuments")) "Mission Planner"
    New-Item -ItemType Directory -Force -Path $dir | Out-Null
    $file = Join-Path $dir "aeroaid-cloud.json"
    $cfg = [ordered]@{
        projectId   = $ProjectId
        apiKey      = $ApiKey
        databaseURL = $DatabaseUrl
        stationId   = $StationId
        stationName = $StationName
        websiteUrl  = $WebsiteUrl
        email       = $Email
    }
    $cfg | ConvertTo-Json | Set-Content -Path $file -Encoding UTF8
    Write-Host "    wrote $file (contains no password or token)"
}

Write-Host ""
Write-Host "Done. In the Ground Station open 'Cloud Connection', sign in as $Email and press Connect." -ForegroundColor Green
exit 0
