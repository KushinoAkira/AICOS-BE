"""Out-of-scope questions get a polite refusal plus the shop's best sellers (no model weights, no network)."""
import asyncio

from common.catalogs import CAPHENHA_Q1
from rag.guest_flows import bestseller_reply
from rag.llm import LlmChain
from rag.scope import is_off_topic, out_of_scope_reply, pick_best_sellers

ITEMS = list(CAPHENHA_Q1)


def test_off_topic_questions_are_detected():
    for q in ["giá bitcoin hôm nay bao nhiêu", "giải giúp mình bài toán đạo hàm", "ai vô địch world cup 2022",
              "viết code python đảo ngược chuỗi", "dự báo thời tiết ngày mai", "hôm nay giá vàng sjc thế nào"]:
        assert is_off_topic(q, ITEMS, "menu_info", 0.9), q


def test_shop_questions_stay_in_scope():
    for q in ["Latte giá bao nhiêu", "quán mở cửa lúc mấy giờ", "gợi ý món ít ngọt", "mình có bao nhiêu điểm",
              "trời nóng uống gì", "cho mình gặp nhân viên", "mình dị ứng sữa"]:
        assert not is_off_topic(q, ITEMS, "recommend", 0.9), q


def test_smalltalk_is_not_off_topic():
    assert not is_off_topic("xin chào", ITEMS, "smalltalk", 0.8)
    assert not is_off_topic("cảm ơn bạn", ITEMS, "smalltalk", 0.3)


def test_unsure_intent_without_shop_words_is_off_topic():
    assert is_off_topic("asdf qwer zxcv", ITEMS, "menu_info", 0.2)


def test_best_sellers_prefer_real_sales_over_tags():
    by_name = {it.name: it for it in ITEMS}
    a, b = ITEMS[0], ITEMS[1]
    picks, source = pick_best_sellers(ITEMS, [{"productId": a.id, "quantity": 5}, {"productId": b.id, "quantity": 50}, {"productId": "nope", "quantity": 99}])
    assert source == "sales" and [p.id for p in picks] == [b.id, a.id]
    picks, source = pick_best_sellers(ITEMS, None)
    assert source == "tag" and picks and all(any("bán chạy" in t for t in p.tags) for p in picks)
    assert by_name  # sample menu is not empty


def test_out_of_scope_reply_names_real_best_sellers():
    top = ITEMS[2]
    out = out_of_scope_reply("Caphe Nha", ITEMS, [{"productId": top.id, "quantity": 30}])
    assert "ngoài phạm vi" in out["reply"] and "được nhiều người mua" in out["reply"] and top.name in out["reply"]
    assert out["suggestions"][0]["productId"] == top.id


def test_out_of_scope_reply_without_data_makes_no_sales_claim():
    out = out_of_scope_reply(None, [], None)
    assert "ngoài phạm vi" in out["reply"] and out["suggestions"] == [] and "nhiều người mua" not in out["reply"]


def test_bestseller_flow_uses_real_sales_when_given():
    top = ITEMS[3]
    out = bestseller_reply(ITEMS, None, [{"productId": top.id, "quantity": 9}])
    assert top.name in out["reply"] and "gần đây" in out["reply"]


def test_qwen_is_not_a_default_provider(monkeypatch):
    monkeypatch.setenv("OLLAMA_URL", "http://localhost:11434")
    for k in ("OLLAMA_MODEL", "GROQ_API_KEY", "GEMINI_API_KEY", "DEEPSEEK_API_KEY"):
        monkeypatch.delenv(k, raising=False)
    assert asyncio.run(LlmChain().complete([{"role": "user", "content": "hi"}])) is None
