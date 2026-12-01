[CmdletBinding()]
param(
    [switch]$Check,
    [switch]$Apply,
    [string]$SuperAdminLogin,
    [string]$BrandAdminLogin = 'admin@aicos-cashier-local.test',
    [pscredential]$SuperAdminCredential,
    [pscredential]$BrandAdminCredential,
    [ValidateRange(1024, 65535)][int]$GatewayPort = 8081,
    [string]$SecretPath = (Join-Path $env:LOCALAPPDATA 'AICOS\payos-staff\credentials.dpapi.json')
)
# Gate A (REAL_PAYOS_ACTIVATION_RUNBOOK.md): load the DPAPI-protected payOS keys into the PayOS provider row and create a DISABLED
# merchant setting for ONE branch. It never enables anything, never calls payOS, never opens ingress, never creates a payment.
#   (no switch) prints the plan and does nothing.
#   -Check      read-only: decrypts nothing to text, logs in, runs every precondition with GET requests only.
#   -Apply      repeats -Check, then POST /providers (disabled) + PUT /merchant-settings (disabled) + read-back verification.
# Keys travel only DPAPI file -> process memory -> loopback Gateway. Nothing is written to disk, logged or printed.
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'

$Gateway = 'http://127.0.0.1:' + $GatewayPort   # 8081 in real use; another port only for the offline mock test
$TenantId = 'a9bb6a51-d073-4a4b-8c7d-b0f9dd731ef0'
$BranchId = '4b0d7554-ce15-411c-b7bf-86a7540f7448'   # Nguyen Hue (Q.1), the only pilot branch

if ($Check -and $Apply) { throw 'Choose -Check or -Apply, not both.' }
if (-not $Check -and -not $Apply) {
    Write-Output 'Plan only (no network, no file read). Gate A steps:'
    Write-Output (' 1. Read the DPAPI file (' + $SecretPath + ') and confirm ClientId/ApiKey/ChecksumKey/ReceivingAccountNumber exist.')
    Write-Output ' 2. Log in as SuperAdmin and as the tenant BrandAdmin (passwords typed hidden); confirm roles and tenant.'
    Write-Output ' 3. Confirm via GET: no PayOS provider yet, no PayOS merchant setting, pilot branch exists and is Active.'
    Write-Output ' 4. -Apply only: POST /api/v1/payments/providers (code PayOS, Sandbox enum, keys) -> created DISABLED, no callbackUrl.'
    Write-Output ' 5. -Apply only: PUT /api/v1/payments/merchant-settings for the pilot branch with isEnabled=false.'
    Write-Output ' 6. Read back booleans only; log both users out. Payments__PayOs__StaffPaymentsEnabled stays unset (OFF).'
    return
}

# Keys must never leave this machine: the only accepted target is the loopback Gateway.
$uri = [Uri]$Gateway
if (-not $uri.IsLoopback -or $uri.Scheme -ne 'http' -or $uri.Host -ne '127.0.0.1') { throw 'Gateway target must be loopback 127.0.0.1.' }

function Invoke-Api([string]$Method, [string]$Path, $Body = $null, [string]$Token = $null) {
    $parameters = @{ Uri = $Gateway + $Path; Method = $Method; ContentType = 'application/json; charset=utf-8'; TimeoutSec = 30; ErrorAction = 'Stop' }
    if ($Token) { $parameters.Headers = @{ Authorization = 'Bearer ' + $Token } }
    if ($null -ne $Body) { $parameters.Body = [Text.Encoding]::UTF8.GetBytes(($Body | ConvertTo-Json -Depth 8 -Compress)) }
    try { return Invoke-RestMethod @parameters }
    catch {
        $status = if ($_.Exception.Response) { [int]$_.Exception.Response.StatusCode } else { 'unreachable' }
        throw ('Gate A stopped: ' + $Method + ' ' + $Path + ' (' + $status + '). Response body and secrets omitted.')
    }
}

function ConvertTo-PlainText([Security.SecureString]$Secure) {
    $pointer = [Runtime.InteropServices.Marshal]::SecureStringToBSTR($Secure)
    try { return [Runtime.InteropServices.Marshal]::PtrToStringBSTR($pointer) }
    finally { [Runtime.InteropServices.Marshal]::ZeroFreeBSTR($pointer) }
}

function Read-Login([string]$Role, [string]$Login, [pscredential]$Credential) {
    if ($Credential) { $Login = $Credential.UserName; $password = $Credential.Password }
    else {
        if (-not $Login) { $Login = Read-Host ($Role + ' login (email or username)') }
        $password = Read-Host ($Role + ' password (hidden)') -AsSecureString
    }
    try {
        $auth = Invoke-Api POST '/api/v1/identity/auth/login' @{ login = $Login; password = (ConvertTo-PlainText $password) }
    } finally { if (-not $Credential) { $password.Dispose() } }
    $me = Invoke-Api GET '/api/v1/identity/auth/me' $null $auth.accessToken
    if ($me.role -ne $Role) { throw ('Signed-in account is not ' + $Role + '.') }
    return [pscustomobject]@{ Token = $auth.accessToken; Refresh = $auth.refreshToken; Me = $me }
}

