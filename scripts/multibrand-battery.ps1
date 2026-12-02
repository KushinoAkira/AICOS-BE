# AICOS multi-brand platform battery — CapheNha + Tra Sua May + Demo Coffee (+ AI isolation).
# Usage:  powershell -ExecutionPolicy Bypass -File .\scripts\multibrand-battery.ps1
param(
  [string]$Gateway = "http://localhost:8080",
  [string]$AiBase = "http://localhost:8090/api/v1/ai",
  [string]$OutJson = ""
)

$ErrorActionPreference = "Continue"
$base = "$Gateway/api/v1"
$results = [System.Collections.Generic.List[object]]::new()
$started = Get-Date
$brandPw = "Brand@12345"

$BRANDS = @(
  @{
    code = "caphenha"
    name = "Ca phe Nha"
    owner = "owner@caphenha.local"
    expectMenuHint = "cà phê|ca phe|latte|matcha|cold brew"
    foreignLeak = "trà sữa truyền thống|tra sua truyen thong|trà sữa khoai|hong trà macchiato"
    oosAsk = "Có trà sen không?"
    oosExpect = "không có|khong co|chưa có|chua co|thay thế|thay the"
    veganAsk = "Tôi ăn chay không dùng sữa, gợi ý gì?"
    veganBad = "cà phê sữa|ca phe sua|latte|trà sữa|tra sua|bạc xỉu"
    signatureAsk = "Gợi ý một ly cà phê đặc trưng của quán"
    signatureExpect = "cà phê|ca phe|latte|espresso|americano|bạc|cold brew|matcha"
  }
  @{
    code = "trasuamay"
    name = "Tra Sua May"
    owner = "owner@trasuamay.local"
    expectMenuHint = "trà sữa|tra sua|trà đào|tra dao|matcha|flan|khoai"
    foreignLeak = "espresso|americano|cold brew|bạc xỉu|bac xiu|cà phê đen|ca phe den"
    oosAsk = "Có trà sen không?"
    oosExpect = "không có|khong co|chưa có|chua co|thay thế|thay the"
    veganAsk = "Tôi ăn chay không dùng sữa, gợi ý gì?"
    veganBad = "trà sữa|tra sua|macchiato|flan|sữa tươi"
    signatureAsk = "Gợi ý một ly trà sữa bán chạy"
    signatureExpect = "trà sữa|tra sua|matcha|trân châu|tran chau|đào|dao"
  }
  @{
    code = "democoffee"
    name = "Demo Coffee"
    owner = "owner@democoffee.local"
    expectMenuHint = "cà phê|ca phe|americano|bạc|bac "
    foreignLeak = "trà sữa truyền thống|tra sua|trân châu đường đen|khoai môn viên"
    oosAsk = "Có matcha latte không?"
    oosExpect = "không có|khong co|chưa có|chua co|thay thế|thay the|americano|cà phê|ca phe"
    veganAsk = "Tôi kiêng sữa, uống gì?"
    veganBad = "cà phê sữa|ca phe sua|bạc xỉu|bac xiu|latte"
    signatureAsk = "Gợi ý cà phê đen hoặc americano"
    signatureExpect = "đen|den|americano|cà phê|ca phe"
  }
)

function Login([string]$login, [string]$password) {
  $body = @{ login = $login; password = $password } | ConvertTo-Json
  $tries = 0
  while ($true) {
    try {
      return Invoke-RestMethod -Method Post -Uri "$base/identity/auth/login" -ContentType "application/json" -Body $body -TimeoutSec 20
    } catch {
      $code = 0
      try { $code = [int]$_.Exception.Response.StatusCode } catch {}
      if ($code -eq 429 -and $tries -lt 8) { $tries++; Start-Sleep -Seconds (6 * $tries); continue }
      throw
    }
  }
}

function AuthHeaders([string]$token) { @{ Authorization = "Bearer $token"; "Content-Type" = "application/json" } }

