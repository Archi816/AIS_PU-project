using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Lems.Tests;

// =====================================================================================
//  Prescriptive logic: no database, no HTTP.
// =====================================================================================
public class DemandPlannerTests
{
    static readonly DateTime Now = new(2026, 12, 1, 6, 0, 0);       // before opening hours, so every slot of today is still ahead
    static readonly DateOnly Today = DateOnly.FromDateTime(Now);
    static readonly DemandOptions Opt = new();
    static DemandPlanner Planner() => new(Opt, 8, 20);

    static List<DemandDay> Days(string type, int capacity, params int[] predicted) =>
        predicted.Select((p, i) => new DemandDay(type, Today.AddDays(i), p, capacity, 1)).ToList();

    static PlannerDevice Dev(int id, string inv, string type, bool maint = false, bool repair = false) =>
        new(id, inv, "Device " + inv, type, maint, repair);

    static List<RecDraft> Run(IReadOnlyList<DemandDay> days, IReadOnlyList<PlannerDevice> devices, ISet<(int, DateTime)>? busy = null,
        IReadOnlyDictionary<string, int>? history = null, ISet<int>? planned = null) =>
        Planner().Plan(days, devices, busy ?? new HashSet<(int, DateTime)>(), history ?? new Dictionary<string, int>(), planned ?? new HashSet<int>(), Now);

    [Fact] public void Deficit_is_demand_minus_capacity_and_never_negative()
    {
        Assert.Equal(3, new DemandDay("PRN", Today, 15, 12, 1).Deficit);    // example of the assignment: capacity 12 h, demand 15
        Assert.Equal(6, new DemandDay("PRN", Today, 42, 36, 3).Deficit);    // 42 requests vs 36 slots
        Assert.Equal(0, new DemandDay("PRN", Today, 5, 12, 1).Deficit);
    }

    [Fact] public void Risk_levels_follow_the_thresholds()
    {
        Assert.Equal("DEFICIT", DemandPlanner.Risk(15, 12, Opt));
        Assert.Equal("HIGH", DemandPlanner.Risk(11, 12, Opt));
        Assert.Equal("NORMAL", DemandPlanner.Risk(7, 12, Opt));
        Assert.Equal("LOW", DemandPlanner.Risk(3, 12, Opt));
        Assert.Equal("NO_CAPACITY", DemandPlanner.Risk(4, 0, Opt));
    }

    [Fact] public void High_demand_offers_a_calmer_day_with_free_slots()
    {
        var recs = Run(Days("PRN", 12, 15, 14, 3, 4, 5, 6, 5), new[] { Dev(1, "PRN-001", "PRN") });
        var alt = recs.Where(r => r.RecType == RecType.Alternative).ToList();
        Assert.NotEmpty(alt);
        Assert.All(alt, r => Assert.NotNull(r.WindowStart));
        Assert.Contains(alt, r => r.Date == Today.AddDays(1) && DateOnly.FromDateTime(r.WindowStart!.Value) == Today.AddDays(2));   // nearest calm day
    }

    [Fact] public void High_demand_offers_compatible_equipment_when_it_is_free()
    {
        var devices = new[] { Dev(1, "PC-001", "PC"), Dev(2, "LAP-001", "LAP") };
        var recs = Run(Days("PC", 12, 20, 20, 20, 20, 20, 20, 20), devices);
        var alt = Assert.Single(recs, r => r.RecType == RecType.Alternative && r.Date == Today);
        Assert.Equal(2, alt.AlternativeEquipmentId);
    }

    [Fact] public void High_demand_without_any_alternative_gives_no_alternative_recommendation()
    {
        var recs = Run(Days("PRN", 12, 20, 20, 20, 20, 20, 20, 20), new[] { Dev(1, "PRN-001", "PRN") });
        Assert.DoesNotContain(recs, r => r.RecType == RecType.Alternative);
    }

    [Fact] public void Low_demand_proposes_a_free_maintenance_window_of_the_configured_length()
    {
        var recs = Run(Days("PRN", 12, 10, 3, 4, 8, 9, 9, 9), new[] { Dev(1, "PRN-001", "PRN") });
        var m = Assert.Single(recs, r => r.RecType == RecType.MaintenanceWindow);
        Assert.Equal(Today.AddDays(1), m.Date);                                    // calmest day (3 of 12 h)
        Assert.Equal(Opt.MaintenanceWindowHours, (m.WindowEnd!.Value - m.WindowStart!.Value).TotalHours);
        Assert.Equal(1, m.EquipmentId);
    }

