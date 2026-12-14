<#
.SYNOPSIS
  Seed toàn bộ dữ liệu demo CapheNha (và tùy chọn brand phụ) khớp web đã deploy.

.DESCRIPTION
  Idempotent qua Gateway. Gồm:
    1. Plan + tenant caphenha + Owner
    2. Brand profile, 3 chi nhánh (Quan 1 / Thu Duc / Quan 3)
    3. Staff (manager/cashier/barista mỗi chi nhánh)
    4. Menu (danh mục, món, size/đường/đá/topping) + publish mọi CN
    5. Loyalty, cancellation policy, pay-rules, merchant Mock/VietQR, pickup slots
    6. Voucher mẫu, bàn theo khu vực
    7. Workforce: employee, ca, phân ca vài ngày tới
    8. Tài khoản khách khach@demo.local + select-brand caphenha
    9. (Tùy chọn) vài đơn mang về đã thu tiền mặt
    10. (Tùy chọn) clear mustChangePassword qua railway ssh

.EXAMPLE
  # Deployed Railway (mặc định)
  powershell -ExecutionPolicy Bypass -File .\scripts\seed-demo-all.ps1

  # Local Docker gateway
  powershell -ExecutionPolicy Bypass -File .\scripts\seed-demo-all.ps1 -Gateway http://localhost:8080 -BrandPassword Brand@12345 -AdminEmail admin@… -AdminPassword …

  # Thêm đơn mẫu + clear mustChangePassword
  powershell -ExecutionPolicy Bypass -File .\scripts\seed-demo-all.ps1 -SampleOrders -ClearMustChangePassword
#>
[CmdletBinding()]
param(
  [string]$Gateway = "https://gateway-production-1cc8bc43.up.railway.app",
  [string]$BrandPassword = "",
  [string]$AdminEmail = "",
  [string]$AdminPassword = "",
  [string]$CustomerEmail = "khach@demo.local",
  [string]$CustomerPassword = "Khach@12345",
  [switch]$SampleOrders,
  [switch]$ClearMustChangePassword,
  [switch]$SkipMenu,
  [switch]$SkipOps
)

$ErrorActionPreference = "Stop"
$api = "$($Gateway.TrimEnd('/'))/api/v1"

# ---- secrets: params > .deploy-secrets.local > defaults ----
$secretsPath = Join-Path $PSScriptRoot "..\.deploy-secrets.local"
$secrets = @{}
if (Test-Path $secretsPath) {
  Get-Content $secretsPath | ForEach-Object {
    if ($_ -match "^(.*?)=(.*)$") { $secrets[$Matches[1].Trim()] = $Matches[2].Trim() }
  }
}
if (-not $BrandPassword) {
  $BrandPassword = $secrets.CAPHENHA_BRAND_PASSWORD
  if (-not $BrandPassword) { $BrandPassword = "Brand@12345" }
}
if (-not $AdminEmail) { $AdminEmail = $secrets.SEED_ADMIN_EMAIL }
if (-not $AdminPassword) { $AdminPassword = $secrets.SEED_ADMIN_PASSWORD }
if (-not $AdminEmail -or -not $AdminPassword) {
  throw "Thiếu Super Admin. Truyền -AdminEmail/-AdminPassword hoặc điền SEED_ADMIN_* trong Backend/.deploy-secrets.local"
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
  $payload = if ($null -eq $Body) { $null } else { ($Body | ConvertTo-Json -Depth 16 -Compress) }
  for ($i = 1; $i -le $Retries; $i++) {
    try {
      if ($null -eq $payload) {
        return Invoke-RestMethod -Method $Method -Uri $Url -Headers $Headers
      }
      return Invoke-RestMethod -Method $Method -Uri $Url -Headers $Headers `
        -ContentType "application/json; charset=utf-8" `
        -Body ([System.Text.Encoding]::UTF8.GetBytes($payload))
    } catch {
      $code = $null; $detail = $null
      try { $code = [int]$_.Exception.Response.StatusCode } catch {}
      try {
        $reader = New-Object System.IO.StreamReader($_.Exception.Response.GetResponseStream())
        $detail = $reader.ReadToEnd()
      } catch {}
      if ($code -eq 429 -and $i -lt $Retries) {
        Start-Sleep -Seconds ([Math]::Min(20, 2 * $i))
        continue
      }
      if ($AllowFail -and $code -in 400, 401, 403, 404, 409, 422) {
        Write-Host "  skip ($code): $detail"
        return $null
      }
      throw "HTTP $Method $Url failed ($code): $detail $($_.Exception.Message)"
    }
  }
}

