using System.Globalization;

namespace Lems;

/// <summary>Forecast and real capacity of one equipment TYPE on one day (both in hourly slots).</summary>
public record DemandDay(string Type, DateOnly Date, int Predicted, int CapacityHours, int Units)
{
    public int Deficit => Math.Max(0, Predicted - CapacityHours);
    public double? Ratio => CapacityHours > 0 ? (double)Predicted / CapacityHours : null;
}

public record PlannerDevice(int Id, string Inventory, string Title, string Type, bool InMaintenance, bool HasOpenRepair);

public record RecDraft(
    string RecType, string EquipmentType, int? EquipmentId, int? AlternativeEquipmentId, DateOnly Date,
    DateTime? WindowStart, DateTime? WindowEnd, string Title, string Rationale,
    Dictionary<string, object?> Factors, int Predicted, int CapacityHours, int Deficit);

/// <summary>
/// Prescriptive rules (no database, no HTTP - unit-testable). Three measures, each justified by at least two factors:
///  1. ALTERNATIVE        high demand  : factors = predicted/capacity ratio, free slots on a calmer day, compatible equipment, waiting time.
///  2. MAINTENANCE_WINDOW low demand   : factors = ratio, a free window of the required length, open repair request (priority),
///                                       bookings that day (impact), capacity left after the window.
///  3. CAPACITY_INCREASE  repeated deficit : factors = deficit days in horizon and in history, average/total shortage,
///                                       relocation candidate with low demand, unit cost (if configured).
/// The planner only PROPOSES. It never changes equipment status: that stays an administrator decision.
/// </summary>
public class DemandPlanner(DemandOptions opt, int openHour, int closeHour)
{
    /// <summary>Equipment types that can stand in for each other (assumption, see docs/demand-backend.md).</summary>
    public static readonly IReadOnlyDictionary<string, string[]> Compatible = new Dictionary<string, string[]>
    {
        ["PC"] = new[] { "LAP" }, ["LAP"] = new[] { "PC" },
        ["ARD"] = new[] { "RPI" }, ["RPI"] = new[] { "ARD" },
    };

    public static string Risk(int predicted, int capacity, DemandOptions o)
    {
        if (capacity <= 0) return predicted > 0 ? "NO_CAPACITY" : "LOW";
        if (predicted > capacity) return "DEFICIT";
        var r = (double)predicted / capacity;
        return r >= o.HighDemandRatio ? "HIGH" : r <= o.LowDemandRatio ? "LOW" : "NORMAL";
    }

    static string Pct(DemandDay d) => d.Ratio is double r ? (r * 100).ToString("0", CultureInfo.InvariantCulture) + " %" : "no capacity";
    static string Dt(DateOnly d) => d.ToString("dd.MM.yyyy", CultureInfo.InvariantCulture);
    static string Cut(string s, int max) => s.Length <= max ? s : s[..(max - 1)] + "…";

    List<DateTime> FreeStarts(int deviceId, DateOnly day, DateTime now, ISet<(int, DateTime)> busy)
    {
        var res = new List<DateTime>();
        var d0 = day.ToDateTime(TimeOnly.MinValue);
        for (var h = openHour; h < closeHour; h++)
        {
            var s = d0.AddHours(h);
            if (s > now && !busy.Contains((deviceId, s))) res.Add(s);
        }
        return res;
    }

    /// <param name="days">Forecast + capacity for the selected equipment types.</param>
    /// <param name="devices">All devices (every type), used for compatible equipment and maintenance.</param>
    /// <param name="busy">(device id, hour start) of active bookings.</param>
    /// <param name="historyDeficitDays">Per type: distinct past days (before the horizon) whose forecast showed a deficit.</param>
    /// <param name="plannedMaintenance">Devices that already have a pending or approved maintenance window.</param>
    public List<RecDraft> Plan(
        IReadOnlyList<DemandDay> days, IReadOnlyList<PlannerDevice> devices, ISet<(int, DateTime)> busy,
        IReadOnlyDictionary<string, int> historyDeficitDays, ISet<int> plannedMaintenance, DateTime now)
    {
        var drafts = new List<RecDraft>();
        var today = DateOnly.FromDateTime(now);
        var types = days.Select(d => d.Type).Distinct().OrderBy(t => t, StringComparer.Ordinal).ToList();
        foreach (var t in types) drafts.AddRange(Alternatives(t, days, devices, busy, now, today));
        drafts.AddRange(Maintenance(types, days, devices, busy, plannedMaintenance, now, today));
        foreach (var t in types) { var c = CapacityIncrease(t, days, devices, historyDeficitDays); if (c != null) drafts.Add(c); }
        return drafts;
    }