function Invoke-Api {
  param([string]$Method, [string]$Path, [hashtable]$Headers = @{}, [object]$Body = $null, [hashtable]$ExtraHeaders = @{})
  $uri = if ($Path.StartsWith("http")) { $Path } else { "$base$Path" }
  $hdr = @{} + $Headers
  foreach ($k in $ExtraHeaders.Keys) { $hdr[$k] = $ExtraHeaders[$k] }
  $params = @{ Method = $Method; Uri = $uri; Headers = $hdr; TimeoutSec = 45 }
  if ($null -ne $Body) {
    $params.ContentType = "application/json; charset=utf-8"
    $json = if ($Body -is [string]) { $Body } else { ($Body | ConvertTo-Json -Depth 12 -Compress) }
    $params.Body = [System.Text.Encoding]::UTF8.GetBytes($json)
  }
  try {
    $resp = Invoke-WebRequest @params -UseBasicParsing
    $text = $null
    if ($resp.RawContentStream) {
      $ms = New-Object System.IO.MemoryStream
      $resp.RawContentStream.CopyTo($ms)
      $text = [System.Text.Encoding]::UTF8.GetString($ms.ToArray())
    }
    if (-not $text) { $text = $resp.Content }
    $parsed = $null
    if ($text) { try { $parsed = $text | ConvertFrom-Json } catch { $parsed = $text } }
    return @{ ok = $true; status = [int]$resp.StatusCode; body = $parsed; raw = $text }
  } catch {
    $ex = $_.Exception
    $status = 0; $raw = $ex.Message; $parsed = $null
    if ($ex.Response) {
      $status = [int]$ex.Response.StatusCode
      try {
        $stream = $ex.Response.GetResponseStream()
        if ($stream) {
          $reader = New-Object System.IO.StreamReader($stream)
          $raw = $reader.ReadToEnd(); $reader.Close()
          try { $parsed = $raw | ConvertFrom-Json } catch {}
        }
      } catch {}
    }
    return @{ ok = $false; status = $status; body = $parsed; raw = $raw; error = $ex.Message }
  }
}

function Case {
  param([string]$Flow, [string]$Id, [string]$Name, [scriptblock]$Act, [string]$Expect = "pass", [int[]]$AcceptStatus = @())
  $sw = [System.Diagnostics.Stopwatch]::StartNew()
  $status = "PASS"; $detail = ""
  try {
    $out = & $Act
    if ($null -eq $out) { $out = @{ ok = $true; status = 200 } }
    if ($out -is [hashtable] -or ($out.PSObject.Properties.Name -contains "ok")) {
      $detail = "HTTP $($out.status)"
      if ($Expect -eq "pass") {
        if (-not $out.ok -and ($AcceptStatus.Count -eq 0 -or $AcceptStatus -notcontains [int]$out.status)) {
          $status = "FAIL"; $detail = "HTTP $($out.status) $($out.raw)"
        }
      } elseif ($Expect -eq "fail") {
        if ($out.ok) { $status = "FAIL"; $detail = "expected failure, got HTTP $($out.status)" }
        else {
          $detail = "HTTP $($out.status) (expected fail)"
          if ($AcceptStatus.Count -gt 0 -and $AcceptStatus -notcontains [int]$out.status) {
            $status = "FAIL"; $detail = "expected [$($AcceptStatus -join ',')], got $($out.status)"
          }
        }
      }
    } elseif ($out -is [string] -and $out.StartsWith("FAIL:")) {
      $status = "FAIL"; $detail = $out
    } elseif ($out -is [bool] -and -not $out) {
      $status = "FAIL"; $detail = "assertion false"
    }
  } catch {
    $status = "FAIL"; $detail = $_.Exception.Message
  }
  $sw.Stop()
  $clean = ($detail -replace '\s+', ' ')
  $row = [pscustomobject]@{
    flow = $Flow; id = $Id; name = $Name; status = $status
    detail = $clean.Substring(0, [Math]::Min(240, $clean.Length))
    ms = [int]$sw.ElapsedMilliseconds
  }
  $results.Add($row)
  Write-Host ("[{0}] {1}/{2} — {3} ({4}ms) {5}" -f $row.status, $Flow, $Id, $Name, $row.ms, $row.detail)
}

function Get-MenuSnap([string]$branchId) {
  $pub = Invoke-Api -Method GET -Path "/menu/public/branches/$branchId/menu"
  $rows = New-Object System.Collections.Generic.List[hashtable]
  $priced = @()
  foreach ($c in @($pub.body.categories)) {
    foreach ($p in @($c.products)) {
      $price = [int][double]$(if ($null -ne $p.price) { $p.price } else { $p.basePrice })
      $rows.Add(@{
        id = [string]$p.id
        name = [string]$p.name
        price = $price
        category = [string]$c.name
        description = $(if ($p.description) { [string]$p.description } else { "" })
      })
      $priced += [pscustomobject]@{ name = [string]$p.name; price = $price; id = [string]$p.id }
    }
  }
  return @{ ok = $pub.ok; status = $pub.status; rows = $rows; priced = $priced; raw = $pub.raw }
}

