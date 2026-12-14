# Gộp bàn thành một bill (TableMerge)

Ngày 14/12/2026. Chức năng này gộp hai phiên bàn đang mở thành MỘT bill: mọi đơn chưa thanh toán của bàn nguồn chuyển sang phiên và bàn đích, phiên nguồn đóng, bàn nguồn trống lại. Khác với "liên kết chỗ ngồi" (`TableSeatingLink`) chỉ gắn nhãn nhóm và giữ bill riêng.

## API (tiền tố `/api/v1/orders`, quyền Counter, đọc lại tài khoản hiện tại như liên kết chỗ ngồi)

| API | Việc |
| --- | --- |
| `GET /qr/sessions/{id}/merge?sourceSessionId=` | Xem trước: `eligible`, `reasons[]`, số đơn và tiền sẽ chuyển. Không đổi gì |
| `POST /qr/sessions/{id}/merge` | Gộp `sourceSessionId` vào phiên `{id}` (bàn giữ lại). Body: `sourceSessionId`, `expectedSourceTableId`, `expectedTargetTableId`; header `Idempotency-Key` 8–80 ký tự. 200 hoàn tất, 202 còn chờ báo bếp |

Phản hồi POST: `sessionId, tableId, tableCode` (bàn giữ lại), `sourceSessionId, sourceTableCode, orders, operationId, syncStatus` (`COMPLETED` hoặc `PENDING_SYNC`).

Lịch sử dùng lại `GET /qr/sessions/{id}/transfers` và `GET /qr/transfers`: dòng gộp có `kind: "MERGE"`, `mergedSessionId`, `sourceTableId` là bàn nguồn. Dòng chuyển bàn thường có `kind: "TRANSFER"`. `GET /orders/staff/capabilities` có thêm `tableMerge`.

## Quy tắc và mã từ chối (409 trừ khi ghi chú)

- `merge.same_table` / 400: cùng phiên hoặc cùng bàn.
- `qr.session_closed`: một trong hai phiên đã đóng.
- `merge.different_branch` (khác chi nhánh người dùng không có quyền trả 403).
- `billing.session_frozen`: một trong hai phiên đã chốt thu hoặc đã trả (đã có `session_checkouts`).
- `order.cancel_pending`: còn yêu cầu hủy chờ bếp.
- `table.transfer_pending`: còn chuyển/gộp trước đó chưa đồng bộ xong sang bếp.
- `table.transfer_paid`: có đơn của bàn nguồn đã trả, đã hoàn tất hoặc đã hoàn tiền.
- `order.cup_serving_required`: có đơn dùng quy trình phục vụ từng ly (CupV1).
- `merge.source_discount`: bàn nguồn đang có giảm giá tay phiên; gỡ trước khi gộp. Giảm giá tay của bàn giữ lại được giữ nguyên và bill báo cần xem lại do nội dung đổi.
- `table.merge_stale`: bàn của một trong hai phiên đã đổi so với lúc mở hộp thoại.
- `table.merge_key_conflict`: cùng `Idempotency-Key` nhưng yêu cầu khác.

## Cách hoạt động

1. Khóa tư vấn Postgres theo hai bàn (cùng khóa với tạo đơn, chuyển bàn, thu tiền; sắp theo thứ tự cố định).
2. Với mỗi đơn còn sống của phiên nguồn: gắn sang phiên đích, đổi bàn/số bàn sang bàn đích. Đơn đã hủy/không thực hiện ở lại phiên nguồn làm lịch sử.
3. Phiên nguồn rời nhóm chỗ ngồi (nhóm còn một bàn thì giải tán) rồi đóng với lý do `Staff`; bàn đích được cập nhật hoạt động.
4. Ghi một dòng vào sổ `table_transfer_operations` thuộc phiên đích với `version = max(phiên đích, phiên nguồn) + 1`, nhờ vậy bếp (chỉ nhận phiên bản lớn hơn) và các lần chuyển bàn sau luôn tăng đúng.
5. Sau commit: phát sự kiện đóng phiên, rồi gửi bếp qua cùng bộ gửi bền của chuyển bàn. Bếp tắt thì trả 202, nhân viên chuyển bàn khác bị chặn đến khi bếp nhận (worker thử lại mỗi 5 giây).

