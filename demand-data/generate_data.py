"""Generate synthetic booking intents and allocate available physical devices."""
import numpy as np
import pandas as pd

from common import DATA, calendar_features, dates, load_config


def make_inventory(config):
    return pd.DataFrame([
        {"equipment_id": f"{kind}-{i:03d}", "equipment_type": kind, "model": spec["model"]}
        for kind, spec in config["equipment"].items()
        for i in range(1, spec["units"] + 1)
    ])


def make_maintenance(inventory, days, config, rng):
    """Simulate whole-day outages, including consecutive days of maintenance."""
    rows = []
    for device in inventory["equipment_id"]:
        remaining = 0
        for day in days:
            if remaining == 0 and rng.random() < config["maintenance_probability"]:
                remaining = int(rng.integers(1, config["maintenance_max_days"] + 1))
            if remaining:
                rows.append({"date": day, "equipment_id": device})
                remaining -= 1
    return pd.DataFrame(rows, columns=["date", "equipment_id"])


def expected_demand(day, spec, config, shared_noise):
    calendar = calendar_features(day, config)
    period_factor = {"semester": 1.0, "exam": spec["exam_factor"], "holiday": 0.16}
    window = config["deadline_window_days"]
    proximity = max(0.0, 1 - calendar["days_to_deadline"] / window)
    deadline_factor = 1 + spec["deadline_boost"] * proximity ** 2
    years = (day - pd.Timestamp(config["start_date"])).days / 365.25
    trend = (1 + spec["growth"]) ** years
    return (spec["base_demand"] * config["weekday_factors"][day.day_of_week]
            * period_factor[calendar["academic_period"]] * deadline_factor
            * trend * shared_noise)


def create_time(start, config, rng):
    """Mostly short lead times, with occasional reservations further ahead."""
    max_days = config["max_days_ahead"]
    if rng.random() < 0.08:
        minutes = rng.integers(1, max_days * 1440 + 1)
    else:
        minutes = min(max_days * 1440, 1 + int(rng.exponential(3 * 1440)))
    return start - pd.Timedelta(minutes=int(minutes))


def make_requests(inventory, maintenance, days, config, rng):
    hours = np.arange(config["open_hour"], config["close_hour"])
    # Students prefer late morning and afternoon; every open hour is possible.
    x = np.linspace(0, 1, len(hours))
    weights = 0.25 + np.exp(-((x - 0.35) / 0.19) ** 2) + 0.85 * np.exp(-((x - 0.65) / 0.17) ** 2)
    weights /= weights.sum()
    offline = maintenance.groupby("date")["equipment_id"].agg(set).to_dict()
    units = inventory.groupby("equipment_type")["equipment_id"].agg(list).to_dict()
    rows = []
    weekly_noise = 1.0
    dispersion = config["dispersion"]

    for index, day in enumerate(days):
        if index % 7 == 0:
            weekly_noise = rng.lognormal(-0.012, 0.15)
        daily_noise = weekly_noise * rng.lognormal(-0.005, 0.10)
        for kind, spec in config["equipment"].items():
            mean = expected_demand(day, spec, config, daily_noise)
            count = rng.negative_binomial(dispersion, dispersion / (dispersion + mean))
            available = [unit for unit in units[kind] if unit not in offline.get(day, set())]
            occupied = set()
            intents = []
            for hour in rng.choice(hours, size=count, p=weights):
                start = day + pd.Timedelta(hours=int(hour))
                intents.append((create_time(start, config, rng), start))

            # First-come allocation for each desired slot. No automatic rescheduling.
            for created, start in sorted(intents):
                free = [unit for unit in available if (unit, start) not in occupied]
                assigned = None
                if free:
                    assigned = str(rng.choice(free))
                    occupied.add((assigned, start))
                    result = "ACCEPTED"
                elif not available:
                    result = "MAINTENANCE_UNAVAILABLE"
                else:
                    result = "SLOT_UNAVAILABLE"
                rows.append({
                    "equipment_type": kind,
                    "created_at": created,
                    "requested_start": start,
                    "requested_end": start + pd.Timedelta(hours=1),
                    "assigned_equipment_id": assigned,
                    "request_result": result,
                })

    columns = ["equipment_type", "created_at", "requested_start", "requested_end",
               "assigned_equipment_id", "request_result"]
    requests = pd.DataFrame(rows, columns=columns).sort_values("created_at", kind="stable")
    requests.insert(0, "request_id", np.arange(1, len(requests) + 1))
    return requests


def main():
    config = load_config()
    rng = np.random.default_rng(config["seed"])
    days = dates(config)
    inventory = make_inventory(config)
    maintenance = make_maintenance(inventory, days, config, rng)
    requests = make_requests(inventory, maintenance, days, config, rng)
    DATA.mkdir(exist_ok=True)
    inventory.to_csv(DATA / "equipment.csv", index=False)
    maintenance.to_csv(DATA / "maintenance.csv", index=False, date_format="%Y-%m-%d")
    requests.to_csv(DATA / "booking_requests.csv", index=False, date_format="%Y-%m-%d %H:%M:%S")
    print(f"Generated {len(inventory):,} devices, {len(requests):,} requests and "
          f"{len(maintenance):,} maintenance device-days.")


if __name__ == "__main__":
    main()
