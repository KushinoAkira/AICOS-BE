import numpy as np

from rag.barista import Barista


class StubIntent:
    classes_ = np.asarray(["order", "menu"])

    def predict_proba(self, rows):
        assert rows == ["synthetic question"]
        return np.asarray([[0.2, 0.8]])


def test_classify_returns_highest_probability_label_and_confidence():
    barista = Barista.__new__(Barista)
    barista.intent = StubIntent()

    assert barista.classify("synthetic question") == ("menu", 0.8)
