[CmdletBinding()]
param(
    [switch]$Check,
    [switch]$Apply,
    [string]$SuperAdminLogin,
    [string]$BrandAdminLogin = 'admin@aicos-cashier-local.test',
    [pscredential]$SuperAdminCredential,
    [pscredential]$BrandAdminCredential,
    [ValidateRange(1024, 65535)][int]$GatewayPort = 8081,
    [string]$SecretPath = (Join-Path $env:LOCALAPPDATA 'AICOS\payos-staff\credentials.dpapi.json'),
    [string]$TunnelPath = (Join-Path $env:LOCALAPPDATA 'AICOS\payos-staff\tunnel-session.json')
)
# Gate C3 (REAL_PAYOS_ACTIVATION_RUNBOOK.md), part 1 of 2: set the provider callback URL to the live tunnel webhook, enable the PayOS provider
# and enable the PayOS merchant setting of the ONE pilot branch. The shared flag Payments__PayOs__StaffPaymentsEnabled is NOT touched here
# (it is a container variable, set in part 2), so after this script staff still cannot create a payOS payment.
#   (no switch) plan only.  -Check read-only.  -Apply = Check + the three changes + read-back.
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$Gateway = 'http://127.0.0.1:' + $GatewayPort
$TenantId = 'a9bb6a51-d073-4a4b-8c7d-b0f9dd731ef0'
$BranchId = '4b0d7554-ce15-411c-b7bf-86a7540f7448'   # Nguyen Hue (Q.1)

if ($Check -and $Apply) { throw 'Choose -Check or -Apply, not both.' }
if (-not $Check -and -not $Apply) {
    Write-Output 'Plan only. Gate C3 part 1:'
    Write-Output ' 1. Read tunnel-session.json: the tunnel process must be running; webhook URL = its WebhookUrl.'
    Write-Output ' 2. Log in as SuperAdmin and BrandAdmin (hidden passwords); verify roles and tenant.'
    Write-Output ' 3. Require: provider PayOS exists, disabled, has both keys; exactly one PayOS merchant setting, pilot branch, disabled.'
    Write-Output ' 4. -Apply only: PUT /providers/{id} (callbackUrl = tunnel webhook; merchantId re-sent from DPAPI; keys untouched), PATCH /providers/{id}/status enable.'
    Write-Output ' 5. -Apply only: PUT /merchant-settings pilot branch isEnabled=true. Read back. StaffPaymentsEnabled is NOT changed.'
    return
}
$uri = [Uri]$Gateway
if (-not $uri.IsLoopback -or $uri.Scheme -ne 'http' -or $uri.Host -ne '127.0.0.1') { throw 'Gateway target must be loopback 127.0.0.1.' }

function Invoke-Api([string]$Method, [string]$Path, $Body = $null, [string]$Token = $null) {
    $parameters = @{ Uri = $Gateway + $Path; Method = $Method; ContentType = 'application/json; charset=utf-8'; TimeoutSec = 30; ErrorAction = 'Stop' }
    if ($Token) { $parameters.Headers = @{ Authorization = 'Bearer ' + $Token } }
    if ($null -ne $Body) { $parameters.Body = [Text.Encoding]::UTF8.GetBytes(($Body | ConvertTo-Json -Depth 8 -Compress)) }
    try { return Invoke-RestMethod @parameters }
    catch {
        $status = if ($_.Exception.Response) { [int]$_.Exception.Response.StatusCode } else { 'unreachable' }
        throw ('Gate C3 stopped: ' + $Method + ' ' + $Path + ' (' + $status + '). Response body and secrets omitted.')
    }
}
function ConvertTo-PlainText([Security.SecureString]$Secure) {
    $pointer = [Runtime.InteropServices.Marshal]::SecureStringToBSTR($Secure)
    try { return [Runtime.InteropServices.Marshal]::PtrToStringBSTR($pointer) } finally { [Runtime.InteropServices.Marshal]::ZeroFreeBSTR($pointer) }
}
function Read-Login([string]$Role, [string]$Login, [pscredential]$Credential) {
    if ($Credential) { $Login = $Credential.UserName; $password = $Credential.Password }
    else {
        if (-not $Login) { $Login = Read-Host ($Role + ' login (email or username)') }
        $password = Read-Host ($Role + ' password (hidden)') -AsSecureString
    }
    try { $auth = Invoke-Api POST '/api/v1/identity/auth/login' @{ login = $Login; password = (ConvertTo-PlainText $password) } }
    finally { if (-not $Credential) { $password.Dispose() } }
    $me = Invoke-Api GET '/api/v1/identity/auth/me' $null $auth.accessToken
    if ($me.role -ne $Role) { throw ('Signed-in account is not ' + $Role + '.') }
    return [pscustomobject]@{ Token = $auth.accessToken; Refresh = $auth.refreshToken; Me = $me }
}

