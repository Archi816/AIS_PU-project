using System.Globalization;
using System.Linq.Expressions;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Lems;

public record DemandRunReq(List<int>? EquipmentIds, DateOnly? StartDate, int? Days);
public record DemandDecisionReq(string? Decision, string? Note);

/// <summary>Records every valid initial booking intent, also when the slot was taken, so demand is not capped by capacity.
/// Best-effort: a failure here is logged and never breaks the booking itself.</summary>
public static class DemandLog
{
    public static async Task RecordAsync(OpsDb ops, ILogger log, int userId, int equipmentId, DateTime start, string result, bool clearTracker = false)
    {
        try
        {
            if (clearTracker) ops.ChangeTracker.Clear();   // the failed insert of the booking itself must not be retried
            var existing = await ops.DemandRequests.FirstOrDefaultAsync(r =>
                r.UserId == userId && r.EquipmentId == equipmentId && r.RequestedStart == start);
            if (existing != null)
            {
                // The same attempt again is counted once. If the user finally got the slot, keep the better outcome.
                if (existing.Result != DemandResult.Accepted && result == DemandResult.Accepted)
                {
                    existing.Result = DemandResult.Accepted;
                    await ops.SaveChangesAsync();
                }
                return;
            }
            ops.DemandRequests.Add(new DemandRequest
            {
                UserId = userId, EquipmentId = equipmentId, RequestedStart = start, RequestedEnd = start.AddHours(1),
                Result = result, DataSource = DemandSource.Real, CreatedAt = DateTime.Now,
            });
            await ops.SaveChangesAsync();
        }
        catch (Exception ex)
        {
            log.LogWarning("Could not record the demand request: {Msg}", ex.Message);
            foreach (var e in ops.ChangeTracker.Entries<DemandRequest>().Where(x => x.State == EntityState.Added).ToList())
                e.State = EntityState.Detached;
        }
    }
}

/// <summary>Endpoints of the demand module. The frontend talks only to these (never to the Python service).
/// A failing ML service only fails /demand/forecast; bookings and every other endpoint are independent of it.</summary>
public static class DemandApi
{
    // explicit OR-chain: translates reliably on every provider (enum <-> string conversion)
    static readonly Expression<Func<Booking, bool>> IsActive = b =>
        b.Status == BookingStatus.PENDING || b.Status == BookingStatus.CONFIRMED || b.Status == BookingStatus.IN_PROGRESS;

    static readonly HashSet<string> Types = new(StringComparer.Ordinal) { "PC", "LAP", "PRN", "ROB", "ARD", "RPI", "MUL" };

    public static void Map(RouteGroupBuilder api)
    {
        api.MapPost("/demand/forecast", Forecast);
        api.MapGet("/demand/forecasts", ListForecasts);
        api.MapGet("/demand/recommendations", ListRecommendations);
        api.MapPost("/demand/recommendations/{id:int}/decision", Decide);
        api.MapGet("/demand/alternatives", Alternatives);
    }

    // ---------- helpers ----------
    static IResult Err(int code, string msg, string? errCode = null, object? extra = null) =>
        Results.Json(new { error = msg, code = errCode, extra }, statusCode: code);

    static ILogger Log(HttpContext h) => h.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("Lems.Demand");

    /// <summary>Equipment type from the inventory-number prefix (PRN-001 -> PRN), as the AI service contract requires. Null = unsupported.</summary>
    public static string? TypeOf(string inventoryNumber)
    {
        var i = inventoryNumber.IndexOf('-');
        if (i <= 0) return null;
        var p = inventoryNumber[..i].ToUpperInvariant();
        return Types.Contains(p) ? p : null;
    }

    static string Trunc(string? s, int max) => string.IsNullOrEmpty(s) ? "" : s.Length <= max ? s : s[..max];
    static DateTime Later(DateTime a, DateTime b) => a > b ? a : b;
    static DateTime Earlier(DateTime a, DateTime b) => a < b ? a : b;
    static string D(DateOnly d) => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    static IResult? AdminOnly(HttpContext http, out Me me)
    {
        me = Security.Current(http)!;
        if (me == null) return Err(401, "Not authenticated");
        if (me.Role != Role.ADMIN) return Err(403, "You do not have permission to do this");
        return null;
    }

    static JsonElement ParseFactors(string json)
    {
        try { return JsonDocument.Parse(json).RootElement.Clone(); }
        catch (JsonException) { return JsonDocument.Parse("{}").RootElement.Clone(); }
    }

