<#
  Tao du lieu cham cong + luong cac thang da qua theo DUNG quy tac luong cua brand (khong dat cung so tien).
  Dung chung cho ca nhom: chay lai nhieu lan duoc, co the xoa (-Undo).

  Script lam gi (theo thu tu):
   1. Doc quy tac luong cua brand (GET /workforce/pay-rules). Chua co thi dat mac dinh; -SetDefaultRules de ghi de.
   2. Nhan vien: FullTime chua co luong co ban -> dat -FullTimeSalary; chua co tai khoan ngan hang -> them
      (rieng nguoi cuoi cua moi chi nhanh de trong, dung de test tra tien mat). PartTime dung gio cong cua brand.
   3. Mau ca: neu chi nhanh chua co ca 3-7 gio (Sang/Chieu/Toi) hoac ca ~8 gio (Ca Hanh Chinh) thi tao.
   4. Cham cong (ghi thang vao DB vi API khong cho xep ca ngay da qua), theo quy tac brand:
        - FullTime: Thu 2-7 ca hanh chinh 8 gio, ~1/5 ngay o lai tang ca, Chu nhat chi lam thinh thoang (tang ca he so CN),
          moi thang 1 ngay nghi phep co luong.
        - PartTime: ~5 ngay/tuan, ca 5.5 gio, ~1/12 ngay lam ca doi (11 gio -> co tang ca), thinh thoang vang mat.
        - Gio vao/ra lech vai phut. Tat ca da duyet (Approved). Ca mau co ghi chu "seed-payroll".
   5. Nghi phep co luong (FullTime), thuong / phat / ung luong, bang API bang tai khoan QUAN LY chi nhanh.
   6. Chot ky luong tung chi nhanh bang tai khoan QUAN LY (Chu quan KHONG chot duoc luong nhan vien).
   7. -Pay: ghi nhan da tra (chuyen khoan cho nguoi co tai khoan, tien mat cho nguoi con lai).
   8. Luong QUAN LY: Chu quan dat luong thang cho tung quan ly, chot ky luong quan ly, ghi nhan chuyen khoan (-Pay).

  Chay trong thu muc AICOS-BE-main (BE dang chay, da chay scripts\seed-demo.ps1):
    powershell -ExecutionPolicy Bypass -File scripts\seed-payroll-months.ps1                      # thang 8, 9/2026: cham cong + chot ky
    powershell -ExecutionPolicy Bypass -File scripts\seed-payroll-months.ps1 -Pay                 # + ghi nhan da tra
    powershell -ExecutionPolicy Bypass -File scripts\seed-payroll-months.ps1 -Months "2026-10,2026-11"
    powershell -ExecutionPolicy Bypass -File scripts\seed-payroll-months.ps1 -NoFinalize          # chi cham cong, tu chot tren FE
    powershell -ExecutionPolicy Bypass -File scripts\seed-payroll-months.ps1 -FixExisting         # duyet nhanh ca that con "chua duyet"
    powershell -ExecutionPolicy Bypass -File scripts\seed-payroll-months.ps1 -Undo                # xoa du lieu mau (ky da chot phai mo lai tren FE)
  Luu y: -Months la MOT chuoi, cac thang cach nhau dau phay, nho dat trong dau ngoac kep.
#>
param(
  [string]$Months = "2026-08,2026-09",
  [switch]$NoFinalize,
  [switch]$Pay,
  [switch]$Undo,
  [switch]$FixExisting,
  [switch]$SetDefaultRules,
  [switch]$WithAdjustments,   # them thuong/phat/ung luong/phu cap mau (mac dinh KHONG them)
  [decimal]$FullTimeSalary = 0,   # 0 = khong dat luong co ban rieng, tinh theo cau hinh luong cua chu
  [decimal]$ManagerSalary = 12000000,
  [string]$Api = "http://localhost:8080/api/v1",
  [string]$DatabaseUrl = "",   # Railway: chuoi ket noi Postgres cua DB workforce (postgresql://user:pass@host:port/db). De trong = dung docker compose local

  [string]$Owner = "owner@demo.local",
  [string]$Password = "Demo@12345"
)
$ErrorActionPreference = "Stop"
$utf8 = New-Object System.Text.UTF8Encoding $false
$OutputEncoding = $utf8; [Console]::OutputEncoding = $utf8
$Temp = "Tmp#Aicos2026"
$Tag = "seed-payroll"
$root = Split-Path $PSScriptRoot -Parent

