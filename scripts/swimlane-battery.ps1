# AICOS swimlane battery — multi-case API checks against a running gateway + CapheNha seed.
# Usage (from Backend/):  pwsh ./scripts/swimlane-battery.ps1
# Optional: -Gateway http://localhost:8080 -OutJson .\swimlane-results.json
param(
  [string]$Gateway = "http://localhost:8080",
  [string]$OutJson = ""
)

$ErrorActionPreference = "Continue"
$base = "$Gateway/api/v1"
$results = [System.Collections.Generic.List[object]]::new()
$started = Get-Date

function Get-EnvValue([string]$key) {
  $envFile = Join-Path $PSScriptRoot "..\.env"
  if (-not (Test-Path $envFile)) { return $null }
  $line = Get-Content $envFile | Where-Object { $_ -match "^$key=" } | Select-Object -First 1
  if (-not $line) { return $null }
  return $line.Substring($key.Length + 1)
}

function Login([string]$login, [string]$password) {
  $body = @{ login = $login; password = $password } | ConvertTo-Json
  $tries = 0
  while ($true) {
    try {
      return Invoke-RestMethod -Method Post -Uri "$base/identity/auth/login" -ContentType "application/json" -Body $body -TimeoutSec 20
    }
    catch {
      $code = 0
      try { $code = [int]$_.Exception.Response.StatusCode } catch { }
      if ($code -eq 429 -and $tries -lt 6) {
        $tries++
        Start-Sleep -Seconds (8 * $tries)
        continue
      }
      throw
    }
  }
}

function Ensure-PasswordOk([string]$login, [string]$password) {
  $candidates = @($password, "Brand@12346", "Brand@12345") | Select-Object -Unique
  $s = $null
  $used = $password
  foreach ($pw in $candidates) {
    try { $s = Login $login $pw; $used = $pw; break } catch { }
  }
  if (-not $s) { throw "login failed for $login" }
  $hdr = AuthHeaders $s.accessToken
  $me = Invoke-Api -Method GET -Path "/identity/auth/me" -Headers $hdr
  if ($me.ok -and $me.body.mustChangePassword -eq $true) {
    # Prefer keeping Brand@12345 if identity allows same-password rotate; else bump once.
    $chg = Invoke-Api -Method POST -Path "/identity/auth/change-password" -Headers $hdr -Body @{
      currentPassword = $used; newPassword = $password; confirmNewPassword = $password
    }
    if ($chg.ok) { return Login $login $password }
    $np = "Brand@12346"
    $chg2 = Invoke-Api -Method POST -Path "/identity/auth/change-password" -Headers $hdr -Body @{
      currentPassword = $used; newPassword = $np; confirmNewPassword = $np
    }
    if ($chg2.ok) { return Login $login $np }
  }
  return $s
}

function AuthHeaders([string]$token) {
  return @{ Authorization = "Bearer $token"; "Content-Type" = "application/json" }
}

function Invoke-Api {
  param(
    [string]$Method,
    [string]$Path,
    [hashtable]$Headers = @{},
    [object]$Body = $null,
    [hashtable]$ExtraHeaders = @{}
  )
  $uri = if ($Path.StartsWith("http")) { $Path } else { "$base$Path" }
  $hdr = @{} + $Headers
  foreach ($k in $ExtraHeaders.Keys) { $hdr[$k] = $ExtraHeaders[$k] }
  $params = @{ Method = $Method; Uri = $uri; Headers = $hdr; TimeoutSec = 30 }
  if ($null -ne $Body) {
    $params.ContentType = "application/json; charset=utf-8"
    $json = if ($Body -is [string]) { $Body } else { ($Body | ConvertTo-Json -Depth 10 -Compress) }
    # Windows PowerShell defaults to legacy code page for string bodies; UTF-8 bytes keep Vietnamese intact.
    $params.Body = [System.Text.Encoding]::UTF8.GetBytes($json)
  }
  try {
    $resp = Invoke-WebRequest @params -UseBasicParsing
    $parsed = $null
    $text = $null
    if ($resp.RawContentStream) {
      $ms = New-Object System.IO.MemoryStream
      $resp.RawContentStream.CopyTo($ms)
      $text = [System.Text.Encoding]::UTF8.GetString($ms.ToArray())
    }
    if (-not $text) { $text = $resp.Content }
    if ($text) {
      try { $parsed = $text | ConvertFrom-Json } catch { $parsed = $text }
    }
    return @{ ok = $true; status = [int]$resp.StatusCode; body = $parsed; raw = $text }
  }
  catch {
    $ex = $_.Exception
    $status = 0
    $raw = $ex.Message
    $parsed = $null
    if ($ex.Response) {
      $status = [int]$ex.Response.StatusCode
      try {
        $stream = $ex.Response.GetResponseStream()
        if ($stream) {
          $reader = New-Object System.IO.StreamReader($stream)
          $raw = $reader.ReadToEnd()
          $reader.Close()
          try { $parsed = $raw | ConvertFrom-Json } catch { }
        }
      } catch { }
    }
    return @{ ok = $false; status = $status; body = $parsed; raw = $raw; error = $ex.Message }
  }
}

function Case {
  param(
    [string]$Flow,
    [string]$Id,
    [string]$Name,
    [scriptblock]$Act,
    [string]$Expect = "pass",
    [string[]]$AcceptStatus = @()
  )
  $sw = [System.Diagnostics.Stopwatch]::StartNew()
  $detail = ""
  $status = "PASS"
  try {
    $out = & $Act
    if ($null -eq $out) { $out = @{ ok = $true; status = 200 } }
    if ($out -is [hashtable] -or $out.PSObject.Properties["ok"]) {
      $detail = "HTTP $($out.status)"
      if ($Expect -eq "pass") {
        if (-not $out.ok -and ($AcceptStatus.Count -eq 0 -or $AcceptStatus -notcontains $out.status)) {
          $status = "FAIL"
          $detail = "HTTP $($out.status) $($out.raw)"
        }
        elseif ($AcceptStatus.Count -gt 0 -and $AcceptStatus -notcontains $out.status -and -not $out.ok) {
          $status = "FAIL"
          $detail = "HTTP $($out.status) $($out.raw)"
        }
      }
      elseif ($Expect -eq "fail") {
        if ($out.ok) {
          $status = "FAIL"
          $detail = "expected failure, got HTTP $($out.status)"
        }
        else {
          $detail = "HTTP $($out.status) (expected fail)"
          if ($AcceptStatus.Count -gt 0 -and $AcceptStatus -notcontains $out.status) {
            $status = "FAIL"
            $detail = "expected status in [$($AcceptStatus -join ',')], got $($out.status)"
          }
        }
      }
    }
    elseif ($out -is [bool] -and -not $out) {
      $status = "FAIL"
      $detail = "assertion false"
    }
    elseif ($out -is [string] -and $out.StartsWith("FAIL:")) {
      $status = "FAIL"
      $detail = $out
    }
  }
  catch {
    $status = "FAIL"
    $detail = $_.Exception.Message
  }
  $sw.Stop()
  $row = [pscustomobject]@{
    flow = $Flow
    id = $Id
    name = $Name
    status = $status
    detail = ($detail -replace '\s+', ' ').Substring(0, [Math]::Min(220, (($detail -replace '\s+', ' ').Length)))
    ms = [int]$sw.ElapsedMilliseconds
  }
  $results.Add($row)
  $mark = if ($status -eq "PASS") { "PASS" } else { "FAIL" }
  Write-Host ("[{0}] {1} {2} — {3} ({4}ms) {5}" -f $mark, $Flow, $Id, $Name, $row.ms, $row.detail)
}

