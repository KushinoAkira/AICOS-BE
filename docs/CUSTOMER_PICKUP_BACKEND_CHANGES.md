# Customer đặt trước — Thay đổi Backend (idempotency, cổng giờ pha, thời hạn mã thanh toán)

Ngày: 2026-11-30. Nhánh: `feature/pickup-idempotency-kitchen-gate-20261130`, xếp trên `feature/pickup-slot-lock-20261130` (PR #57). Chính sách P1–P6 đã duyệt theo khuyến nghị. Liên quan: `docs/CUSTOMER_PICKUP_BACKEND_PROPOSAL.md` trong repo Mobile.

**Chưa áp dụng migration lên bất kỳ môi trường nào. Chưa deploy. Chưa động `aicos-main`.**

## 1. GAP-3 — Cùng khóa, khác nội dung (Ordering)

- `POST /api/v1/orders/pickup` tính SHA-256 của chi nhánh, giờ lấy (UTC), ghi chú, mã giảm giá và các dòng (món, số lượng, tùy chọn, ghi chú; thứ tự dòng/tùy chọn không ảnh hưởng) — `PickupRequestFingerprint`.
- Lưu ở cột mới `ordering.orders.idempotency_fingerprint varchar(64) NULL`.
- Gặp lại khóa: cùng mã → 200 và đơn cũ; khác mã → 409 `pickup.request_key_conflict`; đơn cũ không có mã (NULL) → giữ hành vi cũ. Hai yêu cầu cùng khóa tranh nhau: người thua đọc lại đơn của người thắng và trả như một lần gửi lại (voucher được hoàn nếu có).
- Mobile đã tự sinh khóa mới cho mỗi nội dung mới nên không cần sửa app.

## 2. GAP-6 — Đơn hẹn xa không vào hàng pha ngay (Kitchen)

- Ticket có thêm `kitchen.kitchen_tickets.release_at_utc timestamptz NULL` (+ chỉ mục có điều kiện). Khi tạo ticket của đơn mang về có giờ hẹn: `release_at = giờ hẹn − Kitchen:PickupLeadMinutes` (mặc định 10; 0 tắt; đã qua thì không giữ). Đơn tại bàn không bị ảnh hưởng.
- Khi ticket đang `Pending` và chưa tới `release_at`: không vào hàng chờ, không vào batch, không tạo sticker, không báo ticket mới (`KitchenTicket.IsHeld`).
- `PickupReleaseWorker` (20 giây/lần, `Kitchen:PickupReleaseEnabled`, mặc định bật) hiện ticket đã trả khi tới giờ và tạo sticker một lần; chạy lại không báo lặp. Thanh toán đến sau giờ release thì hiện ngay như trước.
- Ticket đã bắt đầu pha không bao giờ bị giữ lại.

## 3. GAP-5 — Mã thanh toán không sống lâu hơn thời gian giữ chỗ (Payment)

- `OrderInfo` mang thêm `PaymentDueAtUtc` (Ordering đã trả sẵn `paymentDueAtUtc`). Khi tạo giao dịch online cho đơn đặt trước: `expiresAt = min(chính sách hủy của brand, hạn giữ chỗ)`; hạn giữ chỗ đã qua thì không tạo mã, trả 422 `payment.order_hold_expired`. Đơn không có hạn giữ chỗ giữ nguyên thời hạn cũ.
- Tiền đến sau khi đơn bị hủy: Payment đã đánh dấu `PaidLate` và liệt kê ở đối soát (`ReconciliationEndpoints`); không tự hoàn, không cộng điểm, không hồi sinh đơn (P6). Chưa thêm luồng hoàn tiền.

## 4. SQL để xem trước (không chạy)

- `docs/proposals/pickup-preorder/01_ordering_idempotency_fingerprint.sql`: một `ALTER TABLE ... ADD` và dòng lịch sử migration, trong một transaction.
- `docs/proposals/pickup-preorder/02_kitchen_release_gate.sql`: một `ALTER TABLE ... ADD`, một `CREATE INDEX ... WHERE`, dòng lịch sử, trong một transaction.
- Chỉ thêm cột/chỉ mục, không xóa hay sửa dữ liệu; hoàn tác bằng `DROP INDEX`/`DROP COLUMN` (Down của migration).
- Triển khai thật theo mẫu đã dùng trước đó: sao lưu có SHA-256, thử khôi phục vào Postgres tạm, áp SQL trong một transaction, giữ container cũ để quay lại, `Database__MigrateOnStartup=false`. Mỗi bước cần bạn duyệt riêng.

## 5. Kiểm thử

| Nhóm | Kết quả |
|---|---|
| `PickupOrderTests` (+3 mới: khác slot, khác món/cùng món khác thứ tự, đơn cũ không có mã) + `PickupSlot*` | PASS (35) |
| `KitchenTests` (+3 mới: giữ rồi hiện đúng một lần, đơn sắp tới giờ và đơn chưa trả, trả sau giờ release) và Barista/CupServing/Admission | PASS |
| `PaymentOrderTests` (+2 mới: mã không sống lâu hơn hạn giữ chỗ và không tạo mã sau hạn; đơn không có hạn giữ nguyên) và toàn bộ Payment | PASS (171) |
| Toàn bộ `AICOS.Services.IntegrationTests` | 842 PASS / 69 SKIP / 0 FAIL |
| Hai instance tranh một slot, khóa advisory thật, hai request cùng khóa tranh nhau, migration và worker trên PostgreSQL thật | NOT RUN (test dùng InMemory; cần môi trường cô lập) |
| Webhook trùng/muộn với nhà cung cấp thật, bếp offline/recovery thật | NOT RUN |

## 6. Bàn giao cho Codex

```powershell
cd C:\Users\ASUS\AppData\Local\Temp\aicos-be-pickup-backend-20261130
git status --short
git add src/Services/Ordering src/Services/KitchenOperations src/Services/Payments tests/AICOS.Services.IntegrationTests docs/CUSTOMER_PICKUP_BACKEND_CHANGES.md docs/proposals/pickup-preorder
dotnet test tests/AICOS.Services.IntegrationTests
git status --short
```

Commit gợi ý: `feat(pickup): idempotency fingerprint, kitchen release gate, payment code capped to the hold`. Không `git add -A`, không push khi chưa được duyệt. PR nên đặt base là `feature/pickup-slot-lock-20261130` hoặc chờ PR #57 merge rồi rebase vào main.
