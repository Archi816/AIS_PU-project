# LEMS demand dataset

Synthetic booking demand for Assignment 2. The forecasting unit is an equipment
**type per calendar day**, not an individual physical device. All demand, deadlines,
inventory quantities and maintenance observations are simulated; they are not
actual TUKE records.

## Run

From this directory with Python 3.10+:

```powershell
python -m pip install -r requirements.txt
python generate_data.py
python prepare_data.py
python visualize_data.py
```

The scripts write into this directory's `data/` and `figures/` folders. Rerunning
overwrites the generated outputs only. No database, AI API or credentials are
needed. The default seed is 42; change assumptions in `config.json`. For exact
reproduction, use the same config and library versions (tested with Python 3.14.5,
NumPy 2.5.4, pandas 3.1.0, Matplotlib 3.11.2).

## Simulation and preparation

- Seven equipment types and 25 simulated physical units, with the same inventory
  prefixes as LEMS. The current development seed has one unit per type; the extra
  simulated units are not automatically added to the application's database.
- 2024-09-01 to 2026-08-31 inclusive: 730 days, 5,110 type-day observations.
- Expected daily demand is the type's base demand times weekday, academic period,
  quadratic deadline proximity, long-term growth and shared weekly/daily random
  factors. A negative binomial distribution generates integer request counts
  (variance = mean + mean² / dispersion). The exam and deadline effects vary by
  equipment type. The calendar is a simplified, repeated academic-year scenario.
- Requests target one hour within 08:00–20:00; their creation time is strictly
  before the slot and at most 60 days in advance. The generator favors popular
  daytime hours and simulates multiple-day equipment maintenance outages.
- Requests are allocated in creation order to free units of the same type for
  that hour. If none is available, the intent stays in the data as rejected.
  ACCEPTED means a slot was allocated (analogous to a pending booking), not that
  a booking was ultimately completed. For simplicity, there are no cancellations,
  approval decisions, rescheduling, or partial-day maintenance.
- Preparation removes exact duplicate rows, rejects inconsistent or incomplete
  data, checks slot and device constraints, and aggregates by requested date.
  Zero-request days are retained. No synthetic events are written to LEMS.

## Data contract

All timestamps are local wall time (Europe/Bratislava), in ISO format; no user
names or personal information are included.

| File | Grain | Purpose |
| --- | --- | --- |
| `equipment.csv` | One physical unit | `equipment_id`, `equipment_type`, `model` |
| `maintenance.csv` | One device and unavailable date | Full-day outages: `date`, `equipment_id` |
| `booking_requests.csv` | One initial booking intent | Demand, time, allocation and outcome |
| `daily_demand.csv` | One date and equipment type | Training target and capacity analysis |

The raw request fields are `request_id`, `equipment_type`, `created_at`,
`requested_start`, `requested_end`, `assigned_equipment_id` (empty if rejected),
and `request_result` (ACCEPTED, SLOT_UNAVAILABLE, MAINTENANCE_UNAVAILABLE).

Daily data:

| Column | Meaning |
| --- | --- |
| date | ISO date of the requested slot, not the creation date |
| equipment_type | PC, LAP, PRN, ROB, ARD, RPI or MUL |
| day_of_week | 0=Monday, 6=Sunday |
| month | 1–12 |
| is_weekend | 0 or 1 |
| academic_period | semester, exam or holiday |
| days_to_deadline | Days to next simulated deadline, capped at window+1 (31 by default) |
| total_units | Number of physical units |
| available_units | Units not in maintenance that day |
| capacity_slots | Available units × open hours |
| accepted_count | Requests allocated a slot |
| rejected_count | Requests with no allocation |
| total_demand | All initial requests: accepted_count + rejected_count |
| split | train (first 70% of dates), validation (next 15%), test (last 15%) |

The target is `total_demand`, an integer count of desired one-hour bookings on
that date. It can exceed capacity. Rejections are possible even below the daily
capacity if many users want the same hour.

## Handoff to the ML and backend developers

Use `daily_demand.csv` for training two regressors. A simple feature set is
equipment_type, day_of_week, month, is_weekend, academic_period and
days_to_deadline; date may be used to derive a time trend. Encode categorical
features using only the training split. Compare both models on identical
chronological splits. Do not train on the split column, actual target-day counts,
or observed future availability. Capacity is primarily for recommendations.
If adding historical demand lags, compute them using only dates strictly before
the forecast origin, for every horizon from 1 to 7 days. The calendar helper in
`common.py` can be reused in the inference service; future dates do not need an
observed demand row. Keep the simulation calendar separate from actual
university-calendar data when adapting to production.

The agreed prediction granularity is `equipment_type + date` for the next seven
days. For example, PRN on 2026-12-07 with predicted total demand 38. The C# backend
should map actual inventory numbers (e.g. PRN-001, PRN-002) to explicit type codes;
do not group by the existing broad Category field. Actual capacity must come
from the current inventory, opening hours and planned maintenance (if known),
not from the simulated quantities in config. Existing reservations are part of
total demand, so do not add them to a forecast of total demand. A daily forecast
cannot guarantee that a particular hour is free; check actual slots in LEMS.

For future real-data training, capture initial booking intents including failed
attempts on full slots or unavailable equipment. LEMS currently stores accepted
booking requests but not all unmet demand; the booking table alone measures
observed bookings rather than total demand. The synthetic data is an example
scenario, and validation on it does not establish forecasting accuracy on real data.

## Visualizations

- `demand_over_time.png`: average daily requests by type for complete calendar weeks.
- `demand_heatmap.png`: mean daily demand by type and weekday.
- `demand_vs_capacity.png`: average daily capacity vs. demand and the number of
  days with unmet demand, separated into daily capacity shortages and slot conflicts.

No paid services are used.