    [Fact] public void Maintenance_window_avoids_booked_hours_and_never_touches_bookings()
    {
        var d1 = Today.AddDays(1).ToDateTime(TimeOnly.MinValue);
        var busy = new HashSet<(int, DateTime)> { (1, d1.AddHours(8)), (1, d1.AddHours(9)), (1, d1.AddHours(10)) };   // 8:00-11:00 taken
        var recs = Run(Days("PRN", 12, 10, 3, 4, 8, 9, 9, 9), new[] { Dev(1, "PRN-001", "PRN") }, busy);
        var m = Assert.Single(recs, r => r.RecType == RecType.MaintenanceWindow);
        Assert.True(m.WindowStart >= d1.AddHours(11));
        for (var h = m.WindowStart!.Value; h < m.WindowEnd!.Value; h = h.AddHours(1)) Assert.DoesNotContain((1, h), busy);
    }

    [Fact] public void No_maintenance_window_when_there_is_no_free_block()
    {
        var busy = new HashSet<(int, DateTime)>();
        for (var d = 1; d < 7; d++)
            for (var h = 8; h < 20; h += 3)   // one booking in every 3-hour block of every future day
                busy.Add((1, Today.AddDays(d).ToDateTime(TimeOnly.MinValue).AddHours(h + 1)));
        var recs = Run(Days("PRN", 12, 10, 3, 4, 3, 2, 3, 2), new[] { Dev(1, "PRN-001", "PRN") }, busy);
        Assert.DoesNotContain(recs, r => r.RecType == RecType.MaintenanceWindow);
    }

    [Fact] public void Maintenance_priority_is_high_with_an_open_repair_and_listed_first()
    {
        var devices = new[] { Dev(1, "PRN-001", "PRN"), Dev(2, "PRN-002", "PRN", repair: true) };
        var recs = Run(Days("PRN", 24, 3, 3, 3, 3, 3, 3, 3), devices).Where(r => r.RecType == RecType.MaintenanceWindow).ToList();
        Assert.Equal(2, recs.Count);
        Assert.Equal(2, recs[0].EquipmentId);
        Assert.Equal("HIGH", recs[0].Factors["priority"]);
    }

    [Fact] public void Equipment_in_maintenance_or_with_a_planned_window_gets_no_new_window()
    {
        var devices = new[] { Dev(1, "PRN-001", "PRN", maint: true), Dev(2, "PRN-002", "PRN") };
        var recs = Run(Days("PRN", 12, 3, 3, 3, 3, 3, 3, 3), devices, planned: new HashSet<int> { 2 });
        Assert.DoesNotContain(recs, r => r.RecType == RecType.MaintenanceWindow);
    }

    [Fact] public void Repeated_deficit_recommends_more_capacity()
    {
        var recs = Run(Days("PRN", 12, 15, 16, 17, 14, 13, 14, 15), new[] { Dev(1, "PRN-001", "PRN") });
        var c = Assert.Single(recs, r => r.RecType == RecType.CapacityIncrease);
        Assert.Equal(7, c.Factors["deficitDaysInHorizon"]);
        Assert.True((int)c.Factors["suggestedExtraUnits"]! >= 1);
    }

    [Fact] public void Two_deficit_days_are_not_yet_repeated_unless_history_adds_up()
    {
        var days = Days("PRN", 12, 15, 14, 3, 4, 5, 6, 5);
        var devices = new[] { Dev(1, "PRN-001", "PRN") };
        Assert.DoesNotContain(Run(days, devices), r => r.RecType == RecType.CapacityIncrease);
        Assert.Contains(Run(days, devices, history: new Dictionary<string, int> { ["PRN"] = 1 }), r => r.RecType == RecType.CapacityIncrease);
    }

    [Fact] public void Capacity_recommendation_suggests_relocation_from_a_calm_compatible_type()
    {
        var days = Days("PC", 12, 20, 20, 20, 20, 20, 20, 20).Concat(Days("LAP", 24, 2, 2, 2, 2, 2, 2, 2)).ToList();
        var devices = new[] { Dev(1, "PC-001", "PC"), Dev(2, "LAP-001", "LAP"), Dev(3, "LAP-002", "LAP") };
        var c = Assert.Single(Run(days, devices), r => r.RecType == RecType.CapacityIncrease);
        Assert.Equal("LAP", c.Factors["relocateFromType"]);
    }