Không đổi lược đồ DB: không có migration. `TransferSnapshot` có thêm `MergedSessionId` (JSON, mặc định null, tương thích dòng cũ).

## Cờ cấu hình (mặc định tắt, tắt trả 503)

- `TableMerge__Enabled=true` và `TableTransfer__Enabled=true` (sổ + worker + khóa máy `TableTransfer__MachineKey` đã có).

Quay lại: đặt `TableMerge__Enabled=false`, tạo lại container Ordering. Các gộp đã làm vẫn giữ nguyên (đơn nằm ở phiên đích). Không có thao tác hoàn tác gộp.

## Chưa làm

- Hoàn tác gộp (tách lại hai bàn): dùng Tách bill cho việc chia tiền; không có API khôi phục phiên nguồn.
- Chưa chạy trên PostgreSQL/Gateway thật. Test hiện dùng HTTP TestServer với EF InMemory, bếp và Payments là bản trong tiến trình; khóa tư vấn và đua hai thu ngân chưa được thử trên Postgres.
- Gộp bàn có đơn đã trả của bàn nguồn bị từ chối, chưa có cách tách đơn trả sẵn.

Test: `AICOS.Services.IntegrationTests/TableMergeTests.cs`.

## Chuyển đơn sang bàn khác (move-orders)

Cùng cờ `TableMerge__Enabled`, không migration.

`POST /api/v1/orders/qr/sessions/{id}/move-orders` (header `Idempotency-Key` 8–80 ký tự). Body: `orderIds[]` (1–100), `expectedSourceTableId`, và đúng MỘT đích:
- bàn đang có khách: `targetSessionId` + `expectedTargetTableId`; hoặc
- bàn trống: `targetQrToken` (mở phiên mới ở bàn đó).

Phản hồi: `sourceSessionId, sourceTableCode, targetSessionId, tableId, tableCode, orders, openedTarget, operationId, syncStatus` (200 hoàn tất, 202 còn chờ báo bếp).

Quy tắc: chỉ chuyển nguyên đơn (một lượt gọi món), đơn giữ món, giá, phiếu bếp; chỉ đổi phiên (bill) và nhãn bàn. Bắt buộc còn lại ít nhất một đơn sống ở bàn nguồn (muốn chuyển hết thì dùng Chuyển bàn hoặc Gộp bàn). Mã từ chối (409): `move.all_orders`, `move.order_not_found`, `table.target_occupied`, `table.merge_stale`, `table.move_key_conflict` và các mã của gộp bàn (`billing.session_frozen`, `order.cancel_pending`, `table.transfer_pending`, `table.transfer_paid`, `order.cup_serving_required`, `merge.source_discount`, `merge.same_table`, `merge.different_branch`, `qr.session_closed`).

Báo bếp: dòng sổ `table_transfer_operations` thuộc phiên đích, `kind = MOVE_ORDERS`, `sourceSessionId`, `version = max(nguồn, đích) + 1`. Phiên mới ở bàn trống được lưu trước khi đơn chuyển sang (bộ chặn ghi bill đọc lại phiên đích).

Chưa làm: tách TỪNG MÓN trong một đơn (cần tạo đơn mới, giảm số lượng ở đơn cũ và sửa phiếu bếp); đơn đã trả, đang phục vụ từng ly.

## Tách món sang bàn khác (move-items)

Cùng cờ `TableMerge__Enabled`, không migration. Cần thêm `KitchenAdmission__CaptureEnabled=true` (nếu tắt, trả 409 `split.admission_off`, vì phiếu pha chế của đơn mới do outbox ghi nhận bền vững; đường sự kiện cũ sẽ làm bar pha lại ly đã giao).

