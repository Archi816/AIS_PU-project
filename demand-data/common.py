"""Shared calendar and configuration for generation, preparation and inference."""
import json
from pathlib import Path

import pandas as pd

ROOT = Path(__file__).resolve().parent
DATA = ROOT / "data"
FIGURES = ROOT / "figures"


def load_config():
    return json.loads((ROOT / "config.json").read_text(encoding="utf-8"))


def dates(config):
    return pd.date_range(config["start_date"], config["end_date"], freq="D")


def calendar_features(day, config):
    """Calendar assumptions, not the official TUKE academic calendar."""
    day = pd.Timestamp(day).normalize()
    month, day_of_month = day.month, day.day
    if month in (7, 8) or (month == 12 and day_of_month >= 21):
        period = "holiday"
    elif month in (1, 6) or (month == 2 and day_of_month <= 9):
        period = "exam"
    else:
        period = "semester"

    # The next simulated deadline is known in advance; 31 means outside the window.
    window = config["deadline_window_days"]
    upcoming = [
        pd.Timestamp(f"{year}-{deadline}")
        for year in (day.year, day.year + 1)
        for deadline in config["deadlines"]
    ]
    distance = min((d - day).days for d in upcoming if d >= day)
    return {
        "day_of_week": day.day_of_week,
        "month": month,
        "is_weekend": int(day.day_of_week >= 5),
        "academic_period": period,
        "days_to_deadline": min(distance, window + 1),
    }
