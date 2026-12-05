# Seed CapheNha sample accounts + branches on the Railway gateway.
# Usage (from Backend/):  pwsh ./scripts/seed-railway-caphenha.ps1
# Requires Backend/.deploy-secrets.local with SEED_ADMIN_* and CAPHENHA_BRAND_PASSWORD.
$ErrorActionPreference = "Stop"
$base = "https://gateway-production-1cc8bc43.up.railway.app/api/v1"
$secrets = @{}
Get-Content (Join-Path $PSScriptRoot "..\.deploy-secrets.local") | ForEach-Object {
  if ($_ -match "^(.*?)=(.*)$") { $secrets[$Matches[1]] = $Matches[2] }
}
if (-not $secrets.SEED_ADMIN_EMAIL -or -not $secrets.SEED_ADMIN_PASSWORD) {
  throw "Missing SEED_ADMIN_* in Backend/.deploy-secrets.local"
}
$brandPassword = $secrets.CAPHENHA_BRAND_PASSWORD
if (-not $brandPassword) {
  throw "Missing CAPHENHA_BRAND_PASSWORD in Backend/.deploy-secrets.local"
}

function Invoke-Json {
  param(
    [string]$Method,
    [string]$Url,
    [hashtable]$Headers = @{},
    $Body = $null,
    [switch]$AllowFail,
    [int]$Retries = 8
  )
  $payload = if ($null -eq $Body) { $null } else { ($Body | ConvertTo-Json -Depth 12 -Compress) }
  for ($i = 1; $i -le $Retries; $i++) {
    try {
      if ($null -eq $payload) {
        return Invoke-RestMethod -Method $Method -Uri $Url -Headers $Headers
      }
      return Invoke-RestMethod -Method $Method -Uri $Url -Headers $Headers -ContentType "application/json; charset=utf-8" -Body ([System.Text.Encoding]::UTF8.GetBytes($payload))
    } catch {
      $code = $_.Exception.Response.StatusCode.value__
      $detail = $null
      try {
        $reader = New-Object System.IO.StreamReader($_.Exception.Response.GetResponseStream())
        $detail = $reader.ReadToEnd()
      } catch { }
      if ($code -eq 429 -and $i -lt $Retries) {
        Start-Sleep -Seconds ([Math]::Min(20, 2 * $i))
        continue
      }
      if ($AllowFail -and $code -in 400, 409, 422) {
        Write-Host "  skip ($code): $detail"
        return $null
      }
      throw "HTTP $Method $Url failed ($code): $detail $($_.Exception.Message)"
    }
  }
}

function Login([string]$login, [string]$password) {
  Start-Sleep -Milliseconds 400
  return Invoke-Json -Method Post -Url "$base/identity/auth/login" -Body @{ login = $login; password = $password }
}

function AuthHeaders($token) { @{ Authorization = "Bearer $token" } }

function ItemsOf($response) {
  if ($null -eq $response) { return @() }
  if ($response -isnot [System.Array] -and $response.PSObject.Properties.Name -contains "items") { return @($response.items) }
  if ($response -is [System.Array]) { return @($response) }
  return @($response)
}

function Ymd([datetime]$d) { $d.ToString("yyyy-MM-dd") }

Write-Host "=== Railway CapheNha seed ==="
$admin = Login $secrets.SEED_ADMIN_EMAIL $secrets.SEED_ADMIN_PASSWORD
$adminH = AuthHeaders $admin.accessToken

Write-Host "[plans]"
$plans = ItemsOf (Invoke-Json -Method Get -Url "$base/identity/subscription-plans?pageSize=50" -Headers $adminH)
$standard = $plans | Where-Object { $_.tier -eq "Standard" -or $_.maxBranches -eq 5 } | Select-Object -First 1
if (-not $standard) {
  $standard = Invoke-Json -Method Post -Url "$base/identity/subscription-plans" -Headers $adminH -Body @{
    name = "Goi Chuoi Tieu Chuan - 5 Quan"
    tier = "Standard"
    fee = 0
    billingPeriod = "Monthly"
    maxBranches = 5
    maxStaffAccounts = 50
    description = "Demo Standard plan for CapheNha on Railway."
    maxTablesPerBranch = 100
  }
  Write-Host "  created plan $($standard.name) ($($standard.id))"
} else {
  Write-Host "  using plan $($standard.name) ($($standard.id))"
}

Write-Host "[tenant caphenha]"
$tenants = ItemsOf (Invoke-Json -Method Get -Url "$base/identity/tenants?pageSize=100" -Headers $adminH)
$cafe = $tenants | Where-Object { $_.code -eq "caphenha" } | Select-Object -First 1
if (-not $cafe) {
  $cafe = Invoke-Json -Method Post -Url "$base/identity/tenants" -Headers $adminH -Body @{
    name = "Ca phe Nha"
    code = "caphenha"
    planId = $standard.id
    firstAdmin = @{
      fullName = "Chu quan"
      email = "owner@caphenha.local"
      phone = "0901000001"
      password = $brandPassword
    }
  }
  Write-Host "  created tenant $($cafe.id) status=$($cafe.status)"
} else {
  Write-Host "  tenant exists $($cafe.id) status=$($cafe.status)"
}

