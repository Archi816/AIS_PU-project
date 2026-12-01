import unittest
from datetime import date
from unittest.mock import patch

import numpy as np
from pydantic import ValidationError

from app.demand_forecast import (
    ACADEMIC_PERIOD_CODES,
    EQUIPMENT_TYPE_CODES,
    FEATURES,
    forecast_demand,
)
from app.schemas import DemandForecastRequest


class FakeModel:
    feature_names_in_ = np.asarray(FEATURES)

    def __init__(self):
        self.frame = None

    def predict(self, frame):
        self.frame = frame
        return np.asarray([15.4, -0.2, 19.7, -0.2])


class DemandForecastTests(unittest.TestCase):
    def test_request_rejects_duplicate_ids_and_invalid_horizons(self):
        device = {"equipment_id": "PRN-001", "equipment_type": "PRN"}
        with self.assertRaises(ValidationError):
            DemandForecastRequest(
                equipment=[device, device],
                start_date="2026-12-01",
                days=1,
            )
        with self.assertRaises(ValidationError):
            DemandForecastRequest(
                equipment=[{"equipment_id": "PRN-001", "equipment_type": "PC"}],
                start_date="2026-12-01",
                days=1,
            )
        with self.assertRaises(ValidationError):
            DemandForecastRequest(
                equipment=[device],
                start_date="2026-12-01",
                days=8,
            )

    def test_forecast_clamps_and_reuses_type_day_estimate_per_device(self):
        model = FakeModel()
        payload = DemandForecastRequest(
            equipment=[
                {"equipment_id": "PRN-001", "equipment_type": "PRN"},
                {"equipment_id": "PRN-002", "equipment_type": "PRN"},
                {"equipment_id": "PC-001", "equipment_type": "PC"},
            ],
            start_date="2026-12-01",
            days=2,
        )

        with patch("app.demand_forecast._load_model", return_value=model):
            forecasts = forecast_demand(payload)

        self.assertEqual(len(model.frame), 4)
        self.assertEqual(list(model.frame.columns), list(FEATURES))
        self.assertEqual(model.frame.iloc[0]["equipment_type"], EQUIPMENT_TYPE_CODES["PRN"])
        self.assertEqual(model.frame.iloc[0]["academic_period"], ACADEMIC_PERIOD_CODES["semester"])
        self.assertEqual(
            [(item.equipment_id, item.date) for item in forecasts],
            [
                ("PRN-001", date(2026, 12, 1)),
                ("PRN-001", date(2026, 12, 2)),
                ("PRN-002", date(2026, 12, 1)),
                ("PRN-002", date(2026, 12, 2)),
                ("PC-001", date(2026, 12, 1)),
                ("PC-001", date(2026, 12, 2)),
            ],
        )
        self.assertEqual([item.predicted_demand for item in forecasts], [15, 20, 15, 20, 0, 0])
        self.assertTrue(all(item.data_source == "synthetic" for item in forecasts))


if __name__ == "__main__":
    unittest.main()