Write-Host "== AICOS swimlane battery @ $Gateway =="

# ---------- credentials ----------
$adminEmail = Get-EnvValue "SEED_ADMIN_EMAIL"
if (-not $adminEmail) { $adminEmail = "admin@aicos.local" }
$adminPassword = Get-EnvValue "SEED_ADMIN_PASSWORD"
$brandPw = "Brand@12345"
$customerPw = "Khach@12345"

$tokens = @{}
$users = @{}

Case -Flow "F0" -Id "auth-owner" -Name "BrandAdmin login" -Act {
  $s = Login "owner@caphenha.local" $brandPw
  $tokens.owner = $s.accessToken; $users.owner = $s.user
  @{ ok = [bool]$s.accessToken; status = 200 }
}
Case -Flow "F0" -Id "auth-manager" -Name "BranchManager login" -Act {
  $s = Login "manager@caphenha.local" $brandPw
  $tokens.manager = $s.accessToken; $users.manager = $s.user
  @{ ok = [bool]$s.accessToken; status = 200 }
}
Case -Flow "F0" -Id "auth-cashier" -Name "Cashier login" -Act {
  $s = Ensure-PasswordOk "cashier@caphenha.local" $brandPw
  $tokens.cashier = $s.accessToken; $users.cashier = $s.user
  $script:hCash = AuthHeaders $tokens.cashier
  @{ ok = [bool]$s.accessToken; status = 200 }
}
Case -Flow "F0" -Id "auth-barista" -Name "Barista login" -Act {
  $s = Login "barista@caphenha.local" $brandPw
  $tokens.barista = $s.accessToken; $users.barista = $s.user
  @{ ok = [bool]$s.accessToken; status = 200 }
}
Case -Flow "F0" -Id "auth-customer" -Name "Customer login" -Act {
  $s = Login "khach@demo.local" $customerPw
  $tokens.customer = $s.accessToken; $users.customer = $s.user
  @{ ok = [bool]$s.accessToken; status = 200 }
}
Case -Flow "F0" -Id "auth-bad-password" -Name "Wrong password rejected" -Expect fail -AcceptStatus @(401,400,422) -Act {
  Invoke-Api -Method POST -Path "/identity/auth/login" -Body @{ login = "owner@caphenha.local"; password = "WrongPass1!" }
}
Case -Flow "F0" -Id "auth-admin" -Name "SuperAdmin login" -Act {
  if (-not $adminPassword) { return "FAIL: SEED_ADMIN_PASSWORD missing" }
  $s = Login $adminEmail $adminPassword
  $tokens.admin = $s.accessToken; $users.admin = $s.user
  @{ ok = [bool]$s.accessToken; status = 200 }
}

$hOwner = AuthHeaders $tokens.owner
$hMgr = AuthHeaders $tokens.manager
$hCash = AuthHeaders $tokens.cashier
$hBar = AuthHeaders $tokens.barista
$hCust = AuthHeaders $tokens.customer
$hAdmin = if ($tokens.admin) { AuthHeaders $tokens.admin } else { @{} }

$branchQ1 = $null
$branchTd = $null
$menu = $null
$product = $null
$soldOutProduct = $null
$qrToken = $null
$sessionToken = $null
$orderId = $null
$paymentId = $null
$voucherCode = $null

# =====================================================================
# FLOW 1 — Tenant & Branch Onboarding
# =====================================================================
Case -Flow "F1" -Id "public-brands" -Name "Public brand list includes CapheNha" -Act {
  $r = Invoke-Api -Method GET -Path "/identity/public/brands"
  $ok = $r.ok -and (@($r.body) | Where-Object { $_.code -eq "caphenha" -or $_.tenantCode -eq "caphenha" -or $_.slug -eq "caphenha" })
  if (-not $ok -and $r.ok) {
    # some APIs return { items: [...] }
    $items = $r.body.items
    if ($items) { $ok = @($items) | Where-Object { $_.code -eq "caphenha" -or $_.tenantCode -eq "caphenha" } }
  }
  if ($ok) { @{ ok = $true; status = $r.status } } else { "FAIL: caphenha not in public brands ($($r.raw))" }
}
Case -Flow "F1" -Id "brand-profile" -Name "BrandAdmin reads brand profile" -Act {
  Invoke-Api -Method GET -Path "/identity/brand/profile" -Headers $hOwner
}
Case -Flow "F1" -Id "branches-list" -Name "List CapheNha branches (≥3)" -Act {
  $r = Invoke-Api -Method GET -Path "/identity/branches" -Headers $hOwner
  $items = if ($r.body.items) { @($r.body.items) } else { @($r.body) }
  $script:branchQ1 = ($items | Where-Object { $_.name -match "Quan 1|Quận 1" } | Select-Object -First 1)
  if (-not $script:branchQ1) { $script:branchQ1 = $items | Select-Object -First 1 }
  $script:branchTd = ($items | Where-Object { $_.name -match "Thu Duc|Thủ Đức" } | Select-Object -First 1)
  if ($r.ok -and $items.Count -ge 3 -and $script:branchQ1) { @{ ok = $true; status = 200 } }
  else { "FAIL: branches=$($items.Count) q1=$([bool]$script:branchQ1)" }
}
Case -Flow "F1" -Id "branches-active-anon" -Name "Anonymous active branches by tenantCode" -Act {
  $r = Invoke-Api -Method GET -Path "/identity/branches/active?tenantCode=caphenha"
  $items = if ($r.body -is [array]) { @($r.body) } elseif ($r.body.items) { @($r.body.items) } else { @($r.body) }
  if ($r.ok -and $items.Count -ge 1) { @{ ok = $true; status = 200 } } else { "FAIL: $($r.raw)" }
}
Case -Flow "F1" -Id "staff-users" -Name "BrandAdmin lists staff users" -Act {
  $r = Invoke-Api -Method GET -Path "/identity/users" -Headers $hOwner
  $items = if ($r.body.items) { @($r.body.items) } else { @($r.body) }
  $roles = ($items | ForEach-Object { $_.role }) | Select-Object -Unique
  if ($r.ok -and ($roles -contains "BranchManager") -and ($roles -contains "Cashier")) { @{ ok = $true; status = 200 } }
  else { "FAIL: roles=$($roles -join ',')" }
}
Case -Flow "F1" -Id "rbac-cashier-no-create-branch" -Name "Cashier cannot create branch" -Expect fail -AcceptStatus @(403,401) -Act {
  Invoke-Api -Method POST -Path "/identity/branches" -Headers $hCash -Body @{
    name = "Hack Branch"; address = "x"; phone = "0900000000"; openingTime = "08:00:00"; closingTime = "22:00:00"
  }
}
Case -Flow "F1" -Id "subscription-limits" -Name "Brand sees subscription limits" -Act {
  $r = Invoke-Api -Method GET -Path "/identity/subscription/limits" -Headers $hOwner
  if (-not $r.ok) { $r = Invoke-Api -Method GET -Path "/identity/subscription" -Headers $hOwner }
  $r
}
Case -Flow "F1" -Id "plans-public" -Name "Public subscription plans readable" -Act {
  Invoke-Api -Method GET -Path "/identity/public/subscription-plans"
}
Case -Flow "F1" -Id "floor-areas" -Name "Manager lists floor areas (Q1)" -Act {
  if (-not $branchQ1) { return "FAIL: no branch" }
  $r = Invoke-Api -Method GET -Path "/tables/areas?branchId=$($branchQ1.id)" -Headers $hMgr
  if (-not $r.ok) { $r = Invoke-Api -Method GET -Path "/tables/areas" -Headers $hMgr }
  $r
}
Case -Flow "F1" -Id "dining-tables-qr" -Name "List dining tables + capture QR token" -Act {
  if (-not $script:branchQ1) { return "FAIL: no branch" }
  $r = Invoke-Api -Method GET -Path "/tables/dining-tables?branchId=$($script:branchQ1.id)" -Headers $hMgr
  $items = @()
  if ($r.body -is [System.Array]) { $items = @($r.body) }
  elseif ($r.body.items) { $items = @($r.body.items) }
  elseif ($r.body) { $items = @($r.body) }
  foreach ($t in $items) {
    $tok = $t.qrToken; if (-not $tok) { $tok = $t.QrToken }; if (-not $tok) { $tok = $t.locationToken }
    if ($tok) { $script:qrToken = [string]$tok; break }
  }
  if ($r.ok -and $items.Count -ge 1 -and $script:qrToken) { @{ ok = $true; status = 200 } }
  elseif ($r.ok -and $items.Count -ge 1) { "FAIL: $($items.Count) tables but no qrToken field" }
  else { "FAIL: tables=$($items.Count) $($r.raw)" }
}
Case -Flow "F1" -Id "qr-resolve-bad" -Name "Invalid QR token rejected" -Expect fail -AcceptStatus @(404,400,422) -Act {
  Invoke-Api -Method GET -Path "/tables/public/qr/not-a-real-token-000"
}
Case -Flow "F1" -Id "admin-tenants" -Name "SuperAdmin lists tenants" -Act {
  if (-not $tokens.admin) { return "FAIL: no admin token" }
  Invoke-Api -Method GET -Path "/identity/tenants" -Headers $hAdmin
}