function Login([string]$login, [string]$password) {
  Start-Sleep -Milliseconds 350
  return Invoke-Json -Method Post -Url "$api/identity/auth/login" -Body @{ login = $login; password = $password }
}
function AuthHeaders([string]$token) { @{ Authorization = "Bearer $token" } }
function ItemsOf($r) {
  if ($null -eq $r) { return @() }
  if ($r -isnot [System.Array] -and $r.PSObject.Properties.Name -contains "items") { return @($r.items) }
  if ($r -is [System.Array]) { return @($r) }
  return @($r)
}
function Ymd([datetime]$d) { $d.ToString("yyyy-MM-dd") }

Write-Host "=== AICOS demo seed ==="
Write-Host "Gateway: $Gateway"
Write-Host ""

# =============================================================================
# 1) Platform: plan + tenant CapheNha
# =============================================================================
Write-Host "[1] Platform admin + tenant caphenha"
$admin = Login $AdminEmail $AdminPassword
$adminH = AuthHeaders $admin.accessToken

$plans = ItemsOf (Invoke-Json -Method Get -Url "$api/identity/subscription-plans?pageSize=50" -Headers $adminH)
$standard = $plans | Where-Object { $_.tier -eq "Standard" -or $_.maxBranches -ge 5 } | Select-Object -First 1
if (-not $standard) {
  $standard = Invoke-Json -Method Post -Url "$api/identity/subscription-plans" -Headers $adminH -Body @{
    name = "Goi Chuoi Tieu Chuan - 5 Quan"
    tier = "Standard"
    fee = 0
    billingPeriod = "Monthly"
    maxBranches = 5
    maxStaffAccounts = 50
    description = "Demo Standard plan for CapheNha."
    maxTablesPerBranch = 100
  }
  Write-Host "  created plan $($standard.id)"
} else {
  Write-Host "  plan $($standard.name)"
}

$tenants = ItemsOf (Invoke-Json -Method Get -Url "$api/identity/tenants?pageSize=100" -Headers $adminH)
$cafe = $tenants | Where-Object { $_.code -eq "caphenha" } | Select-Object -First 1
if (-not $cafe) {
  $cafe = Invoke-Json -Method Post -Url "$api/identity/tenants" -Headers $adminH -Body @{
    name = "Ca phe Nha"
    code = "caphenha"
    planId = $standard.id
    firstAdmin = @{
      fullName = "Chu quan"
      email = "owner@caphenha.local"
      phone = "0901000001"
      password = $BrandPassword
    }
  }
  Write-Host "  created tenant $($cafe.id) status=$($cafe.status)"
} else {
  Write-Host "  tenant exists $($cafe.id) status=$($cafe.status)"
}

if ("$($cafe.status)" -eq "AwaitingPayment") {
  $sub = Invoke-Json -Method Get -Url "$api/identity/tenants/$($cafe.id)/subscription" -Headers $adminH
  if ([decimal]$sub.outstanding -gt 0) {
    $null = Invoke-Json -Method Post -Url "$api/identity/tenants/$($cafe.id)/subscription/payments" -Headers $adminH -Body @{
      amount = $sub.outstanding; method = "Simulated"; reference = "DEMO-SEED"
    }
  }
  $cafe = Invoke-Json -Method Get -Url "$api/identity/tenants/$($cafe.id)" -Headers $adminH
  Write-Host "  tenant status → $($cafe.status)"
}

$owner = Login "owner@caphenha.local" $BrandPassword
$ownerH = AuthHeaders $owner.accessToken

$null = Invoke-Json -Method Put -Url "$api/identity/brand/profile" -Headers $ownerH -Body @{
  name = "Ca phe Nha"
  description = "Ca phe phin & specialty — mang di nhanh, diem thuong moi ly."
  primaryColor = "#6F4E37"
  secondaryColor = "#C97B4A"
} -AllowFail