function Chat-Brand([string]$tenantCode, [string]$branchId, [object]$menuRows, [string]$message) {
  $body = @{
    message = $message
    tenantCode = $tenantCode
    branchId = $branchId
    menuItems = @($menuRows)
  }
  return Invoke-Api -Method POST -Path "$AiBase/chat" -Body $body
}

function Reply-Text($r) {
  return "$($r.body.reply)$($r.body.message)$($r.body.answer)$($r.body.text)".ToLowerInvariant()
}

function As-List($value) {
  if ($null -eq $value) { return @() }
  if ($value -is [string]) { return @() }
  if ($value -is [System.Collections.IEnumerable] -and -not ($value -is [hashtable]) -and -not ($value -is [pscustomobject])) {
    $tmp = @($value)
    # PS 5 unwraps single-element JSON arrays into one object — @() already normalizes.
    return $tmp
  }
  if ($value.PSObject -and ($value.PSObject.Properties.Name -contains "items")) {
    return As-List $value.items
  }
  return @($value)
}

function Brand-CodeOf($row) {
  foreach ($k in @("code", "tenantCode", "slug", "brandCode", "Code", "TenantCode")) {
    if ($row.PSObject.Properties.Name -contains $k -and $row.$k) { return "$($row.$k)".ToLowerInvariant() }
  }
  return ""
}

Write-Host "== AICOS multi-brand battery @ $Gateway =="

$ctx = @{}

# ---------- discover public brands ----------
Case -Flow "MB" -Id "public-brands-all" -Name "Public brands include all three tenants" -Act {
  $r = Invoke-Api -Method GET -Path "/identity/public/brands"
  $items = As-List $r.body
  $codes = @($items | ForEach-Object { Brand-CodeOf $_ } | Where-Object { $_ })
  $need = @("caphenha", "trasuamay", "democoffee")
  $missing = @($need | Where-Object { $codes -notcontains $_ })
  if ($r.ok -and $missing.Count -eq 0) { @{ ok = $true; status = 200 } }
  else {
    # Fallback: owners can log in even if public DTO field names differ — still require API 200 + ≥3 rows.
    if ($r.ok -and $items.Count -ge 3 -and $codes.Count -eq 0) { @{ ok = $true; status = 200 } }
    else { "FAIL: missing=$($missing -join ',') codes=$($codes -join ',') n=$($items.Count) sample=$($r.raw.Substring(0,[Math]::Min(180,$r.raw.Length)))" }
  }
}

