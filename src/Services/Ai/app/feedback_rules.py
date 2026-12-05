"""Vietnamese feedback cue labeler used when ai-models has no PhoBERT ONNX."""
from __future__ import annotations

import re
import unicodedata
from typing import Iterable

ASPECTS = ["drink", "service", "price", "ambience", "speed"]
ASPECT_LABEL = {
    "drink": "Đồ uống",
    "service": "Phục vụ",
    "price": "Giá",
    "ambience": "Không gian",
    "speed": "Tốc độ",
}

_ASPECT_CUES: dict[str, tuple[tuple[str, ...], tuple[str, ...]]] = {
    "drink": (
        ("ngon", "thom", "dam da", "vua mieng", "chuan vi", "beo ngay", "tuyet", "xin", "ok mon", "dung vi", "do uong"),
        ("nhat", "dang gat", "chua", "loi", "mui la", "pha sai", "qua ngot", "qua dang", "khong ngon", "te"),
    ),
    "service": (
        ("than thien", "nhiet tinh", "lich su", "chu dao", "tan tinh", "de thuong", "vui ve", "phuc vu tot"),
        ("kho chiu", "coc loc", "thieu chuyen nghiep", "mac ke", "thai do", "cau kinh", "phuc vu kem", "phuc vu te"),
    ),
    "price": (
        ("hop ly", "dang tien", "gia mem", "re", "uu dai", "sinh vien"),
        ("dat", "gia cao", "hoi cao", "phu thu", "khong dang", "chay hang gia", "mac"),
    ),
    "ambience": (
        ("khong gian", "am cung", "sach se", "dep", "yen tinh", "view", "thoai mai", "mat me"),
        ("on ao", "ban", "chat choi", "nong buc", "ve sinh do", "nhieu ruoi", "nhac to"),
    ),
    "speed": (
        ("nhanh", "khong phai cho", "ra do nhanh", "cho chua"),
        ("cham", "cho lau", "doi lau", "lau moi", "qua cham", "cho mai", "hoi cham"),
    ),
}

_POS = ("tot", "hay", "tuyet", "hai long", "se quay lai", "recommend", "ung ho", "xin", "5 sao", "5*", "rat ok", "qua ok", "thich", "tuyet voi", "xuat sac")
_NEG = ("te", "do", "that vong", "khong hai long", "khong quay lai", "1 sao", "2 sao", "toi", "chem", "lua", "ao", "kem", "chan", "buc xuc", "tuc")
_TOPIC = {
    "drink": ("do uong", "ca phe", "tra ", "latte", "tra sua", "bac xiu"),
    "service": ("phuc vu", "nhan vien", "thu ngan", "barista"),
    "price": ("gia ", "gia.", "tien"),
    "ambience": ("quan ", "khong gian", "cho ngoi"),
    "speed": ("cho ", "doi ", "len mon", "ra mon"),
}


def _fold(text: str) -> str:
    s = text.lower().replace("đ", "d").replace("Đ", "d")
    s = "".join(c for c in unicodedata.normalize("NFD", s) if unicodedata.category(c) != "Mn")
    return re.sub(r"\s+", " ", s).strip()


def _hits(folded: str, cues: Iterable[str]) -> int:
    return sum(1 for c in cues if c in folded)


def analyze_texts(texts: list[str]) -> list[dict]:
    return [_one(t) for t in texts]


def _one(text: str) -> dict:
    folded = _fold(text or "")
    aspects: list[str] = []
    aspect_score = 0
    for aspect in ASPECTS:
        pos_cues, neg_cues = _ASPECT_CUES[aspect]
        p, n = _hits(folded, pos_cues), _hits(folded, neg_cues)
        if p or n:
            aspects.append(aspect)
            aspect_score += p - n
    for aspect, words in _TOPIC.items():
        if aspect not in aspects and any(w in folded for w in words):
            aspects.append(aspect)

    score = aspect_score + _hits(folded, _POS) - _hits(folded, _NEG)
    if score >= 1:
        sentiment, conf = "POSITIVE", min(0.55 + 0.08 * score, 0.85)
    elif score <= -1:
        sentiment, conf = "NEGATIVE", min(0.55 + 0.08 * abs(score), 0.85)
    else:
        sentiment, conf = "NEUTRAL", 0.5 if aspects or folded else 0.4

    return {
        "sentiment": sentiment,
        "confidence": round(float(conf), 3),
        "aspects": aspects,
        "aspectLabels": [ASPECT_LABEL[a] for a in aspects if a in ASPECT_LABEL],
    }