# =============================================================================
# 2) Branches + staff
# =============================================================================
Write-Host "[2] Branches + staff"
function Ensure-Branch($headers, [string]$name, [string]$address, [string]$phone) {
  $existing = ItemsOf (Invoke-Json -Method Get -Url "$api/identity/branches?pageSize=100" -Headers $headers)
  $hit = $existing | Where-Object { $_.name -eq $name } | Select-Object -First 1
  if ($hit) { Write-Host "  branch $name"; return $hit }
  $created = Invoke-Json -Method Post -Url "$api/identity/branches" -Headers $headers -Body @{
    name = $name; address = $address; phone = $phone
    openingTime = "07:00:00"; closingTime = "22:00:00"
  }
  Write-Host "  created branch $name"
  return $created
}
$q1 = Ensure-Branch $ownerH "Quan 1" "1 Nguyen Hue, Q1" "0281234567"
$td = Ensure-Branch $ownerH "Thu Duc" "1 Vo Van Ngan, Thu Duc" "0287654321"
$q3 = Ensure-Branch $ownerH "Quan 3" "88 Nguyen Thi Minh Khai, Q3" "0283456789"

function Ensure-User($headers, [string]$fullName, [string]$email, [string]$role, $branchId) {
  $users = ItemsOf (Invoke-Json -Method Get -Url "$api/identity/users?pageSize=200" -Headers $headers)
  $hit = $users | Where-Object { $_.email -eq $email } | Select-Object -First 1
  if ($hit) { Write-Host "  user $email"; return $hit }
  $body = @{ fullName = $fullName; email = $email; password = $BrandPassword; role = $role }
  if ($branchId) { $body.branchId = $branchId }
  $created = Invoke-Json -Method Post -Url "$api/identity/users" -Headers $headers -Body $body -AllowFail
  if ($created) { Write-Host "  created $email ($role)" }
  return $created
}

$null = Ensure-User $ownerH "QL Quan 1" "manager@caphenha.local" "BranchManager" $q1.id
$null = Ensure-User $ownerH "Pha che Q1" "barista@caphenha.local" "Barista" $q1.id
$null = Ensure-User $ownerH "Thu ngan Q1" "cashier@caphenha.local" "Cashier" $q1.id
$null = Ensure-User $ownerH "QL Thu Duc" "manager.td@caphenha.local" "BranchManager" $td.id
$null = Ensure-User $ownerH "Pha che TD" "barista.td@caphenha.local" "Barista" $td.id
$null = Ensure-User $ownerH "Thu ngan TD" "cashier.td@caphenha.local" "Cashier" $td.id
$null = Ensure-User $ownerH "QL Quan 3" "manager.q3@caphenha.local" "BranchManager" $q3.id
$null = Ensure-User $ownerH "Pha che Q3" "barista.q3@caphenha.local" "Barista" $q3.id
$null = Ensure-User $ownerH "Thu ngan Q3" "cashier.q3@caphenha.local" "Cashier" $q3.id

if ($ClearMustChangePassword) {
  Write-Host "[2b] Clear mustChangePassword (railway ssh)"
  $sql = "UPDATE identity.users SET must_change_password = false WHERE email LIKE '%@caphenha.local';"
  railway ssh --service postgres -- psql -U aicos_admin -d aicos_identity -c $sql
  if ($LASTEXITCODE -ne 0) {
    Write-Host "  WARN: SQL clear failed — staff mới vẫn phải đổi mật khẩu lần đầu."
  }
}

