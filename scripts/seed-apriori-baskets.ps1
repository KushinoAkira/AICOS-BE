# Seed paid multi-item baskets so the Apriori miner has enough co-occurrences.
#
#   powershell -ExecutionPolicy Bypass -File .\scripts\seed-apriori-baskets.ps1
#   powershell -ExecutionPolicy Bypass -File .\scripts\seed-apriori-baskets.ps1 -Orders 80 -BranchId <guid>
#
# Every order is a real counter order paid in cash, so the Order service writes it into
# `ordering.order_baskets` through its normal payment flow (no direct SQL writes).
# The basket templates below encode the "customers often buy these together" patterns the
# association rules are supposed to discover.
param(
  [int]$Orders = 60,
  # Quan 1 of "Ca phe Nha" (the brand the demo data belongs to).
  [string]$BranchId = "b89526bb-b405-4033-b4df-56871c54ac84",
  # The cashier must belong to the same branch as the orders (BR-05).
  [string]$Cashier = "cashier@caphenha.local",
  [string]$Password = "Brand@12345"
)

$ErrorActionPreference = "Stop"
$base = "http://localhost:8080/api/v1"

function Invoke-Json {
  param(
    [string]$Method,
    [string]$Url,
    [hashtable]$Headers = @{},
    $Body = $null,
    [switch]$AllowFail,
    [int]$Retries = 8
  )
  $payload = if ($null -eq $Body) { $null } else { ($Body | ConvertTo-Json -Depth 12) }
  for ($i = 1; $i -le $Retries; $i++) {
    try {
      if ($null -eq $payload) {
        return Invoke-RestMethod -Method $Method -Uri $Url -Headers $Headers
      }
      return Invoke-RestMethod -Method $Method -Uri $Url -Headers $Headers -ContentType "application/json" -Body $payload
    } catch {
      $code = $null
      $detail = $null
      try { $code = $_.Exception.Response.StatusCode.value__ } catch { }
      try {
        $reader = New-Object System.IO.StreamReader($_.Exception.Response.GetResponseStream())
        $detail = $reader.ReadToEnd()
      } catch { }
      if ($code -eq 429 -and $i -lt $Retries) {
        $wait = [Math]::Min(25, 3 * $i)
        Write-Host "  rate-limited, wait ${wait}s..."
        Start-Sleep -Seconds $wait
        continue
      }
      if ($AllowFail -and $code -in 400, 404, 409, 422) {
        Write-Host "  skip ($code): $detail"
        return $null
      }
      throw "HTTP $Method $Url failed ($code): $detail $($_.Exception.Message)"
    }
  }
}

function Login([string]$login, [string]$password) {
  $r = Invoke-Json -Method Post -Url "$base/identity/auth/login" -Body @{ login = $login; password = $password }
  return $r
}

function ItemsOf($response) {
  if ($null -eq $response) { return @() }
  if ($response -isnot [System.Array] -and $response.PSObject.Properties.Name -contains "items") { return @($response.items) }
  if ($response -is [System.Array]) { return @($response) }
  return @($response)
}

# ---------------------------------------------------------------- catalogue
# Only the products this branch actually sells (BR-15): an order with a product the
# branch does not carry is refused by the Order service.
$session = Login $Cashier $Password
$token = $session.accessToken
$h = @{ Authorization = "Bearer $token"; "Content-Type" = "application/json" }

# Login JWT omits branch_id until the device picks an active branch (BR-05 / BR-58).
$branchPick = Invoke-Json -Method Post -Url "$base/identity/auth/active-branch" -Headers $h -Body @{ branchId = $BranchId }
$token = $branchPick.accessToken
$h = @{ Authorization = "Bearer $token"; "Content-Type" = "application/json" }

$branchMenu = Invoke-Json -Method Get -Url "$base/menu/branches/$BranchId/menu" -Headers $h
$products = @()
foreach ($cat in @($branchMenu.categories)) {
  foreach ($p in @($cat.products)) {
    if ($p.isAvailable -ne $false) { $products += $p }
  }
}
if ($products.Count -eq 0) { throw "Branch $BranchId has no sellable product. Run seed-demo-menu-ai.ps1 first." }

$byName = @{}
foreach ($p in $products) { $byName[$p.name.Trim().ToLower()] = $p }

function Find-Product([string[]]$names) {
  foreach ($n in $names) {
    $key = $n.Trim().ToLower()
    if ($byName.ContainsKey($key)) { return $byName[$key] }
  }
  return $null
}

