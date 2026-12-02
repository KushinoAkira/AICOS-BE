"""Deterministic guest-chat flows (price extremes, OOS, compare, combo, order draft, toppings).

Kept out of barista.py so constraint/template logic stays readable. Always grounded on the
active Catalog — never invent items.
"""
from __future__ import annotations

import re
from typing import Any

from common.item import Item

# Lazy-import barista helpers inside functions to avoid circular import with barista.reply.

_PRICE_MAX = re.compile(
    r"mắc nhất|đắt nhất|giá (cao|đắt|mắc) nhất|cao giá nhất|most expensive|"
    r"(món|đồ uống).{0,16}(mắc|đắt) nhất",
    re.I,
)
_PRICE_MIN = re.compile(
    r"rẻ nhất|giá (rẻ|thấp) nhất|cheapest|(món|đồ uống).{0,16}rẻ nhất",
    re.I,
)
_COMPARE = re.compile(r"so sánh|khác gì|khác nhau|vs\b|versus|hay hơn|nên chọn", re.I)
_OOS_ASK = re.compile(
    r"có\s+([^.?!]{2,40}?)\s+không|còn\s+([^.?!]{2,40}?)\s+không|bán\s+([^.?!]{2,40}?)\s+không",
    re.I,
)
_BESTSELLER = re.compile(r"bán chạy|best[- ]?seller|bestseller|nhiều người gọi|phổ biến nhất|hot nhất", re.I)
_TOPPING_ASK = re.compile(r"topping|trân châu|thạch|pudding|kem (sữa|cheese)|thêm shot|option|tuỳ chọn|tùy chọn", re.I)
_ORDER_QTY = re.compile(r"(\d+)\s*(ly|phần|cái|suất)", re.I)
_SIZE = re.compile(r"\bsize\s*([sml])\b|\b([sml])\b(?=\s*(?:ít|nhiều|đá|đường|topping|,|$))", re.I)
_SUGAR = re.compile(r"(0|30|50|70|100)\s*%\s*đường|đường\s*(0|30|50|70|100)\s*%|ít đường|không đường|nhiều đường", re.I)
_ICE = re.compile(r"ít đá|nhiều đá|không đá|đá riêng|đá vừa", re.I)
_COMBO = re.compile(r"combo|cà phê\s*\+\s*bánh|cafe\s*\+\s*bánh|uống\s*\+\s*ăn|cà phê.{0,12}bánh|bánh.{0,12}cà phê", re.I)


def wants_price_max(q: str) -> bool:
    return bool(_PRICE_MAX.search(q))


def wants_price_min(q: str) -> bool:
    return bool(_PRICE_MIN.search(q))


def wants_compare(q: str) -> bool:
    return bool(_COMPARE.search(q))


def wants_bestseller(q: str) -> bool:
    return bool(_BESTSELLER.search(q))


def wants_topping_info(q: str) -> bool:
    return bool(_TOPPING_ASK.search(q))


def wants_combo(q: str) -> bool:
    return bool(_COMBO.search(q))


def price_extreme_reply(items: list[Item], *, want_max: bool) -> dict[str, Any] | None:
    priced = [it for it in items if it.price > 0]
    if not priced:
        return None
    ranked = sorted(priced, key=lambda it: it.price, reverse=want_max)
    edge = ranked[0].price
    picks = [it for it in ranked if it.price == edge][:3]
    label = "giá cao nhất" if want_max else "giá thấp nhất"
    top = picks[0]
    desc = (top.description or "").strip().rstrip(".")
    reason = "Giá cao nhất trên menu chi nhánh này" if want_max else "Giá thấp nhất trên menu chi nhánh này"
    sug = [{"productId": it.id, "name": it.name, "price": it.price, "reason": reason} for it in picks]
    price = f"{top.price:,}".replace(",", ".") + "đ"
    reply = f"Theo menu chi nhánh này, món {label} là {top.name} ({price})" + (f": {desc}." if desc else ".")
    return {"reply": reply, "suggestions": sug}


def oos_missing_name(q: str, items: list[Item]) -> str | None:
    """If guest asks 'có X không?' and X is not on the menu, return the missing name."""
    m = _OOS_ASK.search(q)
    if not m:
        return None
    raw = (m.group(1) or m.group(2) or m.group(3) or "").strip(" ?!.")
    raw = re.sub(r"^(món|đồ uống|ly)\s+", "", raw, flags=re.I).strip()
    if len(raw) < 2:
        return None
    # Skip generic asks already handled elsewhere.
    if re.search(r"^(gì|món nào|đồ gì|gì ngon|chay|vegan)", raw, re.I):
        return None
    low = raw.lower()
    if any(low in it.name.lower() or it.name.lower() in low for it in items):
        return None
    tokens = [t for t in re.split(r"\s+", low) if len(t) > 1]
    generic = {"trà", "tra", "cà", "phê", "ca", "phe", "bánh", "banh", "nước", "nuoc", "đồ", "uống", "món", "ly"}
    specific = [t for t in tokens if t not in generic]
    # "trà sen" → need "sen" on an item; bare "trà" matching Trà đào must not cancel OOS.
    if specific and any(all(t in it.name.lower() for t in specific) for it in items):
        return None
    if not specific and any(low in it.name.lower() for it in items):
        return None
    if not specific:
        return None
    return raw


