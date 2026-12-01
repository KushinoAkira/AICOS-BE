[CmdletBinding()]
param(
    [switch]$Apply,
    [string]$BrandAdminLogin = 'admin@aicos-cashier-local.test',
    [pscredential]$BrandAdminCredential,
    [ValidateRange(1024, 65535)][int]$GatewayPort = 8081
)
# Offers the payOS QR to EVERY branch of the tenant by enabling a brand-wide PayOS merchant setting (branchId = null).
# The channel and its receiving account stay pinned to this tenant (Payments__PayOs__MerchantTenantId), so all branches share one account.
# Without -Apply it only reads and prints what would change. It never touches the provider, keys, flags or containers.
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$Gateway = 'http://127.0.0.1:' + $GatewayPort
$TenantId = 'a9bb6a51-d073-4a4b-8c7d-b0f9dd731ef0'
$uri = [Uri]$Gateway
if (-not $uri.IsLoopback -or $uri.Host -ne '127.0.0.1') { throw 'Gateway target must be loopback 127.0.0.1.' }

function Invoke-Api([string]$Method, [string]$Path, $Body = $null, [string]$Token = $null) {
    $parameters = @{ Uri = $Gateway + $Path; Method = $Method; ContentType = 'application/json; charset=utf-8'; TimeoutSec = 30; ErrorAction = 'Stop' }
    if ($Token) { $parameters.Headers = @{ Authorization = 'Bearer ' + $Token } }
    if ($null -ne $Body) { $parameters.Body = [Text.Encoding]::UTF8.GetBytes(($Body | ConvertTo-Json -Depth 8 -Compress)) }
    try { return Invoke-RestMethod @parameters }
    catch {
        $status = if ($_.Exception.Response) { [int]$_.Exception.Response.StatusCode } else { 'unreachable' }
        throw ('Stopped: ' + $Method + ' ' + $Path + ' (' + $status + '). Response body and secrets omitted.')
    }
}
function ConvertTo-PlainText([Security.SecureString]$Secure) {
    $pointer = [Runtime.InteropServices.Marshal]::SecureStringToBSTR($Secure)
    try { return [Runtime.InteropServices.Marshal]::PtrToStringBSTR($pointer) } finally { [Runtime.InteropServices.Marshal]::ZeroFreeBSTR($pointer) }
}

if ($BrandAdminCredential) { $login = $BrandAdminCredential.UserName; $password = $BrandAdminCredential.Password }
else { $login = $BrandAdminLogin; $password = Read-Host 'BrandAdmin password (hidden)' -AsSecureString }
$auth = $null
try {
    $auth = Invoke-Api POST '/api/v1/identity/auth/login' @{ login = $login; password = (ConvertTo-PlainText $password) }
    $me = Invoke-Api GET '/api/v1/identity/auth/me' $null $auth.accessToken
    if ($me.role -ne 'BrandAdmin' -or $me.tenantId -ne $TenantId) { throw 'Not the BrandAdmin of the expected tenant.' }
    $rows = @(Invoke-Api GET '/api/v1/payments/merchant-settings' $null $auth.accessToken | Where-Object { $_ -and $_.providerCode -eq 'PayOS' })
    $brandWide = @($rows | Where-Object { -not $_.branchId })
    Write-Output ('PayOS settings now: ' + $rows.Count + ' row(s); brand-wide: ' + $brandWide.Count + ($(if ($brandWide.Count) { ', enabled=' + $brandWide[0].isEnabled } else { '' })))
    if ($brandWide.Count -gt 1) { throw 'More than one brand-wide PayOS setting; review manually.' }
    if ($brandWide.Count -eq 1 -and $brandWide[0].isEnabled) { Write-Output 'Already enabled for all branches. Nothing to do.'; return }
    if (-not $Apply) { Write-Output 'CHECK ONLY: -Apply would enable PayOS for every branch of this tenant (brand-wide setting).'; return }
    $null = Invoke-Api PUT '/api/v1/payments/merchant-settings' @{ providerCode = 'PayOS'; isEnabled = $true } $auth.accessToken
    $after = @(Invoke-Api GET '/api/v1/payments/merchant-settings' $null $auth.accessToken | Where-Object { $_ -and $_.providerCode -eq 'PayOS' -and -not $_.branchId })
    if ($after.Count -ne 1 -or -not $after[0].isEnabled) { throw 'Read-back mismatch: the brand-wide PayOS setting is not enabled.' }
    Write-Output 'ENABLED: PayOS is now offered to every branch of this tenant (brand-wide setting). Provider, keys and flags unchanged.'
} finally {
    if ($auth -and $auth.refreshToken) { try { $null = Invoke-Api POST '/api/v1/identity/auth/logout' @{ refreshToken = $auth.refreshToken } } catch { } }
    if (-not $BrandAdminCredential -and $password) { $password.Dispose() }
}