# =============================================================================
# 3) Menu (categories + products + options + publish)
# =============================================================================
if (-not $SkipMenu) {
  Write-Host "[3] Menu CapheNha"
  function SizeGroup {
    @{
      name = "Size"; kind = "Size"; selectionType = "Single"; isRequired = $true; sortOrder = 0
      options = @(
        @{ name = "S"; priceDelta = 0; isDefault = $true }
        @{ name = "M"; priceDelta = 5000; isDefault = $false }
        @{ name = "L"; priceDelta = 10000; isDefault = $false }
      )
    }
  }
  function SugarGroup {
    @{
      name = "Đường"; kind = "Sugar"; selectionType = "Single"; isRequired = $false; sortOrder = 1
      options = @(
        @{ name = "0%"; priceDelta = 0; isDefault = $false }
        @{ name = "50%"; priceDelta = 0; isDefault = $true }
        @{ name = "100%"; priceDelta = 0; isDefault = $false }
      )
    }
  }
  function IceGroup {
    @{
      name = "Đá"; kind = "Ice"; selectionType = "Single"; isRequired = $false; sortOrder = 2
      options = @(
        @{ name = "Ít đá"; priceDelta = 0; isDefault = $false }
        @{ name = "Vừa"; priceDelta = 0; isDefault = $true }
        @{ name = "Nhiều đá"; priceDelta = 0; isDefault = $false }
      )
    }
  }
  function ToppingGroup([object[]]$choices) {
    $opts = @()
    foreach ($c in $choices) {
      $opts += @{ name = [string]$c[0]; priceDelta = [int]$c[1]; isDefault = $false }
    }
    @{
      name = "Topping"; kind = "Topping"; selectionType = "Multiple"; isRequired = $false
      maxSelections = $null; sortOrder = 3; options = $opts
    }
  }
  $coffeeTops = @(@("Thêm shot espresso", 10000), @("Kem cheese", 12000), @("Thêm sữa đặc", 5000), @("Thêm sữa tươi", 5000))
  $teaTops = @(@("Trân châu", 8000), @("Trân châu trắng", 8000), @("Thạch trái cây", 7000), @("Pudding trứng", 8000), @("Kem sữa", 10000), @("Nha đam", 7000))
  $fruitTops = @(@("Nha đam", 7000), @("Thạch dừa", 7000), @("Thạch trái cây", 7000))

  function Ensure-Category([string]$name, [int]$sort) {
    $list = ItemsOf (Invoke-Json -Method Get -Url "$api/menu/categories" -Headers $ownerH)
    $hit = @($list) | Where-Object { $_.name -eq $name } | Select-Object -First 1
    if ($hit) { return $hit }
    $created = Invoke-Json -Method Post -Url "$api/menu/categories" -Headers $ownerH -Body @{ name = $name; sortOrder = $sort } -AllowFail
    if ($created) { Write-Host "  category $name"; return $created }
    return (@(ItemsOf (Invoke-Json -Method Get -Url "$api/menu/categories" -Headers $ownerH)) | Where-Object { $_.name -eq $name } | Select-Object -First 1)
  }

  $catCoffee = Ensure-Category "Cà phê" 1
  $catTeaFruit = Ensure-Category "Trà trái cây" 2
  $catMilkTea = Ensure-Category "Trà sữa" 3
  $catBlend = Ensure-Category "Đá xay" 4
  $catBakery = Ensure-Category "Bánh ngọt" 5

  $catalog = @(
    @{ cat = $catCoffee; name = "Cà phê sữa đá"; desc = "Robusta pha phin, sữa đặc."; price = 35000; kind = "coffee" }
    @{ cat = $catCoffee; name = "Cà phê đen đá"; desc = "Cà phê phin đậm đà."; price = 29000; kind = "coffee" }
    @{ cat = $catCoffee; name = "Americano"; desc = "Espresso pha loãng."; price = 35000; kind = "coffee" }
    @{ cat = $catCoffee; name = "Latte"; desc = "Espresso với sữa tươi."; price = 45000; kind = "coffee" }
    @{ cat = $catCoffee; name = "Cappuccino"; desc = "Espresso, sữa nóng và bọt dày."; price = 45000; kind = "coffee" }
    @{ cat = $catCoffee; name = "Cold brew"; desc = "Ủ lạnh, vị thanh."; price = 49000; kind = "coffee" }
    @{ cat = $catTeaFruit; name = "Trà đào cam sả"; desc = "Trà đen, đào, cam và sả."; price = 42000; kind = "fruit" }
    @{ cat = $catTeaFruit; name = "Trà vải hoa hồng"; desc = "Trà vải thơm hoa hồng."; price = 45000; kind = "fruit" }
    @{ cat = $catMilkTea; name = "Trà sữa trân châu"; desc = "Trà sữa truyền thống."; price = 45000; kind = "tea" }
    @{ cat = $catMilkTea; name = "Matcha latte"; desc = "Matcha Nhật pha sữa tươi."; price = 48000; kind = "tea" }
    @{ cat = $catBlend; name = "Matcha đá xay"; desc = "Matcha xay đá mát lạnh."; price = 55000; kind = "fruit" }
    @{ cat = $catBakery; name = "Bánh croissant"; desc = "Bánh sừng bò giòn xốp."; price = 35000; kind = "food" }
    @{ cat = $catBakery; name = "Bánh tiramisu"; desc = "Tiramisu vị cà phê."; price = 45000; kind = "food" }
  )

  function OptionGroupsFor([string]$kind) {
    if ($kind -eq "food") { return @() }
    $tops = switch ($kind) {
      "coffee" { $coffeeTops }
      "tea" { $teaTops }
      "fruit" { $fruitTops }
      default { $coffeeTops }
    }
    return @((SizeGroup), (SugarGroup), (IceGroup), (ToppingGroup $tops))
  }

  $existing = ItemsOf (Invoke-Json -Method Get -Url "$api/menu/products?pageSize=100" -Headers $ownerH)
  $byName = @{}
  foreach ($p in @($existing)) { if ($p -and $p.name) { $byName[[string]$p.name] = $p } }
  $created = @{}
  $branchesActive = ItemsOf (Invoke-Json -Method Get -Url "$api/identity/branches/active" -Headers $ownerH)

  foreach ($row in $catalog) {
    $groups = @(OptionGroupsFor $row.kind)
    $body = @{
      categoryId = $row.cat.id; name = $row.name; description = $row.desc
      basePrice = $row.price; tags = @($row.kind, "seed"); optionGroups = @($groups)
    }
    if ($byName.ContainsKey($row.name)) {
      $p = $byName[$row.name]
      $updated = Invoke-Json -Method Put -Url "$api/menu/products/$($p.id)" -Headers $ownerH -Body $body -AllowFail
      $created[$row.name] = $(if ($updated) { $updated } else { $p })
      Write-Host "  product $($row.name)"
    } else {
      $p = Invoke-Json -Method Post -Url "$api/menu/products" -Headers $ownerH -Body $body -AllowFail
      if ($p) { $created[$row.name] = $p; Write-Host "  created $($row.name)" }
    }
  }

  foreach ($row in $catalog) {
    $p = $created[$row.name]
    if (-not $p) { continue }
    foreach ($b in $branchesActive) {
      $null = Invoke-Json -Method Put -Url "$api/menu/products/$($p.id)/branches/$($b.id)" -Headers $ownerH -Body @{
        isPublished = $true; priceOverride = $null
      } -AllowFail
    }
  }
} else {
  Write-Host "[3] Menu skipped"
}