if ("$($cafe.status)" -eq "AwaitingPayment") {
  Write-Host "[record subscription payment]"
  $sub = Invoke-Json -Method Get -Url "$base/identity/tenants/$($cafe.id)/subscription" -Headers $adminH
  if ([decimal]$sub.outstanding -gt 0) {
    $null = Invoke-Json -Method Post -Url "$base/identity/tenants/$($cafe.id)/subscription/payments" -Headers $adminH -Body @{
      amount = $sub.outstanding
      method = "Simulated"
      reference = "RAILWAY-DEMO"
    }
  }
  $cafe = Invoke-Json -Method Get -Url "$base/identity/tenants/$($cafe.id)" -Headers $adminH
  Write-Host "  tenant status now $($cafe.status)"
}

$owner = Login "owner@caphenha.local" $brandPassword
$ownerH = AuthHeaders $owner.accessToken
Write-Host "[brand profile]"
$null = Invoke-Json -Method Put -Url "$base/identity/brand/profile" -Headers $ownerH -Body @{
  name = "Ca phe Nha"
  description = "Ca phe phin & specialty — mang di nhanh, diem thuong moi ly."
  primaryColor = "#6F4E37"
  secondaryColor = "#C97B4A"
} -AllowFail

function Ensure-Branch($headers, [string]$name, [string]$address, [string]$phone) {
  $existing = ItemsOf (Invoke-Json -Method Get -Url "$base/identity/branches?pageSize=100" -Headers $headers)
  $hit = $existing | Where-Object { $_.name -eq $name } | Select-Object -First 1
  if ($hit) {
    Write-Host "  branch exists: $name ($($hit.id))"
    return $hit
  }
  $created = Invoke-Json -Method Post -Url "$base/identity/branches" -Headers $headers -Body @{
    name = $name; address = $address; phone = $phone
    openingTime = "07:00:00"; closingTime = "22:00:00"
  }
  Write-Host "  created branch: $name ($($created.id))"
  return $created
}

Write-Host "[branches]"
$q1 = Ensure-Branch $ownerH "Quan 1" "1 Nguyen Hue, Q1" "0281234567"
$td = Ensure-Branch $ownerH "Thu Duc" "1 Vo Van Ngan, Thu Duc" "0287654321"
$q3 = Ensure-Branch $ownerH "Quan 3" "88 Nguyen Thi Minh Khai, Q3" "0283456789"

function Ensure-User($headers, [string]$fullName, [string]$email, [string]$role, $branchId) {
  $users = ItemsOf (Invoke-Json -Method Get -Url "$base/identity/users?pageSize=100" -Headers $headers)
  $hit = $users | Where-Object { $_.email -eq $email } | Select-Object -First 1
  if ($hit) {
    Write-Host "  user exists: $email ($($hit.role))"
    return $hit
  }
  $body = @{
    fullName = $fullName
    email = $email
    password = $brandPassword
    role = $role
  }
  if ($branchId) { $body.branchId = $branchId }
  $created = Invoke-Json -Method Post -Url "$base/identity/users" -Headers $headers -Body $body
  Write-Host "  created user: $email ($role)"
  return $created
}

Write-Host "[staff users]"
$null = Ensure-User $ownerH "QL Quan 1" "manager@caphenha.local" "BranchManager" $q1.id
$null = Ensure-User $ownerH "Pha che" "barista@caphenha.local" "Barista" $q1.id
$null = Ensure-User $ownerH "Thu ngan" "cashier@caphenha.local" "Cashier" $q1.id
$null = Ensure-User $ownerH "QL Thu Duc" "manager.td@caphenha.local" "BranchManager" $td.id
$null = Ensure-User $ownerH "Pha che Thu Duc" "barista.td@caphenha.local" "Barista" $td.id
$null = Ensure-User $ownerH "Thu ngan Thu Duc" "cashier.td@caphenha.local" "Cashier" $td.id
$null = Ensure-User $ownerH "QL Quan 3" "manager.q3@caphenha.local" "BranchManager" $q3.id
$null = Ensure-User $ownerH "Pha che Quan 3" "barista.q3@caphenha.local" "Barista" $q3.id
$null = Ensure-User $ownerH "Thu ngan Quan 3" "cashier.q3@caphenha.local" "Cashier" $q3.id

Write-Host "[clear mustChangePassword via Railway SSH]"
$sql = "UPDATE identity.users SET must_change_password = false WHERE email LIKE '%@caphenha.local';"
railway ssh --service postgres -- psql -U aicos_admin -d aicos_identity -c $sql
if ($LASTEXITCODE -ne 0) {
  Write-Host "  SQL clear failed; accounts may still require a password change on first login."
}