    static object ForecastDto(DemandForecast f, DemandOptions o) => new
    {
        runId = f.RunId, equipmentType = f.EquipmentType, date = D(f.ForecastDate),
        predictedDemand = f.PredictedDemand, capacityHours = f.CapacityHours, availableUnits = f.AvailableUnits,
        deficitHours = f.DeficitHours,
        ratio = f.CapacityHours > 0 ? Math.Round((double)f.PredictedDemand / f.CapacityHours, 2) : (double?)null,
        risk = DemandPlanner.Risk(f.PredictedDemand, f.CapacityHours, o),
        model = f.Model, modelVersion = f.ModelVersion, dataSource = f.DataSource, createdAt = f.CreatedAt,
    };

    static object? EqRef(int? id, IReadOnlyDictionary<int, Equipment> eq) =>
        id is int i && eq.TryGetValue(i, out var e) ? new { id = e.Id, inventoryNumber = e.InventoryNumber, title = e.Title, location = e.Location } : null;

    static object RecDto(DemandRecommendation r, IReadOnlyDictionary<int, Equipment> eq) => new
    {
        id = r.Id, runId = r.RunId, type = r.RecType, equipmentType = r.EquipmentType,
        equipment = EqRef(r.EquipmentId, eq), alternativeEquipment = EqRef(r.AlternativeEquipmentId, eq),
        date = D(r.TargetDate), windowStart = r.WindowStart, windowEnd = r.WindowEnd,
        title = r.Title, rationale = r.Rationale, factors = ParseFactors(r.Factors),
        predictedDemand = r.PredictedDemand, capacityHours = r.CapacityHours, deficitHours = r.DeficitHours,
        status = r.Status, decidedBy = r.DecidedBy, decidedAt = r.DecidedAt, decisionNote = r.DecisionNote, createdAt = r.CreatedAt,
    };

    static IResult MlError(AiServiceResponse resp)
    {
        string code = "AI_ERROR", message = "The demand forecast service could not complete the request.";
        try
        {
            using var doc = JsonDocument.Parse(resp.Json);
            if (doc.RootElement.TryGetProperty("error", out var e) && e.ValueKind == JsonValueKind.Object)
            {
                if (e.TryGetProperty("code", out var c) && c.ValueKind == JsonValueKind.String) code = c.GetString() ?? code;
                if (e.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String) message = m.GetString() ?? message;
            }
        }
        catch (JsonException) { }
        var status = resp.StatusCode is 503 or 504 ? resp.StatusCode : 502;   // 401/422 from the service are our configuration problem, not the user's
        return Err(status, "Demand forecast is temporarily unavailable. Bookings and all other functions work normally. " + message, code,
            new { mlUnavailable = true, reservationsUnaffected = true });
    }

