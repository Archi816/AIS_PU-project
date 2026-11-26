"""Validate raw events and create one training row per equipment type and day."""
import pandas as pd

from common import DATA, calendar_features, dates, load_config


def require(condition, message):
    if not condition:
        raise ValueError(message)


def read_clean(name, parse_dates=None):
    df = pd.read_csv(DATA / name)
    for col in parse_dates or []:
        df[col] = pd.to_datetime(df[col], errors="raise")
    clean = df.drop_duplicates()
    if len(clean) != len(df):
        print(f"{name}: removed {len(df) - len(clean)} exact duplicate rows.")
    return clean.copy()


def prepare(config):
    days = dates(config)
    inventory = read_clean("equipment.csv")
    maintenance = read_clean("maintenance.csv", ["date"])
    requests = read_clean("booking_requests.csv", ["created_at", "requested_start", "requested_end"])
    require(not inventory.isna().any().any() and inventory["equipment_id"].is_unique,
            "Inventory is missing values or has duplicate IDs.")
    require(inventory.groupby("equipment_type").size().to_dict() ==
            {kind: spec["units"] for kind, spec in config["equipment"].items()},
            "Inventory counts do not match config.")
    require(inventory["equipment_id"].str.split("-").str[0].eq(inventory["equipment_type"]).all(),
            "Inventory numbers must match their equipment type.")
    require(not maintenance.isna().any().any() and
            maintenance["equipment_id"].isin(inventory["equipment_id"]).all() and
            maintenance["date"].isin(days).all(),
            "Invalid maintenance dates or equipment IDs.")

    mandatory = requests.columns.difference(["assigned_equipment_id"])
    require(not requests[mandatory].isna().any().any() and requests["request_id"].is_unique,
            "Requests contain missing data or duplicate IDs.")
    require(requests["equipment_type"].isin(config["equipment"]).all(),
            "Unknown equipment type.")
    start = requests["requested_start"]
    lead = start - requests["created_at"]
    requests["date"] = start.dt.normalize()
    require(requests["date"].isin(days).all() and
            start.dt.hour.between(config["open_hour"], config["close_hour"] - 1).all() and
            (start == start.dt.floor("h")).all() and
            (requests["requested_end"] - start == pd.Timedelta(hours=1)).all() and
            (lead > pd.Timedelta(0)).all() and
            (lead <= pd.Timedelta(days=config["max_days_ahead"])).all(),
            "Invalid booking slot, duration or booking lead time.")

    accepted = requests["request_result"].eq("ACCEPTED")
    allowed = ["ACCEPTED", "SLOT_UNAVAILABLE", "MAINTENANCE_UNAVAILABLE"]
    require(requests["request_result"].isin(allowed).all() and
            requests["assigned_equipment_id"].notna().eq(accepted).all(),
            "Only accepted requests may have an assigned device.")
    bookings = requests.loc[accepted].copy()
    type_by_device = inventory.set_index("equipment_id")["equipment_type"]
    require(bookings["assigned_equipment_id"].map(type_by_device).eq(bookings["equipment_type"]).all(),
            "Assigned device is not of the requested type.")
    require(not bookings.duplicated(["assigned_equipment_id", "requested_start"]).any(),
            "Overlapping accepted bookings.")
    require(bookings.merge(maintenance, left_on=["date", "assigned_equipment_id"],
                           right_on=["date", "equipment_id"]).empty,
            "Accepted booking during maintenance.")

    # The complete grid preserves days without any requests.
    daily = pd.MultiIndex.from_product([days, config["equipment"]],
                                       names=["date", "equipment_type"]).to_frame(index=False)
    calendar = pd.DataFrame([{"date": day, **calendar_features(day, config)} for day in days])
    daily = daily.merge(calendar, on="date")
    daily["total_units"] = daily["equipment_type"].map(inventory.groupby("equipment_type").size())
    downtime = maintenance.assign(equipment_type=maintenance["equipment_id"].map(type_by_device))
    downtime = downtime.groupby(["date", "equipment_type"]).size().rename("offline_units")
    daily = daily.join(downtime, on=["date", "equipment_type"])
    daily["available_units"] = daily["total_units"] - daily.pop("offline_units").fillna(0).astype(int)
    daily["capacity_slots"] = daily["available_units"] * (config["close_hour"] - config["open_hour"])
    rejected = requests.loc[~accepted].merge(
        daily[["date", "equipment_type", "available_units"]], on=["date", "equipment_type"])
    require(rejected["request_result"].eq("MAINTENANCE_UNAVAILABLE").eq(
        rejected["available_units"].eq(0)).all(), "Rejection reason conflicts with device availability.")
    # A slot rejection is valid only if every available unit was already allocated.
    slot_fill = bookings.groupby(["equipment_type", "requested_start"])["created_at"].agg(
        allocated="size", last_allocation="max").reset_index()
    slot_rejected = rejected[rejected["request_result"].eq("SLOT_UNAVAILABLE")].merge(
        slot_fill, on=["equipment_type", "requested_start"], how="left")
    require(slot_rejected["allocated"].eq(slot_rejected["available_units"]).all() and
            slot_rejected["last_allocation"].le(slot_rejected["created_at"]).all(),
            "Slot rejected before all available devices were allocated.")
    counts = (requests.assign(accepted_count=accepted.astype(int))
              .groupby(["date", "equipment_type"])["accepted_count"].agg(["sum", "size"])
              .rename(columns={"sum": "accepted_count", "size": "total_demand"}))
    daily = daily.join(counts, on=["date", "equipment_type"])
    for col in ("accepted_count", "total_demand"):
        daily[col] = daily[col].fillna(0).astype(int)
    daily["rejected_count"] = daily["total_demand"] - daily["accepted_count"]

    require(daily["available_units"].ge(0).all() and
            daily["accepted_count"].le(daily["capacity_slots"]).all() and
            daily["total_demand"].sum() == len(requests),
            "Daily capacity or request totals do not reconcile.")
    # Split by date, never randomly or by individual device.
    train_end, validation_end = len(days) * 70 // 100, len(days) * 85 // 100
    daily["split"] = "test"
    daily.loc[daily["date"] < days[validation_end], "split"] = "validation"
    daily.loc[daily["date"] < days[train_end], "split"] = "train"
    order = ["date", "equipment_type", "day_of_week", "month", "is_weekend",
             "academic_period", "days_to_deadline", "total_units", "available_units",
             "capacity_slots", "accepted_count", "rejected_count", "total_demand", "split"]
    return daily[order].sort_values(["date", "equipment_type"])


def main():
    daily = prepare(load_config())
    daily.to_csv(DATA / "daily_demand.csv", index=False, date_format="%Y-%m-%d")
    print(f"Validated and prepared {len(daily):,} daily rows.")
    print(daily.groupby("split").size().to_string())
    print(daily.groupby("equipment_type")[["total_demand", "accepted_count", "rejected_count"]].sum())


if __name__ == "__main__":
    main()
