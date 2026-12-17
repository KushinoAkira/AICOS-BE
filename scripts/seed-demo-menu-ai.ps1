# Seed a richer Cà phê Nhà menu (2 branches) so AI can recommend/pair within each branch.
# Usage (from Backend/):  pwsh ./scripts/seed-demo-menu-ai.ps1
$ErrorActionPreference = "Stop"
$base = "http://localhost:8080/api/v1"

function Login($login, $password) {
  $r = Invoke-RestMethod -Method Post -Uri "$base/identity/auth/login" -ContentType "application/json" -Body (@{ login = $login; password = $password } | ConvertTo-Json)
  return $r.accessToken
}

$token = Login "owner@caphenha.local" "Brand@12345"
$h = @{ Authorization = "Bearer $token"; "Content-Type" = "application/json" }

function ItemsOf($response) {
  if ($null -eq $response) { return @() }
  # Prefer envelope fields only when the payload is a single object (not an array).
  if ($response -isnot [System.Array] -and $response.PSObject.Properties.Name -contains "value") { return @($response.value) }
  if ($response -isnot [System.Array] -and $response.PSObject.Properties.Name -contains "items") { return @($response.items) }
  return @($response)
}

$all = ItemsOf (Invoke-RestMethod -Uri "$base/identity/branches/active" -Headers $h)
$q1 = $all | Where-Object { $_.name -match "Quan 1|Quận 1|Q1" } | Select-Object -First 1
if (-not $q1) { $q1 = $all | Select-Object -First 1 }
Write-Host "Branch Q1: $($q1.id) $($q1.name)"

$td = $all | Where-Object { $_.name -match "Thu|Thủ|Duc|Đức" } | Select-Object -First 1
$q3 = $all | Where-Object { $_.name -match "Quan 3|Quận 3|Q3" } | Select-Object -First 1
if (-not $td) {
  try {
    $td = Invoke-RestMethod -Method Post -Uri "$base/identity/branches" -Headers $h -Body (@{
        name = "Thủ Đức"; address = "1 Võ Văn Ngân, Thủ Đức"; phone = "0287654321"
        openingTime = "07:00:00"; closingTime = "22:00:00"
      } | ConvertTo-Json)
    Write-Host "Created branch TD: $($td.id)"
  } catch {
    Write-Host "Skip second branch (plan limit or API error): $($_.Exception.Message)"
  }
}
if (-not $q3) {
  try {
    $q3 = Invoke-RestMethod -Method Post -Uri "$base/identity/branches" -Headers $h -Body (@{
        name = "Quận 3"; address = "88 Nguyễn Thị Minh Khai, Q3"; phone = "0283456789"
        openingTime = "07:00:00"; closingTime = "22:00:00"
      } | ConvertTo-Json)
    Write-Host "Created branch Q3: $($q3.id)"
  } catch {
    Write-Host "Skip Quận 3 branch (plan limit or API error): $($_.Exception.Message)"
  }
}

function Ensure-Category($name, $sort) {
  $list = ItemsOf (Invoke-RestMethod -Uri "$base/menu/categories" -Headers $h)
  $hit = @($list) | Where-Object { $_.name -eq $name } | Select-Object -First 1
  if ($hit) { return $hit }
  try {
    return Invoke-RestMethod -Method Post -Uri "$base/menu/categories" -Headers $h -Body (@{ name = $name; sortOrder = $sort } | ConvertTo-Json)
  } catch {
    $list = ItemsOf (Invoke-RestMethod -Uri "$base/menu/categories" -Headers $h)
    $hit = @($list) | Where-Object { $_.name -eq $name } | Select-Object -First 1
    if ($hit) { return $hit }
    throw
  }
}

$catCoffee = Ensure-Category "Cà phê" 1
$catTea = Ensure-Category "Trà" 2
$catBakery = Ensure-Category "Bánh" 3
$catSnack = Ensure-Category "Ăn vặt" 4