`POST /api/v1/orders/qr/sessions/{id}/move-items` (header `Idempotency-Key` 8–80 ký tự). Body: `lines[] {itemId, quantity}` (1–100 dòng, mỗi món một lần, 1–99 ly), `expectedSourceTableId`, và đúng MỘT đích (`targetSessionId` + `expectedTargetTableId`, hoặc `targetQrToken` của bàn trống, mở phiên mới).

Phản hồi: `sourceSessionId, sourceTableCode, targetSessionId, tableId, tableCode, units, orders, openedTarget, operationId, syncStatus` (200 hoàn tất, 202 phiếu pha chế của đơn mới còn đang được ghi nhận).

Quy tắc:
- Chỉ tách món của đơn ĐÃ GIAO (`deliveredAtUtc` có giá trị), chưa thanh toán, chế độ cả đơn, không voucher/giảm giá tay trên đơn, không giảm giá phiên ở bàn nguồn.
- Đơn chỉ mất một phần dòng: tạo ĐƠN MỚI ở bàn đích (mã đơn mới) giữ giá, tuỳ chọn, ghi chú, trạng thái và giờ giao của đơn cũ; dòng giảm số lượng (không ghi là "huỷ"). Đơn mất toàn bộ ly: chính đơn đó chuyển sang bàn đích (như Chuyển đơn).
- Tổng tiền được bảo toàn: tiền rời bàn nguồn đúng bằng tiền sang bàn đích.
- Bắt buộc còn lại ít nhất một ly ở bàn nguồn (`move.all_orders`).
- Mã từ chối (409): `split.not_served`, `split.order_discount`, `split.admission_off`, `move.item_not_found`, `move.all_orders`, `table.merge_stale`, `table.move_key_conflict` và các mã của gộp bàn (`billing.session_frozen`, `order.cancel_pending`, `table.transfer_pending`, `table.transfer_paid`, `order.cup_serving_required`, `merge.source_discount`, `merge.same_table`, `merge.different_branch`, `qr.session_closed`, `table.target_occupied`).
- Sổ `table_transfer_operations`: `kind = MOVE_ITEMS`, thuộc phiên đích, chứa mã các đơn đến bàn đích; còn PENDING_SYNC cho tới khi Kitchen có phiếu của đơn mới.

Phiếu pha chế của đơn mới do `kitchen_admission_outbox` tạo, kèm `deliveredAtUtc` nên phiếu hoàn tất ngay, bar không pha lại.

Giới hạn đã biết:
- Phiếu pha chế của đơn gốc vẫn ghi đủ số ly ban đầu (lịch sử đã pha); thống kê số ly theo phiếu có thể đếm lặp các ly đã tách.
- Báo cáo doanh thu theo đơn đúng (tính theo tiền thu của từng đơn), nhưng "đơn đặt" ban đầu của đơn gốc giữ số tiền cũ và đơn mới chưa có sự kiện tạo đơn.
- Đơn chưa giao: chưa tách từng món (cần giữ phiếu bar và giảm ly an toàn, giống huỷ món); dùng Chuyển đơn để chuyển nguyên đơn.

Bật trên hệ thống thật (hiện Railway chưa bật, nên tách món trả `split.admission_off`): ở dịch vụ `order` đặt `KitchenAdmission__CaptureEnabled=true`, `KitchenAdmission__DispatcherEnabled=true`, `KitchenAdmission__MachineKey` (≥32 ký tự); ở dịch vụ `kitchen` đặt `KitchenAdmission__ReceiverEnabled=true` và cùng `KitchenAdmission__MachineKey`. Đây là đường ghi nhận phiếu pha chế bền vững có sẵn; bật nó đổi cách MỌI đơn mới vào bar (qua HTTP bền vững thay cho sự kiện), nên thử trên một chi nhánh trước. Hoàn tác: tắt các cờ rồi redeploy `order` và `kitchen`.
