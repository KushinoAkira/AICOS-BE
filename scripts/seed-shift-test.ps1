<#
  Seed du lieu test cho: Ca lam viec (Bao ban, Vao ca), Ca thay (cung vai tro), Cham cong, Bang luong.
  Chi dung local. Chay lai nhieu lan duoc (da co thi bo qua).

  Can: BE dang chay (docker compose up -d) va da chay scripts\seed-demo.ps1.
  Chay trong thu muc AICOS-BE-main:
    powershell -ExecutionPolicy Bypass -File scripts\seed-shift-test.ps1

  Tao:
   - Tai khoan phu: barista2@demo.local (Pha Che Demo 2), cashier2@demo.local (Thu Ngan Demo 2). Mat khau Demo@12345
   - Ho so nhan vien cho barista, barista2, cashier, cashier2 (barista2 = FullTime, con lai PartTime)
   - Ca mau: Sang 06:30-12:00, Chieu 12:00-17:30, Toi 17:30-22:30 va "Ca thu" (bat dau 30 phut truoc gio hien tai, dai 4 gio) de bam Vao ca duoc ngay
   - Xep ca hom nay + 3 ngay toi cho 4 nguoi (xem bang cuoi script)
#>
param(
  [string]$Api = "http://localhost:8080/api/v1",
  [string]$Password = "Demo@12345",
  [int]$Days = 3
)
$ErrorActionPreference = "Stop"
$utf8 = New-Object System.Text.UTF8Encoding $false
$OutputEncoding = $utf8; [Console]::OutputEncoding = $utf8
$Temp = "Tmp#Aicos2026"

function Say($m, $c = "Gray") { Write-Host $m -ForegroundColor $c }
function Call([string]$Method, [string]$Url, $Body = $null, [string]$Token = $null) {
  $h = @{}; if ($Token) { $h["Authorization"] = "Bearer $Token" }
  $req = @{ Method = $Method; Uri = $Url; Headers = $h; ContentType = "application/json; charset=utf-8" }
  if ($null -ne $Body) { $req["Body"] = [Text.Encoding]::UTF8.GetBytes(($Body | ConvertTo-Json -Depth 10)) }
  try { return Invoke-RestMethod @req }
  catch {
    $code = 0; if ($_.Exception.Response) { $code = [int]$_.Exception.Response.StatusCode }
    $d = "$($_.ErrorDetails.Message)"
    if (-not $d) {
      try { $sr = New-Object IO.StreamReader($_.Exception.Response.GetResponseStream()); $d = $sr.ReadToEnd() } catch { }
    }
    if (-not $d) { $d = $_.Exception.Message }
    return [pscustomobject]@{ __error = $code; __detail = "HTTP $code $Method $Url :: $d" }
  }
}
function Failed($r) { ($null -ne $r) -and ($r.PSObject.Properties.Name -contains "__error") }
function Items($r) {
  if ($null -eq $r -or (Failed $r)) { return @() }
  if ($r.PSObject.Properties.Name -contains "items") { return @($r.items) }
  return @($r)
}
function TryLogin([string]$login, [string]$pwd) {
  $r = Call POST "$Api/identity/auth/login" @{ login = $login; password = $pwd }
  if (Failed $r) { return $null } else { return $r }
}
function Login([string]$login) {
  $cur = $Password
  $r = TryLogin $login $Password
  if (-not $r) { $r = TryLogin $login $Temp; $cur = $Temp }
  if (-not $r) { return $null }
  if (-not $r.user.mustChangePassword) { return $r }
  if ($cur -eq $Password) {
    $null = Call POST "$Api/identity/auth/change-password" @{ currentPassword = $Password; newPassword = $Temp; confirmNewPassword = $Temp } $r.accessToken
    $r = TryLogin $login $Temp
  }
  $null = Call POST "$Api/identity/auth/change-password" @{ currentPassword = $Temp; newPassword = $Password; confirmNewPassword = $Password } $r.accessToken
  return (TryLogin $login $Password)
}

Say "== Dang nhap" Cyan
$own = Login "owner@demo.local"; if (-not $own) { throw "Khong dang nhap duoc owner@demo.local. Chay seed-demo.ps1 truoc." }
$mgr = Login "manager@demo.local"; if (-not $mgr) { throw "Khong dang nhap duoc manager@demo.local." }
$O = $own.accessToken; $M = $O   # manager@demo.local chua gan chi nhanh nen dung tai khoan chu quan (BrandAdmin)

Say "== Tai khoan nhan vien" Cyan
$users = Items (Call GET "$Api/identity/users?pageSize=100" -Token $O)
$base = $users | Where-Object { $_.email -eq "barista@demo.local" } | Select-Object -First 1
if (-not $base) { throw "Khong thay barista@demo.local. Chay seed-demo.ps1 truoc." }
$branchId = $base.branchId
$extra = @(
  @{ fullName = "Pha Che Demo 2";  email = "barista2@demo.local"; username = "barista2"; phone = "0900000024"; role = "Barista" },
  @{ fullName = "Thu Ngan Demo 2"; email = "cashier2@demo.local"; username = "cashier2"; phone = "0900000025"; role = "Cashier" }
)
foreach ($s in $extra) {
  if (-not ($users | Where-Object { $_.email -eq $s.email })) {
    $r = Call POST "$Api/identity/users" ($s + @{ password = $Temp; branchId = $branchId }) $O
    if (Failed $r) { Say "  ! $($s.email): $($r.__detail)" Yellow } else { Say "  + $($s.email)" Green }
  }
  $null = Login $s.email
}
$users = Items (Call GET "$Api/identity/users?pageSize=100" -Token $O)