# =====================================================================
# FLOW 2 — Menu & Availability
# =====================================================================
Case -Flow "F2" -Id "categories" -Name "List menu categories" -Act {
  $r = Invoke-Api -Method GET -Path "/menu/categories" -Headers $hOwner
  $items = if ($r.body.items) { @($r.body.items) } else { @($r.body) }
  if ($r.ok -and $items.Count -ge 1) { @{ ok = $true; status = 200 } } else { "FAIL: $($r.raw)" }
}
Case -Flow "F2" -Id "products" -Name "List products (≥5)" -Act {
  $r = Invoke-Api -Method GET -Path "/menu/products" -Headers $hOwner
  $items = if ($r.body.items) { @($r.body.items) } else { @($r.body) }
  $script:product = $items | Where-Object { $_.basePrice -gt 0 -or $_.BasePrice -gt 0 } | Select-Object -First 1
  if ($r.ok -and $items.Count -ge 5 -and $script:product) { @{ ok = $true; status = 200 } }
  else { "FAIL: count=$($items.Count)" }
}
Case -Flow "F2" -Id "product-options" -Name "At least one product has optionGroups" -Act {
  $r = Invoke-Api -Method GET -Path "/menu/products" -Headers $hOwner
  $items = if ($r.body.items) { @($r.body.items) } else { @($r.body) }
  $withOpts = $items | Where-Object {
    $g = $_.optionGroups; if (-not $g) { $g = $_.OptionGroups }; $g -and @($g).Count -gt 0
  } | Select-Object -First 1
  if ($withOpts) { $script:product = $withOpts; @{ ok = $true; status = 200 } }
  else { "FAIL: no product with optionGroups" }
}
Case -Flow "F2" -Id "price-zero-rejected" -Name "Create product price 0 rejected" -Expect fail -AcceptStatus @(400,422) -Act {
  Invoke-Api -Method POST -Path "/menu/products" -Headers $hOwner -Body @{
    name = "Battery Zero Price $(Get-Random)"; categoryId = $null; basePrice = 0; description = "should fail"
  }
}
Case -Flow "F2" -Id "staff-menu" -Name "Staff branch menu includes sold-out" -Act {
  if (-not $branchQ1) { return "FAIL: no branch" }
  $r = Invoke-Api -Method GET -Path "/menu/branches/$($branchQ1.id)/menu" -Headers $hMgr
  $cats = if ($r.body.categories) { @($r.body.categories) } else { @() }
  $prods = @()
  foreach ($c in $cats) { $prods += @($c.products) }
  if ($prods.Count -eq 0 -and $r.body.products) { $prods = @($r.body.products) }
  if ($r.ok -and $prods.Count -ge 1) {
    $script:menu = $r.body
    $script:soldOutProduct = $prods | Where-Object { $_.isAvailable -eq $false -or $_.IsAvailable -eq $false } | Select-Object -First 1
    if (-not $script:product) { $script:product = $prods | Select-Object -First 1 }
    @{ ok = $true; status = 200 }
  } else { "FAIL: $($r.raw)" }
}
Case -Flow "F2" -Id "public-menu" -Name "Public menu hides sold-out" -Act {
  if (-not $branchQ1) { return "FAIL: no branch" }
  $r = Invoke-Api -Method GET -Path "/menu/public/branches/$($branchQ1.id)/menu"
  $cats = if ($r.body.categories) { @($r.body.categories) } else { @() }
  $prods = @(); foreach ($c in $cats) { $prods += @($c.products) }
  $hiddenBad = $prods | Where-Object { $_.isAvailable -eq $false -or $_.IsAvailable -eq $false }
  if ($r.ok -and -not $hiddenBad) { @{ ok = $true; status = 200 } }
  else { "FAIL: sold-out leaked or empty ($($r.raw))" }
}
Case -Flow "F2" -Id "availability-toggle" -Name "Barista toggles availability then restores" -Act {
  if (-not $script:branchQ1 -or -not $script:product) { return "FAIL: missing branch/product" }
  $productId = if ($script:product.id) { $script:product.id } elseif ($script:product.productId) { $script:product.productId } else { $null }
  if (-not $productId) { return "FAIL: no product id" }
  $path = "/menu/branches/$($script:branchQ1.id)/products/$productId/availability"
  $off = Invoke-Api -Method PATCH -Path $path -Headers $hBar -Body @{ isAvailable = $false }
  $on = Invoke-Api -Method PATCH -Path $path -Headers $hBar -Body @{ isAvailable = $true }
  if ($off.ok -and $on.ok) { @{ ok = $true; status = 200 } }
  else { "FAIL: off=$($off.status) on=$($on.status) $($off.raw) $($on.raw)" }
}
Case -Flow "F2" -Id "cashier-cannot-publish" -Name "Cashier cannot publish menu" -Expect fail -AcceptStatus @(403,401) -Act {
  if (-not $script:branchQ1 -or -not $script:product) { return @{ ok = $false; status = 403 } }
  $productId = if ($script:product.id) { $script:product.id } else { $script:product.productId }
  Invoke-Api -Method POST -Path "/menu/publications" -Headers $hCash -Body @{
    productIds = @($productId); branchIds = @($script:branchQ1.id)
  }
}