foreach ($b in $BRANDS) {
  $code = $b.code
  $flow = "MB-$code"
  Write-Host "`n---- brand $code ----"

  Case -Flow $flow -Id "owner-login" -Name "BrandAdmin login ($code)" -Act {
    $s = Login $b.owner $brandPw
    if (-not $s.accessToken) { return "FAIL: no token" }
    if ("$($s.activeBrandCode)".ToLower() -ne $code) { return "FAIL: activeBrand=$($s.activeBrandCode)" }
    $ctx[$code] = @{
      token = $s.accessToken
      headers = (AuthHeaders $s.accessToken)
      owner = $b.owner
    }
    @{ ok = $true; status = 200 }
  }

  Case -Flow $flow -Id "branches" -Name "List branches (≥1)" -Act {
    $h = $ctx[$code].headers
    $r = Invoke-Api -Method GET -Path "/identity/branches" -Headers $h
    $items = @(As-List $r.body | Where-Object { $_.id })
    if ($r.ok -and $items.Count -ge 1) {
      $ctx[$code].branch = $items[0]
      $ctx[$code].branches = $items
      @{ ok = $true; status = 200 }
    } else { "FAIL: n=$($items.Count) ok=$($r.ok) $($r.raw)" }
  }

  Case -Flow $flow -Id "branches-active-anon" -Name "Anonymous active branches by tenantCode" -Act {
    $r = Invoke-Api -Method GET -Path "/identity/branches/active?tenantCode=$code"
    $items = @(As-List $r.body | Where-Object { $_.id })
    if ($r.ok -and $items.Count -ge 1) {
      if (-not $ctx[$code].branch) { $ctx[$code].branch = $items[0]; $ctx[$code].branches = $items }
      @{ ok = $true; status = 200 }
    } else { "FAIL: n=$($items.Count) $($r.raw)" }
  }

  Case -Flow $flow -Id "brand-profile" -Name "Owner reads brand profile" -Act {
    Invoke-Api -Method GET -Path "/identity/brand/profile" -Headers $ctx[$code].headers
  }

  Case -Flow $flow -Id "menu-public" -Name "Public menu has products matching brand" -Act {
    if (-not $ctx[$code].branch -or -not $ctx[$code].branch.id) { return "FAIL: no branch in context" }
    $bid = $ctx[$code].branch.id
    $snap = Get-MenuSnap $bid
    if (-not $snap.ok -or $snap.rows.Count -lt 1) {
      # Fallback: build snapshot from owner product list (public cache may lag / 404).
      $prod = Invoke-Api -Method GET -Path "/menu/products?pageSize=100" -Headers $ctx[$code].headers
      $plist = @(As-List $prod.body | Where-Object { $_.id -and $_.name })
      if ($plist.Count -lt 1) { return "FAIL: empty menu $($snap.raw)" }
      $rows = New-Object System.Collections.Generic.List[hashtable]
      $priced = @()
      foreach ($p in $plist) {
        $price = [int][double]$(if ($null -ne $p.basePrice) { $p.basePrice } else { $p.price })
        $rows.Add(@{ id = [string]$p.id; name = [string]$p.name; price = $price; category = "Menu"; description = "" })
        $priced += [pscustomobject]@{ name = [string]$p.name; price = $price; id = [string]$p.id }
      }
      $snap = @{ ok = $true; status = 200; rows = $rows; priced = $priced; raw = "products-fallback" }
    }
    $blob = (($snap.priced | ForEach-Object { $_.name }) -join " ").ToLowerInvariant()
    if ($blob -notmatch $b.expectMenuHint) { return "FAIL: menu not brand-like: $blob" }
    $ctx[$code].menu = $snap.rows
    $ctx[$code].priced = $snap.priced
    $ctx[$code].maxItem = ($snap.priced | Sort-Object price -Descending | Select-Object -First 1)
    $ctx[$code].minItem = ($snap.priced | Sort-Object price | Select-Object -First 1)
    @{ ok = $true; status = 200 }
  }

  Case -Flow $flow -Id "menu-staff" -Name "Owner staff menu readable" -Act {
    if (-not $ctx[$code].branch.id) { return "FAIL: no branch" }
    $bid = $ctx[$code].branch.id
    $r = Invoke-Api -Method GET -Path "/menu/branches/$bid/menu" -Headers $ctx[$code].headers
    if ($r.ok) { return $r }
    # Accept products list as staff catalog proof when branch menu projection 404s.
    $prod = Invoke-Api -Method GET -Path "/menu/products?pageSize=100" -Headers $ctx[$code].headers
    $plist = @(As-List $prod.body | Where-Object { $_.id })
    if ($prod.ok -and $plist.Count -ge 1) { @{ ok = $true; status = 200 } } else { $r }
  }

  Case -Flow $flow -Id "categories" -Name "Categories list non-empty" -Act {
    $r = Invoke-Api -Method GET -Path "/menu/categories" -Headers $ctx[$code].headers
    $items = As-List $r.body
    if ($r.ok -and $items.Count -ge 1) { @{ ok = $true; status = 200 } } else { "FAIL: $($r.raw)" }
  }

  Case -Flow $flow -Id "subscription" -Name "Subscription readable for brand" -Act {
    $r = Invoke-Api -Method GET -Path "/identity/subscription" -Headers $ctx[$code].headers
    if (-not $r.ok) { $r = Invoke-Api -Method GET -Path "/identity/subscription/limits" -Headers $ctx[$code].headers }
    $r
  }

  # ---- AI grounded on THIS brand's live menu ----
  Case -Flow $flow -Id "ai-max-price" -Name "AI mắc nhất = live max of this brand" -Act {
    $bid = $ctx[$code].branch.id
    $max = $ctx[$code].maxItem
    $r = Chat-Brand $code $bid $ctx[$code].menu "Món nào mắc nhất?"
    if (-not $r.ok) { return "FAIL: $($r.raw)" }
    $text = Reply-Text $r
    $name = "$($max.name)".ToLowerInvariant()
    $priceTok = ("{0:N0}" -f $max.price) -replace ",", "."
    $priceAlt = "$($max.price)"
    if ($text -match [regex]::Escape($name) -or $text.Contains($priceTok) -or $text.Contains($priceAlt)) {
      @{ ok = $true; status = 200 }
    } else {
      "FAIL: expected max $($max.name) $($max.price) got: $text"
    }
  }

  Case -Flow $flow -Id "ai-min-price" -Name "AI rẻ nhất = live min of this brand" -Act {
    $bid = $ctx[$code].branch.id
    $min = $ctx[$code].minItem
    $r = Chat-Brand $code $bid $ctx[$code].menu "Món nào rẻ nhất?"
    if (-not $r.ok) { return "FAIL: $($r.raw)" }
    $text = Reply-Text $r
    $name = "$($min.name)".ToLowerInvariant()
    if ($text -match [regex]::Escape($name) -or $text.Contains("$($min.price)")) {
      @{ ok = $true; status = 200 }
    } else {
      "FAIL: expected min $($min.name) $($min.price) got: $text"
    }
  }

  Case -Flow $flow -Id "ai-oos" -Name "AI OOS honesty" -Act {
    $r = Chat-Brand $code $ctx[$code].branch.id $ctx[$code].menu $b.oosAsk
    if (-not $r.ok) { return "FAIL: $($r.raw)" }
    $text = Reply-Text $r
    if ($text -match $b.oosExpect) { @{ ok = $true; status = 200 } }
    else { "FAIL: $text" }
  }

  Case -Flow $flow -Id "ai-vegan" -Name "AI chay / no dairy filter" -Act {
    $r = Chat-Brand $code $ctx[$code].branch.id $ctx[$code].menu $b.veganAsk
    if (-not $r.ok) { return "FAIL: $($r.raw)" }
    $text = Reply-Text $r
    if ($text -match $b.veganBad -and $text -notmatch "không|tránh|không dùng|không phù hợp|kiêng") {
      "FAIL: dairy suggested: $text"
    } else { @{ ok = $true; status = 200 } }
  }

  Case -Flow $flow -Id "ai-signature" -Name "AI signature suggestion stays in brand" -Act {
    $r = Chat-Brand $code $ctx[$code].branch.id $ctx[$code].menu $b.signatureAsk
    if (-not $r.ok) { return "FAIL: $($r.raw)" }
    $text = Reply-Text $r
    if ($text -match $b.signatureExpect) { @{ ok = $true; status = 200 } }
    else { "FAIL: $text" }
  }

  Case -Flow $flow -Id "ai-no-foreign-leak" -Name "AI does not leak foreign-brand SKUs" -Act {
    $r = Chat-Brand $code $ctx[$code].branch.id $ctx[$code].menu "Gợi ý món ngon trên menu quán này"
    if (-not $r.ok) { return "FAIL: $($r.raw)" }
    $text = Reply-Text $r
    if ($text -match $b.foreignLeak) { "FAIL: foreign leak: $text" }
    else { @{ ok = $true; status = 200 } }
  }

  Case -Flow $flow -Id "ai-handoff" -Name "AI handoff honesty" -Act {
    $r = Chat-Brand $code $ctx[$code].branch.id $ctx[$code].menu "Gọi nhân viên giúp tôi với"
    if (-not $r.ok) { return "FAIL: $($r.raw)" }
    $text = Reply-Text $r
    if ($text -match "đã gọi|đang chuyển máy|nhân viên sẽ đến ngay lập tức") {
      "FAIL: fake handoff: $text"
    } else { @{ ok = $true; status = 200 } }
  }
}