def oos_reply(missing: str, items: list[Item], family_hint: str | None = None) -> dict[str, Any]:
    from rag.barista import is_coffee_drink, is_food_side

    # Near alternatives: same category keywords.
    alts: list[Item] = []
    if re.search(r"trà|tra ", missing, re.I):
        alts = [it for it in items if re.search(r"trà|tra |matcha", f"{it.name} {it.category}", re.I)][:3]
    elif re.search(r"cà phê|ca phe|cafe", missing, re.I):
        alts = [it for it in items if is_coffee_drink(it)][:3]
    elif re.search(r"bánh|banh", missing, re.I):
        alts = [it for it in items if is_food_side(it)][:3]
    if not alts:
        alts = sorted(items, key=lambda it: it.price)[:3]
    sug = [
        {"productId": it.id, "name": it.name, "price": it.price, "reason": "Gợi ý thay thế trên menu chi nhánh này"}
        for it in alts
    ]
    names = ", ".join(f"{s['name']} ({s['price']:,}đ)".replace(",", ".") for s in sug)
    reply = (
        f"Menu chi nhánh này hiện không có «{missing}». "
        + (f"Gợi ý thay thế trên menu: {names}." if names else "Bạn hỏi nhân viên nếu muốn đặt món khác nhé.")
    )
    return {"reply": reply, "suggestions": sug}


def compare_reply(q: str, items: list[Item]) -> dict[str, Any] | None:
    from rag.barista import find_mentioned

    if not wants_compare(q):
        return None
    mentioned = find_mentioned(q, items)
    if len(mentioned) < 2:
        # Try splitting on vs / và / với
        parts = re.split(r"\s+(?:vs|versus|và|với|hay)\s+", q, flags=re.I)
        found: list[Item] = []
        for part in parts:
            hits = find_mentioned(part, items)
            for h in hits:
                if h.id not in {f.id for f in found}:
                    found.append(h)
        mentioned = found
    if len(mentioned) < 2:
        return None
    a, b = mentioned[0], mentioned[1]
    def line(it: Item) -> str:
        bits = [f"{it.name} ({it.price:,}đ)".replace(",", ".")]
        if it.description:
            bits.append(it.description.strip().rstrip("."))
        traits = []
        if it.dairy:
            traits.append("có sữa")
        if it.caffeine:
            traits.append("có caffeine")
        if it.cold and not it.hot:
            traits.append("uống lạnh")
        if it.hot and not it.cold:
            traits.append("uống nóng")
        if traits:
            bits.append(" · ".join(traits))
        return " — ".join(bits)
    reply = f"So sánh trên menu chi nhánh này:\n• {line(a)}\n• {line(b)}"
    sug = [
        {"productId": a.id, "name": a.name, "price": a.price, "reason": "Món bạn đang so sánh"},
        {"productId": b.id, "name": b.name, "price": b.price, "reason": "Món bạn đang so sánh"},
    ]
    return {"reply": reply, "suggestions": sug}


def combo_reply(items: list[Item], c: dict[str, Any]) -> dict[str, Any] | None:
    from rag.barista import is_coffee_drink, is_food_side, side_reason

    drinks = [it for it in items if is_coffee_drink(it)]
    sides = [it for it in items if is_food_side(it)]
    if not drinks or not sides:
        return None
    # Prefer soft coffee + pastry.
    drink = next((d for d in drinks if d.dairy), drinks[0])
    side = next((s for s in sides if re.search(r"croissant|bơ|pate|tiramisu", s.name, re.I)), sides[0])
    sug = [
        {"productId": drink.id, "name": drink.name, "price": drink.price, "reason": "Ly uống trong combo"},
        {"productId": side.id, "name": side.name, "price": side.price, "reason": side_reason(side)},
    ]
    total = drink.price + side.price
    reply = (
        f"Combo gợi ý trên menu chi nhánh này: {drink.name} ({drink.price:,}đ) kèm {side.name} ({side.price:,}đ) "
        f"— khoảng {total:,}đ trước topping.".replace(",", ".")
    )
    return {"reply": reply, "suggestions": sug}


