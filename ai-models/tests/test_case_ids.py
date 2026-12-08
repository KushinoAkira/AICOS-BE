"""Approved Test Case IDs BE-AI-*. Oracle: current source behaviour."""
import numpy as np
import pytest

from common.catalogs import Catalog, seed_catalog
from feedback.rules_analyzer import RulesFeedbackAnalyzer
from rag.barista import Barista
from reco.predict import Recommender

CATALOG = seed_catalog("caphenha", "q1")
IDS = [i.id for i in CATALOG.items[:4]]
BY_ID = CATALOG.by_id
EMPTY = Catalog("unit", "none", "", ())


def trained(tmp_path, popularity=(0.4, 0.3, 0.2, 0.1)):
    path = tmp_path / "reco.npz"
    np.savez(path, ids=np.asarray(IDS), similarity=np.eye(4), popularity=np.asarray(popularity), item_factors=np.eye(4))
    return Recommender(path)


def untrained(tmp_path):
    return Recommender(tmp_path / "missing.npz")


def product_ids(rows):
    return [r["productId"] for r in rows]


def test_BE_AI_RECO_001(tmp_path):
    reco = trained(tmp_path)
    out = reco.recommend([IDS[0]], 5, exclude={IDS[1]}, allow=set(IDS[:3]), catalog=CATALOG)
    assert out == reco._from_matrix([IDS[0]], 5, {IDS[1]}, set(IDS[:3]), BY_ID)
    assert set(product_ids(out)) == {IDS[0], IDS[2]}


def test_BE_AI_RECO_002(tmp_path):
    reco = untrained(tmp_path)
    allow = set(IDS)
    out = reco.recommend([], 4, allow=allow, catalog=CATALOG)
    assert out == reco._from_catalog([], 4, set(), allow, BY_ID, CATALOG)
    assert set(product_ids(out)) == allow


def test_BE_AI_RECO_003(tmp_path):
    reco = untrained(tmp_path)
    assert reco.recommend(["nope"], 5, allow={"ghost"}, catalog=CATALOG) == []
    assert reco.recommend(["nope"], 5, catalog=EMPTY) == []


def test_BE_AI_RECO_004(tmp_path):
    reco = untrained(tmp_path)
    allow = set(IDS)
    assert len(reco.recommend([], 1, allow=allow, catalog=CATALOG)) == 1
    assert len(reco.recommend([], 4, allow=allow, catalog=CATALOG)) == 4
    assert len(reco.recommend([], 99, allow=allow, catalog=CATALOG)) == 4
    # k=0 is not special-cased by the source: the length check never matches, so every item comes back.
    assert len(reco.recommend([], 0, allow=allow, catalog=CATALOG)) == 4


def test_BE_AI_RECO_005(tmp_path):
    reco = trained(tmp_path)
    first = reco._from_matrix([IDS[2]], 4, {IDS[0]}, set(IDS), BY_ID)
    assert first == reco._from_matrix([IDS[2]], 4, {IDS[0]}, set(IDS), BY_ID)
    assert product_ids(first)[0] == IDS[2] and IDS[0] not in product_ids(first)


def test_BE_AI_RECO_006(tmp_path):
    reco = trained(tmp_path, popularity=(0.5, 0.5, 0.5, 0.5))
    out = reco._from_matrix([], 2, set(), set(IDS), BY_ID)
    assert len(out) == 2
    assert out[0]["score"] == out[1]["score"]
    assert product_ids(out) == [IDS[j] for j in np.argsort(-np.ones(4))[:2]]


def test_BE_AI_RECO_007(tmp_path):
    out = untrained(tmp_path)._from_catalog([], 4, set(), set(IDS), BY_ID, CATALOG)
    scores = [r["score"] for r in out]
    assert set(product_ids(out)) == set(IDS) and scores == sorted(scores, reverse=True)
    assert "bán chạy" in BY_ID[out[0]["productId"]].tags


def test_BE_AI_RECO_008(tmp_path):
    reco = untrained(tmp_path)
    assert reco._from_catalog([], 3, set(), set(), {}, None) == []
    assert len(reco._from_catalog(["unknown"], 3, set(), set(IDS), BY_ID, CATALOG)) == 3


def test_BE_AI_RECO_009(tmp_path):
    reco = untrained(tmp_path)
    assert len(reco._from_catalog([], 3, set(), set(IDS), BY_ID, CATALOG)) == 3
    assert len(reco._from_catalog([], 10, {IDS[0]}, set(IDS), BY_ID, CATALOG)) == 3


def test_BE_AI_FEEDBACK_001():
    assert RulesFeedbackAnalyzer().analyze([]) == []


def test_BE_AI_FEEDBACK_002():
    texts = ["Cà phê ngon", "Phục vụ chậm", "Cà phê ngon"]
    out = RulesFeedbackAnalyzer().analyze(texts)
    assert len(out) == 3 and out[0] == out[2]
    assert all(set(r) == {"sentiment", "confidence", "aspects"} for r in out)
    assert texts == ["Cà phê ngon", "Phục vụ chậm", "Cà phê ngon"]


def test_BE_AI_FEEDBACK_003():
    out = RulesFeedbackAnalyzer().analyze(["", "   ", "☕ 很好", "service chậm quá"])
    assert [r["confidence"] for r in out[:2]] == [0.4, 0.4]
    assert out[2] == {"sentiment": "NEUTRAL", "confidence": 0.5, "aspects": []}
    assert out[3]["sentiment"] == "NEGATIVE" and "speed" in out[3]["aspects"]


def test_BE_AI_FEEDBACK_004():
    analyzer = RulesFeedbackAnalyzer()
    one = analyzer._one("thích")
    assert (one["sentiment"], one["confidence"]) == ("POSITIVE", 0.63)
    many = analyzer._one("ngon thơm tuyệt vời, xuất sắc, hài lòng, sẽ quay lại, ủng hộ, 5 sao")
    assert (many["sentiment"], many["confidence"]) == ("POSITIVE", 0.85)
    tie = analyzer._one("ngon nhưng chậm")
    assert tie["sentiment"] == "NEUTRAL" and tie["aspects"] == ["drink", "speed"]


def test_BE_AI_FEEDBACK_005():
    analyzer = RulesFeedbackAnalyzer()
    first = analyzer._one("Nhân viên thân thiện")
    assert first == analyzer._one("Nhân viên thân thiện")
    assert set(first) == {"sentiment", "confidence", "aspects"}


class Stub:
    def __init__(self, proba, error=None):
        self.classes_ = np.asarray(["greet", "order"])
        self.proba, self.error = proba, error

    def predict_proba(self, texts):
        if self.error:
            raise self.error
        return np.asarray([self.proba])


def barista(stub):
    instance = Barista.__new__(Barista)
    instance.intent = stub
    return instance


def test_BE_AI_INTENT_001():
    assert barista(Stub([0.1, 0.9])).classify("cho một ly") == ("order", 0.9)


@pytest.mark.parametrize("proba", [[0.51, 0.49], [0.5, 0.5], [0.99, 0.01]])
def test_BE_AI_INTENT_002(proba):
    # classify applies no threshold of its own.
    assert barista(Stub(proba)).classify("x") == ("greet", max(proba))


def test_BE_AI_INTENT_003():
    assert barista(Stub([0.6, 0.4])).classify("") == ("greet", 0.6)
    assert barista(Stub([0.6, 0.4])).classify("☕ 很好") == ("greet", 0.6)
    with pytest.raises(RuntimeError):
        barista(Stub([0, 0], RuntimeError("model down"))).classify("x")