    // ---------- POST /api/demand/forecast ----------
    static async Task<IResult> Forecast(DemandRunReq? req, HttpContext http, CoreDb core, OpsDb ops, AiClient ai,
        IOptions<LemsOptions> lemsOpt, IOptions<DemandOptions> demandOpt)
    {
        if (AdminOnly(http, out var me) is { } denied) return denied;
        var lems = lemsOpt.Value; var o = demandOpt.Value;
        var now = DateTime.Now; var today = DateOnly.FromDateTime(now);

        var ids = req?.EquipmentIds;
        if (ids != null && (ids.Count is < 1 or > 100 || ids.Any(i => i <= 0) || ids.Distinct().Count() != ids.Count))
            return Err(400, "Select between 1 and 100 unique equipment items");
        var days = req?.Days ?? 7;
        if (days is < 1 or > 7) return Err(400, "Forecast days must be between 1 and 7");
        var start = req?.StartDate ?? today;
        if (start < today || start > today.AddDays(lems.MaxDaysAhead)) return Err(400, "Start date must be today or later (within the booking horizon)");

        var all = await core.Equipment.AsNoTracking().OrderBy(e => e.InventoryNumber).ToListAsync();
        var supported = all.Where(e => TypeOf(e.InventoryNumber) != null).ToList();
        List<string> types;
        if (ids == null) types = supported.Select(e => TypeOf(e.InventoryNumber)!).Distinct().OrderBy(t => t, StringComparer.Ordinal).ToList();
        else
        {
            var picked = all.Where(e => ids.Contains(e.Id)).ToList();
            if (picked.Count != ids.Count) return Err(404, "Equipment not found");
            var bad = picked.FirstOrDefault(e => TypeOf(e.InventoryNumber) == null);
            if (bad != null) return Err(400, $"Equipment {bad.InventoryNumber} has no supported demand type");
            types = picked.Select(e => TypeOf(e.InventoryNumber)!).Distinct().OrderBy(t => t, StringComparer.Ordinal).ToList();
        }
        if (types.Count == 0) return Err(409, "There is no equipment with a supported demand type (PC, LAP, PRN, ROB, ARD, RPI, MUL)");

        // The model forecasts per equipment TYPE: one representative device per type is enough.
        var reps = types.Select(t => supported.First(e => TypeOf(e.InventoryNumber) == t))
            .Select(e => new DemandForecastDevice(e.InventoryNumber, TypeOf(e.InventoryNumber)!)).ToList();
        var resp = await ai.ForecastAsync(reps, start, days, http.RequestAborted);
        if (resp.StatusCode != 200) return MlError(resp);

        // ---- read and validate the ML answer ----
        var predicted = new Dictionary<(string, DateOnly), int>();
        string model = "", version = "", source = DemandSource.Synthetic;
        try
        {
            using var doc = JsonDocument.Parse(resp.Json);
            foreach (var el in doc.RootElement.GetProperty("forecasts").EnumerateArray())
            {
                var t = TypeOf(el.GetProperty("equipment_id").GetString() ?? "");
                var date = DateOnly.ParseExact(el.GetProperty("date").GetString() ?? "", "yyyy-MM-dd", CultureInfo.InvariantCulture);
                var p = el.GetProperty("predicted_demand").GetInt32();
                if (t == null || p < 0) throw new FormatException("bad forecast row");
                // Rows are repeated for every device of a type; the largest value is the conservative one if they ever differ.
                predicted[(t, date)] = predicted.TryGetValue((t, date), out var prev) ? Math.Max(prev, p) : p;
                model = el.GetProperty("model").GetString() ?? model;
                version = el.GetProperty("model_version").GetString() ?? version;
                source = el.GetProperty("data_source").GetString() ?? source;
            }
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            Log(http).LogWarning("Invalid demand forecast answer: {Msg}", ex.Message);
            return Err(502, "The demand forecast service returned an invalid answer. Bookings are not affected.", "INVALID_AI_RESPONSE",
                new { mlUnavailable = true, reservationsUnaffected = true });
        }
        var dates = Enumerable.Range(0, days).Select(i => start.AddDays(i)).ToList();
        if (types.Any(t => dates.Any(d => !predicted.ContainsKey((t, d)))))
            return Err(502, "The demand forecast service returned an incomplete answer. Bookings are not affected.", "INVALID_AI_RESPONSE",
                new { mlUnavailable = true, reservationsUnaffected = true });

        // ---- real capacity from inventory, status, opening hours and approved maintenance windows ----
        var open = lems.OpenHour; var close = lems.CloseHour; var hoursPerDay = Math.Max(0, close - open);
        var rangeStart = start.ToDateTime(TimeOnly.MinValue); var rangeEnd = rangeStart.AddDays(days);
        var approved = await ops.DemandRecommendations.AsNoTracking()
            .Where(r => r.RecType == RecType.MaintenanceWindow && r.Status == RecStatus.Approved && r.WindowEnd > now && r.EquipmentId != null).ToListAsync();
        int Blocked(int deviceId, DateOnly day)
        {
            var o0 = day.ToDateTime(TimeOnly.MinValue).AddHours(open); var o1 = day.ToDateTime(TimeOnly.MinValue).AddHours(close);
            return approved.Where(w => w.EquipmentId == deviceId && w.WindowStart != null && w.WindowEnd != null)
                .Sum(w => (int)Math.Max(0, (Earlier(w.WindowEnd!.Value, o1) - Later(w.WindowStart!.Value, o0)).TotalHours));
        }
        var dayRows = new List<DemandDay>();
        foreach (var t in types)
        {
            var usable = supported.Where(e => TypeOf(e.InventoryNumber) == t && e.Status != EquipmentStatus.MAINTENANCE).ToList();
            foreach (var d in dates)
            {
                var cap = usable.Sum(e => Math.Max(0, hoursPerDay - Blocked(e.Id, d)));
                dayRows.Add(new DemandDay(t, d, predicted[(t, d)], cap, usable.Count));
            }
        }

        // ---- data for the prescriptive rules ----
        var supportedIds = supported.Select(e => e.Id).ToList();
        var busy = (await ops.Bookings.AsNoTracking()
                .Where(b => supportedIds.Contains(b.EquipmentId) && b.StartTime >= rangeStart && b.StartTime < rangeEnd).Where(IsActive)
                .Select(b => new { b.EquipmentId, b.StartTime }).ToListAsync())
            .Select(b => (b.EquipmentId, b.StartTime)).ToHashSet();
        var openRepairs = (await ops.RepairRequests.AsNoTracking().Where(r => r.Status == RepairStatus.OPEN).Select(r => r.EquipmentId).ToListAsync()).ToHashSet();
        var devices = supported.Select(e => new PlannerDevice(e.Id, e.InventoryNumber, e.Title, TypeOf(e.InventoryNumber)!,
            e.Status == EquipmentStatus.MAINTENANCE, openRepairs.Contains(e.Id))).ToList();
        var histFrom = start.AddDays(-Math.Max(1, o.HistoryDays));
        var pastRows = await ops.DemandForecasts.AsNoTracking()
            .Where(f => types.Contains(f.EquipmentType) && f.ForecastDate >= histFrom && f.ForecastDate < start).OrderBy(f => f.CreatedAt).ToListAsync();
        var history = pastRows.GroupBy(f => (f.EquipmentType, f.ForecastDate)).Select(g => g.Last()).Where(f => f.DeficitHours > 0)
            .GroupBy(f => f.EquipmentType).ToDictionary(g => g.Key, g => g.Count());
        var plannedDevices = approved.Select(a => a.EquipmentId!.Value).ToHashSet();

        var drafts = new DemandPlanner(o, open, close).Plan(dayRows, devices, busy, history, plannedDevices, now);

        // ---- save (Ops only; Core is not touched) ----
        var runId = Guid.NewGuid().ToString("N");
        foreach (var r in dayRows)
            ops.DemandForecasts.Add(new DemandForecast
            {
                RunId = runId, EquipmentType = r.Type, ForecastDate = r.Date, PredictedDemand = r.Predicted, CapacityHours = r.CapacityHours,
                AvailableUnits = r.Units, DeficitHours = r.Deficit, Model = Trunc(model, 50), ModelVersion = Trunc(version, 30),
                DataSource = Trunc(source, 20), CreatedBy = me.Id, CreatedAt = now,
            });
        // The new forecast replaces recommendations nobody has decided yet; decided ones stay as history.
        foreach (var old in await ops.DemandRecommendations.Where(r => r.Status == RecStatus.Pending && types.Contains(r.EquipmentType)).ToListAsync())
            old.Status = RecStatus.Superseded;
        var recs = drafts.Select(x => new DemandRecommendation
        {
            RunId = runId, RecType = x.RecType, EquipmentType = x.EquipmentType, EquipmentId = x.EquipmentId, AlternativeEquipmentId = x.AlternativeEquipmentId,
            TargetDate = x.Date, WindowStart = x.WindowStart, WindowEnd = x.WindowEnd, Title = x.Title, Rationale = x.Rationale,
            Factors = JsonSerializer.Serialize(x.Factors), PredictedDemand = x.Predicted, CapacityHours = x.CapacityHours, DeficitHours = x.Deficit,
            Status = RecStatus.Pending, CreatedAt = now,
        }).ToList();
        ops.DemandRecommendations.AddRange(recs);
        ops.Activity.Add(new ActivityEvent
        {
            Message = $"Demand forecast {start:dd.MM.yyyy} (+{days - 1} d) for {string.Join(", ", types)}: {recs.Count} recommendation(s) to review.",
            CreatedAt = now,
        });
        try { await ops.SaveChangesAsync(); }
        catch (Exception ex)
        {
            Log(http).LogError(ex, "Could not save the demand forecast");
            return Err(503, "The forecast was computed but could not be saved. Please try again.", "DB_ERROR");
        }

        var eqById = all.ToDictionary(e => e.Id);
        var saved = await ops.DemandForecasts.AsNoTracking().Where(f => f.RunId == runId).OrderBy(f => f.EquipmentType).ThenBy(f => f.ForecastDate).ToListAsync();
        return Results.Ok(new
        {
            runId, createdAt = now, startDate = D(start), days, model, modelVersion = version, dataSource = source,
            forecasts = saved.Select(f => ForecastDto(f, o)),
            recommendations = recs.Select(r => RecDto(r, eqById)),
        });
    }