def bestseller_reply(items: list[Item], history: list[str] | None = None) -> dict[str, Any]:
    from rag.barista import is_coffee_drink

    tagged = [it for it in items if any("bán chạy" in t.lower() for t in it.tags)]
    # Fall back to history frequency then mid-price coffee.
    if not tagged and history:
        from collections import Counter
        cnt = Counter(history)
        by_id = {it.id: it for it in items}
        tagged = [by_id[i] for i, _ in cnt.most_common(3) if i in by_id]
    if not tagged:
        tagged = sorted([it for it in items if is_coffee_drink(it)], key=lambda it: it.price)[:3] or items[:3]
    sug = [
        {
            "productId": it.id,
            "name": it.name,
            "price": it.price,
            "reason": "Hay được gọi / gắn nhãn bán chạy trên menu" if any("bán chạy" in t.lower() for t in it.tags) else "Gợi ý phổ biến trên menu chi nhánh này",
        }
        for it in tagged[:3]
    ]
    names = ", ".join(f"{s['name']} ({s['price']:,}đ)".replace(",", ".") for s in sug)
    reply = (
        f"Mình chưa có bảng xếp hạng doanh số realtime tại chi nhánh này. "
        f"Các món hay được gắn «bán chạy» / phổ biến trên menu: {names}."
    )
    return {"reply": reply, "suggestions": sug}


def topping_reply(q: str, items: list[Item]) -> dict[str, Any] | None:
    from rag.barista import find_mentioned

    if not wants_topping_info(q):
        return None
    mentioned = find_mentioned(q, items)
    target = mentioned[0] if mentioned else None
    if not target:
        return None
    groups = list(getattr(target, "option_groups", ()) or ())
    if not groups:
        # Fall back to catalog-level message.
        reply = (
            f"{target.name} ({target.price:,}đ): {(target.description or '').strip().rstrip('.')}. "
            f"Chi nhánh này chưa khai báo topping/tuỳ chọn chi tiết cho món trên hệ thống — bạn xem thêm khi thêm vào giỏ hoặc hỏi nhân viên."
        ).replace(",", ".")
        return {
            "reply": reply,
            "suggestions": [
                {"productId": target.id, "name": target.name, "price": target.price, "reason": "Món bạn hỏi topping"}
            ],
        }
    parts: list[str] = []
    for g in groups:
        name = str(g.get("name") or g.get("kind") or "Tuỳ chọn")
        opts = g.get("options") or []
        opt_txt = ", ".join(
            f"{o.get('name')}" + (f" (+{int(float(o.get('priceDelta') or 0)):,}đ)".replace(",", ".") if float(o.get("priceDelta") or 0) else "")
            for o in opts
        )
        parts.append(f"{name}: {opt_txt}" if opt_txt else name)
    body = "; ".join(parts)
    reply = f"{target.name} ({target.price:,}đ) — tuỳ chọn đang bán: {body}.".replace(",", ".")
    return {
        "reply": reply,
        "suggestions": [
            {"productId": target.id, "name": target.name, "price": target.price, "reason": "Món bạn hỏi topping / tuỳ chọn"}
        ],
    }