# =============================================================================
# 4) Ops: loyalty, policies, merchant, pickup, vouchers, tables
# =============================================================================
if (-not $SkipOps) {
  Write-Host "[4] Ops (loyalty / policy / merchant / pickup / vouchers / tables)"
  $null = Invoke-Json -Method Put -Url "$api/customers/loyalty/rules" -Headers $ownerH -Body @{
    isActive = $true; amountPerPoint = 10000; redeemValuePerPoint = 1000
    minPointsToRedeem = 10; silverThreshold = 100; goldThreshold = 500
  } -AllowFail

  $null = Invoke-Json -Method Put -Url "$api/payments/policies/cancellation" -Headers $ownerH -Body @{
    cancelRefundPercent = 100; noShowAfterMinutes = 30; noShowRefundPercent = 50
    unpaidOrderTimeoutMinutes = 15; autoApproveWithinPolicy = $true; exceptionApprover = "BranchManager"
  } -AllowFail

  $null = Invoke-Json -Method Put -Url "$api/workforce/pay-rules" -Headers $ownerH -Body @{
    fullTimeDayRate = 300000; partTimeHourRate = 30000; replacementHourRate = 45000
    overtimeAfterHours = 8; overtimeMultiplier = 1.5
  } -AllowFail

  $null = Invoke-Json -Method Put -Url "$api/payments/merchant-settings" -Headers $ownerH -Body @{
    branchId = $null; providerCode = "Mock"; isEnabled = $true
  } -AllowFail
  $null = Invoke-Json -Method Put -Url "$api/payments/merchant-settings" -Headers $ownerH -Body @{
    branchId = $null; providerCode = "VietQR"; isEnabled = $true
    accountName = "CA PHE NHA"; bankCode = "970436"; accountNumber = "0123456789"; merchantCode = "CAPHENHA"
  } -AllowFail

  $null = Invoke-Json -Method Put -Url "$api/orders/pickup-slots" -Headers $ownerH -Body @{
    branchId = $null; slotMinutes = 15; capacityPerSlot = 12; cutoffMinutes = 15; advanceDays = 2
  } -AllowFail
  $allBranches = ItemsOf (Invoke-Json -Method Get -Url "$api/identity/branches?pageSize=50" -Headers $ownerH)
  foreach ($b in $allBranches) {
    $null = Invoke-Json -Method Put -Url "$api/orders/pickup-slots" -Headers $ownerH -Body @{
      branchId = $b.id; slotMinutes = 15; capacityPerSlot = 10; cutoffMinutes = 20; advanceDays = 2
    } -AllowFail
  }

  $existingV = ItemsOf (Invoke-Json -Method Get -Url "$api/customers/vouchers?pageSize=50" -Headers $ownerH)
  function Ensure-Voucher([string]$code, [string]$discountType, $value, $minOrder, $requiredOrders = $null, $requiredOrderAmount = $null) {
    if ($existingV | Where-Object { $_.code -eq $code }) { Write-Host "  voucher $code"; return }
    $expires = (Get-Date).ToUniversalTime().AddMonths(3).ToString("o")
    $body = @{
      branchId = $null; code = $code; type = "Voucher"; discountType = $discountType
      value = $value; minOrderAmount = $minOrder; expiresAt = $expires
    }
    if ($null -ne $requiredOrders) {
      $body.requiredOrders = $requiredOrders
      $body.requiredOrderAmount = $requiredOrderAmount
      $body.countOrdersFrom = (Get-Date).ToUniversalTime().ToString("o")
    }
    $created = Invoke-Json -Method Post -Url "$api/customers/vouchers" -Headers $ownerH -Body $body -AllowFail
    if ($created) { Write-Host "  created voucher $code" } else { Write-Host "  voucher $code (already exists / skipped)" }
  }
  Ensure-Voucher "DEMO10K" "FixedAmount" 10000 50000
  Ensure-Voucher "CHAOMUNG15" "Percentage" 15 30000
  Ensure-Voucher "TEST50K" "FixedAmount" 50000 100000
  Ensure-Voucher "HUNT3" "FixedAmount" 20000 0 3 40000

  foreach ($branch in $allBranches) {
    $existing = ItemsOf (Invoke-Json -Method Get -Url "$api/tables/dining-tables?branchId=$($branch.id)&pageSize=5" -Headers $ownerH)
    if ($existing.Count -gt 0) { Write-Host "  tables $($branch.name): keep"; continue }
    $rows = @(); $y = 0
    foreach ($area in @(
        @{ name = "Trong nha"; prefix = "A"; count = 6 },
        @{ name = "San thuong"; prefix = "B"; count = 4 },
        @{ name = "Mang di"; prefix = "T"; count = 2 }
      )) {
      for ($n = 1; $n -le $area.count; $n++) {
        $rows += @{
          areaName = $area.name
          tableCode = ("{0}{1:D2}" -f $area.prefix, $n)
          capacity = if ($area.prefix -eq "T") { 1 } else { 4 }
          positionX = (($n - 1) % 3)
          positionY = $y
        }
      }
      $y++
    }
    $result = Invoke-Json -Method Post -Url "$api/tables/dining-tables/batch" -Headers $ownerH -Body @{
      branchId = $branch.id; rows = $rows
    } -AllowFail
    Write-Host "  tables $($branch.name): created=$($result.created)"
  }
} else {
  Write-Host "[4] Ops skipped"
}

