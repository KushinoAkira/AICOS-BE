from feedback.rules_analyzer import RulesFeedbackAnalyzer


def test_rules_analyzer_empty_batch_returns_empty_list():
    assert RulesFeedbackAnalyzer().analyze([]) == []


def test_rules_analyzer_preserves_input_and_returns_repeatable_neutral_result():
    texts = ["Xin chào, tôi ghé quán hôm nay"]
    original = list(texts)
    analyzer = RulesFeedbackAnalyzer()

    first = analyzer.analyze(texts)
    second = analyzer.analyze(texts)

    assert texts == original
    assert first == second
    assert first[0]["sentiment"] == "NEUTRAL"


def test_rules_marks_slow_service_negative():
    out = RulesFeedbackAnalyzer().analyze(["Nhân viên thái độ khó chịu, chờ gần 30 phút mới có nước"])[0]
    assert out["sentiment"] == "NEGATIVE"
    assert "service" in out["aspects"] or "speed" in out["aspects"]


def test_rules_marks_tasty_drink_positive():
    out = RulesFeedbackAnalyzer().analyze(["Cà phê sữa rất ngon, vị đậm đà, sẽ quay lại"])[0]
    assert out["sentiment"] == "POSITIVE"
    assert "drink" in out["aspects"]


def test_rules_price_aspect():
    out = RulesFeedbackAnalyzer().analyze(["Giá quá đắt so với chất lượng"])[0]
    assert "price" in out["aspects"]
    assert out["sentiment"] == "NEGATIVE"