    [Fact] public void Every_recommendation_has_a_rationale_and_at_least_two_factors()
    {
        var days = Days("PC", 12, 20, 3, 3, 20, 20, 20, 3).Concat(Days("LAP", 12, 2, 2, 2, 2, 2, 2, 2)).ToList();
        var devices = new[] { Dev(1, "PC-001", "PC"), Dev(2, "LAP-001", "LAP") };
        var recs = Run(days, devices);
        Assert.Contains(recs, r => r.RecType == RecType.Alternative);
        Assert.Contains(recs, r => r.RecType == RecType.MaintenanceWindow);
        Assert.Contains(recs, r => r.RecType == RecType.CapacityIncrease);
        Assert.All(recs, r =>
        {
            Assert.False(string.IsNullOrWhiteSpace(r.Rationale));
            Assert.True(r.Factors.Count >= 2);
            Assert.True(r.Title.Length <= 100 && r.Rationale.Length <= 1000);
        });
    }
}

// =====================================================================================
//  API: the Python service is replaced by an in-memory fake (no network, no ports).
// =====================================================================================
public class DemandMlFactory : LemsFactory
{
    /// <summary>What the fake ML service does with a request. Null = answer like the real service with the default demand rule.</summary>
    public Func<HttpRequestMessage, Task<HttpResponseMessage>>? Ml { get; set; }

    sealed class Handler(DemandMlFactory owner) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            (owner.Ml ?? DefaultMl)(request);
    }

    /// <summary>PRN: 40 every day (permanent deficit). PC: 20 today, then 3. Everything else: 2.</summary>
    public static async Task<HttpResponseMessage> DefaultMl(HttpRequestMessage request)
    {
        using var doc = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
        var start = DateOnly.Parse(doc.RootElement.GetProperty("start_date").GetString()!);
        var days = doc.RootElement.GetProperty("days").GetInt32();
        var rows = new List<object>();
        foreach (var e in doc.RootElement.GetProperty("equipment").EnumerateArray())
            for (var i = 0; i < days; i++)
            {
                var type = e.GetProperty("equipment_type").GetString();
                rows.Add(new
                {
                    equipment_id = e.GetProperty("equipment_id").GetString(), date = start.AddDays(i).ToString("yyyy-MM-dd"),
                    predicted_demand = type == "PRN" ? 40 : type == "PC" ? (i == 0 ? 20 : 3) : 2,
                    model = "random forest", model_version = "v1", data_source = "synthetic",
                });
            }
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(new { forecasts = rows }), Encoding.UTF8, "application/json"),
        };
    }

    protected override void ConfigureWebHost(IWebHostBuilder b)
    {
        base.ConfigureWebHost(b);
        b.ConfigureAppConfiguration((_, cfg) => cfg.AddInMemoryCollection(new Dictionary<string, string?> { ["AiService:ServiceKey"] = "test-service-key" }));
        b.ConfigureTestServices(s => s.AddHttpClient("ai").ConfigurePrimaryHttpMessageHandler(() => new Handler(this)));
    }
}

public class DemandApiTests : IClassFixture<DemandMlFactory>
{
    readonly DemandMlFactory f;
    public DemandApiTests(DemandMlFactory f) { this.f = f; f.Ml = null; }

    static async Task<JsonElement> Json(HttpResponseMessage r) => JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement.Clone();
    static string Today => DateTime.Today.ToString("yyyy-MM-dd");

    async Task<JsonElement> RunForecast(HttpClient admin)
    {
        var r = await admin.PostAsJsonAsync("/api/demand/forecast", new { startDate = Today, days = 7 });
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        return await Json(r);
    }

    int EquipmentId(string inventory)
    {
        using var scope = f.Services.CreateScope();
        return scope.ServiceProvider.GetRequiredService<CoreDb>().Equipment.Single(e => e.InventoryNumber == inventory).Id;
    }

    [Fact] public async Task Forecast_needs_an_administrator()
    {
        var body = new { startDate = Today, days = 7 };
        Assert.Equal(HttpStatusCode.Unauthorized, (await f.NewClient().PostAsJsonAsync("/api/demand/forecast", body)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await (await f.Student()).PostAsJsonAsync("/api/demand/forecast", body)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await (await f.Student()).GetAsync("/api/demand/recommendations")).StatusCode);
    }