    // ---------- 1. alternative time or compatible equipment ----------
    IEnumerable<RecDraft> Alternatives(string type, IReadOnlyList<DemandDay> days, IReadOnlyList<PlannerDevice> devices,
        ISet<(int, DateTime)> busy, DateTime now, DateOnly today)
    {
        var own = devices.Where(d => d.Type == type && !d.InMaintenance).ToList();
        var rep = devices.Where(d => d.Type == type).OrderBy(d => d.Inventory, StringComparer.Ordinal).FirstOrDefault();
        var peaks = days.Where(d => d.Type == type && d.Date >= today && Risk(d.Predicted, d.CapacityHours, opt) is "HIGH" or "DEFICIT" or "NO_CAPACITY")
            .OrderByDescending(d => d.Ratio ?? double.MaxValue).ThenBy(d => d.Date).Take(opt.MaxAlternativeDays).ToList();

        foreach (var peak in peaks)
        {
            // (a) the calmest nearby day of the same type that still has free slots
            var alt = days.Where(d => d.Type == type && d.Date != peak.Date && d.Date >= today && (d.Ratio ?? 99.0) <= opt.AlternativeMaxRatio)
                .Select(d => new { Day = d, Free = own.Sum(v => FreeStarts(v.Id, d.Date, now, busy).Count) })
                .Where(x => x.Free > 0)
                .OrderBy(x => Math.Abs(x.Day.Date.DayNumber - peak.Date.DayNumber)).ThenBy(x => x.Day.Ratio)
                .FirstOrDefault();

            // (b) compatible equipment with a free slot on the same day (and, if forecast, not busy itself)
            PlannerDevice? altDev = null; var altDevFree = 0;
            if (Compatible.TryGetValue(type, out var others))
                foreach (var ot in others)
                {
                    var otDay = days.FirstOrDefault(d => d.Type == ot && d.Date == peak.Date);
                    if (otDay != null && (otDay.Ratio ?? 99.0) > opt.AlternativeMaxRatio) continue;
                    foreach (var v in devices.Where(d => d.Type == ot && !d.InMaintenance))
                    {
                        var free = FreeStarts(v.Id, peak.Date, now, busy).Count;
                        if (free > altDevFree) { altDev = v; altDevFree = free; }
                    }
                }

            if (alt == null && altDev == null) continue;   // nothing to offer: the capacity recommendation covers it

            var parts = new List<string>
            {
                $"Forecast {peak.Predicted} hourly requests for {type} on {Dt(peak.Date)} against {peak.CapacityHours} h of capacity ({Pct(peak)}" +
                (peak.Deficit > 0 ? $", expected shortage {peak.Deficit} h)." : ").")
            };
            var factors = new Dictionary<string, object?>
            {
                ["predicted"] = peak.Predicted, ["capacityHours"] = peak.CapacityHours, ["deficitHours"] = peak.Deficit,
                ["ratio"] = peak.Ratio is double r ? Math.Round(r, 2) : null, ["highDemandRatio"] = opt.HighDemandRatio,
            };
            DateTime? ws = null, we = null;
            if (alt != null)
            {
                var first = own.SelectMany(v => FreeStarts(v.Id, alt.Day.Date, now, busy)).Min();
                ws = first; we = first.AddHours(1);
                var wait = alt.Day.Date.DayNumber - peak.Date.DayNumber;
                parts.Add($"Alternative time: {Dt(alt.Day.Date)} is calmer ({alt.Day.Predicted} of {alt.Day.CapacityHours} h expected, {alt.Free} free slots, " +
                          $"{(wait > 0 ? $"{wait} day(s) later" : $"{-wait} day(s) earlier")}), first free slot {first:HH:mm}.");
                factors["alternativeDate"] = alt.Day.Date.ToString("yyyy-MM-dd");
                factors["alternativeRatio"] = alt.Day.Ratio is double ar ? Math.Round(ar, 2) : null;
                factors["alternativeFreeSlots"] = alt.Free;
                factors["waitDays"] = wait;
            }
            if (altDev != null)
            {
                parts.Add($"Compatible equipment: {altDev.Title} ({altDev.Inventory}) has {altDevFree} free slots on {Dt(peak.Date)}.");
                factors["alternativeEquipment"] = altDev.Inventory;
                factors["alternativeEquipmentFreeSlots"] = altDevFree;
            }
            yield return new RecDraft(RecType.Alternative, type, rep?.Id, altDev?.Id, peak.Date, ws, we,
                Cut($"High demand for {type} on {Dt(peak.Date)}: offer {(alt != null && altDev != null ? "another time or equipment" : alt != null ? "another time" : "compatible equipment")}", 100),
                Cut(string.Join(" ", parts), 1000), factors, peak.Predicted, peak.CapacityHours, peak.Deficit);
        }
    }