    // ---------- GET /api/demand/forecasts ----------
    static async Task<IResult> ListForecasts(string? type, int? days, string? runId, HttpContext http, OpsDb ops, IOptions<DemandOptions> demandOpt)
    {
        if (AdminOnly(http, out _) is { } denied) return denied;
        var from = DateOnly.FromDateTime(DateTime.Today).AddDays(-Math.Clamp(days ?? 14, 1, 90));
        var q = ops.DemandForecasts.AsNoTracking().Where(f => f.ForecastDate >= from);
        if (!string.IsNullOrWhiteSpace(type)) { var t = type.Trim().ToUpperInvariant(); q = q.Where(f => f.EquipmentType == t); }
        if (!string.IsNullOrWhiteSpace(runId)) { var r = runId.Trim(); q = q.Where(f => f.RunId == r); }
        var rows = await q.OrderBy(f => f.CreatedAt).ToListAsync();
        // By default the newest forecast of every (type, day) wins; with runId the run is shown as it was.
        var items = string.IsNullOrWhiteSpace(runId) ? rows.GroupBy(f => (f.EquipmentType, f.ForecastDate)).Select(g => g.Last()).ToList() : rows;
        var runs = rows.GroupBy(f => f.RunId).Select(g => new
        {
            runId = g.Key, createdAt = g.Max(f => f.CreatedAt), types = g.Select(f => f.EquipmentType).Distinct().OrderBy(x => x).ToList(),
            model = g.First().Model, modelVersion = g.First().ModelVersion, dataSource = g.First().DataSource,
        }).OrderByDescending(r => r.createdAt).Take(10).ToList();
        return Results.Ok(new
        {
            items = items.OrderBy(f => f.ForecastDate).ThenBy(f => f.EquipmentType).Select(f => ForecastDto(f, demandOpt.Value)),
            runs,
        });
    }

