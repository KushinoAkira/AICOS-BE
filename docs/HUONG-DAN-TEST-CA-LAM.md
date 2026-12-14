# Hướng dẫn test Ca làm việc, Ca thay, Chấm công, Bảng lương (local)

Dữ liệu mẫu để cả nhóm test cùng một kịch bản. Chỉ dùng trên máy local, không chạy trên Railway.

## Chuẩn bị

1. BE đang chạy: `docker compose up -d`.
2. Đã chạy dữ liệu nền một lần: `powershell -ExecutionPolicy Bypass -File scripts\seed-demo.ps1`.
3. Bật luồng barista cho service `kitchen` nếu muốn dùng Hàng chờ pha chế: đặt `BaristaWorkflow__Enabled: "true"` trong `docker-compose.yml` (chỉ để chạy local, đừng đẩy lên Railway).

## Tạo dữ liệu

Chạy trong thư mục `AICOS-BE-main`:

```powershell
powershell -ExecutionPolicy Bypass -File scripts\seed-shift-test.ps1
```

Script chạy lại nhiều lần được, cái gì đã có thì bỏ qua. Nên chạy lại vào đầu mỗi ngày test để có ca cho hôm nay.

Script tạo:

- Hai tài khoản phụ: `barista2@demo.local` (Pha Che Demo 2, toàn thời gian) và `cashier2@demo.local` (Thu Ngan Demo 2, bán thời gian).
- Hồ sơ nhân viên cho 4 người: barista, barista2, cashier, cashier2.
- Mẫu ca: Ca Sang 06:30-12:00, Ca Chieu 12:00-17:30, Ca Toi 17:30-22:30 và **Ca Thu**.
  - Ca Thu bắt đầu 30 phút trước lúc chạy script và dài 4 giờ, để bấm **Vào ca** được ngay.
- Lịch xếp ca cho hôm nay và 3 ngày tới:

| Ngày | barista | cashier | barista2 | cashier2 |
|---|---|---|---|---|
| Hôm nay | Ca Thu | Ca Thu | Ca Toi | Ca Toi |
| 3 ngày tới | Ca Sang | Ca Chieu | Ca Chieu | Ca Sang |

## Tài khoản

Mật khẩu tất cả: `Demo@12345`

| Tài khoản | Vai trò |
|---|---|
| `owner@demo.local` | Chủ quán |
| `manager@demo.local` | Quản lý chi nhánh |
| `barista@demo.local`, `barista2@demo.local` | Pha chế |
| `cashier@demo.local`, `cashier2@demo.local` | Thu ngân |

## Kịch bản test

1. **Vào ca và kết thúc ca.** Đăng nhập `barista@demo.local`, vào **Ca làm việc**, bấm **Vào ca** ở Ca Thu, sau đó **Kết thúc ca**.
   - Các lần chấm công phải cách nhau ít nhất 5 phút.
   - Ca ngày khác hoặc ngoài khung giờ (15 phút trước giờ bắt đầu đến hết ca) thì nút Vào ca bị khóa.
2. **Báo bận và ca thay cùng vai trò.** Đăng nhập `barista@demo.local`, bấm **Báo bận** ở một ca ngày mai. Đăng nhập quản lý, vào **Ca thay**.
   - Danh sách người thay chỉ có Pha Che Demo 2.
   - Không có thu ngân, không có chính người báo bận.
   - Làm tương tự với `cashier@demo.local`, người thay chỉ có Thu Ngan Demo 2.
3. **Chấm công của quản lý.** Vào **Chấm công**: lọc theo ngày, duyệt, sửa giờ, ghi vắng.
   - Ca nào quên kết thúc thì bấm **Chốt giờ hết ca**.
4. **Bảng lương.** Vào **Bảng lương**, chọn tháng, mở chi tiết một nhân viên.
   - Thẻ **Cách tính lương** hiện công thức theo loại hợp đồng.
   - Barista2 là toàn thời gian (tính theo ngày công), các tài khoản còn lại là bán thời gian (tính theo giờ).
5. **Lịch làm việc.** Vào **Lịch làm việc**: xếp thêm người vào ca, bỏ người khỏi ca, tạo hoặc sửa ca mẫu.

## Dữ liệu lương nhiều tháng (tùy chọn)

```powershell
powershell -ExecutionPolicy Bypass -File scripts\seed-feedback-attendance-payroll.ps1
```

Script này tạo chấm công đã duyệt cho các tháng trước, chốt kỳ lương và đánh giá đơn hàng. Xem phần đầu file script để biết các tùy chọn (`-Months`, `-NoFinalize`, `-Undo`).

## Dọn dẹp

- Bỏ người khỏi ca: bấm dấu ✕ trong **Lịch làm việc** (không bỏ được ca đã vào ca hoặc đã duyệt chấm công).
- Ca mẫu không dùng nữa: bấm **Ngừng dùng**, sau đó **Xóa** ở mục "Ca mẫu đã ngừng dùng".

## Lưu ý

- Nếu script báo `403 Your account is not assigned to a branch`: tài khoản quản lý chưa gán chi nhánh. Script dùng tài khoản chủ quán nên không bị ảnh hưởng.
- Ca thay cùng vai trò là rule của BE (`replacement.role_mismatch`). Cần build lại service workforce: `docker compose up -d --build workforce`.