    [Fact] public async Task Forecast_saves_per_type_rows_with_real_capacity_and_all_three_recommendation_types()
    {
        var admin = await f.Admin();
        var run = await RunForecast(admin);
        var rows = run.GetProperty("forecasts").EnumerateArray().ToList();
        Assert.Equal(7 * 7, rows.Count);                                         // 7 equipment types x 7 days
        Assert.All(rows, r => Assert.Equal(12, r.GetProperty("capacityHours").GetInt32()));   // one unit, open 8-20
        var prn = rows.First(r => r.GetProperty("equipmentType").GetString() == "PRN");
        Assert.Equal(40, prn.GetProperty("predictedDemand").GetInt32());
        Assert.Equal(28, prn.GetProperty("deficitHours").GetInt32());            // 40 - 12
        Assert.Equal("DEFICIT", prn.GetProperty("risk").GetString());
        Assert.Equal("synthetic", prn.GetProperty("dataSource").GetString());

        var recs = run.GetProperty("recommendations").EnumerateArray().ToList();
        foreach (var type in new[] { "ALTERNATIVE", "MAINTENANCE_WINDOW", "CAPACITY_INCREASE" })
            Assert.Contains(recs, r => r.GetProperty("type").GetString() == type);
        Assert.All(recs, r =>
        {
            Assert.Equal("PENDING", r.GetProperty("status").GetString());
            Assert.False(string.IsNullOrWhiteSpace(r.GetProperty("rationale").GetString()));
            Assert.True(r.GetProperty("factors").EnumerateObject().Count() >= 2);
        });

        var history = await Json(await admin.GetAsync("/api/demand/forecasts?days=14"));
        Assert.Equal(49, history.GetProperty("items").GetArrayLength());
        Assert.True(history.GetProperty("runs").GetArrayLength() >= 1);
    }

    [Fact] public async Task A_new_run_replaces_undecided_recommendations()
    {
        var admin = await f.Admin();
        await RunForecast(admin);
        var second = await RunForecast(admin);
        var pending = await Json(await admin.GetAsync("/api/demand/recommendations?status=PENDING"));
        Assert.All(pending.GetProperty("items").EnumerateArray(), r => Assert.Equal(second.GetProperty("runId").GetString(), r.GetProperty("runId").GetString()));
        var superseded = await Json(await admin.GetAsync("/api/demand/recommendations?status=SUPERSEDED"));
        Assert.True(superseded.GetProperty("items").GetArrayLength() > 0);
    }

    [Fact] public async Task Decision_is_stored_once_and_does_not_change_equipment_status()
    {
        var admin = await f.Admin();
        var run = await RunForecast(admin);
        var rec = run.GetProperty("recommendations").EnumerateArray().First(r => r.GetProperty("type").GetString() == "MAINTENANCE_WINDOW");
        var id = rec.GetProperty("id").GetInt32();
        var deviceId = rec.GetProperty("equipment").GetProperty("id").GetInt32();

        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync($"/api/demand/recommendations/{id}/decision", new { decision = "MAYBE" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await (await f.Student()).PostAsJsonAsync($"/api/demand/recommendations/{id}/decision", new { decision = "APPROVED" })).StatusCode);
        var ok = await admin.PostAsJsonAsync($"/api/demand/recommendations/{id}/decision", new { decision = "APPROVED", note = "Checked with the lab technician" });
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        var body = await Json(ok);
        Assert.Equal("APPROVED", body.GetProperty("status").GetString());
        Assert.Equal("Checked with the lab technician", body.GetProperty("decisionNote").GetString());
        Assert.Equal(HttpStatusCode.Conflict, (await admin.PostAsJsonAsync($"/api/demand/recommendations/{id}/decision", new { decision = "REJECTED" })).StatusCode);

        using var scope = f.Services.CreateScope();
        Assert.Equal(EquipmentStatus.AVAILABLE, scope.ServiceProvider.GetRequiredService<CoreDb>().Equipment.Single(e => e.Id == deviceId).Status);
        var stored = scope.ServiceProvider.GetRequiredService<OpsDb>().DemandRecommendations.Single(r => r.Id == id);
        Assert.Equal(RecStatus.Approved, stored.Status);
        Assert.NotNull(stored.DecidedBy);
    }