    // ---------- GET /api/demand/recommendations ----------
    static async Task<IResult> ListRecommendations(string? status, string? type, int? limit, HttpContext http, CoreDb core, OpsDb ops)
    {
        if (AdminOnly(http, out _) is { } denied) return denied;
        var q = ops.DemandRecommendations.AsNoTracking().AsQueryable();
        if (!string.IsNullOrWhiteSpace(status)) { var s = status.Trim().ToUpperInvariant(); q = q.Where(r => r.Status == s); }
        else q = q.Where(r => r.Status != RecStatus.Superseded);
        if (!string.IsNullOrWhiteSpace(type)) { var t = type.Trim().ToUpperInvariant(); q = q.Where(r => r.RecType == t || r.EquipmentType == t); }
        var rows = await q.OrderByDescending(r => r.CreatedAt).ThenBy(r => r.Id).Take(Math.Clamp(limit ?? 100, 1, 200)).ToListAsync();
        var eq = await core.Equipment.AsNoTracking().ToDictionaryAsync(e => e.Id);
        // pending first, then decided, newest first inside each group
        return Results.Ok(new { items = rows.OrderBy(r => r.Status == RecStatus.Pending ? 0 : 1).Select(r => RecDto(r, eq)) });
    }

    // ---------- POST /api/demand/recommendations/{id}/decision ----------
    static async Task<IResult> Decide(int id, DemandDecisionReq? req, HttpContext http, CoreDb core, OpsDb ops)
    {
        if (AdminOnly(http, out var me) is { } denied) return denied;
        var decision = req?.Decision?.Trim().ToUpperInvariant();
        if (decision != RecStatus.Approved && decision != RecStatus.Rejected) return Err(400, "Decision must be APPROVED or REJECTED");
        var note = req?.Note?.Trim() ?? "";
        if (note.Length > 500) return Err(400, "Note can have at most 500 characters");
        var rec = await ops.DemandRecommendations.FindAsync(id);
        if (rec == null) return Err(404, "Recommendation not found");
        if (rec.Status != RecStatus.Pending) return Err(409, "This recommendation has already been decided or replaced by a newer forecast");

        rec.Status = decision!; rec.DecidedBy = me.Id; rec.DecidedAt = DateTime.Now; rec.DecisionNote = note.Length == 0 ? null : note;
        // Approval only records the plan (an approved maintenance window also lowers capacity in later forecasts).
        // It never changes the equipment status: an administrator does that after checking, because MAINTENANCE cancels bookings.
        ops.Activity.Add(new ActivityEvent
        {
            Message = $"Administrator {(decision == RecStatus.Approved ? "approved" : "rejected")} the recommendation: {rec.Title}",
            CreatedAt = DateTime.Now,
        });
        try { await ops.SaveChangesAsync(); }
        catch (Exception ex)
        {
            Log(http).LogError(ex, "Could not save the decision");
            return Err(503, "The decision could not be saved. Please try again.", "DB_ERROR");
        }
        var eq = await core.Equipment.AsNoTracking().ToDictionaryAsync(e => e.Id);
        return Results.Ok(RecDto(rec, eq));
    }