# Tunnel must be the live, verified one.
if (-not (Test-Path -LiteralPath $TunnelPath)) { throw 'No tunnel record. Open the HTTPS ingress first (Gate B).' }
$tunnel = Get-Content -LiteralPath $TunnelPath -Raw | ConvertFrom-Json
if (-not (Get-Process -Id $tunnel.ProcessId -ErrorAction SilentlyContinue)) { throw 'The recorded tunnel process is not running; the URL is gone. Redo Gate B/C2.' }
if ($tunnel.WebhookUrl -notmatch '^https://[a-z0-9-]+\.trycloudflare\.com/api/v1/payments/payos/webhook$') { throw 'Unexpected webhook URL in the tunnel record.' }
Write-Output 'PASS tunnel: recorded process is running; webhook URL taken from the record.'

# DPAPI: only the ClientId is needed again, because PUT /providers replaces merchantId (keys are kept when omitted).
$file = Get-Content -LiteralPath $SecretPath -Raw | ConvertFrom-Json
if ($file.Format -ne 'AICOS-payOS-DPAPI-v1' -or -not $file.ClientId) { throw 'Unexpected credential file.' }
$clientId = ConvertTo-SecureString $file.ClientId

$superAdmin = $null; $brandAdmin = $null
try {
    $superAdmin = Read-Login 'SuperAdmin' $SuperAdminLogin $SuperAdminCredential
    $brandAdmin = Read-Login 'BrandAdmin' $BrandAdminLogin $BrandAdminCredential
    if ($brandAdmin.Me.tenantId -ne $TenantId) { throw 'BrandAdmin does not belong to the expected tenant.' }
    Write-Output 'PASS identities.'

    $providers = @(Invoke-Api GET '/api/v1/payments/providers' $null $superAdmin.Token | Where-Object { $_ })
    $provider = @($providers | Where-Object { $_.code -eq 'PayOS' })
    if ($provider.Count -ne 1 -or $provider[0].isEnabled -or -not $provider[0].hasApiKey -or -not $provider[0].hasSecretKey -or -not $provider[0].merchantId) { throw 'PayOS provider is not in the expected state (one row, disabled, both keys stored).' }
    $rows = @(Invoke-Api GET '/api/v1/payments/merchant-settings' $null $brandAdmin.Token | Where-Object { $_ -and $_.providerCode -eq 'PayOS' })
    if ($rows.Count -ne 1 -or $rows[0].branchId -ne $BranchId -or $rows[0].isEnabled) { throw 'PayOS merchant setting is not in the expected state (one row, pilot branch, disabled).' }
    Write-Output 'PASS preconditions: provider disabled with keys; one disabled merchant setting for the pilot branch.'
    if ($Check) { Write-Output 'CHECK ONLY: nothing was changed.'; return }

    $id = $provider[0].id
    $null = Invoke-Api PUT ('/api/v1/payments/providers/' + $id) @{
        displayName = $provider[0].displayName; mode = 'Sandbox'; merchantId = (ConvertTo-PlainText $clientId); callbackUrl = $tunnel.WebhookUrl
    } $superAdmin.Token
    Write-Output 'UPDATED provider callback URL.'
    $null = Invoke-Api PATCH ('/api/v1/payments/providers/' + $id + '/status') @{ isEnabled = $true } $superAdmin.Token
    Write-Output 'ENABLED provider PayOS.'
    $null = Invoke-Api PUT '/api/v1/payments/merchant-settings' @{ branchId = $BranchId; providerCode = 'PayOS'; isEnabled = $true } $brandAdmin.Token
    Write-Output 'ENABLED merchant setting for the pilot branch.'

    $after = @(Invoke-Api GET '/api/v1/payments/providers' $null $superAdmin.Token | Where-Object { $_.code -eq 'PayOS' })
    if ($after.Count -ne 1 -or -not $after[0].isEnabled -or $after[0].callbackUrl -ne $tunnel.WebhookUrl -or -not $after[0].hasApiKey -or -not $after[0].hasSecretKey) { throw 'Provider read-back mismatch.' }
    $afterRows = @(Invoke-Api GET '/api/v1/payments/merchant-settings' $null $brandAdmin.Token | Where-Object { $_ -and $_.providerCode -eq 'PayOS' })
    if ($afterRows.Count -ne 1 -or $afterRows[0].branchId -ne $BranchId -or -not $afterRows[0].isEnabled) { throw 'Merchant setting read-back mismatch.' }
    Write-Output 'PASS read-back: provider enabled with the tunnel callback and both keys kept; exactly one enabled PayOS setting, pilot branch only.'
    Write-Output 'StaffPaymentsEnabled is untouched: staff still cannot create payOS payments until part 2 (container variable).'
} finally {
    foreach ($session in @($superAdmin, $brandAdmin)) {
        if ($session -and $session.Refresh) { try { $null = Invoke-Api POST '/api/v1/identity/auth/logout' @{ refreshToken = $session.Refresh } } catch { } }
    }
    $clientId.Dispose()
}