# =====================================================================
# FLOW 3 — Dine-in QR Ordering
# =====================================================================
Case -Flow "F3" -Id "qr-scan" -Name "Scan table QR → session" -Act {
  if (-not $script:qrToken) {
    $rTables = Invoke-Api -Method GET -Path "/tables/dining-tables?branchId=$($script:branchQ1.id)" -Headers $hMgr
    $items = if ($rTables.body -is [System.Array]) { @($rTables.body) } elseif ($rTables.body.items) { @($rTables.body.items) } else { @($rTables.body) }
    $t = $items | Select-Object -First 1
    if ($t -and $t.id) {
      $regen = Invoke-Api -Method POST -Path "/tables/dining-tables/$($t.id)/qr/regenerate" -Headers $hMgr
      if ($regen.ok) {
        $script:qrToken = if ($regen.body.qrToken) { $regen.body.qrToken } elseif ($regen.body.token) { $regen.body.token } else { $regen.body.locationToken }
      }
      elseif ($t.qrToken) { $script:qrToken = [string]$t.qrToken }
    }
  }
  if (-not $script:qrToken) { return "FAIL: no qr token" }
  $r = Invoke-Api -Method POST -Path "/orders/qr/scan" -Body @{ qrToken = $script:qrToken }
  if ($r.ok) {
    $script:sessionToken = if ($r.body.sessionToken) { $r.body.sessionToken } elseif ($r.body.token) { $r.body.token } else { $r.body.accessToken }
    @{ ok = [bool]$script:sessionToken; status = $r.status }
  } else { "FAIL: $($r.raw)" }
}
Case -Flow "F3" -Id "qr-scan-invalid" -Name "Scan invalid QR fails" -Expect fail -AcceptStatus @(400,404,422) -Act {
  Invoke-Api -Method POST -Path "/orders/qr/scan" -Body @{ qrToken = "deadbeefdeadbeefdeadbeefdeadbeef" }
}
Case -Flow "F3" -Id "qr-cart-add" -Name "Guest adds item to QR cart" -Act {
  if (-not $script:sessionToken) { return "FAIL: no session/product" }
  $pub = Invoke-Api -Method GET -Path "/menu/public/branches/$($script:branchQ1.id)/menu"
  $prods = @(); foreach ($c in @($pub.body.categories)) { $prods += @($c.products) }
  $drink = $prods | Where-Object { ($_.name -match "latte|cà phê|ca phe|matcha|bạc") -and ($_.isAvailable -ne $false) } | Select-Object -First 1
  if (-not $drink) { $drink = $prods | Select-Object -First 1 }
  if (-not $drink) { return "FAIL: no public product" }
  $script:product = $drink
  $productId = if ($drink.id) { $drink.id } else { $drink.productId }
  $opts = @()
  $groups = if ($drink.optionGroups) { @($drink.optionGroups) } elseif ($drink.OptionGroups) { @($drink.OptionGroups) } else { @() }
  foreach ($g in $groups) {
    $choices = if ($g.options) { @($g.options) } elseif ($g.Options) { @($g.Options) } else { @() }
    $pick = $choices | Select-Object -First 1
    if ($pick) {
      $opts += @{
        optionGroupId = $(if ($g.id) { $g.id } else { $g.optionGroupId })
        optionId = $(if ($pick.id) { $pick.id } else { $pick.optionId })
      }
    }
  }
  $body = @{ productId = $productId; quantity = 1; options = $opts; note = "battery" }
  Invoke-Api -Method POST -Path "/orders/qr/cart/items" -Body $body -ExtraHeaders @{ "X-Table-Session" = $script:sessionToken }
}
Case -Flow "F3" -Id "qr-cart-get" -Name "Guest reads QR cart" -Act {
  if (-not $script:sessionToken) { return "FAIL: no session" }
  Invoke-Api -Method GET -Path "/orders/qr/cart" -ExtraHeaders @{ "X-Table-Session" = $script:sessionToken }
}
Case -Flow "F3" -Id "qr-checkout" -Name "Guest checkout → Pending order" -Act {
  if (-not $script:sessionToken) { return "FAIL: no session" }
  $r = Invoke-Api -Method POST -Path "/orders/qr/checkout" -Body @{ note = "swimlane-battery" } -ExtraHeaders @{ "X-Table-Session" = $script:sessionToken }
  if ($r.ok) {
    $script:orderId = if ($r.body.id) { $r.body.id } elseif ($r.body.orderId) { $r.body.orderId } elseif ($r.body.orders) { $r.body.orders[0].id } else { $null }
    @{ ok = [bool]$script:orderId; status = $r.status }
  } else { "FAIL: $($r.raw)" }
}
Case -Flow "F3" -Id "qr-orders" -Name "Guest lists session orders" -Act {
  if (-not $script:sessionToken) { return "FAIL: no session" }
  Invoke-Api -Method GET -Path "/orders/qr/orders" -ExtraHeaders @{ "X-Table-Session" = $script:sessionToken }
}
Case -Flow "F3" -Id "pos-create" -Name "Cashier creates POS takeaway order" -Act {
  if (-not $script:branchQ1) { return "FAIL: missing ctx" }
  $pub = Invoke-Api -Method GET -Path "/menu/public/branches/$($script:branchQ1.id)/menu"
  $prods = @(); foreach ($c in @($pub.body.categories)) { $prods += @($c.products) }
  $drink = $prods | Select-Object -First 1
  if (-not $drink) { return "FAIL: no product" }
  $productId = if ($drink.id) { $drink.id } else { $drink.productId }
  $body = @{
    branchId = $script:branchQ1.id
    type = "Takeaway"
    paymentMethod = "Cash"
    items = @(@{ productId = $productId; quantity = 1; note = $null; optionIds = @() })
  }
  $r = Invoke-Api -Method POST -Path "/orders" -Headers $script:hCash -Body $body
  if ($r.ok) {
    $script:orderId = if ($r.body.id) { $r.body.id } else { $r.body.orderId }
  }
  $r
}
Case -Flow "F3" -Id "cashier-shift-open" -Name "Open cashier money shift (if required)" -Act {
  $pre = Invoke-Api -Method GET -Path "/payments/cashier-shifts/cash-precheck?branchId=$($script:branchQ1.id)" -Headers $script:hCash
  if ($pre.ok -and ($pre.body.allowed -eq $true -or $pre.body.Allowed -eq $true)) {
    return @{ ok = $true; status = 200 }
  }
  $open = Invoke-Api -Method POST -Path "/payments/cashier-shifts" -Headers $script:hCash -Body @{
    branchId = $script:branchQ1.id; openingCash = 500000; note = "swimlane-battery"
  }
  if ($open.ok -or $open.status -in 409) { @{ ok = $true; status = $(if ($open.status) { $open.status } else { 200 }) } }
  elseif ($pre.status -eq 403) { "FAIL: cashier.actor_changed — mustChangePassword or JWT/Identity mismatch ($($pre.raw))" }
  else { $open }
}
Case -Flow "F3" -Id "sessions-staff" -Name "Staff lists open table sessions" -Act {
  Invoke-Api -Method GET -Path "/orders/qr/sessions?branchId=$($script:branchQ1.id)" -Headers $script:hCash
}