# =============================================================================
# 5) Workforce per branch
# =============================================================================
Write-Host "[5] Workforce"
$staffMap = @(
  @{ manager = "manager@caphenha.local"; barista = "barista@caphenha.local"; cashier = "cashier@caphenha.local"; branch = $q1 },
  @{ manager = "manager.td@caphenha.local"; barista = "barista.td@caphenha.local"; cashier = "cashier.td@caphenha.local"; branch = $td },
  @{ manager = "manager.q3@caphenha.local"; barista = "barista.q3@caphenha.local"; cashier = "cashier.q3@caphenha.local"; branch = $q3 }
)
foreach ($row in $staffMap) {
  Write-Host "  $($row.branch.name)"
  $mgr = Login $row.manager $BrandPassword
  $mgrH = AuthHeaders $mgr.accessToken
  try {
    $act = Invoke-Json -Method Post -Url "$api/identity/auth/active-branch" -Headers $mgrH -Body @{ branchId = $row.branch.id } -AllowFail
    if ($act -and $act.accessToken) { $mgrH = AuthHeaders $act.accessToken }
  } catch {}

  $users = ItemsOf (Invoke-Json -Method Get -Url "$api/identity/users?pageSize=100" -Headers $mgrH)
  $cashier = $users | Where-Object { $_.email -eq $row.cashier } | Select-Object -First 1
  $barista = $users | Where-Object { $_.email -eq $row.barista } | Select-Object -First 1
  $employees = ItemsOf (Invoke-Json -Method Get -Url "$api/workforce/employees?pageSize=100" -Headers $mgrH)

  function Ensure-Employee($headers, $user, [string]$position, [string]$contractType) {
    if (-not $user) { return $null }
    $hit = $employees | Where-Object { $_.userId -eq $user.id } | Select-Object -First 1
    if ($hit) { return $hit }
    return Invoke-Json -Method Post -Url "$api/workforce/employees" -Headers $headers -Body @{
      userId = $user.id; branchId = $user.branchId; fullName = $user.fullName
      position = $position; hireDate = (Ymd (Get-Date).Date.AddMonths(-3)); contractType = $contractType
    } -AllowFail
  }
  $empCashier = Ensure-Employee $mgrH $cashier "Thu ngan quay" "FullTime"
  $empBarista = Ensure-Employee $mgrH $barista "Pha che" "PartTime"

  $shifts = ItemsOf (Invoke-Json -Method Get -Url "$api/workforce/work-shifts" -Headers $mgrH)
  function Ensure-Shift($headers, [string]$name, [string]$start, [string]$end) {
    $hit = $shifts | Where-Object { $_.name -eq $name } | Select-Object -First 1
    if ($hit) { return $hit }
    $created = Invoke-Json -Method Post -Url "$api/workforce/work-shifts" -Headers $headers -Body @{
      name = $name; startTime = $start; endTime = $end
    } -AllowFail
    $script:shifts = ItemsOf (Invoke-Json -Method Get -Url "$api/workforce/work-shifts" -Headers $headers)
    return $created
  }
  $morning = Ensure-Shift $mgrH "Ca sang" "07:00:00" "12:00:00"
  $afternoon = Ensure-Shift $mgrH "Ca chieu" "12:00:00" "18:00:00"
  $null = Ensure-Shift $mgrH "Ca toi" "18:00:00" "22:00:00"

  if ($empCashier -and $empBarista -and $morning -and $afternoon) {
    $today = (Get-Date).Date
    for ($i = 0; $i -le 3; $i++) {
      $d = Ymd $today.AddDays($i)
      $null = Invoke-Json -Method Post -Url "$api/workforce/shift-assignments" -Headers $mgrH -Body @{
        employeeId = $empCashier.id; workShiftId = $morning.id; workDate = $d
      } -AllowFail
      $null = Invoke-Json -Method Post -Url "$api/workforce/shift-assignments" -Headers $mgrH -Body @{
        employeeId = $empBarista.id; workShiftId = $afternoon.id; workDate = $d
      } -AllowFail
    }
  }
}