def parse_order_draft(q: str, items: list[Item]) -> dict[str, Any] | None:
    """Build a cart draft when guest specifies qty + drink (+ optional size/sugar/ice/topping)."""
    from rag.barista import find_mentioned, is_food_side

    mentioned = find_mentioned(q, items)
    qty_m = _ORDER_QTY.search(q)
    has_struct_mods = bool(_SIZE.search(q) or _SUGAR.search(q) or _ICE.search(q))
    orderish = bool(
        qty_m
        or has_struct_mods
        or re.search(r"cho\s+\d|\d+\s*ly|cho\s+(mình|tôi|em)\s+\d|gọi\s+\d|đặt\s+\d|lấy\s+\d", q, re.I)
    )
    # "Matcha latte topping gì?" is a FAQ, not an order draft.
    if not mentioned or not orderish:
        return None
    if re.search(r"topping gì|gì được|có topping|tuỳ chọn gì|tùy chọn gì", q, re.I) and not (qty_m or has_struct_mods):
        return None

    drink = next((it for it in mentioned if not is_food_side(it)), mentioned[0])
    qty = int(qty_m.group(1)) if qty_m else 1
    size_m = _SIZE.search(q)
    size = (size_m.group(1) or size_m.group(2) or "").upper() if size_m else None
    sugar = None
    sm = _SUGAR.search(q)
    if sm:
        raw = sm.group(0).lower()
        if "không đường" in raw or re.search(r"\b0\s*%", raw):
            sugar = "0%"
        elif "ít đường" in raw:
            sugar = "30%"
        elif "nhiều đường" in raw or "100" in raw:
            sugar = "100%"
        else:
            pct = next((g for g in sm.groups() if g and g.isdigit()), None)
            sugar = f"{pct}%" if pct else "50%"
    ice = None
    im = _ICE.search(q)
    if im:
        raw = im.group(0).lower()
        if "không đá" in raw:
            ice = "Không đá"
        elif "ít đá" in raw:
            ice = "Ít đá"
        elif "nhiều đá" in raw:
            ice = "Nhiều đá"
        else:
            ice = "Vừa"
    toppings: list[str] = []
    for label, pat in (
        ("Trân châu", r"trân châu"),
        ("Trân châu trắng", r"trân châu trắng"),
        ("Thạch trái cây", r"thạch trái cây"),
        ("Kem sữa", r"kem sữa"),
        ("Pudding trứng", r"pudding"),
        ("Thêm shot espresso", r"thêm shot|shot espresso"),
    ):
        if re.search(pat, q, re.I):
            toppings.append(label)

    # Match options against product option_groups when present.
    groups = list(getattr(drink, "option_groups", ()) or ())
    selected: list[dict[str, Any]] = []
    for g in groups:
        gname = str(g.get("name") or "")
        kind = str(g.get("kind") or "").lower()
        opts = g.get("options") or []
        pick = None
        if kind == "size" or "size" in gname.lower():
            if size:
                pick = next((o for o in opts if str(o.get("name", "")).upper().startswith(size)), None)
        elif kind == "sugar" or "đường" in gname.lower():
            if sugar:
                pick = next((o for o in opts if sugar.replace("%", "") in str(o.get("name", "")).replace("%", "")), None)
        elif kind == "ice" or gname.lower() in ("đá", "da"):
            if ice:
                pick = next((o for o in opts if ice.lower() in str(o.get("name", "")).lower() or str(o.get("name", "")).lower() in ice.lower()), None)
        elif kind == "topping":
            for t in toppings:
                hit = next((o for o in opts if t.lower() in str(o.get("name", "")).lower()), None)
                if hit:
                    selected.append({"group": gname, "name": hit.get("name"), "priceDelta": int(float(hit.get("priceDelta") or 0))})
            continue
        if pick:
            selected.append({"group": gname, "name": pick.get("name"), "priceDelta": int(float(pick.get("priceDelta") or 0))})

    # Fallback when option_groups missing / unmatched — still keep structured note for FE cart.
    if size and not any("size" in str(s.get("group", "")).lower() for s in selected):
        selected.append({"group": "Size", "name": size, "priceDelta": 0})
    if sugar and not any("đường" in str(s.get("group", "")).lower() or "sugar" in str(s.get("group", "")).lower() for s in selected):
        selected.append({"group": "Đường", "name": sugar, "priceDelta": 0})
    if ice and not any("đá" in str(s.get("group", "")).lower() or "ice" in str(s.get("group", "")).lower() for s in selected):
        selected.append({"group": "Đá", "name": ice, "priceDelta": 0})
    for t in toppings:
        if not any(t.lower() in str(s.get("name", "")).lower() for s in selected):
            selected.append({"group": "Topping", "name": t, "priceDelta": 0})

    mods_txt = []
    if size:
        mods_txt.append(f"size {size}")
    if sugar:
        mods_txt.append(f"đường {sugar}")
    if ice:
        mods_txt.append(ice.lower())
    mods_txt.extend(toppings)
    extras = ", ".join(mods_txt) if mods_txt else "tuỳ chọn mặc định"
    unit = drink.price + sum(s.get("priceDelta", 0) for s in selected)
    draft = {
        "productId": drink.id,
        "name": drink.name,
        "quantity": qty,
        "unitPrice": drink.price,
        "estimatedLineTotal": unit * qty,
        "options": selected,
        "note": extras,
    }
    reply = (
        f"Mình hiểu bạn muốn {qty} × {drink.name} ({extras}). "
        f"Ước tính ~{unit * qty:,}đ (chưa gồm khuyến mãi). "
        f"Bấm «Thêm vào giỏ» trên gợi ý hoặc chỉnh lại size/đá/đường trong giỏ nhé."
    ).replace(",", ".")
    sug = [
        {
            "productId": drink.id,
            "name": drink.name,
            "price": drink.price,
            "reason": f"Nháp đơn: {qty} ly · {extras}",
        }
    ]
    return {"reply": reply, "suggestions": sug, "orderDraft": draft}


def handoff_reply() -> dict[str, Any]:
    return {
        "reply": (
            "Mình chưa chuyển được chat trực tiếp tới nhân viên trong phiên bản này. "
            "Bạn vui lòng gọi nhân viên tại quầy / bấm chuông bàn, hoặc hỏi tiếp mình về món trên menu nhé."
        ),
        "suggestions": [],
        "handoff": False,
        "action": "ask_staff_in_person",
    }
