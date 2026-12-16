# Seed dữ liệu chấm công + lương để test (local)

Script: `scripts/seed-payroll-months.ps1`. Chạy trong thư mục `AICOS-BE-main`, BE đang chạy (`docker compose up -d`), đã chạy `scripts\seed-demo.ps1` và `scripts\seed-shift-test.ps1` (để có nhân viên + quản lý).

## Chạy

```powershell
# Tháng 8, 9/2026: chấm công + chốt kỳ lương nhân viên + chốt lương quản lý
powershell -ExecutionPolicy Bypass -File scripts\seed-payroll-months.ps1

# Thêm bước "ghi nhận đã trả lương" (nhân viên và quản lý)
powershell -ExecutionPolicy Bypass -File scripts\seed-payroll-months.ps1 -Pay

# Tháng khác: MỘT chuỗi, ngăn cách bằng dấu phẩy, nhớ đặt trong ngoặc kép
powershell -ExecutionPolicy Bypass -File scripts\seed-payroll-months.ps1 -Months "2026-10,2026-11"

# Chỉ chấm công, tự chốt/trả trên giao diện
powershell -ExecutionPolicy Bypass -File scripts\seed-payroll-months.ps1 -NoFinalize

# Tháng đã có ca thật còn "chưa duyệt" làm nút chốt bị khoá: duyệt nhanh rồi chốt
powershell -ExecutionPolicy Bypass -File scripts\seed-payroll-months.ps1 -Months "2026-11" -FixExisting

# Xoá dữ liệu mẫu (kỳ đã chốt phải mở lại trên giao diện trước)
powershell -ExecutionPolicy Bypass -File scripts\seed-payroll-months.ps1 -Undo
```

Tuỳ chọn: `-FullTimeSalary 7000000`, `-ManagerSalary 12000000`, `-SetDefaultRules` (ghi đè quy tắc lương của brand bằng bộ mặc định). Chạy lại nhiều lần được: chỉ thêm phần còn thiếu.

## Script tạo gì (theo quy tắc lương của brand)

Quy tắc lương lấy từ `Cài đặt → Quy tắc lương` của brand (nếu brand chưa cấu hình, script đặt mặc định: part-time 25.000/giờ, thay ca 30.000/giờ, tăng ca sau 8 giờ x1,5, Chủ nhật x2, 26 ngày công chuẩn, bảo hiểm 10,5%, phụ cấp full-time 500.000). Script không đặt cứng số tiền: tiền lương do chính hệ thống tính.

- **Full-time**: được đặt lương cơ bản (mặc định 7.000.000). Làm thứ 2 - thứ 7 ca hành chính 8 giờ, khoảng 1/5 số ngày ở lại tăng ca, Chủ nhật chỉ làm thỉnh thoảng (tăng ca hệ số Chủ nhật), mỗi tháng 1 ngày nghỉ phép có lương. Có bảo hiểm và phụ cấp.
- **Part-time**: lương theo giờ của brand, khoảng 5 ngày/tuần ca 5,5 giờ, thỉnh thoảng ca đôi 11 giờ (có tăng ca), thỉnh thoảng vắng mặt.
- Mỗi chi nhánh có thưởng chuyên cần, phạt đi trễ, ứng lương, phụ cấp xăng xe (qua API, bằng tài khoản quản lý chi nhánh).
- Tài khoản ngân hàng cho nhân viên (VCB, số giả), trừ người cuối mỗi chi nhánh để test trả tiền mặt.
- Lương quản lý: Chủ quán đặt lương tháng từng quản lý (mặc định 12.000.000), chốt kỳ lương quản lý, có thưởng +500.000 cho người đầu và trừ 200.000 người thứ hai.

## Ai làm được gì (vì sao script dùng nhiều tài khoản)

| Việc | Tài khoản |
|---|---|
| Chốt kỳ lương nhân viên, thêm điều chỉnh, nghỉ phép, ghi nhận trả | **Quản lý chi nhánh** (Chủ quán bị chặn: `payroll.manager_pays_staff`) |
| Đặt quy tắc lương, lương quản lý, chốt + trả lương quản lý | **Chủ quán** |
| Xem phiếu lương | Nhân viên / quản lý của kỳ đó |

Tài khoản quản lý được tìm từ danh sách người dùng (role BranchManager) và đăng nhập bằng mật khẩu `Demo@12345`. Chi nhánh nào không có quản lý đăng nhập được thì script bỏ qua phần chốt, chốt tay trên giao diện.

## Checklist test

1. Quản lý → Bảng lương → tháng 8: thấy full-time có lương cơ bản, bảo hiểm, phụ cấp, nghỉ phép; part-time có giờ tăng ca; thưởng/phạt/ứng lương hiện đúng cột.
2. Ghi nhận đã trả: chuyển khoản (bắt buộc mã giao dịch, người chưa có tài khoản không chọn được), tiền mặt cho người còn lại. Sau khi có người đã trả thì nút "Mở lại kỳ" bị khoá.
3. Chủ quán → Lương quản lý: tháng 8, 9 đã chốt; ghi nhận chuyển khoản; mở lại kỳ (khi chưa trả) và chốt lại.
4. Nhân viên → Phiếu lương: thấy kỳ, trạng thái đã nhận, mã giao dịch.

## Lưu ý khi dùng chung

- Dữ liệu chấm công mẫu ghi thẳng vào DB (API không cho xếp ca/chấm công ngày đã qua), có ghi chú `seed-payroll` để xoá lại được.
- Không dùng cho Railway/production. Chỉ chạy trên local.
- Không commit `docker-compose.yml` bản sửa local (bật `CashierShifts`, chấm công 10 giây).
- Chủ nhật hay ngày lễ: hệ thống chỉ phân biệt Chủ nhật, chưa có lịch ngày lễ.