# =============================================================================
# 6) Customer demo account
# =============================================================================
Write-Host "[6] Customer $CustomerEmail"
$cust = $null
try {
  $cust = Login $CustomerEmail $CustomerPassword
  Write-Host "  login OK"
} catch {
  Write-Host "  register…"
  $null = Invoke-Json -Method Post -Url "$api/identity/auth/register" -Body @{
    fullName = "Khach Demo"
    email = $CustomerEmail
    password = $CustomerPassword
    confirmPassword = $CustomerPassword
  } -AllowFail
  Start-Sleep -Seconds 1
  $cust = Login $CustomerEmail $CustomerPassword
}

if ($cust) {
  $sel = Invoke-Json -Method Post -Url "$api/identity/auth/select-brand" -Headers (AuthHeaders $cust.accessToken) -Body @{
    tenantCode = "caphenha"
    refreshToken = $cust.refreshToken
  } -AllowFail
  if ($sel) { Write-Host "  select-brand caphenha OK" }
}

# =============================================================================
# 7) Sample paid takeaway orders (optional)
# =============================================================================
if ($SampleOrders) {
  Write-Host "[7] Sample counter orders (Quan 1)"
  $cashierLogin = Login "cashier@caphenha.local" $BrandPassword
  $cH = AuthHeaders $cashierLogin.accessToken
  try {
    $act = Invoke-Json -Method Post -Url "$api/identity/auth/active-branch" -Headers $cH -Body @{ branchId = $q1.id } -AllowFail
    if ($act -and $act.accessToken) { $cH = AuthHeaders $act.accessToken; $cashierLogin = $act }
  } catch {}
  $products = ItemsOf (Invoke-Json -Method Get -Url "$api/menu/products?pageSize=20" -Headers $cH)
  $sellable = @($products | Where-Object { $_.isActive -ne $false } | Select-Object -First 3)
  for ($n = 1; $n -le [Math]::Min(3, $sellable.Count); $n++) {
    $p = $sellable[$n - 1]
    $orderHeaders = @{
      Authorization = $cH.Authorization
      "Idempotency-Key" = [guid]::NewGuid().ToString()
    }
    $order = Invoke-Json -Method Post -Url "$api/orders" -Headers $orderHeaders -Body @{
      type = "Takeaway"; tableNumber = $null; note = "Seed demo order $n"; promotionCode = $null
      items = @(@{ productId = $p.id; quantity = 1; note = $null; optionIds = @() })
    } -AllowFail
    if ($order) {
      $amount = $order.finalAmount
      if (-not $amount) { $amount = $order.totalAmount }
      if (-not $amount) { $amount = $p.basePrice }
      $null = Invoke-Json -Method Post -Url "$api/payments/transactions/cash" -Headers $cH -Body @{
        orderId = $order.id; amount = $amount; amountTendered = ([decimal]$amount + 10000)
      } -AllowFail
      Write-Host "  order $($order.orderCode) paid"
    }
  }
} else {
  Write-Host "[7] Sample orders skipped (pass -SampleOrders to enable)"
}