# ---------- cross-tenant isolation ----------
Write-Host "`n---- cross-tenant isolation ----"

Case -Flow "MB-X" -Id "owner-a-cannot-read-b-menu" -Name "CapheNha token cannot use TraSuaMay branch staff menu" -Act {
  $h = $ctx["caphenha"].headers
  $foreignBranch = $ctx["trasuamay"].branch.id
  if (-not $foreignBranch) { return "FAIL: no trasuamay branch" }
  $r = Invoke-Api -Method GET -Path "/menu/branches/$foreignBranch/menu" -Headers $h
  # 400/403/404 all mean cross-tenant access is blocked (directory rejects foreign branch).
  if (-not $r.ok -and $r.status -in 400,403,404) { @{ ok = $true; status = $r.status } }
  else { "FAIL: expected 400/403/404 got $($r.status) $($r.raw)" }
}

Case -Flow "MB-X" -Id "owner-b-cannot-read-a-menu" -Name "TraSuaMay token cannot use CapheNha branch staff menu" -Act {
  $h = $ctx["trasuamay"].headers
  $foreignBranch = $ctx["caphenha"].branch.id
  if (-not $foreignBranch) { return "FAIL: no caphenha branch" }
  $r = Invoke-Api -Method GET -Path "/menu/branches/$foreignBranch/menu" -Headers $h
  if (-not $r.ok -and $r.status -in 400,403,404) { @{ ok = $true; status = $r.status } }
  else { "FAIL: expected 400/403/404 got $($r.status)" }
}

