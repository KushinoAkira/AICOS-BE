<#
  Dua du lieu luong demo ve "theo cau hinh luong cua chu" (chi dung local, khong commit).
  Mac dinh chi XEM (dry run). Them -Apply de lam that.

  Lam 3 viec trong DB workforce:
   1) Xoa moi ky luong da chot (ke ca da ghi nhan tra) tu thang -FromMonth den -ToMonth, de chot lai theo quy tac moi.
   2) Xoa cac khoan thuong / phat / tam ung / phu cap mau (ly do bat dau bang "seed-payroll").
   3) Xoa luong co ban / don gia gio rieng cua tung nhan vien, de moi nguoi tinh theo cau hinh luong cua chu.
  Cham cong, ngay phep, luong quan ly (do chu dat) giu nguyen.

  Chay trong thu muc AICOS-BE-main (docker compose dang chay):
    powershell -ExecutionPolicy Bypass -File scripts\reset-demo-payroll-to-brand-rules.ps1                 # xem
    powershell -ExecutionPolicy Bypass -File scripts\reset-demo-payroll-to-brand-rules.ps1 -Apply          # lam that
  Sau do chot lai cac thang da qua:
    powershell -ExecutionPolicy Bypass -File scripts\seed-payroll-months.ps1 -Months "2026-07,2026-08,2026-09,2026-10" -Pay
#>
param(
  [string]$FromMonth = "2026-07",
  [string]$ToMonth = "2026-12",
  [switch]$Apply,
  [string]$DatabaseUrl = "",   # Railway: chuoi ket noi Postgres DB workforce. De trong = container local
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
  if ($DatabaseUrl) {
    if (Get-Command psql -ErrorAction SilentlyContinue) { $out = $text | psql $DatabaseUrl -v ON_ERROR_STOP=1 -P pager=off }
    else { $out = $text | docker run --rm -i postgres:16-alpine psql $DatabaseUrl -v ON_ERROR_STOP=1 -P pager=off }
  } else {
    $out = $text | docker exec -i $Container psql -U $pgUser -d $db -v ON_ERROR_STOP=1 -P pager=off
  }
  if ($LASTEXITCODE -ne 0) { throw "psql loi (xem thong bao o tren)" }
  $out
}
foreach ($m in @($FromMonth, $ToMonth)) { if ($m -notmatch '^\d{4}-\d{2}$') { throw "Thang phai dang yyyy-MM" } }
$f = ([datetime]::ParseExact("$FromMonth-01", "yyyy-MM-dd", $null)).ToString("yyyy-MM-dd")
$t = ([datetime]::ParseExact("$ToMonth-01", "yyyy-MM-dd", $null)).AddMonths(1).AddDays(-1).ToString("yyyy-MM-dd")

Write-Host "== Ky luong tu $f den $t" -ForegroundColor Cyan
Sql @"
SELECT p.kind, p.status, p."from", p."to", count(l.id) AS dong, count(l.paid_at_utc) AS da_tra
FROM workforce.payroll_periods p LEFT JOIN workforce.payroll_period_lines l ON l.period_id = p.id
WHERE p."from" >= '$f' AND p."to" <= '$t' GROUP BY p.id ORDER BY p."from", p.kind;
"@
Write-Host "== Khoan thuong/phat/tam ung/phu cap mau" -ForegroundColor Cyan
Sql "SELECT category, count(*) AS so_khoan, sum(amount) AS tong FROM workforce.payroll_adjustments WHERE reason LIKE 'seed-payroll%' GROUP BY category;"
Write-Host "== Nhan vien dang co luong rieng" -ForegroundColor Cyan
Sql "SELECT full_name, contract_type, base_salary, hourly_rate FROM workforce.employees WHERE base_salary IS NOT NULL OR hourly_rate IS NOT NULL;"

if (-not $Apply) {
  Write-Host "`nDay moi la XEM. Dung roi thi chay lai kem -Apply." -ForegroundColor Yellow
  return
}
if ($DatabaseUrl) {
  Write-Host "`nCANH BAO: dang tro vao DB tu xa. Script nay XOA ky luong da chot, khoan dieu chinh mau va luong rieng cua nhan vien. Khong chay tren du lieu that." -ForegroundColor Red
  if ((Read-Host "Go DA XOA de tiep tuc") -ne "DA XOA") { Write-Host "Da huy." -ForegroundColor Yellow; return }
}
Sql @"
BEGIN;
DELETE FROM workforce.payroll_periods WHERE "from" >= '$f' AND "to" <= '$t';
DELETE FROM workforce.payroll_adjustments WHERE reason LIKE 'seed-payroll%';
UPDATE workforce.employees SET base_salary = NULL, hourly_rate = NULL WHERE base_salary IS NOT NULL OR hourly_rate IS NOT NULL;
COMMIT;
"@
Write-Host "Xong. Gio chot lai: seed-payroll-months.ps1 -Months `"2026-07,2026-08,2026-09,2026-10`" -Pay" -ForegroundColor Green