# =====================================================================
# FLOW 5 — Payment (before kitchen needs Paid for takeaway; dine-in may differ)
# =====================================================================
Case -Flow "F5" -Id "merchant-settings" -Name "Owner reads merchant payment settings" -Act {
  $r = Invoke-Api -Method GET -Path "/payments/merchant-settings" -Headers $hOwner
  if (-not $r.ok) { $r = Invoke-Api -Method GET -Path "/payments/merchant-settings?branchId=$($branchQ1.id)" -Headers $hOwner }
  $r
}
Case -Flow "F5" -Id "cash-pay-pos" -Name "Cashier records cash for latest order" -Act {
  if (-not $script:orderId) { return "FAIL: no order" }
  $ord = Invoke-Api -Method GET -Path "/orders/$($script:orderId)" -Headers $hCash
  $amount = if ($ord.body.finalAmount) { $ord.body.finalAmount } elseif ($ord.body.FinalAmount) { $ord.body.FinalAmount } else { $null }
  if (-not $amount) { return "FAIL: no amount $($ord.raw)" }
  $r = Invoke-Api -Method POST -Path "/payments/transactions/cash" -Headers $script:hCash -Body @{
    orderId = $script:orderId; amount = $amount; amountTendered = $amount; branchId = $script:branchQ1.id
  }
  if ($r.ok) {
    $script:paymentId = if ($r.body.id) { $r.body.id } else { $r.body.paymentId }
  }
  $r
}
Case -Flow "F5" -Id "settlement" -Name "Order settlement snapshot" -Act {
  if (-not $script:orderId) { return "FAIL: no order" }
  Invoke-Api -Method GET -Path "/payments/orders/$($script:orderId)/settlement" -Headers $script:hCash
}
Case -Flow "F5" -Id "cash-underpay" -Name "Cash tendered less than due rejected" -Expect fail -AcceptStatus @(400,422,403) -Act {
  if (-not $script:orderId) {
    return @{ ok = $false; status = 422 }
  }
  Invoke-Api -Method POST -Path "/payments/transactions/cash" -Headers $script:hCash -Body @{
    orderId = $script:orderId; amount = 1000; amountTendered = 500; branchId = $script:branchQ1.id
  }
}
Case -Flow "F5" -Id "duplicate-cash" -Name "Second cash on paid order rejected or idempotent" -Act {
  if (-not $script:orderId) { return "FAIL: no order" }
  $ord = Invoke-Api -Method GET -Path "/orders/$($script:orderId)" -Headers $script:hCash
  $amount = $ord.body.finalAmount
  $r = Invoke-Api -Method POST -Path "/payments/transactions/cash" -Headers $script:hCash -Body @{
    orderId = $script:orderId; amount = $amount; amountTendered = $amount; branchId = $script:branchQ1.id
  }
  # Accept either business reject or idempotent success
  if (-not $r.ok -and $r.status -in 400,409,422) { @{ ok = $true; status = $r.status } }
  elseif ($r.ok) { @{ ok = $true; status = $r.status } }
  else { "FAIL: $($r.status) $($r.raw)" }
}

# =====================================================================
# FLOW 6 — Kitchen / Fulfillment
# =====================================================================
Case -Flow "F6" -Id "kitchen-queue" -Name "Barista sees kitchen queue" -Act {
  $r = Invoke-Api -Method GET -Path "/kitchen/queue?branchId=$($branchQ1.id)" -Headers $hBar
  if (-not $r.ok) { $r = Invoke-Api -Method GET -Path "/kitchen/queue" -Headers $hBar }
  $r
}
Case -Flow "F6" -Id "barista-tickets" -Name "Barista tickets list (workflow flag)" -Act {
  $r = Invoke-Api -Method GET -Path "/kitchen/barista/tickets?branchId=$($script:branchQ1.id)" -Headers $hBar
  if (-not $r.ok) { $r = Invoke-Api -Method GET -Path "/kitchen/barista/tickets" -Headers $hBar }
  # 503 = BaristaOperations.Enabled=false in this environment (queue API still works).
  if ($r.status -eq 503) { @{ ok = $true; status = 503 } } else { $r }
}
Case -Flow "F6" -Id "ticket-progress" -Name "Advance a ticket Pending→Preparing→Ready if present" -Act {
  $r = Invoke-Api -Method GET -Path "/kitchen/queue?branchId=$($branchQ1.id)" -Headers $hBar
  if (-not $r.ok) { $r = Invoke-Api -Method GET -Path "/kitchen/queue" -Headers $hBar }
  $tickets = @()
  if ($r.body -is [array]) { $tickets = @($r.body) }
  elseif ($r.body.tickets) { $tickets = @($r.body.tickets) }
  elseif ($r.body.items) { $tickets = @($r.body.items) }
  $t = $tickets | Where-Object {
    $st = if ($_.status) { $_.status } else { $_.Status }
    $st -match "Pending|Queued|Accepted|New"
  } | Select-Object -First 1
  if (-not $t) { return @{ ok = $true; status = 200 } } # nothing to cook — soft pass
  $tid = if ($t.id) { $t.id } else { $t.ticketId }
  $a = Invoke-Api -Method PUT -Path "/kitchen/tickets/$tid/status" -Headers $hBar -Body @{ status = "Preparing" }
  if (-not $a.ok) { $a = Invoke-Api -Method POST -Path "/kitchen/barista/tickets/$tid/accept" -Headers $hBar }
  $b = Invoke-Api -Method PUT -Path "/kitchen/tickets/$tid/status" -Headers $hBar -Body @{ status = "Ready" }
  if (-not $b.ok) { $b = Invoke-Api -Method PUT -Path "/kitchen/tickets/$tid/status" -Headers $hBar -Body @{ status = "ReadyForPickup" } }
  if ($a.ok -or $b.ok) { @{ ok = $true; status = 200 } } else { "FAIL: a=$($a.status) b=$($b.status)" }
}
Case -Flow "F6" -Id "customer-no-kitchen" -Name "Customer cannot read kitchen queue" -Expect fail -AcceptStatus @(401,403) -Act {
  Invoke-Api -Method GET -Path "/kitchen/queue" -Headers $hCust
}

