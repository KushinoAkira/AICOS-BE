[CmdletBinding()]
param(
    [switch]$Apply,
    [string]$SuperAdminLogin = 'admin@aicos.local',
    [pscredential]$SuperAdminCredential,
    [ValidateRange(1024, 65535)][int]$GatewayPort = 8081,
    [string]$SecretPath = (Join-Path $env:LOCALAPPDATA 'AICOS\payos-staff\credentials.dpapi.json'),
    [string]$TunnelPath = (Join-Path $env:LOCALAPPDATA 'AICOS\payos-staff\tunnel-session.json')
)
# After a new Quick Tunnel: point the PayOS provider callback URL at the live tunnel webhook (PayOsStaffPolicy needs its host to equal ReturnUrl's).
# Only the callback URL changes; keys are kept (omitted), the provider stays enabled. Without -Apply it only checks.
$ErrorActionPreference = 'Stop'; $ProgressPreference = 'SilentlyContinue'
$Gateway = 'http://127.0.0.1:' + $GatewayPort
$uri = [Uri]$Gateway
if (-not $uri.IsLoopback -or $uri.Host -ne '127.0.0.1') { throw 'Gateway target must be loopback 127.0.0.1.' }
function Invoke-Api([string]$Method, [string]$Path, $Body = $null, [string]$Token = $null) {
    $p = @{ Uri = $Gateway + $Path; Method = $Method; ContentType = 'application/json; charset=utf-8'; TimeoutSec = 30; ErrorAction = 'Stop' }
    if ($Token) { $p.Headers = @{ Authorization = 'Bearer ' + $Token } }
    if ($null -ne $Body) { $p.Body = [Text.Encoding]::UTF8.GetBytes(($Body | ConvertTo-Json -Depth 8 -Compress)) }
    try { return Invoke-RestMethod @p } catch { $s = if ($_.Exception.Response) { [int]$_.Exception.Response.StatusCode } else { 'unreachable' }; throw ('Stopped: ' + $Method + ' ' + $Path + ' (' + $s + '). Response body and secrets omitted.') }
}
function ConvertTo-PlainText([Security.SecureString]$S) { $b = [Runtime.InteropServices.Marshal]::SecureStringToBSTR($S); try { [Runtime.InteropServices.Marshal]::PtrToStringBSTR($b) } finally { [Runtime.InteropServices.Marshal]::ZeroFreeBSTR($b) } }
$tunnel = Get-Content -LiteralPath $TunnelPath -Raw | ConvertFrom-Json
if (-not (Get-Process -Id $tunnel.ProcessId -ErrorAction SilentlyContinue)) { throw 'The recorded tunnel is not running.' }
if ($tunnel.WebhookUrl -notmatch '^https://[a-z0-9-]+\.trycloudflare\.com/api/v1/payments/payos/webhook$') { throw 'Unexpected webhook URL in the tunnel record.' }
$file = Get-Content -LiteralPath $SecretPath -Raw | ConvertFrom-Json
$clientId = ConvertTo-SecureString $file.ClientId
if ($SuperAdminCredential) { $login = $SuperAdminCredential.UserName; $password = $SuperAdminCredential.Password } else { $login = $SuperAdminLogin; $password = Read-Host 'SuperAdmin password (hidden)' -AsSecureString }
$auth = $null
try {
    $auth = Invoke-Api POST '/api/v1/identity/auth/login' @{ login = $login; password = (ConvertTo-PlainText $password) }
    $me = Invoke-Api GET '/api/v1/identity/auth/me' $null $auth.accessToken
    if ($me.role -ne 'SuperAdmin') { throw 'Not a SuperAdmin.' }
    $provider = @(Invoke-Api GET '/api/v1/payments/providers' $null $auth.accessToken | Where-Object { $_ -and $_.code -eq 'PayOS' })
    if ($provider.Count -ne 1 -or -not $provider[0].isEnabled -or -not $provider[0].hasApiKey -or -not $provider[0].hasSecretKey) { throw 'PayOS provider is not in the expected state (one row, enabled, both keys).' }
    Write-Output ('Provider callback is ' + $(if ($provider[0].callbackUrl -eq $tunnel.WebhookUrl) { 'ALREADY the live tunnel.' } else { 'NOT the live tunnel yet.' }))
    if ($provider[0].callbackUrl -eq $tunnel.WebhookUrl) { return }
    if (-not $Apply) { Write-Output 'CHECK ONLY: -Apply would set the callback URL to the live tunnel webhook.'; return }
    $null = Invoke-Api PUT ('/api/v1/payments/providers/' + $provider[0].id) @{ displayName = $provider[0].displayName; mode = 'Sandbox'; merchantId = (ConvertTo-PlainText $clientId); callbackUrl = $tunnel.WebhookUrl } $auth.accessToken
    $after = @(Invoke-Api GET '/api/v1/payments/providers' $null $auth.accessToken | Where-Object { $_.code -eq 'PayOS' })
    if ($after.Count -ne 1 -or $after[0].callbackUrl -ne $tunnel.WebhookUrl -or -not $after[0].isEnabled -or -not $after[0].hasApiKey -or -not $after[0].hasSecretKey) { throw 'Read-back mismatch.' }
    Write-Output 'UPDATED: provider callback URL = live tunnel webhook; provider still enabled; keys kept.'
} finally {
    if ($auth -and $auth.refreshToken) { try { $null = Invoke-Api POST '/api/v1/identity/auth/logout' @{ refreshToken = $auth.refreshToken } } catch { } }
    $clientId.Dispose(); if (-not $SuperAdminCredential -and $password) { $password.Dispose() }
}