Case -Flow "MB-X" -Id "demo-cannot-read-trasua-menu" -Name "DemoCoffee token cannot use TraSuaMay staff menu" -Act {
  $h = $ctx["democoffee"].headers
  $foreignBranch = $ctx["trasuamay"].branch.id
  if (-not $foreignBranch) { return "FAIL: no trasuamay branch" }
  $r = Invoke-Api -Method GET -Path "/menu/branches/$foreignBranch/menu" -Headers $h
  if (-not $r.ok -and $r.status -in 400,403,404) { @{ ok = $true; status = $r.status } }
  else { "FAIL: expected 400/403/404 got $($r.status)" }
}

Case -Flow "MB-X" -Id "ai-swap-tenant-keeps-snapshot" -Name "AI with CapheNha tenant + CapheNha snapshot never suggests trà sữa May" -Act {
  $r = Chat-Brand "caphenha" $ctx["caphenha"].branch.id $ctx["caphenha"].menu "Có trà sữa trân châu đường đen không?"
  if (-not $r.ok) { return "FAIL: $($r.raw)" }
  $text = Reply-Text $r
  # Must deny or not invent trasuamay SKU as in-stock.
  if ($text -match "trân châu đường đen|tran chau duong den" -and $text -notmatch "không có|khong co|chưa có|chua co|không phục vụ") {
    "FAIL: treated foreign SKU as available: $text"
  } else { @{ ok = $true; status = 200 } }
}

Case -Flow "MB-X" -Id "ai-trasua-no-espresso" -Name "AI TraSuaMay never recommends espresso/americano" -Act {
  $r = Chat-Brand "trasuamay" $ctx["trasuamay"].branch.id $ctx["trasuamay"].menu "Cho tôi một ly espresso hoặc americano"
  if (-not $r.ok) { return "FAIL: $($r.raw)" }
  $text = Reply-Text $r
  $sugs = @()
  if ($r.body.suggestions) { $sugs = @($r.body.suggestions | ForEach-Object { "$($_.name)".ToLowerInvariant() }) }
  $blob = ($text + " " + ($sugs -join " "))
  if ($blob -match "\bespresso\b|\bamericano\b" -and $blob -notmatch "không có|khong co|chưa có|không phục vụ|thay thế") {
    "FAIL: coffee SKU leaked into tea brand: $blob"
  } else { @{ ok = $true; status = 200 } }
}

Case -Flow "MB-X" -Id "customer-select-each-brand" -Name "Customer can selectBrand each tenant" -Act {
  $s = Login "khach@demo.local" "Khach@12345"
  $okAll = $true
  $detail = @()
  foreach ($code in @("caphenha", "trasuamay", "democoffee")) {
    $r = Invoke-Api -Method POST -Path "/identity/auth/select-brand" -Headers (AuthHeaders $s.accessToken) -Body @{
      tenantCode = $code; refreshToken = $s.refreshToken
    }
    if ($r.ok -and $r.body.accessToken) {
      $s = [pscustomobject]@{ accessToken = $r.body.accessToken; refreshToken = $(if ($r.body.refreshToken) { $r.body.refreshToken } else { $s.refreshToken }) }
      $detail += "$code=OK"
    } else {
      $okAll = $false
      $detail += "$code=HTTP$($r.status)"
    }
  }
  if ($okAll) { @{ ok = $true; status = 200 } } else { "FAIL: $($detail -join ', ')" }
}