Say "== Ho so nhan vien" Cyan
$emps = Items (Call GET "$Api/workforce/employees?pageSize=100&branchId=$branchId" -Token $M)
$people = @(
  @{ key = "barista";  email = "barista@demo.local";  position = "Pha che";  contract = "PartTime" },
  @{ key = "barista2"; email = "barista2@demo.local"; position = "Pha che";  contract = "FullTime" },
  @{ key = "cashier";  email = "cashier@demo.local";  position = "Thu ngan"; contract = "PartTime" },
  @{ key = "cashier2"; email = "cashier2@demo.local"; position = "Thu ngan"; contract = "PartTime" }
)
$EMP = @{}
foreach ($p in $people) {
  $u = $users | Where-Object { $_.email -eq $p.email } | Select-Object -First 1
  if (-not $u) { Say "  ! Thieu tai khoan $($p.email)" Yellow; continue }
  $e = $emps | Where-Object { $_.userId -eq $u.id } | Select-Object -First 1
  if (-not $e) {
    $e = Call POST "$Api/workforce/employees" @{ userId = $u.id; branchId = $branchId; contractType = $p.contract; position = $p.position } $M
    if (Failed $e) { Say "  ! $($p.email): $($e.__detail)" Yellow; continue }
    Say "  + $($e.fullName) ($($p.contract))" Green
  }
  $EMP[$p.key] = $e
}

Say "== Mau ca" Cyan
$tpl = Items (Call GET "$Api/workforce/work-shifts?branchId=$branchId" -Token $M)
$now = Get-Date
$ts = $now.AddMinutes(-30); $te = $ts.AddHours(4)
if ($te.Date -ne $ts.Date) { $te = $ts.Date.AddHours(23).AddMinutes(59) }
$want = @(
  @{ name = "Ca Sang";  s = "06:30:00"; e = "12:00:00" },
  @{ name = "Ca Chieu"; s = "12:00:00"; e = "17:30:00" },
  @{ name = "Ca Toi";   s = "17:30:00"; e = "22:30:00" },
  @{ name = "Ca Thu";   s = $ts.ToString("HH:mm:00"); e = $te.ToString("HH:mm:00") }
)
$SHF = @{}
foreach ($w in $want) {
  $t = $tpl | Where-Object { $_.name -eq $w.name } | Select-Object -First 1
  if ($t -and $w.name -eq "Ca Thu" -and ($t.startTime -ne $w.s)) {
    $r = Call PUT "$Api/workforce/work-shifts/$($t.id)" @{ name = $w.name; startTime = $w.s; endTime = $w.e } $M
    if (-not (Failed $r)) { $t = $r; Say "  ~ Ca Thu -> $($w.s.Substring(0,5))-$($w.e.Substring(0,5))" Green }
  }
  if (-not $t) {
    $t = Call POST "$Api/workforce/work-shifts" @{ branchId = $branchId; name = $w.name; startTime = $w.s; endTime = $w.e } $M
    if (Failed $t) { Say "  ! $($w.name): $($t.__detail)" Yellow; continue }
    Say "  + $($w.name) $($w.s.Substring(0,5))-$($w.e.Substring(0,5))" Green
  }
  $SHF[$w.name] = $t
}

Say "== Xep ca" Cyan
function Assign($who, $shift, [datetime]$day) {
  if (-not $EMP[$who] -or -not $SHF[$shift]) { return }
  $r = Call POST "$Api/workforce/shift-assignments" @{ employeeId = $EMP[$who].id; workShiftId = $SHF[$shift].id; workDate = $day.ToString("yyyy-MM-dd") } $M
  $tag = "{0} | {1} | {2}" -f $day.ToString("dd/MM"), $shift, $who
  if (Failed $r) {
    $d = "$($r.__detail)"
    if ($d -match "overlap|already|exist|conflict|duplicate") { Say "  = $tag (da co)" DarkGray } else { Say "  ! $tag : $d" Yellow }
  } else { Say "  + $tag" Green }
}
$today = $now.Date
# Hom nay: barista + cashier lam "Ca Thu" (bam Vao ca duoc ngay); barista2 / cashier2 de lam nguoi thay
Assign "barista"  "Ca Thu" $today
Assign "cashier"  "Ca Thu" $today
Assign "barista2" "Ca Toi" $today
Assign "cashier2" "Ca Toi" $today
for ($i = 1; $i -le $Days; $i++) {
  $d = $today.AddDays($i)
  Assign "barista"  "Ca Sang"  $d
  Assign "cashier"  "Ca Chieu" $d
  Assign "barista2" "Ca Chieu" $d
  Assign "cashier2" "Ca Sang"  $d
}

Say ""
Say "Xong. Mat khau tat ca: $Password" Cyan
Say "  Nhan vien : barista@demo.local (Pha Che Demo), cashier@demo.local (Thu Ngan Demo)" White
Say "  Nguoi thay: barista2@demo.local (cung vai tro barista), cashier2@demo.local (cung vai tro thu ngan)" White
Say "  Quan ly   : manager@demo.local   |   Chu quan: owner@demo.local" White
Say ""
Say "Cach test:" Cyan
Say "  1) barista@  -> Ca lam viec -> 'Vao ca' (Ca Thu dang mo) -> 'Ket thuc ca'" White
Say "  2) barista@  -> bam 'Bao ban' o ca ngay mai -> manager@ -> Ca thay: chi thay barista2 (khong thay cashier)" White
Say "  3) manager@  -> Cham cong: duyet / sua gio / chot gio het ca; Bang luong: chon thang hien tai" White