$products = @(
  @{ cat = $catCoffee.id; name = "Cà phê đen"; desc = "Cà phê phin đậm đà, không đường."; price = 25000; tags = @("dam", "truyen thong") }
  @{ cat = $catCoffee.id; name = "Cà phê sữa"; desc = "Cà phê phin pha sữa đặc."; price = 29000; tags = @("ban chay") }
  @{ cat = $catCoffee.id; name = "Bạc xỉu"; desc = "Nhiều sữa ít cà phê, ngọt dịu."; price = 32000; tags = @("nhe", "beo") }
  @{ cat = $catCoffee.id; name = "Americano"; desc = "Espresso pha loãng, ít calo."; price = 35000; tags = @("it calo") }
  @{ cat = $catCoffee.id; name = "Latte"; desc = "Espresso với sữa tươi và bọt mịn."; price = 45000; tags = @("beo", "ban chay") }
  @{ cat = $catCoffee.id; name = "Cappuccino"; desc = "Espresso, sữa nóng và bọt dày."; price = 45000; tags = @("dam") }
  @{ cat = $catCoffee.id; name = "Cold brew"; desc = "Cà phê ủ lạnh 18 giờ."; price = 49000; tags = @("mua he") }
  @{ cat = $catCoffee.id; name = "Espresso"; desc = "Một shot espresso đậm đặc."; price = 30000; tags = @("dam", "tinh tao") }
  @{ cat = $catTea.id; name = "Matcha latte"; desc = "Matcha Nhật pha sữa tươi."; price = 48000; tags = @("matcha") }
  @{ cat = $catTea.id; name = "Trà đào cam sả"; desc = "Trà đen, đào, cam và sả."; price = 42000; tags = @("giai nhiet", "mua he") }
  @{ cat = $catTea.id; name = "Trà gừng mật ong"; desc = "Trà gừng ấm bụng, không caffeine."; price = 38000; tags = @("am", "khong caffeine") }
  @{ cat = $catBakery.id; name = "Croissant bơ"; desc = "Bánh sừng bò giòn xốp, hợp cà phê."; price = 35000; tags = @("an kem", "bua sang") }
  @{ cat = $catBakery.id; name = "Bánh tiramisu"; desc = "Tiramisu vị cà phê."; price = 45000; tags = @("ngot", "an kem") }
  @{ cat = $catBakery.id; name = "Bánh mì que pate"; desc = "Bánh mì que giòn nhân pate."; price = 20000; tags = @("an sang") }
  @{ cat = $catSnack.id; name = "Hạt điều rang muối"; desc = "Hạt điều rang muối giòn."; price = 28000; tags = @("an vat") }
  @{ cat = $catTea.id; name = "Sinh tố xoài"; desc = "Xoài chín xay đá - món Thủ Đức."; price = 42000; tags = @("trai cay", "mua he") }
)

$existItems = ItemsOf (Invoke-RestMethod -Uri "$base/menu/products?pageSize=100" -Headers $h)
$byName = @{}
foreach ($p in @($existItems)) { if ($p -and $p.name) { $byName[[string]$p.name] = $p } }

$created = @{}
foreach ($row in $products) {
  if ($byName.ContainsKey($row.name)) {
    $created[$row.name] = $byName[$row.name]
    continue
  }
  $body = @{
    categoryId = $row.cat
    name       = $row.name
    description = $row.desc
    basePrice  = $row.price
    tags       = $row.tags
  } | ConvertTo-Json -Depth 5
  $p = Invoke-RestMethod -Method Post -Uri "$base/menu/products" -Headers $h -Body $body
  $created[$row.name] = $p
  Write-Host "Created product $($p.name) $($p.id)"
}

function Publish($productId, $branchId, $price) {
  Invoke-RestMethod -Method Put -Uri "$base/menu/products/$productId/branches/$branchId" -Headers $h -Body (@{
      isPublished = $true; priceOverride = $price
    } | ConvertTo-Json) | Out-Null
}

# Quận 1: almost everything except Sinh tố xoài
$q1Names = $products | Where-Object { $_.name -ne "Sinh tố xoài" } | ForEach-Object { $_.name }
foreach ($n in $q1Names) {
  $p = $created[$n]
  Publish $p.id $q1.id ([int]$p.basePrice)
}

if ($td) {
  # Thủ Đức: narrower set + Sinh tố xoài (only when the plan allows a 2nd branch)
  $tdNames = @("Cà phê đen", "Cà phê sữa", "Bạc xỉu", "Cold brew", "Trà đào cam sả", "Sinh tố xoài", "Bánh mì que pate", "Hạt điều rang muối")
  foreach ($n in $tdNames) {
    $p = $created[$n]
    $price = if ($n -eq "Bạc xỉu") { 30000 } elseif ($n -eq "Cold brew") { 45000 } else { [int]$p.basePrice }
    Publish $p.id $td.id $price
  }
}
if ($q3) {
  # Quận 3: same as Q1 but Cà phê sữa is 35.000 (branch price override demo)
  foreach ($n in $q1Names) {
    $p = $created[$n]
    $price = if ($n -eq "Cà phê sữa") { 35000 } else { [int]$p.basePrice }
    Publish $p.id $q3.id $price
  }
}

Write-Host "--- Public menu Q1 ---"
(Invoke-RestMethod -Uri "$base/menu/public/branches/$($q1.id)/menu").categories | ForEach-Object {
  Write-Host $_.name
  $_.products | ForEach-Object { Write-Host ("  - {0} {1}" -f $_.name, $_.price) }
}
if ($td) {
  Write-Host "--- Public menu TD ---"
  (Invoke-RestMethod -Uri "$base/menu/public/branches/$($td.id)/menu").categories | ForEach-Object {
    Write-Host $_.name
    $_.products | ForEach-Object { Write-Host ("  - {0} {1}" -f $_.name, $_.price) }
  }
}
Write-Host "Done."
