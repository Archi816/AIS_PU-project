# Demand forecast – frontend, BPMN and system testing (Assignment 2, member 4)

Synthetic data and a synthetic-data model: everything shown here demonstrates the simulation, **not** forecasting accuracy in a real laboratory.
Branch: `feature/demand-frontend` (based on `feature/demand-backend`, because the API it uses is not in `dev` yet).

## 1. What was added

| Area | Where | What |
| --- | --- | --- |
| Admin page **Demand Forecast** | `frontend/app.js` (`demand()`), `frontend/styles.css` | Menu item *Admin → Demand Forecast* (`#/demand`, administrators only) |
| Student alternatives | `frontend/app.js` (`bookModal()`) | A taken hour can be clicked: LEMS lists nearby free hours of the same equipment and free (compatible) equipment at that hour |
| BPMN | `docs/LEMS-demand-forecast.bpmn`, `docs/assets/demand_bpmn.png` | Two pools: student booking with alternatives, and the forecast process (administrator, LEMS, ML service) |
| Frontend tests | `tests/frontend/demand.test.mjs`, `mock.mjs`, `smoke.test.mjs` | 14 new tests, the old smoke tests were adjusted (11 admin menu items, taken slots are clickable) |
| Integration scenarios | `tests/backend/DemandScenarioTests.cs` | The five scenarios of the assignment through the real HTTP API |
| Screenshots | `tests/frontend/screenshots.mjs`, `docs/assets/demand_*.png` | Reproducible screenshots from the mocked API |

The browser talks only to the C# API (`/api/demand/*`). The ML service is never called from the browser.

## 2. The Demand Forecast page (administrator)

![Demand Forecast](assets/demand_forecast.png)

* **Equipment type selector** – the model forecasts per equipment type (PC, LAP, PRN, ROB, ARD, RPI, MUL). The page opens on the type with the largest expected deficit.
* **Run forecast** – `POST /api/demand/forecast` for 7 days and all supported equipment. While it runs the button is disabled and shows *Running forecast…*.
* **Four figures** – peak demand, deficit hours, days at risk, pending measures.
* **Chart** – predicted demand per day (bars), the part above capacity in the accent colour (the deficit), capacity as a dashed line. Every bar has a tooltip and the chart has a text alternative; the table below repeats the same numbers with the risk (*Deficit, High, Normal, Low, No capacity*).
* **Origin of the data** – badge *Synthetic data*, model name and version, time of the run, and a sentence under the page that the model was trained on synthetic data.
* **Recommendations** – cards for the three measure types (alternative slot/device, preventive maintenance window, capacity increase) with the reason, the numbers, the factors used (expandable), **Approve / Reject** and an optional note. Decided cards show who decided, when and the note. Approving a maintenance window states that the equipment status is not changed.
* **History** – the last runs; *View* shows a run exactly as it was, *Show latest* returns.

### States

| Situation | What the administrator sees |
| --- | --- |
| Loading | Skeleton placeholders (like every LEMS page) |
| No forecast saved yet / not enough data | *No forecast yet* with an explanation, the *Run forecast* button works |
| ML service down | Yellow banner: the service is not available, **bookings and all other functions work normally**, the last saved forecast stays visible; the button is usable again |
| Other error (for example the forecast could not be saved) | Red banner with the server message |
| Recommendation already decided or replaced (409) | The message of the server in the dialog, the list reloads |

![ML outage](assets/demand_ml_down.png)

## 3. Student: alternatives for a taken hour

In the booking dialog a taken hour is red and clickable. Choosing it (or submitting it, which the server answers with 409 and records as unmet demand) shows:

* **Same equipment, other time** – up to five nearest free hours (±3 days);
* **Other equipment, same hour** – free equipment of the same or a compatible type (PC↔LAP, ARD↔RPI).

Clicking a time moves the dialog to it, clicking a device opens its booking dialog at that hour. If the alternatives cannot be loaded the student can still choose another slot.

![Alternatives](assets/demand_student_alternatives.png)

## 4. BPMN

`docs/LEMS-demand-forecast.bpmn` (open it at <https://demo.bpmn.io>, or in the bpmn.io modeler).

![BPMN](assets/demand_bpmn.png)

* **Pool 1 – booking with alternatives** (student, LEMS): the request is checked and recorded as demand; if the hour is free a booking is created, otherwise alternatives are offered and the student tries again or gives up.
* **Pool 2 – forecast and measures** (administrator, LEMS, ML service): the administrator starts the forecast → LEMS collects equipment, status, bookings and maintenance windows → the ML service predicts → LEMS computes capacity, deficit and risk and saves the forecast → *any day at risk?*
  * **no** – end: no action needed, the forecast is stored (branch without intervention);
  * **yes** – recommendations are prepared and saved with reason and factors → the administrator reviews → **approve** or **reject** → LEMS stores the decision (who, when, note).
* **ML outage** (red) – an error boundary event on the ML request: LEMS returns a readable error, the administrator keeps seeing the last saved forecast, bookings are unaffected.

## 5. Tests

| Command | Tests |
| --- | --- |
| `cd tests/frontend && npm install && npm test` | 63 (jsdom, real `app.js`, mocked API): all pages render, XSS escaping, demand page, decisions, outage, empty state, alternatives |
| `dotnet test tests/backend` | existing tests + `DemandScenarioTests` (5 scenarios), ML service replaced by an in-memory fake |

| Scenario of the assignment | Expected result | Test |
| --- | --- | --- |
| High demand | Alternative terms or devices | `Scenario1_high_demand_gives_alternative_terms_or_equipment` |
| Low demand and a free time | A suitable maintenance window | `Scenario2_low_demand_and_free_time_proposes_a_maintenance_window` |
| Repeated deficit | Recommendation to increase capacity | `Scenario3_repeated_deficit_recommends_more_capacity` |
| ML outage | Bookings work, the error is clear | `Scenario4_ml_outage_keeps_bookings_working_and_gives_a_readable_error` + frontend *ML outage* |
| Approval | Decision and forecast are stored in the DB | `Scenario5_approval_stores_the_decision_and_the_forecast_in_the_database` |

The backend scenarios check the stored rows directly (`DemandForecasts`, `DemandRecommendations`) and that a proposed maintenance window never overlaps a booking and never changes the equipment status.

## 6. Demonstration (about 5 minutes)

1. Log in as administrator, open *Demand Forecast*, press *Run forecast*.
2. Show the chart (demand vs. capacity), the deficit days and the risk table; switch the equipment type.
3. Open a recommendation: reason, numbers, factors. Approve one with a note; show it under *Decided*.
4. Log in as a student, open a taken hour: alternatives appear; pick one.
5. Stop the AI service (`docker compose stop ai-service`), press *Run forecast*: readable message, saved forecast still visible, bookings still work. Start it again.

## 7. Limits

* The forecast is per equipment type, not per device; the page labels this.
* With one unit per type in the development inventory (12 h per day) the synthetic demand (12–28 requests per day) produces a permanent deficit, see `docs/demand-backend.md`.
* The screenshots are taken from a mocked API (`tests/frontend/screenshots.mjs`), the numbers are illustrative.
* The five backend scenarios were written against the code of `feature/demand-backend`; run `dotnet test` after merging the branches.