    [Fact] public async Task Ml_outage_gives_a_clear_error_and_bookings_keep_working()
    {
        f.Ml = _ => throw new HttpRequestException("ML service is down");
        var admin = await f.Admin();
        var r = await admin.PostAsJsonAsync("/api/demand/forecast", new { startDate = Today, days = 7 });
        Assert.Equal(HttpStatusCode.ServiceUnavailable, r.StatusCode);
        var body = await Json(r);
        Assert.Contains("Bookings", body.GetProperty("error").GetString());
        Assert.True(body.GetProperty("extra").GetProperty("reservationsUnaffected").GetBoolean());

        var student = await f.Student();
        var booking = await student.PostAsJsonAsync("/api/bookings", new { equipmentId = EquipmentId("ARD-001"), start = DateTime.Today.AddDays(5).AddHours(10), description = "Works without ML" });
        Assert.Equal(HttpStatusCode.OK, booking.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await admin.GetAsync("/api/demand/forecasts")).StatusCode);   // reading saved results needs no ML
    }

    [Fact] public async Task Invalid_ml_answer_is_reported_and_nothing_is_saved()
    {
        f.Ml = _ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"forecasts\":[]}", Encoding.UTF8, "application/json") });
        var admin = await f.Admin();
        var before = (await Json(await admin.GetAsync("/api/demand/forecasts"))).GetProperty("items").GetArrayLength();
        var r = await admin.PostAsJsonAsync("/api/demand/forecast", new { equipmentIds = new[] { EquipmentId("PC-001") }, startDate = Today, days = 3 });
        Assert.Equal(HttpStatusCode.BadGateway, r.StatusCode);
        Assert.Equal(before, (await Json(await admin.GetAsync("/api/demand/forecasts"))).GetProperty("items").GetArrayLength());
    }

    [Fact] public async Task Taken_slot_is_recorded_as_unmet_demand_once_and_alternatives_are_offered()
    {
        var eq = EquipmentId("ROB-001");
        var slot = DateTime.Today.AddDays(7).AddHours(9);
        var first = await f.Student();
        Assert.Equal(HttpStatusCode.OK, (await first.PostAsJsonAsync("/api/bookings", new { equipmentId = eq, start = slot, description = "Experiment" })).StatusCode);

        var other = f.NewClient();
        await other.PostAsJsonAsync("/api/auth/register", new { email = "eva.demand@student.tuke.sk", password = "Passw0rd!x", confirmPassword = "Passw0rd!x" });
        await other.PostAsJsonAsync("/api/auth/login", new { email = "eva.demand@student.tuke.sk", password = "Passw0rd!x" });
        for (var attempt = 0; attempt < 2; attempt++)   // the second try for the same hour must not count again
            Assert.Equal(HttpStatusCode.Conflict, (await other.PostAsJsonAsync("/api/bookings", new { equipmentId = eq, start = slot, description = "Same hour" })).StatusCode);

        using (var scope = f.Services.CreateScope())
        {
            var rows = scope.ServiceProvider.GetRequiredService<OpsDb>().DemandRequests.Where(r => r.EquipmentId == eq && r.RequestedStart == slot).ToList();
            Assert.Equal(2, rows.Count);   // the successful student + one unmet request
            Assert.Contains(rows, r => r.Result == DemandResult.Accepted);
            Assert.Single(rows, r => r.Result == DemandResult.SlotUnavailable);
            Assert.All(rows, r => Assert.Equal(DemandSource.Real, r.DataSource));
        }

        var alt = await Json(await other.GetAsync($"/api/demand/alternatives?equipmentId={eq}&start={slot:yyyy-MM-ddTHH:mm:ss}"));
        var same = alt.GetProperty("sameEquipment").EnumerateArray().ToList();
        Assert.NotEmpty(same);
        Assert.DoesNotContain(same, s => s.GetProperty("start").GetDateTime() == slot);   // the taken hour is not offered
        Assert.Equal(HttpStatusCode.Unauthorized, (await f.NewClient().GetAsync($"/api/demand/alternatives?equipmentId={eq}&start={slot:s}")).StatusCode);
    }

    [Fact] public async Task Alternatives_include_compatible_equipment_that_is_free()
    {
        var pc = EquipmentId("PC-001");
        var slot = DateTime.Today.AddDays(8).AddHours(10);
        var student = await f.Student();
        var alt = await Json(await student.GetAsync($"/api/demand/alternatives?equipmentId={pc}&start={slot:yyyy-MM-ddTHH:mm:ss}"));
        Assert.Contains(alt.GetProperty("otherEquipment").EnumerateArray(), e => e.GetProperty("inventoryNumber").GetString() == "LAP-001");
    }

    [Fact] public async Task Ops_schema_upgrade_is_safe_to_repeat()
    {
        using var scope = f.Services.CreateScope();
        var ops = scope.ServiceProvider.GetRequiredService<OpsDb>();
        SchemaUpgrade.Ops(ops, scope.ServiceProvider.GetRequiredService<ILoggerFactory>().CreateLogger("test"));
        SchemaUpgrade.Ops(ops, scope.ServiceProvider.GetRequiredService<ILoggerFactory>().CreateLogger("test"));
        Assert.True(ops.DemandRequests.Count() >= 0 && ops.DemandForecasts.Count() >= 0 && ops.DemandRecommendations.Count() >= 0);
        await Task.CompletedTask;
    }
}