# 1. DPAPI file: structure only. ConvertTo-SecureString proves the current user can decrypt it; no plaintext is produced here.
if (-not (Test-Path -LiteralPath $SecretPath)) { throw 'No protected payOS credentials. Run Save-PayOsLocalCredentials.ps1 first (Gate A step A1).' }
$file = Get-Content -LiteralPath $SecretPath -Raw | ConvertFrom-Json
if ($file.Format -ne 'AICOS-payOS-DPAPI-v1') { throw 'Unexpected credential file format.' }
$secure = @{}
foreach ($name in @('ClientId', 'ApiKey', 'ChecksumKey', 'ReceivingAccountNumber')) {
    if (-not $file.$name) { throw ('Credential field missing: ' + $name) }
    $secure[$name] = ConvertTo-SecureString $file.$name
    if ($secure[$name].Length -eq 0) { throw ('Credential field empty: ' + $name) }
}
Write-Output 'PASS DPAPI file: 4 fields present and decryptable by this user (values not read out).'

$superAdmin = $null; $brandAdmin = $null
try {
    # 2. Roles and tenant.
    $superAdmin = Read-Login 'SuperAdmin' $SuperAdminLogin $SuperAdminCredential
    $brandAdmin = Read-Login 'BrandAdmin' $BrandAdminLogin $BrandAdminCredential
    if ($brandAdmin.Me.tenantId -ne $TenantId) { throw 'BrandAdmin does not belong to the expected tenant.' }
    Write-Output 'PASS identities: SuperAdmin and the tenant BrandAdmin verified.'

    # 3. Preconditions, GET only.
    $providers = @(Invoke-Api GET '/api/v1/payments/providers' $null $superAdmin.Token | Where-Object { $_ })
    if (@($providers | Where-Object { $_.code -eq 'PayOS' }).Count) { throw 'A PayOS provider already exists. Nothing is overwritten; review it manually.' }
    $settings = @(Invoke-Api GET '/api/v1/payments/merchant-settings' $null $brandAdmin.Token | Where-Object { $_ })
    if (@($settings | Where-Object { $_.providerCode -eq 'PayOS' }).Count) { throw 'A PayOS merchant setting already exists. Nothing is overwritten; review it manually.' }
    $branches = Invoke-Api GET '/api/v1/identity/branches/?pageSize=100' $null $brandAdmin.Token
    $pilot = @($branches.items | Where-Object { $_.id -eq $BranchId })
    if ($pilot.Count -ne 1 -or $pilot[0].status -ne 'Active') { throw 'Pilot branch not found or not Active.' }
    Write-Output ('PASS preconditions: no PayOS provider, no PayOS merchant setting (' + $settings.Count + ' other settings), pilot branch Active.')
    if ($Check) { Write-Output 'CHECK ONLY: nothing was created or changed.'; return }

    # 4-5. Write, both DISABLED.
    $created = Invoke-Api POST '/api/v1/payments/providers' @{
        code = 'PayOS'; displayName = 'payOS'; mode = 'Sandbox'; merchantId = (ConvertTo-PlainText $secure.ClientId)
        apiKey = (ConvertTo-PlainText $secure.ApiKey); secretKey = (ConvertTo-PlainText $secure.ChecksumKey)
    } $superAdmin.Token
    if ($created.isEnabled) { throw 'Provider was created enabled; disable it manually now (PATCH /providers/{id}/status).' }
    Write-Output 'CREATED provider PayOS (disabled).'
    $null = Invoke-Api PUT '/api/v1/payments/merchant-settings' @{ branchId = $BranchId; providerCode = 'PayOS'; isEnabled = $false } $brandAdmin.Token
    Write-Output 'CREATED merchant setting for the pilot branch (disabled).'

    # 6. Read-back, booleans only.
    $provider = @(Invoke-Api GET '/api/v1/payments/providers' $null $superAdmin.Token | Where-Object { $_.code -eq 'PayOS' })
    if ($provider.Count -ne 1 -or $provider[0].isEnabled -or -not $provider[0].hasApiKey -or -not $provider[0].hasSecretKey -or -not $provider[0].merchantId) { throw 'Provider read-back mismatch.' }
    $rows = @(Invoke-Api GET '/api/v1/payments/merchant-settings' $null $brandAdmin.Token | Where-Object { $_.providerCode -eq 'PayOS' })
    if ($rows.Count -ne 1 -or $rows[0].branchId -ne $BranchId -or $rows[0].isEnabled) { throw 'Merchant setting read-back mismatch (must be exactly the pilot branch, disabled, no brand-wide row).' }
    Write-Output 'PASS read-back: provider disabled with keys stored; exactly one disabled PayOS setting, for the pilot branch only.'
    Write-Output 'StaffPaymentsEnabled is untouched (OFF). No payOS call, no ingress, no payment.'
} finally {
    foreach ($session in @($superAdmin, $brandAdmin)) {
        if ($session -and $session.Refresh) { try { $null = Invoke-Api POST '/api/v1/identity/auth/logout' @{ refreshToken = $session.Refresh } } catch { } }
    }
    foreach ($value in $secure.Values) { $value.Dispose() }
}