Write-Host "[ops: employees + shifts for each branch]"
$staffMap = @(
  @{ manager = "manager@caphenha.local"; barista = "barista@caphenha.local"; cashier = "cashier@caphenha.local"; branch = $q1 },
  @{ manager = "manager.td@caphenha.local"; barista = "barista.td@caphenha.local"; cashier = "cashier.td@caphenha.local"; branch = $td },
  @{ manager = "manager.q3@caphenha.local"; barista = "barista.q3@caphenha.local"; cashier = "cashier.q3@caphenha.local"; branch = $q3 }
)

$null = Invoke-Json -Method Put -Url "$base/workforce/pay-rules" -Headers $ownerH -Body @{
  fullTimeDayRate = 300000
  partTimeHourRate = 30000
  replacementHourRate = 45000
  overtimeAfterHours = 8
  overtimeMultiplier = 1.5
} -AllowFail

foreach ($row in $staffMap) {
  Write-Host "  branch $($row.branch.name)"
  $mgr = Login $row.manager $brandPassword
  $mgrH = AuthHeaders $mgr.accessToken
  # Branch managers often need active-branch before workforce writes.
  try {
    $null = Invoke-Json -Method Post -Url "$base/identity/auth/active-branch" -Headers $mgrH -Body @{ branchId = $row.branch.id }
    $mgr = Login $row.manager $brandPassword
    $mgrH = AuthHeaders $mgr.accessToken
  } catch { }

  $users = ItemsOf (Invoke-Json -Method Get -Url "$base/identity/users?pageSize=100" -Headers $mgrH)
  $cashier = $users | Where-Object { $_.email -eq $row.cashier } | Select-Object -First 1
  $barista = $users | Where-Object { $_.email -eq $row.barista } | Select-Object -First 1
  $employees = ItemsOf (Invoke-Json -Method Get -Url "$base/workforce/employees?pageSize=100" -Headers $mgrH)
  function Ensure-EmployeeLocal($headers, $user, [string]$position, [string]$contractType) {
    $hit = $employees | Where-Object { $_.userId -eq $user.id } | Select-Object -First 1
    if ($hit) { return $hit }
    return Invoke-Json -Method Post -Url "$base/workforce/employees" -Headers $headers -Body @{
      userId = $user.id
      branchId = $user.branchId
      fullName = $user.fullName
      position = $position
      hireDate = (Ymd (Get-Date).Date.AddMonths(-3))
      contractType = $contractType
    } -AllowFail
  }
  $empCashier = Ensure-EmployeeLocal $mgrH $cashier "Thu ngan quay" "FullTime"
  $empBarista = Ensure-EmployeeLocal $mgrH $barista "Pha che" "PartTime"

  $shifts = ItemsOf (Invoke-Json -Method Get -Url "$base/workforce/work-shifts" -Headers $mgrH)
  function Ensure-Shift($headers, [string]$name, [string]$start, [string]$end) {
    $hit = $shifts | Where-Object { $_.name -eq $name } | Select-Object -First 1
    if ($hit) { return $hit }
    return Invoke-Json -Method Post -Url "$base/workforce/work-shifts" -Headers $headers -Body @{
      name = $name; startTime = $start; endTime = $end
    } -AllowFail
  }
  $morning = Ensure-Shift $mgrH "Ca sang" "07:00:00" "12:00:00"
  $afternoon = Ensure-Shift $mgrH "Ca chieu" "12:00:00" "18:00:00"
  $null = Ensure-Shift $mgrH "Ca toi" "18:00:00" "22:00:00"

  if ($empCashier -and $empBarista -and $morning -and $afternoon) {
    $today = (Get-Date).Date
    for ($i = 0; $i -le 3; $i++) {
      $d = Ymd $today.AddDays($i)
      $null = Invoke-Json -Method Post -Url "$base/workforce/shift-assignments" -Headers $mgrH -Body @{
        employeeId = $empCashier.id; workShiftId = $morning.id; workDate = $d
      } -AllowFail
      $null = Invoke-Json -Method Post -Url "$base/workforce/shift-assignments" -Headers $mgrH -Body @{
        employeeId = $empBarista.id; workShiftId = $afternoon.id; workDate = $d
      } -AllowFail
    }
  }
}

Write-Host "[verify logins]"
@(
  "owner@caphenha.local",
  "manager@caphenha.local",
  "barista@caphenha.local",
  "cashier@caphenha.local",
  "manager.td@caphenha.local",
  "manager.q3@caphenha.local"
) | ForEach-Object {
  $r = Login $_ $brandPassword
  Write-Host ("  OK {0} mustChange={1} role={2}" -f $_, $r.user.mustChangePassword, $r.user.role)
}

Write-Host "Done. CapheNha staff use CAPHENHA_BRAND_PASSWORD from .deploy-secrets.local."