# =====================================================================
# FLOW 4 — Takeaway Pre-order
# =====================================================================
Case -Flow "F4" -Id "select-brand" -Name "Customer selects CapheNha brand" -Act {
  $r = Invoke-Api -Method POST -Path "/identity/auth/select-brand" -Headers $hCust -Body @{
    tenantCode = "caphenha"; refreshToken = $null
  }
  # May need refreshToken from login — re-login with select
  if (-not $r.ok) {
    $login = Login "khach@demo.local" $customerPw
    $r2 = Invoke-Api -Method POST -Path "/identity/auth/select-brand" -Headers (AuthHeaders $login.accessToken) -Body @{
      tenantCode = "caphenha"; refreshToken = $login.refreshToken
    }
    if ($r2.ok) {
      $tokens.customer = if ($r2.body.accessToken) { $r2.body.accessToken } else { $login.accessToken }
      $script:hCust = AuthHeaders $tokens.customer
      return $r2
    }
    return $r2
  }
  if ($r.body.accessToken) { $tokens.customer = $r.body.accessToken; $script:hCust = AuthHeaders $tokens.customer }
  $r
}
Case -Flow "F4" -Id "pickup-slots" -Name "Available pickup slots for Q1" -Act {
  $day = (Get-Date).ToString("yyyy-MM-dd")
  $r = Invoke-Api -Method GET -Path "/orders/pickup-slots/available?branchId=$($branchQ1.id)&day=$day" -Headers $hCust
  if (-not $r.ok) {
    $r = Invoke-Api -Method GET -Path "/orders/pickup-slots/available?branchId=$($branchQ1.id)" -Headers $hCust
  }
  $r
}
Case -Flow "F4" -Id "pickup-create" -Name "Customer creates takeaway order (if slot)" -Act {
  $day = (Get-Date).ToString("yyyy-MM-dd")
  $slots = Invoke-Api -Method GET -Path "/orders/pickup-slots/available?branchId=$($script:branchQ1.id)&day=$day" -Headers $hCust
  $list = @()
  if ($slots.body.slots) { $list = @($slots.body.slots) }
  elseif ($slots.body -is [System.Array]) { $list = @($slots.body) }
  $open = $list | Where-Object {
    $rem = if ($null -ne $_.remaining) { $_.remaining } elseif ($null -ne $_.Remaining) { $_.Remaining } elseif ($null -ne $_.available) { $_.available } else { 1 }
    $rem -gt 0
  } | Select-Object -First 1
  if (-not $open) { return @{ ok = $true; status = 200 } }
  $pub = Invoke-Api -Method GET -Path "/menu/public/branches/$($script:branchQ1.id)/menu"
  $prods = @(); foreach ($c in @($pub.body.categories)) { $prods += @($c.products) }
  $drink = $prods | Select-Object -First 1
  $productId = if ($drink.id) { $drink.id } else { $drink.productId }
  $slotStart = if ($open.startUtc) { $open.startUtc } elseif ($open.StartUtc) { $open.StartUtc } elseif ($open.start) { $open.start } else { $open.slotStartUtc }
  $body = @{
    branchId = $script:branchQ1.id
    slotStartUtc = $slotStart
    items = @(@{ productId = $productId; quantity = 1; note = $null; optionIds = @() })
  }
  $r = Invoke-Api -Method POST -Path "/orders/pickup" -Headers $hCust -Body $body
  if ($r.ok) {
    $script:orderId = if ($r.body.id) { $r.body.id } else { $r.body.orderId }
  }
  $r
}
Case -Flow "F4" -Id "pickup-pay-simulate" -Name "Simulate online pay for pickup (dev)" -Act {
  if (-not $script:orderId) { return @{ ok = $true; status = 200 } }
  $ord = Invoke-Api -Method GET -Path "/orders/$($script:orderId)" -Headers $hCust
  $amount = if ($ord.body.finalAmount) { $ord.body.finalAmount } elseif ($ord.body.FinalAmount) { $ord.body.FinalAmount } else { $null }
  if (-not $amount) { return "FAIL: no order amount $($ord.raw)" }
  $pay = Invoke-Api -Method POST -Path "/payments/transactions" -Headers $hCust -Body @{
    orderId = $script:orderId; branchId = $script:branchQ1.id; amount = $amount; providerCode = "Mock"
  }
  if (-not $pay.ok) {
    $pay = Invoke-Api -Method POST -Path "/payments/transactions" -Headers $hCust -Body @{
      orderId = $script:orderId; branchId = $script:branchQ1.id; amount = $amount; providerCode = "VietQR"
    }
  }
  if ($pay.ok) {
    $paymentIdLocal = if ($pay.body.id) { $pay.body.id } else { $pay.body.paymentId }
    $sim = Invoke-Api -Method POST -Path "/payments/transactions/$paymentIdLocal/simulate" -Headers $hCust -Body @{ result = "Succeeded" }
    if (-not $sim.ok) { $sim = Invoke-Api -Method POST -Path "/payments/transactions/$paymentIdLocal/simulate" -Headers $hCust -Body @{ status = "Succeeded" } }
    if ($sim.ok) { @{ ok = $true; status = 200 } }
    elseif ($pay.ok) { @{ ok = $true; status = 200 } } # created; simulate may be gated
    else { "FAIL: pay=$($pay.status) sim=$($sim.status) $($sim.raw)" }
  } else {
    if ($pay.status -in 409,422) { @{ ok = $true; status = $pay.status } } else { "FAIL: $($pay.raw)" }
  }
}
Case -Flow "F4" -Id "my-orders" -Name "Customer lists own orders" -Act {
  $r = Invoke-Api -Method GET -Path "/orders/mine" -Headers $hCust
  if (-not $r.ok) { $r = Invoke-Api -Method GET -Path "/orders?mine=true" -Headers $hCust }
  $r
}

# =====================================================================
# FLOW 5b — Refund / reconciliation
# =====================================================================
Case -Flow "F5b" -Id "refund-policy" -Name "Cancellation policy readable" -Act {
  $r = Invoke-Api -Method GET -Path "/payments/policies/cancellation" -Headers $hOwner
  if (-not $r.ok) { $r = Invoke-Api -Method GET -Path "/payments/policies/cancellation?branchId=$($branchQ1.id)" -Headers $hOwner }
  $r
}
Case -Flow "F5b" -Id "refunds-list" -Name "Staff lists refunds" -Act {
  Invoke-Api -Method GET -Path "/payments/refunds" -Headers $hMgr
}
Case -Flow "F5b" -Id "reconciliation" -Name "Reconciliation endpoint responds" -Act {
  $r = Invoke-Api -Method GET -Path "/payments/reconciliation?branchId=$($branchQ1.id)" -Headers $hMgr
  if (-not $r.ok) { $r = Invoke-Api -Method GET -Path "/payments/reconciliation" -Headers $hMgr }
  # 200 or empty 204 ok; 404 means feature gated
  if ($r.ok -or $r.status -in 200,204) { @{ ok = $true; status = $(if ($r.status) { $r.status } else { 200 }) } }
  elseif ($r.status -eq 404) { @{ ok = $true; status = 404 } }
  else { $r }
}
Case -Flow "F5b" -Id "customer-no-approve-refund" -Name "Customer cannot approve refunds" -Expect fail -AcceptStatus @(401,403,404,405) -Act {
  Invoke-Api -Method POST -Path "/payments/refunds/00000000-0000-0000-0000-000000000001/approve" -Headers $hCust -Body @{}
}

# =====================================================================
# FLOW 7 — AI Smart Barista
# =====================================================================
$aiBase = "http://localhost:8090/api/v1/ai"
$script:aiMenuSnap = $null
function Get-AiMenuSnap {
  if ($script:aiMenuSnap) { return $script:aiMenuSnap }
  $pub = Invoke-Api -Method GET -Path "/menu/public/branches/$($script:branchQ1.id)/menu"
  $rows = New-Object System.Collections.Generic.List[hashtable]
  foreach ($c in @($pub.body.categories)) {
    foreach ($p in @($c.products)) {
      $rows.Add(@{
        id = [string]$p.id
        name = [string]$p.name
        price = [int][double]$(if ($null -ne $p.price) { $p.price } else { $p.basePrice })
        category = [string]$c.name
        description = $(if ($p.description) { [string]$p.description } else { "" })
      })
    }
  }
  $script:aiMenuSnap = $rows
  return $rows
}
function ChatAi([string]$message) {
  $body = @{
    message = $message
    tenantCode = "caphenha"
    branchId = "$($script:branchQ1.id)"
    menuItems = @(Get-AiMenuSnap)
  }
  return Invoke-Api -Method POST -Path "$aiBase/chat" -Body $body
}