    // ---------- GET /api/demand/alternatives?equipmentId=&start= (any logged-in user) ----------
    // For a student whose slot is taken: other free hours of the same equipment and other equipment that can do the job.
    static async Task<IResult> Alternatives(int? equipmentId, DateTime? start, HttpContext http, CoreDb core, OpsDb ops, IOptions<LemsOptions> lemsOpt)
    {
        if (Security.Current(http) == null) return Err(401, "Not authenticated");
        if (equipmentId is not int eid || start is not DateTime st) return Err(400, "equipmentId and start are required");
        var eq = await core.Equipment.AsNoTracking().FirstOrDefaultAsync(e => e.Id == eid);
        if (eq == null) return Err(404, "Equipment not found");
        var lems = lemsOpt.Value; var now = DateTime.Now;
        var wanted = new DateTime(st.Year, st.Month, st.Day, st.Hour, 0, 0, DateTimeKind.Unspecified);
        var maxAhead = now.AddDays(lems.MaxDaysAhead);

        // same equipment: nearest free hours within +-3 days of the wanted one
        var sameEquipment = new List<object>();
        if (eq.Status != EquipmentStatus.MAINTENANCE)
        {
            var from = wanted.Date.AddDays(-3); var to = wanted.Date.AddDays(4);
            var taken = (await ops.Bookings.AsNoTracking().Where(b => b.EquipmentId == eid && b.StartTime >= from && b.StartTime < to).Where(IsActive)
                .Select(b => b.StartTime).ToListAsync()).ToHashSet();
            var free = new List<DateTime>();
            for (var day = from; day < to; day = day.AddDays(1))
                for (var h = lems.OpenHour; h < lems.CloseHour; h++)
                {
                    var s = day.AddHours(h);
                    if (s > now && s <= maxAhead && s != wanted && !taken.Contains(s)) free.Add(s);
                }
            sameEquipment = free.OrderBy(s => Math.Abs((s - wanted).TotalMinutes)).Take(5).OrderBy(s => s)
                .Select(s => (object)new { start = s, end = s.AddHours(1) }).ToList();
        }

        // other equipment free at exactly the wanted hour: same type first, then compatible types
        var otherEquipment = new List<object>();
        var type = TypeOf(eq.InventoryNumber);
        if (type != null && wanted > now && wanted <= maxAhead)
        {
            var allowed = new List<string> { type };
            if (DemandPlanner.Compatible.TryGetValue(type, out var compat)) allowed.AddRange(compat);
            var candidates = (await core.Equipment.AsNoTracking().Where(e => e.Id != eid && e.Status != EquipmentStatus.MAINTENANCE).ToListAsync())
                .Where(e => TypeOf(e.InventoryNumber) is string t && allowed.Contains(t)).ToList();
            var candIds = candidates.Select(e => e.Id).ToList();
            var busyNow = (await ops.Bookings.AsNoTracking().Where(b => candIds.Contains(b.EquipmentId) && b.StartTime == wanted).Where(IsActive)
                .Select(b => b.EquipmentId).ToListAsync()).ToHashSet();
            otherEquipment = candidates.Where(e => !busyNow.Contains(e.Id))
                .OrderBy(e => TypeOf(e.InventoryNumber) == type ? 0 : 1).ThenBy(e => e.InventoryNumber, StringComparer.Ordinal).Take(5)
                .Select(e => (object)new
                {
                    equipmentId = e.Id, inventoryNumber = e.InventoryNumber, title = e.Title, location = e.Location,
                    sameType = TypeOf(e.InventoryNumber) == type, start = wanted, end = wanted.AddHours(1),
                }).ToList();
        }
        return Results.Ok(new { requested = new { equipmentId = eid, start = wanted }, sameEquipment, otherEquipment });
    }
}
