<#
  Dua luong + ca lam ve lai luc truoc khi demo (chi dung local, khong commit).
  Mac dinh chi XEM (dry run). Them -Apply de xoa that.

  1) Bang luong: xoa ky luong da chot cua thang -Month (ca ky nhan vien lan ky quan ly, ke ca da ghi nhan tra)
     de demo lai "Chot ky luong" -> "Ghi nhan da tra". Khoan thuong/phat da nhap (adjustments) va cham cong giu nguyen.
  2) Ca lam viec: xoa cac ca da xep (employee_shifts) tao tu thoi diem -ShiftsSince tro di. Bo qua neu khong truyen -ShiftsSince.

  Chay trong thu muc AICOS-BE-main (docker compose dang chay):
    powershell -ExecutionPolicy Bypass -File scripts\reset-demo-payroll-shifts.ps1                       # xem thang truoc co gi
    ... -Month 2026-11 -Apply                                                                            # xoa ky luong thang 11
    ... -ShiftsSince "2026-12-17 08:00"                                                                  # xem ca tao tu 8h sang nay
    ... -Month 2026-11 -ShiftsSince "2026-12-17 08:00" -Apply
  Gio -ShiftsSince la gio may ban.
#>
param(
  [string]$Month = (Get-Date).AddMonths(-1).ToString("yyyy-MM"),
  [string]$ShiftsSince = "",
  [switch]$Apply,
  [string]$Container = "aicos-postgres"
)
$ErrorActionPreference = "Stop"
$BeDir = Split-Path -Parent $PSScriptRoot
$envFile = Join-Path $BeDir ".env"
$pgUser = "aicos_admin"; $pgDb = "aicos"
if (Test-Path $envFile) {
  foreach ($line in Get-Content $envFile) {
    if ($line -match '^\s*POSTGRES_USER\s*=\s*(.+?)\s*$') { $pgUser = $Matches[1].Trim('"') }
    if ($line -match '^\s*POSTGRES_DB\s*=\s*(.+?)\s*$') { $pgDb = $Matches[1].Trim('"') }
  }
}
$db = "${pgDb}_workforce"

function Sql([string]$text) {
  $out = $text | docker exec -i $Container psql -U $pgUser -d $db -v ON_ERROR_STOP=1 -P pager=off
  if ($LASTEXITCODE -ne 0) { throw "psql loi (xem thong bao o tren)" }
  $out
}

if ($Month -notmatch '^\d{4}-\d{2}$') { throw "-Month phai dang yyyy-MM" }
$first = [datetime]::ParseExact("$Month-01", "yyyy-MM-dd", $null)
$last = $first.AddMonths(1).AddDays(-1)
$f = $first.ToString("yyyy-MM-dd"); $t = $last.ToString("yyyy-MM-dd")

Write-Host "== Ky luong thang $Month ($f -> $t) trong $db" -ForegroundColor Cyan
Sql @"
SELECT p.id, p.kind, p.status, p."from", p."to", count(l.id) AS dong, count(l.paid_at_utc) AS da_tra
FROM workforce.payroll_periods p LEFT JOIN workforce.payroll_period_lines l ON l.period_id = p.id
WHERE p."from" >= '$f' AND p."to" <= '$t'
GROUP BY p.id ORDER BY p."from";
"@

$sinceUtc = $null
if ($ShiftsSince) {
  $sinceUtc = ([datetime]::Parse($ShiftsSince)).ToUniversalTime().ToString("yyyy-MM-dd HH:mm:ss")
  Write-Host "== Ca lam viec tao tu $ShiftsSince (UTC $sinceUtc)" -ForegroundColor Cyan
  Sql @"
SELECT id, employee_id, work_date, status, created_at_utc
FROM workforce.employee_shifts WHERE created_at_utc >= '$sinceUtc' ORDER BY created_at_utc;
"@
}

if (-not $Apply) {
  Write-Host "`nDay moi la XEM. Dung roi thi chay lai kem -Apply." -ForegroundColor Yellow
  return
}

$sql = "BEGIN;`nDELETE FROM workforce.payroll_periods WHERE `"from`" >= '$f' AND `"to`" <= '$t';`n"
if ($sinceUtc) { $sql += "DELETE FROM workforce.employee_shifts WHERE created_at_utc >= '$sinceUtc';`n" }
$sql += "COMMIT;"
Sql $sql
Write-Host "Xong. Tai lai trang tren FE (F5)." -ForegroundColor Green