    // ---------- 2. preventive maintenance in a low-demand window ----------
    IEnumerable<RecDraft> Maintenance(List<string> types, IReadOnlyList<DemandDay> days, IReadOnlyList<PlannerDevice> devices,
        ISet<(int, DateTime)> busy, ISet<int> planned, DateTime now, DateOnly today)
    {
        var len = Math.Max(1, opt.MaintenanceWindowHours);
        var found = new List<(RecDraft Draft, bool High)>();
        foreach (var dev in devices.Where(d => types.Contains(d.Type) && !d.InMaintenance && !planned.Contains(d.Id)).OrderBy(d => d.Inventory, StringComparer.Ordinal))
        {
            (DemandDay Day, DateTime Start)? best = null;
            foreach (var day in days.Where(d => d.Type == dev.Type && d.Date > today && d.CapacityHours > 0 && (d.Ratio ?? 1.0) <= opt.LowDemandRatio
                                                && d.CapacityHours - len >= d.Predicted)
                                    .OrderBy(d => d.Ratio).ThenBy(d => d.Date))
            {
                var d0 = day.Date.ToDateTime(TimeOnly.MinValue);
                for (var h = openHour; h + len <= closeHour; h++)
                {
                    var start = d0.AddHours(h);
                    if (start <= now) continue;
                    if (Enumerable.Range(0, len).All(i => !busy.Contains((dev.Id, start.AddHours(i))))) { best = (day, start); break; }
                }
                if (best != null) break;   // days are ordered by calmness, so the first hit is the best one
            }
            if (best is not { } b) continue;

            var end = b.Start.AddHours(len);
            var dayBookings = busy.Count(x => x.Item1 == dev.Id && DateOnly.FromDateTime(x.Item2) == b.Day.Date);
            var priority = dev.HasOpenRepair ? "HIGH" : "NORMAL";
            var rationale = $"Expected demand for {dev.Type} on {Dt(b.Day.Date)} is low ({b.Day.Predicted} of {b.Day.CapacityHours} h, {Pct(b.Day)}). " +
                            $"{dev.Title} ({dev.Inventory}) has no bookings {b.Start:HH:mm}-{end:HH:mm} ({len} h window); after it the type keeps {b.Day.CapacityHours - len} h of capacity. " +
                            $"Priority {priority}{(dev.HasOpenRepair ? " (open repair request)" : "")}; {dayBookings} other booking(s) that day are not affected. " +
                            "The device stays AVAILABLE: setting MAINTENANCE would cancel its future bookings, so an administrator starts the maintenance after checking.";
            var factors = new Dictionary<string, object?>
            {
                ["predicted"] = b.Day.Predicted, ["capacityHours"] = b.Day.CapacityHours,
                ["ratio"] = b.Day.Ratio is double r ? Math.Round(r, 2) : null, ["lowDemandRatio"] = opt.LowDemandRatio,
                ["windowHours"] = len, ["capacityAfterWindow"] = b.Day.CapacityHours - len,
                ["priority"] = priority, ["openRepairRequest"] = dev.HasOpenRepair,
                ["bookingsThatDay"] = dayBookings, ["bookingsInWindow"] = 0, ["inventoryNumber"] = dev.Inventory,
            };
            found.Add((new RecDraft(RecType.MaintenanceWindow, dev.Type, dev.Id, null, b.Day.Date, b.Start, end,
                Cut($"Preventive maintenance of {dev.Inventory} on {Dt(b.Day.Date)} {b.Start:HH:mm}-{end:HH:mm}", 100),
                Cut(rationale, 1000), factors, b.Day.Predicted, b.Day.CapacityHours, b.Day.Deficit), dev.HasOpenRepair));
        }
        return found.OrderByDescending(x => x.High).Select(x => x.Draft);
    }

