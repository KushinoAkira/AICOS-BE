# Creates .env.test from .env.test.example with random secrets. Never reads .env, never overwrites an existing .env.test.
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$target = Join-Path $root '.env.test'
if (Test-Path $target) { Write-Host '.env.test already exists - not touching it.'; exit 0 }

$rng = [Security.Cryptography.RandomNumberGenerator]::Create()
function New-Bytes([int]$count) { $b = New-Object byte[] $count; $rng.GetBytes($b); , $b }
function New-Text([int]$length) { ([Convert]::ToBase64String((New-Bytes 64)) -replace '[^A-Za-z0-9]', '').Substring(0, $length) }

$values = @{
    POSTGRES_PASSWORD   = New-Text 30
    SERVICE_DB_PASSWORD = New-Text 30
    REDIS_PASSWORD      = New-Text 30
    JWT_SIGNING_KEY     = New-Text 40
    PAYMENTS_SECRET_KEY = [Convert]::ToBase64String((New-Bytes 32))
    SEED_ADMIN_PASSWORD = (New-Text 14) + 'aA1!'
    PGADMIN_PASSWORD    = New-Text 20
    SESSION_BILLING_MACHINE_KEY = New-Text 40
    ORDER_CANCELLATION_MACHINE_KEY = New-Text 40
    TABLE_TRANSFER_MACHINE_KEY = New-Text 40
    CASHIER_SHIFTS_MACHINE_KEY = New-Text 40
}
$lines = Get-Content (Join-Path $root '.env.test.example') | ForEach-Object {
    $name = ($_ -split '=')[0]
    if ($values.ContainsKey($name)) { "$name=$($values[$name])" } else { $_ }
}
Set-Content -Path $target -Value $lines -Encoding ascii
Write-Host "Created $target"