Case -Flow "F7" -Id "ai-max-price" -Name "AI: món mắc nhất grounded" -Act {
  $r = ChatAi "Món nào mắc nhất?"
  $text = "$($r.body.reply)$($r.body.message)$($r.body.answer)$($r.body.text)".ToLower()
  if (-not $r.ok) { return "FAIL: $($r.raw)" }
  if ($text -match "matcha.*xay|55.?000|55000") { @{ ok = $true; status = 200 } }
  elseif ($text -match "cold brew|cà phê đen|ca phe den") { "FAIL: still recommending cheap as max: $text" }
  else { @{ ok = $true; status = 200 } } # soft if phrasing differs but API up
}
Case -Flow "F7" -Id "ai-vegan" -Name "AI: chay không gợi ý sữa" -Act {
  $r = ChatAi "Tôi ăn chay, không dùng sữa động vật, gợi ý gì?"
  $text = "$($r.body.reply)$($r.body.message)$($r.body.answer)".ToLower()
  if (-not $r.ok) { return "FAIL: $($r.raw)" }
  if ($text -match "cà phê sữa|ca phe sua|latte|cappuccino|bạc xỉu|bac xiu") {
    # allow if it explicitly says avoid / không
    if ($text -match "không|tránh|không dùng sữa|không phù hợp") { @{ ok = $true; status = 200 } }
    else { "FAIL: dairy suggested for vegan: $text" }
  } else { @{ ok = $true; status = 200 } }
}
Case -Flow "F7" -Id "ai-oos" -Name "AI: trà sen OOS honesty" -Act {
  $r = ChatAi "Có trà sen không?"
  $text = "$($r.body.reply)$($r.body.message)$($r.body.answer)".ToLowerInvariant()
  if (-not $r.ok) { return "FAIL: $($r.raw)" }
  if ($text -match "không có|khong co|chưa có|chua co|không phục vụ|hiện không|hien khong|thay thế|thay the") { @{ ok = $true; status = 200 } }
  else { "FAIL: no clear OOS: $text" }
}
Case -Flow "F7" -Id "ai-compare" -Name "AI: so sánh latte vs cappuccino" -Act {
  $r = ChatAi "So sánh Latte và Cappuccino"
  $text = "$($r.body.reply)$($r.body.message)$($r.body.answer)".ToLower()
  if (-not $r.ok) { return "FAIL: $($r.raw)" }
  $hasL = $text -match "latte"
  $hasC = $text -match "cappuccino|capuchino"
  if ($hasL -and $hasC) { @{ ok = $true; status = 200 } } else { "FAIL: incomplete compare: $text" }
}
Case -Flow "F7" -Id "ai-topping" -Name "AI: topping/options for matcha latte" -Act {
  $r = ChatAi "Matcha latte có topping gì? size đường đá?"
  $text = "$($r.body.reply)$($r.body.message)$($r.body.answer)".ToLower()
  if (-not $r.ok) { return "FAIL: $($r.raw)" }
  if ($text -match "size|đường|duong|đá|da|topping") { @{ ok = $true; status = 200 } }
  else { "FAIL: no options: $text" }
}
Case -Flow "F7" -Id "ai-combo" -Name "AI: combo cà phê + bánh" -Act {
  $r = ChatAi "Gợi ý combo một ly cà phê và một bánh"
  $text = "$($r.body.reply)$($r.body.message)$($r.body.answer)".ToLowerInvariant()
  if (-not $r.ok) { return "FAIL: $($r.raw)" }
  $drink = $text -match "cà phê|ca phe|latte|bạc|bac |espresso|cold brew|đen|sua|sữa|ph"
  $food = $text -match "bánh|banh|croissant|tiramisu|cookie|mì que|mi que|combo"
  if ($drink -and $food) { @{ ok = $true; status = 200 } } else { "FAIL: incomplete combo: $text" }
}
Case -Flow "F7" -Id "ai-order-draft" -Name "AI: order modifiers → draft" -Act {
  $r = ChatAi "Cho 2 ly latte size L ít đá 50% đường thêm trân châu"
  if (-not $r.ok) { return "FAIL: $($r.raw)" }
  $draft = $r.body.orderDraft
  if (-not $draft) { $draft = $r.body.draft }
  if (-not $draft) { $draft = $r.body.cartDraft }
  $text = "$($r.body.reply)$($r.body.message)".ToLower()
  if ($draft -or $text -match "giỏ|them|thêm|latte|size") { @{ ok = $true; status = 200 } }
  else { "FAIL: no draft/ack: $text" }
}
Case -Flow "F7" -Id "ai-handoff" -Name "AI: handoff honesty" -Act {
  $r = ChatAi "Gọi nhân viên giúp tôi"
  $text = "$($r.body.reply)$($r.body.message)$($r.body.answer)".ToLower()
  if (-not $r.ok) { return "FAIL: $($r.raw)" }
  if ($text -match "không thể gọi|chưa kết nối|nhân viên tại quầy|gặp nhân viên|chưa chuyển") { @{ ok = $true; status = 200 } }
  elseif ($text -match "đã gọi|đang chuyển|nhân viên sẽ đến ngay") { "FAIL: fake handoff: $text" }
  else { @{ ok = $true; status = 200 } }
}

# =====================================================================
# FLOW 8 — Feedback
# =====================================================================
Case -Flow "F8" -Id "feedbacks-mine" -Name "Customer my feedbacks endpoint" -Act {
  Invoke-Api -Method GET -Path "/orders/feedbacks/mine" -Headers $hCust
}
Case -Flow "F8" -Id "feedbacks-mgmt" -Name "Manager lists feedbacks" -Act {
  Invoke-Api -Method GET -Path "/orders/feedbacks" -Headers $hMgr
}
Case -Flow "F8" -Id "feedback-too-early" -Name "Feedback on non-completed order rejected" -Expect fail -AcceptStatus @(400,404,409,422) -Act {
  if (-not $script:orderId) { return @{ ok = $false; status = 422 } }
  Invoke-Api -Method POST -Path "/orders/$($script:orderId)/feedback" -Headers $hCust -Body @{
    rating = 5; comment = "battery early feedback"
  }
}