# ---------------------------------------------------------------- basket templates
# Each template is a "typical basket" of the shop. Weights drive how often it appears.
$templates = @(
  @{ name = "Ca phe sua + Banh croissant";      weight = 22; items = @("Ca phe sua", "Bánh croissant", "Croissant bo") }
  @{ name = "Tra sua + Banh tiramisu";          weight = 18; items = @("Trà sữa trân châu", "Trà sữa ngũ vị", "Bánh tiramisu") }
  @{ name = "Americano + Banh mi que pate";     weight = 14; items = @("Americano", "Ca phe den", "Banh mi que pate") }
  @{ name = "Cappuccino + Hat dieu";            weight = 10; items = @("Cappuccino", "Hat dieu rang muoi") }
  @{ name = "Matcha latte + Banh";              weight = 10; items = @("Matcha latte", "Bánh croissant") }
  @{ name = "Ca phe sua + Tra sua";             weight =  9; items = @("Ca phe sua", "Trà sữa trân châu") }
  @{ name = "Ca phe sua + Banh mi que pate";    weight =  9; items = @("Ca phe sua", "Banh mi que pate") }
  @{ name = "Espresso don";                     weight =  5; items = @("Espresso") }
  @{ name = "Cold brew + Hat dieu";             weight =  3; items = @("Cold brew", "Hat dieu rang muoi") }
)

# Resolve every template once; drop the ones whose products are not on the menu.
$resolved = @()
foreach ($t in $templates) {
  $lines = @()
  foreach ($n in $t.items) {
    $p = Find-Product @($n)
    if ($null -eq $p) { continue }
    $lines += @{ productId = $p.id; name = $p.name; price = [decimal]$p.basePrice }
  }
  if ($lines.Count -lt 2) {
    Write-Host "  skip template '$($t.name)': fewer than 2 products on sale in this branch"
    continue
  }
  $resolved += @{ name = $t.name; weight = $t.weight; lines = $lines }
}
if ($resolved.Count -eq 0) { throw "No template matched the menu of this brand." }

$totalWeight = 0.0
foreach ($t in $resolved) { $totalWeight += [double]$t["weight"] }

# Deterministic draw: same input -> same baskets (easy to re-run and compare).
$rng = [System.Random]::new(20261201)
function Draw-Template {
  $roll = $rng.NextDouble() * $totalWeight
  $acc = 0.0
  foreach ($t in $resolved) {
    $acc += $t.weight
    if ($roll -lt $acc) { return $t }
  }
  return $resolved[-1]
}

Write-Host "[apriori seed] branch=$BranchId orders=$Orders templates=$($resolved.Count)"

$created = 0
$paid = 0
$failed = @()
for ($i = 1; $i -le $Orders; $i++) {
  $t = Draw-Template
  $orderHeaders = @{
    Authorization = "Bearer $token"
    "Content-Type" = "application/json"
    "Idempotency-Key" = [guid]::NewGuid().ToString()
  }
  $orderBody = @{
    branchId = $BranchId
    type = "Takeaway"
    note = "apriori seed #$i - $($t.name)"
    items = @($t.lines | ForEach-Object { @{ productId = $_.productId; quantity = 1; note = $null; optionIds = @() } })
  }
  $order = Invoke-Json -Method Post -Url "$base/orders" -Headers $orderHeaders -Body $orderBody -AllowFail
  if ($null -eq $order) {
    $failed += "create #$i"
    continue
  }
  $created++

  $amount = [decimal]$order.finalAmount
  $payBody = @{ orderId = $order.id; amount = $amount; amountTendered = $amount + 10000 }
  $payment = Invoke-Json -Method Post -Url "$base/payments/transactions/cash" -Headers $h -Body $payBody -AllowFail
  if ($null -eq $payment) {
    $failed += "pay #$i"
    continue
  }
  $paid++
  if ($i % 10 -eq 0) { Write-Host "  ... $i/$Orders (created=$created paid=$paid)" }
}

Write-Host "[apriori seed] done: created=$created paid=$paid failed=$($failed.Count)"
if ($failed.Count -gt 0) { Write-Host "  problems: $($failed -join ', ')" }

# ---------------------------------------------------------------- summary
$baskets = Invoke-Json -Method Get -Url "$base/orders?pageSize=200" -Headers $h -AllowFail
Write-Host "[apriori seed] now run POST $base/orders/analytics/apriori/run as the brand admin"