    // ---------- 3. more equipment when the deficit repeats ----------
    RecDraft? CapacityIncrease(string type, IReadOnlyList<DemandDay> days, IReadOnlyList<PlannerDevice> devices,
        IReadOnlyDictionary<string, int> history)
    {
        var mine = days.Where(d => d.Type == type).OrderBy(d => d.Date).ToList();
        var deficitDays = mine.Where(d => d.Deficit > 0).ToList();
        var past = history.TryGetValue(type, out var h) ? h : 0;
        if (deficitDays.Count == 0 || deficitDays.Count + past < opt.RepeatedDeficitDays) return null;

        var perUnit = Math.Max(1, closeHour - openHour);
        var total = deficitDays.Sum(d => d.Deficit);
        var avg = (double)total / deficitDays.Count;
        var peak = deficitDays.OrderByDescending(d => d.Deficit).First();
        var extra = Math.Max(1, (int)Math.Ceiling(avg / perUnit));
        var units = mine.Max(d => d.Units);

        // relocation: a compatible type that is calm on every forecast day and owns a spare unit
        string? relocate = null;
        if (Compatible.TryGetValue(type, out var others))
            foreach (var ot in others)
            {
                var od = days.Where(d => d.Type == ot).ToList();
                var count = devices.Count(d => d.Type == ot && !d.InMaintenance);
                if (od.Count > 0 && count >= 2 && od.All(d => (d.Ratio ?? 99.0) <= opt.LowDemandRatio)) { relocate = ot; break; }
            }

        var cost = opt.UnitCostEur.TryGetValue(type, out var c) ? c : (decimal?)null;
        var text = $"{type} is short of capacity on {deficitDays.Count} of {mine.Count} forecast days" +
                   (past > 0 ? $" and on {past} further day(s) of the last {opt.HistoryDays}" : "") +
                   $": about {total} h of unmet demand this horizon (average {avg:0.#} h per deficit day, peak {peak.Deficit} h on {Dt(peak.Date)}), with {units} available unit(s). " +
                   (relocate != null ? $"Option 1: move one spare {relocate} unit (that type has low demand). " : "") +
                   $"Option {(relocate != null ? 2 : 1)}: add about {extra} unit(s) of {type}. " +
                   (cost != null ? $"Estimated cost {cost * extra:0} EUR." : "Cost of a unit is not tracked in LEMS - estimate it before deciding.");
        var factors = new Dictionary<string, object?>
        {
            ["deficitDaysInHorizon"] = deficitDays.Count, ["horizonDays"] = mine.Count, ["deficitDaysInHistory"] = past,
            ["repeatedDeficitThreshold"] = opt.RepeatedDeficitDays, ["totalDeficitHours"] = total,
            ["averageDeficitHours"] = Math.Round(avg, 1), ["peakDeficitHours"] = peak.Deficit, ["availableUnits"] = units,
            ["suggestedExtraUnits"] = extra, ["relocateFromType"] = relocate,
            ["estimatedCostEur"] = cost != null ? cost * extra : null,
        };
        var rep = devices.Where(d => d.Type == type).OrderBy(d => d.Inventory, StringComparer.Ordinal).FirstOrDefault();
        return new RecDraft(RecType.CapacityIncrease, type, rep?.Id, null, peak.Date, null, null,
            Cut($"Repeated shortage of {type}: {(relocate != null ? "relocate or add" : "add")} ~{extra} unit(s)", 100),
            Cut(text, 1000), factors, peak.Predicted, peak.CapacityHours, peak.Deficit);
    }
}
