# Demand forecast – C# backend and prescriptive logic (Assignment 2, member 3)

Synthetic data and a synthetic-data model: results demonstrate the simulation, **not** forecasting accuracy in a real laboratory.

## What the backend does

```
Browser -> C# API (/api/demand/*) -> Python AI service (POST /api/v1/demand/forecast, local Random Forest)
                |                                 
                +-> Core DB: equipment, status      (capacity)
                +-> Ops DB : bookings, repairs      (busy hours, open repairs)
                +-> Ops DB : DemandRequests / DemandForecasts / DemandRecommendations (results)
```

* The frontend talks only to the C# API. If the Python service is down, **only** `POST /api/demand/forecast` fails (with a readable message);
  bookings and all other endpoints are independent of it. Saved results can still be read.
* The model forecasts per **equipment type** (PC, LAP, PRN, ROB, ARD, RPI, MUL), not per device. The backend maps an inventory number to a type by its
  prefix (`PRN-001` -> `PRN`), sends one representative device per type and stores one row per type and day.
* Capacity (hourly slots per day) = available units of the type x open hours (`Lems:OpenHour`..`CloseHour`, 12 h by default)
  minus the hours of approved maintenance windows. Equipment with status `MAINTENANCE` counts as 0 (the end of the maintenance is not known).
* Deficit = `max(0, predicted - capacity)`. The forecast is **total** demand, so existing bookings are **not** added to it.
  Example: capacity 12 h, demand 15 -> deficit 3 h. (42 requests against 36 slots -> 6.)
* Risk per day: `NO_CAPACITY`, `DEFICIT` (demand > capacity), `HIGH` (>= 85 % of capacity), `NORMAL`, `LOW` (<= 40 %). Thresholds: section `Demand` in `appsettings.json`.

## Recommendations (DemandPlanner.cs – no database, unit-tested)

| Type | When | Factors used (all stored in `factors` JSON) |
| --- | --- | --- |
| `ALTERNATIVE` | day is `HIGH`/`DEFICIT` | predicted/capacity ratio; a calmer day (<= 60 %) of the same type with free slots and its waiting time; compatible equipment (PC<->LAP, ARD<->RPI) with free slots that day |
| `MAINTENANCE_WINDOW` | day is `LOW` | ratio; free block of `MaintenanceWindowHours` (3) without bookings; open repair request (priority HIGH first); bookings that day; capacity left after the window |
| `CAPACITY_INCREASE` | deficit on >= 3 days (forecast horizon + last 14 days of saved forecasts) | deficit days, total/average/peak shortage, suggested extra units, relocation candidate (calm compatible type with >= 2 units), optional unit cost (`Demand:UnitCostEur:PRN=...`) |

Every recommendation stores rationale, forecast used (`predictedDemand`, `capacityHours`, `deficitHours`), factors, status and the administrator's decision (who, when, note).
**Approving never changes equipment status**: setting `MAINTENANCE` cancels future bookings, so the preventive measure only proposes a free window;
an administrator starts the maintenance after checking. An approved window lowers capacity in later forecasts.
A new forecast run marks undecided recommendations of the same types `SUPERSEDED`; decided ones stay as history.

## Database (Ops)

New tables `DemandRequests`, `DemandForecasts`, `DemandRecommendations` (see `Services/DemandModels.cs`). `EnsureCreated` does not add tables to an existing
database, therefore `SchemaUpgrade.Ops` creates them (and their indexes) idempotently at start-up for PostgreSQL, SQL Server and SQLite.

`DemandRequests` holds every **valid** booking intent, including ones refused because the slot was taken or the equipment is in maintenance
(`result` = `ACCEPTED` / `SLOT_UNAVAILABLE` / `MAINTENANCE_UNAVAILABLE`). The same user asking again for the same equipment and hour is counted once
(unique index). `data_source` is `real` for rows written by LEMS; synthetic data is never written to LEMS tables. Forecast rows carry the model's `data_source` (`synthetic`).

## API (all JSON, cookie session + `X-Requested-With: LEMS` like the rest of LEMS)

Errors: `{ "error": "text", "code": "...", "extra": {...} }`. ML problems: status 503/504/502, `code` from the AI service (`DEMAND_MODEL_UNAVAILABLE`, `AI_UNREACHABLE`,
`AI_TIMEOUT`, `SERVICE_NOT_CONFIGURED`, `INVALID_AI_RESPONSE`), `extra.mlUnavailable = true`, `extra.reservationsUnaffected = true`.

| Endpoint | Who | Purpose |
| --- | --- | --- |
| `POST /api/demand/forecast` `{ equipmentIds?: int[], startDate?: "yyyy-MM-dd", days?: 1..7 }` | admin | Run and save a forecast (defaults: all supported equipment, today, 7 days). Returns `{ runId, createdAt, model, modelVersion, dataSource, forecasts[], recommendations[] }` |
| `GET /api/demand/forecasts?type=PRN&days=14&runId=` | admin | Saved forecasts (newest per type and day) + the last 10 runs |
| `GET /api/demand/recommendations?status=PENDING&type=` | admin | Recommendations (without `SUPERSEDED` unless asked), pending first |
| `POST /api/demand/recommendations/{id}/decision` `{ decision: "APPROVED"\|"REJECTED", note? }` | admin | Save the decision; 409 if already decided or superseded |
| `GET /api/demand/alternatives?equipmentId=&start=yyyy-MM-ddTHH:mm:ss` | any user | For a student whose slot is taken: nearest free hours of the same equipment (+-3 days) and free equipment of the same/compatible type at that hour |

Forecast row: `equipmentType, date, predictedDemand, capacityHours, availableUnits, deficitHours, ratio, risk, model, modelVersion, dataSource, createdAt, runId`.
Recommendation: `id, type, equipmentType, equipment{id,inventoryNumber,title,location}, alternativeEquipment, date, windowStart, windowEnd, title, rationale, factors{}, predictedDemand, capacityHours, deficitHours, status, decidedBy, decidedAt, decisionNote`.

## Configuration

`AiService__BaseUrl`, `AiService__ServiceKey` (as for the repair analysis), optional `Demand__*` thresholds (see `appsettings.json`).

## Tests

`tests/backend/DemandTests.cs`: planner rules (no DB) and the API with an in-memory fake of the Python service – forecast + capacity, all three
recommendation types, replacing undecided recommendations, decision stored once, ML outage / invalid answer (bookings keep working), unmet demand recorded once, alternatives,
repeatable schema upgrade. Run: `dotnet test tests/backend`.

## Assumptions and limits

* Equipment compatibility (PC<->LAP, ARD<->RPI) is an assumption (`DemandPlanner.Compatible`), not data.
* The current development inventory has **one unit per type** (12 h/day), while the synthetic data simulates 2-5 units per type (demand 12-28 requests/day).
  Real forecasts against this inventory therefore show a permanent deficit and `CAPACITY_INCREASE`. Add units to the inventory (or rescale the data) for a realistic demo.
* A daily forecast cannot guarantee that a given hour is free: check the real slots (`/api/equipment/{id}/slots`).
* LEMS has no weekend/holiday closing and no planned-maintenance calendar other than the approved windows stored here.
* Costs are not tracked in LEMS; without `Demand:UnitCostEur` the recommendation says so.