# =============================================================================
# Summary
# =============================================================================
Write-Host ""
Write-Host "=== DONE ==="
Write-Host "Staff password: (CAPHENHA_BRAND_PASSWORD / -BrandPassword)"
Write-Host "  owner@caphenha.local"
Write-Host "  manager@caphenha.local / cashier@caphenha.local / barista@caphenha.local     (Quan 1)"
Write-Host "  manager.td@caphenha.local / cashier.td@caphenha.local / barista.td@caphenha.local"
Write-Host "  manager.q3@caphenha.local / cashier.q3@caphenha.local / barista.q3@caphenha.local"
Write-Host "Customer: $CustomerEmail / $CustomerPassword  (select-brand: caphenha)"
Write-Host "Vouchers: DEMO10K, CHAOMUNG15, TEST50K, HUNT3"
Write-Host "POS aliases: NV1024=cashier, PC3001=barista, QL0001=manager (Q1)"
Write-Host ""
Write-Host "Ghi chú:"
Write-Host "  - Staff mới có thể phải đổi mật khẩu lần đầu trừ khi dùng -ClearMustChangePassword"
Write-Host "  - PayOS QR chỉ bật cho tenant MerchantTenantId cấu hình trên Payments (thường CapheNha)"
Write-Host "  - Apriori baskets: chạy thêm scripts/seed-apriori-baskets.ps1 (sửa BranchId + Gateway nếu cần)"
