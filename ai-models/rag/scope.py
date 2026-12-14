"""Scope guard for the Smart Barista: detect questions the shop assistant is not meant to answer
(politics, homework, code, crypto, ...) and answer them politely with the shop's real best sellers.

Pure functions only (no model / network), so they are cheap to unit-test."""
from __future__ import annotations

import re
from collections import Counter
from typing import Any, Iterable

from common.item import Item

# Anything about the shop, its menu, ordering, loyalty or support counts as in scope.
_DOMAIN = re.compile(
    r"menu|thực đơn|thuc don|món|mon (ăn|uống)|đồ (uống|ăn)|do (uong|an)|thức (uống|ăn)|"
    r"cà phê|ca phe|cafe|coffee|trà|tra (sữa|dao|đào)|sữa|matcha|latte|cappuccino|espresso|americano|bạc xỉu|bac xiu|"
    r"cold brew|sinh tố|nước (ép|ngọt)|soda|bánh|banh|croissant|tiramisu|snack|ăn (vặt|kèm|sáng|chay)|combo|"
    r"topping|trân châu|size\b|\bly\b|ngọt|đắng|đá\b|caffeine|cafein|dị ứng|lactose|gluten|vegan|chay|calo|"
    r"đặt (món|hàng|bàn|đơn)|đơn (hàng|mang đi)|order|thanh toán|hủy đơn|hoàn tiền|hóa đơn|"
    r"điểm thưởng|tích điểm|voucher|khuyến mãi|ưu đãi|giảm giá|mã giảm|thành viên|"
    r"chi nhánh|quán|cửa hàng|mở cửa|đóng cửa|giờ (mở|làm)|địa chỉ|wifi|đậu xe|để xe|"
    r"nhân viên|quản lý|khiếu nại|hỗ trợ|gợi ý|đề xuất|tư vấn|uống gì|ăn gì|bán chạy|giá (món|ly|tiền)",
    re.I,
)
# Clear topics a coffee-shop assistant does not cover.
_OFF_TOPIC = re.compile(
    r"chính trị|bầu cử|tổng thống|thủ tướng|đảng|chiến tranh|"
    r"bóng đá|world cup|premier league|tỷ số|kết quả (trận|xổ số)|xổ số|"
    r"bitcoin|crypto|tiền ảo|chứng khoán|cổ phiếu|forex|vàng (sjc|hôm nay)|tỷ giá|giá vàng|"
    r"giải (giúp )?(bài|toán|phương trình)|bài tập|đạo hàm|tích phân|phương trình|"
    r"viết (code|chương trình|hàm|thơ|văn|bài luận|email|thư)|lập trình|python|javascript|java\b|sql\b|bug\b|debug|"
    r"dịch (giúp |sang |câu |đoạn )|translate|"
    r"thời tiết|dự báo|tử vi|bói|cung hoàng đạo|horoscope|"
    r"tình yêu|người yêu|chia tay|crush|"
    r"bệnh|thuốc|triệu chứng|chẩn đoán|kê đơn|"
    r"phim|ca sĩ|ngôi sao|showbiz|tin tức|thủ đô|dân số|lịch sử|địa lý|"
    r"hack|mật khẩu của|chatgpt|openai|gemini|claude|llm\b|"
    r"capital of|who (is|was)|what is the|how to (code|write|make money)",
    re.I,
)

NO_SALES_DATA_HINT = "món nổi bật của quán"


def _fmt_price(price: int) -> str:
    return f"{price:,}đ".replace(",", ".")


def mentions_menu_item(text: str, items: Iterable[Item]) -> bool:
    low = text.lower()
    return any(it.name.lower() in low for it in items)


def is_off_topic(text: str, items: Iterable[Item], intent: str, conf: float) -> bool:
    """True when the message has nothing to do with the shop.

    A shop keyword or a menu item name always keeps a message in scope. Without one, the message is off topic when it hits a
    known off-topic subject, or when the intent model is unsure of it (and it is not plain small talk like "xin chào")."""
    if _DOMAIN.search(text) or mentions_menu_item(text, items):
        return False
    if _OFF_TOPIC.search(text):
        return True
    return intent != "smalltalk" and conf < 0.45


def pick_best_sellers(
    items: list[Item],
    best_sellers: list[dict[str, Any]] | None = None,
    history: list[str] | None = None,
    limit: int = 3,
) -> tuple[list[Item], str]:
    """Best sellers of THIS branch menu, with the source of the ranking:
    'sales' = real order totals sent by the backend, 'tag' = menu items labelled "bán chạy", 'history' = the guest's own orders, '' = none."""
    by_id = {it.id: it for it in items}
    by_name = {it.name.lower(): it for it in items}
    ranked: list[Item] = []
    for row in sorted(best_sellers or [], key=lambda r: -int(r.get("quantity") or 0)):
        it = by_id.get(str(row.get("productId") or "")) or by_name.get(str(row.get("name") or "").lower())
        if it and it not in ranked:
            ranked.append(it)
    if ranked:
        return ranked[:limit], "sales"
    tagged = [it for it in items if any("bán chạy" in t.lower() for t in it.tags)]
    if tagged:
        return tagged[:limit], "tag"
    if history:
        return [by_id[i] for i, _ in Counter(history).most_common(limit) if i in by_id], "history"
    return [], ""


def out_of_scope_reply(
    shop_name: str | None,
    items: list[Item],
    best_sellers: list[dict[str, Any]] | None = None,
    history: list[str] | None = None,
) -> dict[str, Any]:
    where = shop_name or "quán"
    picks, source = pick_best_sellers(items, best_sellers, history)
    head = f"Câu hỏi của bạn nằm ngoài phạm vi hỗ trợ của mình (mình chỉ tư vấn về menu, đặt món, ưu đãi và thông tin của {where})"
    if not picks:
        return {"reply": head + ". Bạn có thể hỏi mình về món, giá hoặc nhờ mình gợi ý đồ uống nhé.", "suggestions": []}
    names = ", ".join(f"{it.name} ({_fmt_price(it.price)})" for it in picks)
    label = "các món được nhiều người mua tại quán" if source == "sales" else "các món nổi bật tại quán"
    reason = "Được nhiều người mua tại quán" if source == "sales" else "Món nổi bật trên menu chi nhánh này"
    reply = f"{head}, nhưng bạn có thể tham khảo {label}: {names}. Bạn muốn mình giới thiệu kỹ hơn món nào không?"
    sug = [{"productId": it.id, "name": it.name, "price": it.price, "reason": reason} for it in picks]
    return {"reply": reply, "suggestions": sug}