$vars = @{}
if (Test-Path (Join-Path $root ".env")) {
  Get-Content (Join-Path $root ".env") | ForEach-Object { if ($_ -match '^\s*([A-Z0-9_]+)\s*=\s*(.*)$') { $vars[$Matches[1]] = $Matches[2].Trim() } }
}
$pgUser = if ($vars["POSTGRES_USER"]) { $vars["POSTGRES_USER"] } else { "aicos_admin" }
$pgDb = $(if ($vars["POSTGRES_DB"]) { $vars["POSTGRES_DB"] } else { "aicos" }) + "_workforce"

function Say($m, $c = "Gray") { Write-Host $m -ForegroundColor $c }
function Sql([string]$sql, [switch]$Rows) {
  Push-Location $root
  try {
    $text = "SET search_path TO workforce, public;`n" + $sql
    if ($DatabaseUrl) {
      $a = @("-v", "ON_ERROR_STOP=1")
      if ($Rows) { $a += @("-At", "-F", "|") }
      if (Get-Command psql -ErrorAction SilentlyContinue) { $out = $text | psql $DatabaseUrl @a }
      else { $out = $text | docker run --rm -i postgres:16-alpine psql $DatabaseUrl @a }
    } else {
      $a = @("compose", "exec", "-T", "postgres", "psql", "-U", $pgUser, "-d", $pgDb, "-v", "ON_ERROR_STOP=1")
      if ($Rows) { $a += @("-At", "-F", "|") }
      $out = $text | docker @a
    }
    if ($LASTEXITCODE -ne 0) { throw "psql loi (xem thong bao o tren)." }
    $out | Where-Object { $_ -and $_ -ne "SET" }
  } finally { Pop-Location }
}
function Call([string]$Method, [string]$Url, $Body = $null, [string]$Token = $null) {
  $h = @{}; if ($Token) { $h["Authorization"] = "Bearer $Token" }
  $req = @{ Method = $Method; Uri = $Url; Headers = $h; ContentType = "application/json; charset=utf-8" }
  if ($null -ne $Body) { $req["Body"] = [Text.Encoding]::UTF8.GetBytes(($Body | ConvertTo-Json -Depth 10)) }
  try { return Invoke-RestMethod @req }
  catch {
    $code = 0; if ($_.Exception.Response) { $code = [int]$_.Exception.Response.StatusCode }
    $d = "$($_.ErrorDetails.Message)"
    if (-not $d) { try { $sr = New-Object IO.StreamReader($_.Exception.Response.GetResponseStream()); $d = $sr.ReadToEnd() } catch { } }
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
function AsciiUpper([string]$s) {
  $n = $s.Normalize([Text.NormalizationForm]::FormD)
  $sb = New-Object Text.StringBuilder
  foreach ($c in $n.ToCharArray()) {
    if ([Globalization.CharUnicodeInfo]::GetUnicodeCategory($c) -ne [Globalization.UnicodeCategory]::NonSpacingMark) { [void]$sb.Append($c) }
  }
  $sb.ToString().Replace([string][char]0x0111, "d").Replace([string][char]0x0110, "D").ToUpper()
}
function Money([decimal]$v) { "{0:N0} d" -f $v }

# ------------------------------------------------------------------ dang nhap
Say "== Dang nhap" Cyan
$own = Login $Owner
if (-not $own) { throw "Khong dang nhap duoc $Owner. Chay scripts\seed-demo.ps1 truoc (hoac dung -Owner / -Password)." }
$O = $own.accessToken

$users = Items (Call GET "$Api/identity/users?pageSize=100" -Token $O)
$mgrToken = @{}   # branchId -> token cua quan ly chi nhanh do
foreach ($u in ($users | Where-Object { ($_.role -eq "BranchManager") -or (@($_.roles) -contains "BranchManager") })) {
  if (-not $u.branchId) { continue }
  $l = Login $u.email
  if ($l) {
    # Dang nhap xong phai chon chi nhanh cua thiet bi (buoc 2) thi token moi co chi nhanh; cac API luong can chi nhanh nay.
    $sel = Call POST "$Api/identity/auth/active-branch" @{ branchId = $u.branchId } $l.accessToken
    if (Failed $sel) { Say "  ! $($u.email) chon chi nhanh that bai: $($sel.__detail)" Yellow; continue }
    $mgrToken["$($u.branchId)"] = $sel.accessToken
    Say "  Quan ly $($u.email) -> chi nhanh $($u.branchId)" DarkGray
  }
  else { Say "  ! Khong dang nhap duoc $($u.email) (bo qua chi nhanh nay)" Yellow }
}
if ($mgrToken.Count -eq 0) { Say "  ! Khong co tai khoan quan ly chi nhanh nao dang nhap duoc: se chi cham cong, khong chot luong nhan vien." Yellow }

# ------------------------------------------------------------------ -Undo
if ($Undo) {
  Say "== Xoa du lieu mau" Cyan
  foreach ($m in ($Months -split "," | ForEach-Object { $_.Trim() } | Where-Object { $_ })) {
    $first = [datetime]::ParseExact("$m-01", "yyyy-MM-dd", [Globalization.CultureInfo]::InvariantCulture)
    $from = $first.ToString("yyyy-MM-dd"); $to = $first.AddMonths(1).AddDays(-1).ToString("yyyy-MM-dd")
    foreach ($b in $mgrToken.Keys) {
      foreach ($a in (Items (Call GET "$Api/workforce/payroll/adjustments?branchId=$b&from=$from&to=$to" -Token $mgrToken[$b]) | Where-Object { "$($_.reason)".StartsWith($Tag) })) {
        $r = Call DELETE "$Api/workforce/payroll/adjustments/$($a.id)" -Token $mgrToken[$b]
        if (Failed $r) { Say "  ! Khong xoa duoc dieu chinh $($a.id) (ky da chot?)" Yellow }
      }
      foreach ($d in (Items (Call GET "$Api/workforce/payroll/paid-leave?branchId=$b&from=$from&to=$to" -Token $mgrToken[$b]) | Where-Object { "$($_.reason)".StartsWith($Tag) })) {
        $r = Call DELETE "$Api/workforce/payroll/paid-leave/$($d.id)" -Token $mgrToken[$b]
        if (Failed $r) { Say "  ! Khong xoa duoc ngay phep $($d.id) (ky da chot?)" Yellow }
      }
    }
  }
  $n = Sql @"
DELETE FROM employee_shifts s WHERE s.review_note = '$Tag' AND NOT EXISTS (
  SELECT 1 FROM payroll_periods p WHERE p.branch_id = s.branch_id AND s.work_date BETWEEN p."from" AND p."to" AND p.status <> 'Reopened');
"@
  Say "Da xoa ca mau: $n" Green
  Say "Ky da chot (ca cham cong, dieu chinh, phep nam trong ky) khong xoa: mo lai ky tren FE roi chay lai -Undo." DarkGray
  exit 0
}

# ------------------------------------------------------------------ 1) quy tac luong cua brand
Say "== Quy tac luong cua brand" Cyan
$rules = Call GET "$Api/workforce/pay-rules" -Token $O
if (Failed $rules) { throw $rules.__detail }
if (-not $rules.isConfigured -or $SetDefaultRules) {
  $rules = Call PUT "$Api/workforce/pay-rules" @{
    fullTimeDayRate = 300000; partTimeHourRate = 25000; replacementHourRate = 30000; overtimeAfterHours = 8; overtimeMultiplier = 1.5
    standardWorkingDays = 26; sundayOvertimeMultiplier = 2.0; insuranceEnabled = $true; insuranceRate = 0.105; fullTimeAllowance = 500000; allowanceProrated = $false
  } $O
  if (Failed $rules) { throw $rules.__detail }
  Say "  Da dat quy tac mac dinh (brand chua cau hinh hoac dung -SetDefaultRules)." Green
}
if ($null -eq $rules.standardWorkingDays -or $null -eq $rules.sundayOvertimeMultiplier) {
  throw "BE workforce dang chay la ban CU (chua co luong co ban / bao hiem / phu cap, PR #84). Chay: git checkout main; git pull; docker compose build workforce; docker compose up -d workforce  roi chay lai script."
}
Say ("  FullTime {0}/ngay (khi chua co luong co ban) | PartTime {1}/gio | Thay ca {2}/gio" -f (Money $rules.fullTimeDayRate), (Money $rules.partTimeHourRate), (Money $rules.replacementHourRate)) White
Say ("  Tang ca sau {0} gio/ngay x{1} (Chu nhat x{2}) | Ngay cong chuan {3} | BH {4}% | Phu cap FT {5}" -f $rules.overtimeAfterHours, $rules.overtimeMultiplier, $rules.sundayOvertimeMultiplier, $rules.standardWorkingDays, ([double]$rules.insuranceRate * 100), (Money $rules.fullTimeAllowance)) White

# ------------------------------------------------------------------ 2) nhan vien
Say "== Nhan vien (luong co ban, tai khoan ngan hang)" Cyan
$emps = Items (Call GET "$Api/workforce/employees?pageSize=100&status=Active" -Token $O)
if ($emps.Count -eq 0) { throw "Chua co ho so nhan vien. Chay scripts\seed-shift-test.ps1 truoc." }
foreach ($b in ($emps | Group-Object branchId)) {
  $sorted = @($b.Group | Sort-Object fullName)
  for ($i = 0; $i -lt $sorted.Count; $i++) {
    $e = $sorted[$i]
    if ($FullTimeSalary -gt 0 -and $e.contractType -eq "FullTime" -and -not ($e.baseSalary -gt 0)) {
      $r = Call PUT "$Api/workforce/employees/$($e.id)" @{ fullName = $e.fullName; position = $e.position; hireDate = $e.hireDate; contractType = "FullTime"; baseSalary = $FullTimeSalary; hourlyRate = $e.hourlyRate } $O
      if (Failed $r) { Say "  ! Luong co ban $($e.fullName): $($r.__detail)" Yellow } else { Say ("  {0}: luong co ban {1}/thang" -f $e.fullName, (Money $FullTimeSalary)) Green }
    }
    $cashOnly = ($sorted.Count -ge 3 -and $i -eq $sorted.Count - 1)
    if (-not $e.bankAccountNumber -and -not $cashOnly) {
      $digits = (("$($e.id)" -replace "[^0-9]", "") + "0000000000").Substring(0, 8)
      $r = Call PUT "$Api/workforce/employees/$($e.id)/bank-account" @{ bankName = "VCB"; accountNumber = "19$digits"; accountName = (AsciiUpper $e.fullName) } $O
      if (Failed $r) { Say "  ! Ngan hang $($e.fullName): $($r.__detail)" Yellow } else { Say "  $($e.fullName): VCB 19$digits" DarkGray }
    } elseif ($cashOnly -and -not $e.bankAccountNumber) { Say "  $($e.fullName): de trong tai khoan (test tra tien mat)" DarkGray }
  }
}
$emps = Items (Call GET "$Api/workforce/employees?pageSize=100&status=Active" -Token $O)

# ------------------------------------------------------------------ 3) mau ca
Say "== Mau ca" Cyan
foreach ($bid in @($emps | ForEach-Object { "$($_.branchId)" } | Select-Object -Unique)) {
  $tpl = Items (Call GET "$Api/workforce/work-shifts?branchId=$bid" -Token $O)
  $dur = { param($t) ([TimeSpan]::Parse($t.endTime) - [TimeSpan]::Parse($t.startTime)).TotalHours }
  $short = @($tpl | Where-Object { $_.isActive -ne $false -and (& $dur $_) -ge 3 -and (& $dur $_) -le 7 })
  $long = @($tpl | Where-Object { $_.isActive -ne $false -and (& $dur $_) -ge 7.5 -and (& $dur $_) -le 9.5 })
  $want = @()
  if ($short.Count -eq 0) { $want += @(@{ n = "Ca Sang"; s = "06:30:00"; e = "12:00:00" }, @{ n = "Ca Chieu"; s = "12:00:00"; e = "17:30:00" }, @{ n = "Ca Toi"; s = "17:30:00"; e = "22:30:00" }) }
  if ($long.Count -eq 0) { $want += @(@{ n = "Ca Hanh Chinh"; s = "07:00:00"; e = "15:00:00" }) }
  foreach ($w in $want) {
    $r = Call POST "$Api/workforce/work-shifts" @{ branchId = $bid; name = $w.n; startTime = $w.s; endTime = $w.e } $O
    if (Failed $r) { Say "  ! $($w.n): $($r.__detail)" Yellow } else { Say "  + $($w.n) $($w.s.Substring(0,5))-$($w.e.Substring(0,5)) (chi nhanh $bid)" Green }
  }
}

# ------------------------------------------------------------------ 4..7) tung thang
$today = (Get-Date).Date
if ($Months -notmatch '^\s*\d{4}-\d{2}(\s*,\s*\d{4}-\d{2})*\s*$') { throw "-Months sai dinh dang: '$Months'. Vi du: -Months ""2026-08,2026-09"" (moi lan chi mot lenh)." }
$monthList = @($Months -split "," | ForEach-Object { $_.Trim() } | Where-Object { $_ })
foreach ($m in $monthList) {
  $first = [datetime]::ParseExact("$m-01", "yyyy-MM-dd", [Globalization.CultureInfo]::InvariantCulture)
  $from = $first.ToString("yyyy-MM-dd"); $to = $first.AddMonths(1).AddDays(-1).ToString("yyyy-MM-dd")
  $last = $first.AddMonths(1).AddDays(-1)
  $cut = if ($last -lt $today) { $last } else { $today.AddDays(-1) }
  Say "`n===== Thang $m =====" Cyan
  if ($cut -lt $first) { Say "  Thang chua bat dau, bo qua." Yellow; continue }
  $cutoff = $cut.ToString("yyyy-MM-dd")
  if ($last -ge $today) { Say "  Thang chua ket thuc: chi cham cong den $cutoff, khong chot ky." Yellow }

  if ($FixExisting) {
    $fixed = Sql @"
UPDATE employee_shifts s SET
  check_in_at_utc = COALESCE(s.check_in_at_utc, (s.work_date + s.start_time) - INTERVAL '7 hours'),
  check_out_at_utc = COALESCE(s.check_out_at_utc, (s.work_date + s.end_time) - INTERVAL '7 hours')
WHERE s.work_date BETWEEN DATE '$from' AND DATE '$cutoff' AND s.review_status = 'Unreviewed' AND NOT s.is_absent
  AND s.status IN ('Assigned', 'Confirmed') AND (s.check_in_at_utc IS NULL OR s.check_out_at_utc IS NULL)
  AND NOT EXISTS (SELECT 1 FROM payroll_periods p WHERE p.branch_id = s.branch_id AND s.work_date BETWEEN p."from" AND p."to" AND p.status <> 'Reopened');
UPDATE employee_shifts s SET review_status = 'Approved', reviewed_at_utc = now()
WHERE s.work_date BETWEEN DATE '$from' AND DATE '$cutoff' AND s.review_status = 'Unreviewed' AND s.status IN ('Assigned', 'Confirmed')
  AND (s.is_absent OR (s.check_in_at_utc IS NOT NULL AND s.check_out_at_utc IS NOT NULL))
  AND NOT EXISTS (SELECT 1 FROM payroll_periods p WHERE p.branch_id = s.branch_id AND s.work_date BETWEEN p."from" AND p."to" AND p.status <> 'Reopened');
"@
    Say "  Duyet ca that con chua duyet: $(@($fixed) -join ' ')" Green
  }

  # ---- cham cong mau (bo qua ngay nhan vien da co ca va ngay thuoc ky da chot)
  $inserted = Sql @"
WITH emp AS (
  SELECT e.id, e.tenant_id, e.branch_id, e.contract_type AS ct, e.hire_date
  FROM employees e WHERE e.status = 'Active' AND e.role <> 'BranchManager'),
days AS (SELECT d::date AS work_date FROM generate_series(DATE '$from', DATE '$cutoff', INTERVAL '1 day') d),
base AS (
  SELECT e.*, d.work_date, abs(hashtext(e.id::text || d.work_date::text)::bigint) AS h,
         extract(isodow FROM d.work_date)::int AS dow,
         (DATE '$from' + 3 + (abs(hashtext(e.id::text || 'leave')::bigint) % 20)::int) AS lv0
  FROM emp e JOIN days d ON (e.hire_date IS NULL OR d.work_date >= e.hire_date)),
plan AS (
  SELECT b.*, CASE WHEN extract(isodow FROM b.lv0) = 7 THEN b.lv0 + 1 ELSE b.lv0 END AS leave_day FROM base b),
works AS (
  SELECT p.* FROM plan p
  WHERE CASE WHEN p.ct = 'FullTime'
             THEN (p.dow <= 6 AND p.work_date <> p.leave_day) OR (p.dow = 7 AND p.h % 12 = 0)
             ELSE p.h % 100 < 70 END
    AND NOT EXISTS (SELECT 1 FROM employee_shifts s WHERE s.employee_id = p.id AND s.work_date = p.work_date)
    AND NOT EXISTS (SELECT 1 FROM payroll_periods pp WHERE pp.branch_id = p.branch_id AND p.work_date BETWEEN pp."from" AND pp."to" AND pp.status <> 'Reopened')),
first AS (
  SELECT w.id, w.tenant_id, w.branch_id, w.ct, w.work_date, w.h, w.dow, t.id AS ws_id, t.start_time AS st, t.end_time AS et, false AS second
  FROM works w
  JOIN LATERAL (
    SELECT s.id, s.start_time, s.end_time FROM work_shifts s
    WHERE s.branch_id = w.branch_id AND s.deleted_at_utc IS NULL AND s.is_active
      AND ((w.ct = 'FullTime' AND s.end_time - s.start_time BETWEEN INTERVAL '7 hours 30 minutes' AND INTERVAL '9 hours 30 minutes')
        OR (w.ct <> 'FullTime' AND s.end_time - s.start_time BETWEEN INTERVAL '3 hours' AND INTERVAL '7 hours'))
    ORDER BY s.start_time
    OFFSET (CASE WHEN w.ct = 'FullTime' THEN 0 ELSE w.h % greatest((SELECT count(*) FROM work_shifts s2 WHERE s2.branch_id = w.branch_id AND s2.deleted_at_utc IS NULL AND s2.is_active AND s2.end_time - s2.start_time BETWEEN INTERVAL '3 hours' AND INTERVAL '7 hours'), 1) END)
    LIMIT 1) t ON true),
second AS (
  SELECT f.id, f.tenant_id, f.branch_id, f.ct, f.work_date, f.h, f.dow, t2.id AS ws_id, t2.start_time AS st, t2.end_time AS et, true AS second
  FROM first f JOIN work_shifts t2 ON t2.branch_id = f.branch_id AND t2.deleted_at_utc IS NULL AND t2.is_active AND t2.start_time = f.et AND t2.end_time > t2.start_time
  WHERE f.ct <> 'FullTime' AND f.h % 12 = 0 AND f.h % 40 <> 0),
allrows AS (SELECT * FROM first UNION ALL SELECT * FROM second),
rows AS (
  SELECT a.*, (NOT a.second AND a.h % 40 = 0) AS absent,
         (a.work_date + a.st) - INTERVAL '7 hours' AS start_utc,
         (a.work_date + a.et) - INTERVAL '7 hours' AS end_utc,
         CASE WHEN a.ct = 'FullTime' AND (a.dow = 7 OR a.h % 5 = 0) THEN 60 + ((a.h / 11) % 61)::int ELSE ((a.h / 7) % 21)::int - 5 END AS out_min
  FROM allrows a)
INSERT INTO employee_shifts (
  id, tenant_id, branch_id, employee_id, work_shift_id, work_date, start_time, end_time, status, review_status, review_note,
  is_absent, is_replacement, check_in_at_utc, check_out_at_utc, reviewed_at_utc, created_at_utc)
SELECT gen_random_uuid(), r.tenant_id, r.branch_id, r.id, r.ws_id, r.work_date, r.st, r.et, 'Confirmed', 'Approved', '$Tag',
       r.absent, false,
       CASE WHEN r.absent THEN NULL ELSE r.start_utc + make_interval(mins => (r.h % 16)::int - 5) END,
       CASE WHEN r.absent THEN NULL ELSE r.end_utc + make_interval(mins => r.out_min) END,
       r.end_utc + INTERVAL '1 day', r.start_utc - INTERVAL '3 days'
FROM rows r;
"@
  Say "  Cham cong mau: $(@($inserted) -join ' ')" Green

  # ---- nghi phep co luong (FullTime) + thuong / phat / ung luong: chi quan ly chi nhanh moi lam duoc
  $leaveRows = @(Sql @"
SELECT DISTINCT ON (e.id) e.id, e.branch_id, d::date
FROM employees e CROSS JOIN generate_series(DATE '$from', DATE '$cutoff', INTERVAL '1 day') d
WHERE e.status = 'Active' AND e.contract_type = 'FullTime' AND e.role <> 'BranchManager' AND extract(isodow FROM d) <= 6
  AND (e.hire_date IS NULL OR d::date >= e.hire_date)
  AND NOT EXISTS (SELECT 1 FROM employee_shifts s WHERE s.employee_id = e.id AND s.work_date = d::date)
  AND NOT EXISTS (SELECT 1 FROM paid_leave_days l WHERE l.employee_id = e.id AND l."date" = d::date)
ORDER BY e.id, abs(hashtext(e.id::text || d::text)::bigint);
"@ -Rows)
  foreach ($line in ($leaveRows | Where-Object { $_ })) {
    $p = $line -split "\|"
    if (-not $mgrToken.ContainsKey($p[1])) { continue }
    $already = Items (Call GET "$Api/workforce/payroll/paid-leave?branchId=$($p[1])&employeeId=$($p[0])&from=$from&to=$to" -Token $mgrToken[$p[1]]) | Where-Object { "$($_.reason)".StartsWith($Tag) }
    if ($already) { continue }
    $r = Call POST "$Api/workforce/payroll/paid-leave" @{ employeeId = $p[0]; date = $p[2]; reason = "$Tag nghi phep nam" } $mgrToken[$p[1]]
    if (Failed $r) { Say "  ! Phep nam $($p[2]): $($r.__detail)" Yellow } else { Say "  Nghi phep co luong $($p[2]) cho $($r.employeeName)" DarkGray }
  }
  foreach ($bid in $mgrToken.Keys) {
    $staff = @($emps | Where-Object { "$($_.branchId)" -eq $bid } | Sort-Object fullName)
    if ($staff.Count -eq 0) { continue }
    if (-not $WithAdjustments) { continue }
    $have = Items (Call GET "$Api/workforce/payroll/adjustments?branchId=$bid&from=$from&to=$to" -Token $mgrToken[$bid]) | Where-Object { "$($_.reason)".StartsWith($Tag) }
    if ($have) { continue }
    $mid = $first.AddDays(14).ToString("yyyy-MM-dd")
    if ($first.AddDays(14) -gt $cut) { $mid = $cutoff }
    $plan = @(
      @{ i = 0; cat = "Bonus"; amt = 200000; why = "thuong chuyen can"; date = $cutoff },
      @{ i = 1; cat = "Penalty"; amt = -50000; why = "di tre"; date = $mid },
      @{ i = 2; cat = "Advance"; amt = -500000; why = "ung luong"; date = $mid },
      @{ i = 0; cat = "Allowance"; amt = 100000; why = "phu cap xang xe"; date = $cutoff }
    )
    foreach ($a in $plan) {
      if ($a.i -ge $staff.Count) { continue }
      $r = Call POST "$Api/workforce/payroll/adjustments" @{ employeeId = $staff[$a.i].id; workDate = $a.date; amount = $a.amt; category = $a.cat; reason = "$Tag $($a.why)" } $mgrToken[$bid]
      if (Failed $r) { Say "  ! Dieu chinh $($a.cat): $($r.__detail)" Yellow } else { Say ("  {0} {1:N0} d cho {2}" -f $a.cat, $a.amt, $staff[$a.i].fullName) DarkGray }
    }
  }

  # ---- chot ky + tra luong nhan vien (quan ly chi nhanh)
  if ($NoFinalize -or $last -ge $today) { continue }
  foreach ($bid in @($emps | ForEach-Object { "$($_.branchId)" } | Select-Object -Unique)) {
    if (-not $mgrToken.ContainsKey($bid)) { Say "  Chi nhanh ${bid}: khong co tai khoan quan ly dang nhap duoc, tu chot tren FE." Yellow; continue }
    $p = Call POST "$Api/workforce/payroll/periods" @{ branchId = $bid; from = $from; to = $to } $mgrToken[$bid]
    if (Failed $p) {
      if ("$($p.__detail)" -match "period_overlap") { Say "  Chi nhanh ${bid}: da co ky chot, bo qua." Yellow; $pid_ = $null }
      else {
        Say "  Chi nhanh ${bid}: $($p.__detail)" Red
        if ("$($p.__detail)" -match "unreviewed") { Say "    -> con ca chua duyet: chay lai kem -FixExisting, hoac duyet o man Cham cong." Yellow }
        continue
      }
    } else {
      $pid_ = $p.id
      Say ("  Chot ky {0} -> {1}, chi nhanh {2}: {3} nhan vien, tong thuc linh {4}" -f $from, $to, $bid, @($p.lines).Count, (Money $p.totalNet)) Cyan
    }
    if ($Pay -and $pid_) {
      $d = Call GET "$Api/workforce/payroll/periods/$pid_" -Token $mgrToken[$bid]
      $todo = @($d.lines | Where-Object { -not $_.isPaid -and $_.netPay -gt 0 })
      $bank = @($todo | Where-Object { $_.bankAccountNumber })
      $cash = @($todo | Where-Object { -not $_.bankAccountNumber })
      $code = "SEED$($first.ToString('yyyyMM'))" + (("$bid" -replace "[^0-9]", "") + "0000").Substring(0, 4)
      if ($bank.Count -gt 0) {
        $r = Call POST "$Api/workforce/payroll/periods/$pid_/payments" @{ employeeIds = @($bank | ForEach-Object { $_.employeeId }); method = "BankTransfer"; reference = $code } $mgrToken[$bid]
        if (Failed $r) { Say "    ! Chuyen khoan: $($r.__detail)" Yellow } else { Say "    Da ghi nhan chuyen khoan $($bank.Count) nguoi (ma $code)" Green }
      }
      if ($cash.Count -gt 0) {
        $r = Call POST "$Api/workforce/payroll/periods/$pid_/payments" @{ employeeIds = @($cash | ForEach-Object { $_.employeeId }); method = "Cash" } $mgrToken[$bid]
        if (Failed $r) { Say "    ! Tien mat: $($r.__detail)" Yellow } else { Say "    Da ghi nhan tien mat $($cash.Count) nguoi" Green }
      }
    }
  }

  # ---- luong QUAN LY: Chu quan tra (ky toan thang, ca brand)
  Say "  -- Luong quan ly (Chu quan tra)" Cyan
  # Ho so luong quan ly chi duoc tao khi dat luong lan dau, nen di tu danh sach tai khoan quan ly cua Identity.
  $mgNow = @(Items (Call GET "$Api/workforce/payroll/managers" -Token $O))
  foreach ($mu in ($users | Where-Object { ($_.role -eq "BranchManager") -or (@($_.roles) -contains "BranchManager") })) {
    if (-not $mu.branchId) { continue }
    $ex = $mgNow | Where-Object { "$($_.userId)" -eq "$($mu.id)" } | Select-Object -First 1
    if (-not $ex -or -not ($ex.monthlySalary -gt 0)) {
      $r = Call PUT "$Api/workforce/payroll/managers/$($mu.id)/salary" @{ monthlySalary = $ManagerSalary } $O
      if (Failed $r) { Say "  ! Luong quan ly $($mu.email): $($r.__detail)" Yellow } else { Say ("    {0}: luong {1}/thang" -f $mu.fullName, (Money $ManagerSalary)) DarkGray }
    }
  }
  foreach ($mg in (Items (Call GET "$Api/workforce/payroll/managers" -Token $O))) {
    if (-not $mg.bankAccountNumber) {
      $digits = (("$($mg.employeeId)" -replace "[^0-9]", "") + "0000000000").Substring(0, 8)
      $r = Call PUT "$Api/workforce/employees/$($mg.employeeId)/bank-account" @{ bankName = "VCB"; accountNumber = "18$digits"; accountName = (AsciiUpper $mg.fullName) } $O
      if (Failed $r) { Say "  ! Ngan hang $($mg.fullName): $($r.__detail)" Yellow }
    }
  }
  $mgs = @(Items (Call GET "$Api/workforce/payroll/managers" -Token $O) | Where-Object { $_.monthlySalary -gt 0 -and $_.status -eq "Active" })
  if ($mgs.Count -eq 0) { Say "    Chua co quan ly nao co luong." Yellow }
  else {
    $adj = @()
    if ($mgs.Count -ge 1) { $adj += @{ employeeId = $mgs[0].employeeId; amount = 500000 } }
    if ($mgs.Count -ge 2) { $adj += @{ employeeId = $mgs[1].employeeId; amount = -200000 } }
    $mp = Call POST "$Api/workforce/payroll/manager-periods" @{ month = $m; adjustments = $adj } $O
    $mpid = $null
    if (Failed $mp) {
      if ("$($mp.__detail)" -match "period_overlap") {
        Say "    Thang $m da chot luong quan ly." Yellow
        $mpid = (Items (Call GET "$Api/workforce/payroll/manager-periods" -Token $O) | Where-Object { "$($_.from)".StartsWith($from) -and $_.status -ne "Reopened" } | Select-Object -First 1).id
      } else { Say "    ! Chot luong quan ly: $($mp.__detail)" Red }
    } else {
      $mpid = $mp.id
      Say ("    Chot luong quan ly thang {0}: {1} nguoi, tong {2} (thuong +500.000 cho nguoi dau, tru 200.000 nguoi thu hai)" -f $m, @($mp.lines).Count, (Money $mp.totalNet)) Cyan
    }
    if ($Pay -and $mpid) {
      $d = Call GET "$Api/workforce/payroll/periods/$mpid" -Token $O
      $todo = @($d.lines | Where-Object { -not $_.isPaid -and $_.netPay -gt 0 })
      $bank = @($todo | Where-Object { $_.bankAccountNumber })
      $cash = @($todo | Where-Object { -not $_.bankAccountNumber })
      if ($bank.Count -gt 0) {
        $r = Call POST "$Api/workforce/payroll/periods/$mpid/payments" @{ employeeIds = @($bank | ForEach-Object { $_.employeeId }); method = "BankTransfer"; reference = "SEEDMGR$($first.ToString('yyyyMM'))" } $O
        if (Failed $r) { Say "    ! Chuyen khoan quan ly: $($r.__detail)" Yellow } else { Say "    Da ghi nhan chuyen khoan $($bank.Count) quan ly" Green }
      }
      if ($cash.Count -gt 0) {
        $r = Call POST "$Api/workforce/payroll/periods/$mpid/payments" @{ employeeIds = @($cash | ForEach-Object { $_.employeeId }); method = "Cash" } $O
        if (Failed $r) { Say "    ! Tien mat quan ly: $($r.__detail)" Yellow } else { Say "    Da ghi nhan tien mat $($cash.Count) quan ly" Green }
      }
    }
  }
}

Say "`nXong. Quan ly -> Bang luong (chon thang) de xem / ghi nhan tra; Chu quan -> Luong quan ly; nhan vien -> Phieu luong." Green
if (-not $Pay) { Say "Them -Pay de script ghi nhan luon buoc 'da tra luong' (neu muon tu bam tren FE thi bo -Pay)." DarkGray }