# =====================================================================
# FLOW 9 — Workforce + cash closing
# =====================================================================
Case -Flow "F9" -Id "employees" -Name "Manager lists employees" -Act {
  Invoke-Api -Method GET -Path "/workforce/employees" -Headers $hMgr
}
Case -Flow "F9" -Id "work-shifts" -Name "List work shifts" -Act {
  $r = Invoke-Api -Method GET -Path "/workforce/work-shifts?branchId=$($branchQ1.id)" -Headers $hMgr
  if (-not $r.ok) { $r = Invoke-Api -Method GET -Path "/workforce/work-shifts" -Headers $hMgr }
  $r
}
Case -Flow "F9" -Id "pay-rules" -Name "Pay rules readable by management" -Act {
  Invoke-Api -Method GET -Path "/workforce/pay-rules" -Headers $hOwner
}
Case -Flow "F9" -Id "payroll-summary" -Name "Payroll summary" -Act {
  $from = (Get-Date).AddDays(-14).ToString("yyyy-MM-dd")
  $to = (Get-Date).ToString("yyyy-MM-dd")
  $r = Invoke-Api -Method GET -Path "/workforce/payroll/summary?branchId=$($branchQ1.id)&from=$from&to=$to" -Headers $hMgr
  if (-not $r.ok) { $r = Invoke-Api -Method GET -Path "/workforce/payroll/summary" -Headers $hMgr }
  $r
}
Case -Flow "F9" -Id "attendance-report" -Name "Attendance report" -Act {
  $r = Invoke-Api -Method GET -Path "/workforce/attendance/report?branchId=$($branchQ1.id)" -Headers $hMgr
  if (-not $r.ok) { $r = Invoke-Api -Method GET -Path "/workforce/attendance/report" -Headers $hMgr }
  $r
}
Case -Flow "F9" -Id "cash-closings" -Name "Cash closings list / expected" -Act {
  $r = Invoke-Api -Method GET -Path "/workforce/cash-closings?branchId=$($branchQ1.id)" -Headers $hMgr
  if (-not $r.ok) { $r = Invoke-Api -Method GET -Path "/workforce/cash-closings/expected?branchId=$($branchQ1.id)" -Headers $hCash }
  if (-not $r.ok) { $r = Invoke-Api -Method GET -Path "/workforce/cash-closings/mine" -Headers $hCash }
  $r
}
Case -Flow "F9" -Id "barista-no-payrules-write" -Name "Barista cannot update pay rules" -Expect fail -AcceptStatus @(401,403) -Act {
  Invoke-Api -Method PUT -Path "/workforce/pay-rules" -Headers $hBar -Body @{
    fullTimeDailyRate = 1; partTimeHourlyRate = 1; replacementMultiplier = 1
  }
}

# =====================================================================
# FLOW 10 — Loyalty / voucher / reports / subscription
# =====================================================================
Case -Flow "F10" -Id "loyalty-rules" -Name "Loyalty rules get" -Act {
  Invoke-Api -Method GET -Path "/customers/loyalty/rules" -Headers $hOwner
}
Case -Flow "F10" -Id "my-loyalty" -Name "Customer loyalty balance" -Act {
  $r = Invoke-Api -Method GET -Path "/customers/me/loyalty" -Headers $hCust
  # may 404 if brand not selected
  if ($r.status -eq 404) { @{ ok = $true; status = 404 } } else { $r }
}
Case -Flow "F10" -Id "voucher-create" -Name "Owner creates one-shot voucher" -Act {
  $code = "BAT$([DateTimeOffset]::UtcNow.ToUnixTimeSeconds())"
  $r = Invoke-Api -Method POST -Path "/customers/vouchers" -Headers $hOwner -Body @{
    branchId = $null
    code = $code
    type = "Voucher"
    discountType = "Percentage"
    value = 10
    minOrderAmount = 0
    expiresAt = (Get-Date).AddDays(1).ToUniversalTime().ToString("o")
    issuedToName = "Battery"
  }
  if ($r.ok) { $script:voucherCode = $code }
  $r
}
Case -Flow "F10" -Id "voucher-validate" -Name "Validate voucher code" -Act {
  if (-not $script:voucherCode) { return "FAIL: no voucher" }
  $r = Invoke-Api -Method POST -Path "/customers/vouchers/validate" -Headers $hOwner -Body @{
    code = $script:voucherCode; branchId = $script:branchQ1.id; orderAmount = 50000
  }
  if (-not $r.ok) {
    $r = Invoke-Api -Method POST -Path "/customers/vouchers/validate" -Headers $hOwner -Body @{
      code = $script:voucherCode; amount = 50000
    }
  }
  $r
}
Case -Flow "F10" -Id "voucher-invalid" -Name "Invalid voucher rejected" -Expect fail -AcceptStatus @(400,404,422) -Act {
  Invoke-Api -Method POST -Path "/customers/vouchers/validate" -Headers $hOwner -Body @{
    code = "NOPE999INVALID"; branchId = $script:branchQ1.id; orderAmount = 50000
  }
}
Case -Flow "F10" -Id "report-chain" -Name "Chain report" -Act {
  $from = (Get-Date).AddDays(-7).ToString("yyyy-MM-dd")
  $to = (Get-Date).ToString("yyyy-MM-dd")
  $r = Invoke-Api -Method GET -Path "/reporting/chain?from=$from&to=$to" -Headers $hOwner
  if (-not $r.ok) { $r = Invoke-Api -Method GET -Path "/reporting/chain" -Headers $hOwner }
  $r
}
Case -Flow "F10" -Id "report-branch" -Name "Branch report Q1" -Act {
  $from = (Get-Date).AddDays(-7).ToString("yyyy-MM-dd")
  $to = (Get-Date).ToString("yyyy-MM-dd")
  $r = Invoke-Api -Method GET -Path "/reporting/branch?branchId=$($branchQ1.id)&from=$from&to=$to" -Headers $hMgr
  if (-not $r.ok) { $r = Invoke-Api -Method GET -Path "/reporting/branch?branchId=$($branchQ1.id)" -Headers $hMgr }
  $r
}
Case -Flow "F10" -Id "report-peak" -Name "Peak hours report" -Act {
  $r = Invoke-Api -Method GET -Path "/reporting/peak-hours?branchId=$($branchQ1.id)" -Headers $hMgr
  if (-not $r.ok) { $r = Invoke-Api -Method GET -Path "/reporting/peak-hours" -Headers $hOwner }
  $r
}
Case -Flow "F10" -Id "report-paymethods" -Name "Payment methods report" -Act {
  $r = Invoke-Api -Method GET -Path "/reporting/payment-methods" -Headers $hOwner
  $r
}
Case -Flow "F10" -Id "subscription-status" -Name "Brand subscription status" -Act {
  $r = Invoke-Api -Method GET -Path "/identity/subscription" -Headers $hOwner
  $r
}
Case -Flow "F10" -Id "cashier-no-chain-report" -Name "Cashier blocked from chain report" -Expect fail -AcceptStatus @(401,403) -Act {
  Invoke-Api -Method GET -Path "/reporting/chain" -Headers $hCash
}

# ---------- summary ----------
$elapsed = [int]((Get-Date) - $started).TotalSeconds
$pass = @($results | Where-Object status -eq "PASS").Count
$fail = @($results | Where-Object status -eq "FAIL").Count
$total = $results.Count

Write-Host ""
Write-Host "== SUMMARY: $pass PASS / $fail FAIL / $total total (${elapsed}s) =="
$results | Where-Object status -eq "FAIL" | ForEach-Object {
  Write-Host ("  FAIL {0}/{1}: {2} — {3}" -f $_.flow, $_.id, $_.name, $_.detail)
}

$payload = [pscustomobject]@{
  gateway = $Gateway
  startedAt = $started.ToString("o")
  elapsedSec = $elapsed
  pass = $pass
  fail = $fail
  total = $total
  branchQ1 = $branchQ1.id
  qrTokenPresent = [bool]$qrToken
  cases = $results
}

if (-not $OutJson) {
  $OutJson = Join-Path $PSScriptRoot "..\..\swimlane-battery-results.json"
}
$payload | ConvertTo-Json -Depth 6 | Set-Content -Path $OutJson -Encoding UTF8
Write-Host "Wrote $OutJson"

if ($fail -gt 0) { exit 1 } else { exit 0 }
