"""Local demand forecasting using the versioned synthetic-data Random Forest."""

import json
import math
import os
import pickle
from datetime import date, timedelta
from functools import lru_cache
from pathlib import Path

import numpy as np
import pandas as pd

from app.schemas import DemandForecastRequest, ForecastItem

FEATURES = (
    "equipment_type",
    "day_of_week",
    "month",
    "is_weekend",
    "academic_period",
    "days_to_deadline",
)

# These are the factorize() codes used when training the committed model.
EQUIPMENT_TYPE_CODES = {
    "ARD": 0,
    "LAP": 1,
    "MUL": 2,
    "PC": 3,
    "PRN": 4,
    "ROB": 5,
    "RPI": 6,
}
ACADEMIC_PERIOD_CODES = {"semester": 0, "holiday": 1, "exam": 2}

PROJECT_ROOT = Path(__file__).resolve().parents[2]


class DemandModelUnavailable(RuntimeError):
    """The local model or its required configuration could not be used."""


def _configured_path(name: str, default: Path) -> Path:
    return Path(os.environ.get(name, str(default))).expanduser()


def _load_config() -> dict:
    path = _configured_path(
        "DEMAND_CONFIG_PATH", PROJECT_ROOT / "demand-data" / "config.json"
    )
    try:
        return json.loads(path.read_text(encoding="utf-8"))
    except (OSError, json.JSONDecodeError) as exc:
        raise DemandModelUnavailable("Demand calendar configuration is unavailable.") from exc


@lru_cache(maxsize=1)
def _load_model():
    path = _configured_path(
        "DEMAND_RF_MODEL_PATH",
        PROJECT_ROOT / "demand-data" / "models" / "best_random_forest.pkl",
    )
    try:
        with path.open("rb") as model_file:
            model = pickle.load(model_file)
    except (OSError, pickle.PickleError, EOFError, AttributeError, ImportError, ValueError) as exc:
        raise DemandModelUnavailable("The local demand model could not be loaded.") from exc

    feature_names = tuple(getattr(model, "feature_names_in_", ()))
    if not hasattr(model, "predict") or feature_names != FEATURES:
        raise DemandModelUnavailable("The local demand model has an incompatible feature schema.")
    return model


def _calendar_features(day: date, config: dict) -> dict[str, int]:
    if day.month in (7, 8) or (day.month == 12 and day.day >= 21):
        period = "holiday"
    elif day.month in (1, 6) or (day.month == 2 and day.day <= 9):
        period = "exam"
    else:
        period = "semester"

    deadlines = []
    for year in (day.year, day.year + 1):
        for value in config["deadlines"]:
            month, day_of_month = (int(part) for part in value.split("-", 1))
            deadline = date(year, month, day_of_month)
            if deadline >= day:
                deadlines.append(deadline)
    if not deadlines:
        raise DemandModelUnavailable("No future deadlines are configured.")

    distance = min((deadline - day).days for deadline in deadlines)
    window = int(config["deadline_window_days"])
    weekday = day.weekday()
    return {
        "day_of_week": weekday,
        "month": day.month,
        "is_weekend": int(weekday >= 5),
        "academic_period": ACADEMIC_PERIOD_CODES[period],
        "days_to_deadline": min(distance, window + 1),
    }


def forecast_demand(payload: DemandForecastRequest) -> list[ForecastItem]:
    """Predict type/day demand, returning a row for every requested device and date."""
    config = _load_config()
    devices = payload.equipment
    unique_features: dict[tuple[str, date], dict[str, int]] = {}

    for offset in range(payload.days):
        target_day = payload.start_date + timedelta(days=offset)
        try:
            calendar = _calendar_features(target_day, config)
        except (KeyError, TypeError, ValueError) as exc:
            raise DemandModelUnavailable("Demand calendar configuration is invalid.") from exc
        for device in devices:
            key = (device.equipment_type, target_day)
            if key not in unique_features:
                unique_features[key] = {
                    "equipment_type": EQUIPMENT_TYPE_CODES[device.equipment_type],
                    **calendar,
                }

    keys = list(unique_features)
    frame = pd.DataFrame(
        [unique_features[key] for key in keys],
        columns=FEATURES,
    )
    try:
        values = np.asarray(_load_model().predict(frame), dtype=float).reshape(-1)
    except (ValueError, TypeError, AttributeError, RuntimeError) as exc:
        raise DemandModelUnavailable("The local demand model could not produce a forecast.") from exc

    if len(values) != len(keys) or not np.isfinite(values).all():
        raise DemandModelUnavailable("The local demand model returned invalid predictions.")

    predictions: dict[tuple[str, date], int] = {}
    for key, value in zip(keys, values):
        predictions[key] = max(0, math.floor(float(value) + 0.5))

    result = []
    for device in devices:
        for offset in range(payload.days):
            target_day = payload.start_date + timedelta(days=offset)
            result.append(ForecastItem(
                equipment_id=device.equipment_id,
                date=target_day,
                predicted_demand=predictions[(device.equipment_type, target_day)],
                model="random forest",
                model_version="v1",
                data_source="synthetic",
            ))
    return result