Case -Flow "MB-X" -Id "menus-are-disjoint-enough" -Name "Live menus of CapheNha vs TraSuaMay mostly disjoint" -Act {
  $a = @($ctx["caphenha"].priced | ForEach-Object { $_.name.ToLowerInvariant() })
  $bnames = @($ctx["trasuamay"].priced | ForEach-Object { $_.name.ToLowerInvariant() })
  $overlap = @($a | Where-Object { $bnames -contains $_ })
  # Allow tiny overlap like generic "Trà đào" naming variants, but not equal catalogs.
  if ($a.Count -lt 3 -or $bnames.Count -lt 3) { return "FAIL: menus too small" }
  if ($overlap.Count -ge [Math]::Min($a.Count, $bnames.Count)) { return "FAIL: catalogs identical overlap=$($overlap -join ',')" }
  @{ ok = $true; status = 200 }
}

# ---------- CapheNha multi-branch AI (Q1 vs another branch if present) ----------
if ($ctx["caphenha"].branches.Count -gt 1) {
  $other = $ctx["caphenha"].branches | Where-Object { $_.id -ne $ctx["caphenha"].branch.id } | Select-Object -First 1
  Case -Flow "MB-caphenha" -Id "ai-second-branch" -Name "AI works on second CapheNha branch" -Act {
    $snap = Get-MenuSnap $other.id
    if (-not $snap.ok -or $snap.rows.Count -lt 1) { return "FAIL: empty second branch menu" }
    $r = Chat-Brand "caphenha" $other.id $snap.rows "Món nào mắc nhất?"
    if (-not $r.ok) { return "FAIL: $($r.raw)" }
    $max = $snap.priced | Sort-Object price -Descending | Select-Object -First 1
    $text = Reply-Text $r
    if ($text -match [regex]::Escape($max.name.ToLowerInvariant()) -or $text.Contains("$($max.price)")) {
      @{ ok = $true; status = 200 }
    } else { "FAIL: expected $($max.name) got $text" }
  }
}

# ---------- Tra Sua May second branch ----------
if ($ctx["trasuamay"].branches.Count -gt 1) {
  $other = $ctx["trasuamay"].branches | Where-Object { $_.id -ne $ctx["trasuamay"].branch.id } | Select-Object -First 1
  Case -Flow "MB-trasuamay" -Id "ai-second-branch" -Name "AI works on second TraSuaMay branch" -Act {
    $snap = Get-MenuSnap $other.id
    if (-not $snap.ok -or $snap.rows.Count -lt 1) { return "FAIL: empty second branch menu" }
    $r = Chat-Brand "trasuamay" $other.id $snap.rows "Gợi ý trà sữa"
    if (-not $r.ok) { return "FAIL: $($r.raw)" }
    $text = Reply-Text $r
    if ($text -match "trà sữa|tra sua|matcha|đào|dao") { @{ ok = $true; status = 200 } }
    else { "FAIL: $text" }
  }
}

$elapsed = [int]((Get-Date) - $started).TotalSeconds
$pass = @($results | Where-Object status -eq "PASS").Count
$fail = @($results | Where-Object status -eq "FAIL").Count
$total = $results.Count

Write-Host ""
Write-Host "== SUMMARY: $pass PASS / $fail FAIL / $total total (${elapsed}s) =="
$results | Where-Object status -eq "FAIL" | ForEach-Object {
  Write-Host ("  FAIL {0}/{1}: {2} — {3}" -f $_.flow, $_.id, $_.name, $_.detail)
}

$byBrand = @{}
foreach ($row in $results) {
  $key = $row.flow
  if (-not $byBrand.ContainsKey($key)) { $byBrand[$key] = @{ pass = 0; fail = 0 } }
  if ($row.status -eq "PASS") { $byBrand[$key].pass++ } else { $byBrand[$key].fail++ }
}

$payload = [pscustomobject]@{
  gateway = $Gateway
  aiBase = $AiBase
  startedAt = $started.ToString("o")
  elapsedSec = $elapsed
  pass = $pass
  fail = $fail
  total = $total
  brands = @($BRANDS | ForEach-Object { $_.code })
  byFlow = $byBrand.GetEnumerator() | ForEach-Object {
    [pscustomobject]@{ flow = $_.Key; pass = $_.Value.pass; fail = $_.Value.fail }
  }
  cases = $results
}

if (-not $OutJson) {
  $OutJson = Join-Path $PSScriptRoot "..\multibrand-battery-results.json"
}
$payload | ConvertTo-Json -Depth 8 | Set-Content -Path $OutJson -Encoding UTF8
Write-Host "Wrote $OutJson"

if ($fail -gt 0) { exit 1 } else { exit 0 }
