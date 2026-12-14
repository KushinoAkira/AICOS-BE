import numpy as np

from common.catalogs import Catalog, seed_catalog
from reco.predict import Recommender


def test_matrix_recommendations_respect_allowed_and_excluded_catalog_ids(tmp_path):
    catalog = seed_catalog("caphenha", "q1")
    items = list(catalog.items[:3])
    ids = [item.id for item in items]
    model_path = tmp_path / "unit-reco.npz"
    np.savez(
        model_path,
        ids=np.asarray(ids),
        similarity=np.eye(len(ids)),
        popularity=np.asarray([0.3, 0.2, 0.1]),
        item_factors=np.asarray([[1.0, 0.0], [0.8, 0.2], [0.0, 1.0]]),
    )
    recommender = Recommender(model_path)

    result = recommender.recommend(
        [ids[0]],
        k=5,
        exclude={ids[0]},
        allow={ids[0], ids[1]},
        catalog=catalog,
    )

    assert result
    assert all(row["productId"] in {ids[0], ids[1]} for row in result)
    assert all(row["productId"] != ids[0] for row in result)
    assert len(result) <= 5


def test_catalog_fallback_respects_allow_exclude_and_requested_limit(tmp_path):
    catalog = seed_catalog("caphenha", "q1")
    allowed = {item.id for item in catalog.items[:3]}
    excluded = next(iter(allowed))
    recommender = Recommender(tmp_path / "missing-model.npz")

    result = recommender.recommend(
        ["unknown-history-item"],
        k=1,
        exclude={excluded},
        allow=allowed,
        catalog=catalog,
    )

    assert len(result) <= 1
    assert all(row["productId"] in allowed for row in result)
    assert all(row["productId"] != excluded for row in result)


def test_empty_catalog_fallback_returns_no_suggestions(tmp_path):
    recommender = Recommender(tmp_path / "missing-model.npz")
    catalog = Catalog("unknown-brand", "none", "", ())

    assert recommender.recommend([], catalog=catalog) == []
