using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lems.Tests;

// =====================================================================================
//  Assignment 2, member 4: the five integration scenarios of the assignment, each one a
//  complete story through the real HTTP API (cookie login, CSRF headers, both databases).
//  Only the Python ML service is replaced by the in-memory fake of DemandMlFactory
//  (PRN: 40 requests every day, PC: 20 today and then 3, all other types: 2).
//
//   1. High demand            -> alternative terms or equipment
//   2. Low demand, free time  -> a window for preventive maintenance
//   3. Repeated deficit       -> recommendation to increase capacity
//   4. ML outage              -> bookings keep working, readable error
//   5. Approval               -> decision and forecast are stored in the database
// =====================================================================================
public class DemandScenarioTests : IClassFixture<DemandMlFactory>
{
    readonly DemandMlFactory f;
    public DemandScenarioTests(DemandMlFactory f) { this.f = f; f.Ml = null; }

    static async Task<JsonElement> Json(HttpResponseMessage r) => JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement.Clone();
    static string Today => DateTime.Today.ToString("yyyy-MM-dd");
    static bool IsNull(JsonElement e, string name) => !e.TryGetProperty(name, out var v) || v.ValueKind == JsonValueKind.Null;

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
    static List<JsonElement> Recs(JsonElement run, string type, string? equipmentType = null) =>
        run.GetProperty("recommendations").EnumerateArray()
           .Where(r => r.GetProperty("type").GetString() == type && (equipmentType == null || r.GetProperty("equipmentType").GetString() == equipmentType)).ToList();

    async Task<HttpClient> NewStudent(string email)
    {
        var c = f.NewClient();
        await c.PostAsJsonAsync("/api/auth/register", new { email, password = "Passw0rd!x", confirmPassword = "Passw0rd!x" });
        Assert.Equal(HttpStatusCode.OK, (await c.PostAsJsonAsync("/api/auth/login", new { email, password = "Passw0rd!x" })).StatusCode);
        return c;
    }

    // ---------------------------------------------------------------- 1
    [Fact] public async Task Scenario1_high_demand_gives_alternative_terms_or_equipment()
    {
        var admin = await f.Admin();
        var run = await RunForecast(admin);

        // forecast: PC needs 20 hours today, one unit offers 12 -> deficit 8
        var pcToday = run.GetProperty("forecasts").EnumerateArray().First(r => r.GetProperty("equipmentType").GetString() == "PC" && r.GetProperty("date").GetString() == Today);
        Assert.Equal(20, pcToday.GetProperty("predictedDemand").GetInt32());
        Assert.Equal(8, pcToday.GetProperty("deficitHours").GetInt32());
        Assert.Equal("DEFICIT", pcToday.GetProperty("risk").GetString());

        // recommendation: a calmer day or a compatible device, with a reason and at least two factors
        var alt = Recs(run, "ALTERNATIVE", "PC");
        Assert.NotEmpty(alt);
        Assert.All(alt, r =>
        {
            Assert.False(IsNull(r, "windowStart") && IsNull(r, "alternativeEquipment"), "an alternative must name a time or a device");
            Assert.False(string.IsNullOrWhiteSpace(r.GetProperty("rationale").GetString()));
            Assert.True(r.GetProperty("factors").EnumerateObject().Count() >= 2);
            Assert.Equal("PENDING", r.GetProperty("status").GetString());
        });

        // student side: the hour is taken -> nearby hours of the same equipment and the compatible laptop are offered
        var pc = EquipmentId("PC-001");
        var slot = DateTime.Today.AddDays(9).AddHours(9);
        Assert.Equal(HttpStatusCode.OK, (await (await f.Student()).PostAsJsonAsync("/api/bookings", new { equipmentId = pc, start = slot, description = "First" })).StatusCode);
        var eva = await NewStudent("scenario1.eva@student.tuke.sk");
        Assert.Equal(HttpStatusCode.Conflict, (await eva.PostAsJsonAsync("/api/bookings", new { equipmentId = pc, start = slot, description = "Same hour" })).StatusCode);
        var offer = await Json(await eva.GetAsync($"/api/demand/alternatives?equipmentId={pc}&start={slot:yyyy-MM-ddTHH:mm:ss}"));
        Assert.NotEmpty(offer.GetProperty("sameEquipment").EnumerateArray());
        Assert.DoesNotContain(offer.GetProperty("sameEquipment").EnumerateArray(), s => s.GetProperty("start").GetDateTime() == slot);
        Assert.Contains(offer.GetProperty("otherEquipment").EnumerateArray(), e => e.GetProperty("inventoryNumber").GetString() == "LAP-001");
    }

    // ---------------------------------------------------------------- 2
    [Fact] public async Task Scenario2_low_demand_and_free_time_proposes_a_maintenance_window()
    {
        var admin = await f.Admin();
        // one real booking, so that the proposed window has something to avoid
        var ard = EquipmentId("ARD-001");
        var booked = DateTime.Today.AddDays(2).AddHours(10);
        Assert.Equal(HttpStatusCode.OK, (await (await f.Student()).PostAsJsonAsync("/api/bookings", new { equipmentId = ard, start = booked, description = "Busy hour" })).StatusCode);

        var run = await RunForecast(admin);
        var windows = Recs(run, "MAINTENANCE_WINDOW");
        Assert.NotEmpty(windows);

        var all = (await Json(await admin.GetAsync("/api/bookings"))).EnumerateArray().ToList();
        foreach (var w in windows)
        {
            var from = w.GetProperty("windowStart").GetDateTime(); var to = w.GetProperty("windowEnd").GetDateTime();
            Assert.Equal(3, (to - from).TotalHours);                                          // configured window length
            Assert.True(from > DateTime.Now && from < DateTime.Today.AddDays(8));             // in the future, inside the 7-day horizon
            var device = w.GetProperty("equipment").GetProperty("id").GetInt32();
            var clash = all.Where(b => b.GetProperty("equipmentId").GetInt32() == device)
                           .Where(b => b.GetProperty("status").GetString() is "PENDING" or "CONFIRMED" or "IN_PROGRESS")
                           .Where(b => b.GetProperty("start").GetDateTime() < to && b.GetProperty("end").GetDateTime() > from);
            Assert.Empty(clash);                                                              // never on top of a booking
            Assert.Contains(w.GetProperty("factors").EnumerateObject(), p => p.Name == "priority");
            Assert.False(string.IsNullOrWhiteSpace(w.GetProperty("rationale").GetString()));
        }

        // the proposal alone changes nothing: the equipment is still available and the booking is still there
        using var scope = f.Services.CreateScope();
        Assert.DoesNotContain(scope.ServiceProvider.GetRequiredService<CoreDb>().Equipment.ToList(), e => e.Status == EquipmentStatus.MAINTENANCE);
    }

    // ---------------------------------------------------------------- 3
    [Fact] public async Task Scenario3_repeated_deficit_recommends_more_capacity()
    {
        var admin = await f.Admin();
        var run = await RunForecast(admin);

        var prnDays = run.GetProperty("forecasts").EnumerateArray().Where(r => r.GetProperty("equipmentType").GetString() == "PRN").ToList();
        Assert.Equal(7, prnDays.Count);
        Assert.All(prnDays, d => Assert.Equal("DEFICIT", d.GetProperty("risk").GetString()));   // 40 h of demand against 12 h

        var more = Assert.Single(Recs(run, "CAPACITY_INCREASE", "PRN"));
        var factors = more.GetProperty("factors");
        Assert.True(factors.GetProperty("deficitDaysInHorizon").GetInt32() >= 3);
        Assert.True(factors.GetProperty("suggestedExtraUnits").GetInt32() >= 1);
        Assert.True(more.GetProperty("deficitHours").GetInt32() > 0);
        Assert.False(string.IsNullOrWhiteSpace(more.GetProperty("rationale").GetString()));
        Assert.Equal("PENDING", more.GetProperty("status").GetString());
        // quiet types (2 h of 12 h) do not get a capacity recommendation
        Assert.Empty(Recs(run, "CAPACITY_INCREASE", "ARD"));
    }

    // ---------------------------------------------------------------- 4
    [Fact] public async Task Scenario4_ml_outage_keeps_bookings_working_and_gives_a_readable_error()
    {
        var admin = await f.Admin();
        await RunForecast(admin);                                                                 // something is already saved
        var savedBefore = (await Json(await admin.GetAsync("/api/demand/forecasts"))).GetProperty("items").GetArrayLength();
        Assert.True(savedBefore > 0);

        f.Ml = _ => throw new HttpRequestException("connection refused");
        var down = await admin.PostAsJsonAsync("/api/demand/forecast", new { startDate = Today, days = 7 });
        Assert.Equal(HttpStatusCode.ServiceUnavailable, down.StatusCode);
        var body = await Json(down);
        Assert.Contains("Bookings and all other functions work normally", body.GetProperty("error").GetString());
        Assert.True(body.GetProperty("extra").GetProperty("mlUnavailable").GetBoolean());
        Assert.True(body.GetProperty("extra").GetProperty("reservationsUnaffected").GetBoolean());

        // everything else works: list equipment, book, see the booking, cancel it, read the saved forecast
        var student = await f.Student();
        Assert.Equal(HttpStatusCode.OK, (await student.GetAsync("/api/equipment")).StatusCode);
        var created = await student.PostAsJsonAsync("/api/bookings", new { equipmentId = EquipmentId("MUL-001"), start = DateTime.Today.AddDays(4).AddHours(11), description = "ML is down" });
        Assert.Equal(HttpStatusCode.OK, created.StatusCode);
        var mine = (await Json(await student.GetAsync("/api/bookings"))).EnumerateArray().ToList();
        Assert.Contains(mine, b => b.GetProperty("description").GetString() == "ML is down");
        Assert.Equal(savedBefore, (await Json(await admin.GetAsync("/api/demand/forecasts"))).GetProperty("items").GetArrayLength());   // nothing lost, nothing half-saved
        Assert.Equal(HttpStatusCode.OK, (await admin.GetAsync("/api/demand/recommendations")).StatusCode);

        // after the service is back the next run works again
        f.Ml = null;
        Assert.Equal(HttpStatusCode.OK, (await admin.PostAsJsonAsync("/api/demand/forecast", new { startDate = Today, days = 7 })).StatusCode);
    }

    // ---------------------------------------------------------------- 5
    [Fact] public async Task Scenario5_approval_stores_the_decision_and_the_forecast_in_the_database()
    {
        var admin = await f.Admin();
        var run = await RunForecast(admin);
        var runId = run.GetProperty("runId").GetString()!;
        var rec = Assert.Single(Recs(run, "CAPACITY_INCREASE", "PRN"));
        var id = rec.GetProperty("id").GetInt32();

        var ok = await admin.PostAsJsonAsync($"/api/demand/recommendations/{id}/decision", new { decision = "APPROVED", note = "Order one more printer" });
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);

        // what the database holds (a new scope = a new DbContext, nothing is cached)
        using (var scope = f.Services.CreateScope())
        {
            var ops = scope.ServiceProvider.GetRequiredService<OpsDb>();
            var adminId = scope.ServiceProvider.GetRequiredService<CoreDb>().Users.Single(u => u.Email == "admin@lems.local").Id;
            var stored = ops.DemandRecommendations.Single(r => r.Id == id);
            Assert.Equal(RecStatus.Approved, stored.Status);
            Assert.Equal(adminId, stored.DecidedBy);
            Assert.NotNull(stored.DecidedAt);
            Assert.Equal("Order one more printer", stored.DecisionNote);
            Assert.Equal(7 * 7, ops.DemandForecasts.Count(x => x.RunId == runId));                 // 7 equipment types x 7 days
            Assert.All(ops.DemandForecasts.Where(x => x.RunId == runId).ToList(), x => Assert.Equal(DemandSource.Synthetic, x.DataSource));
        }

        // the decision is final and survives the next forecast run (decided recommendations are history, not superseded)
        Assert.Equal(HttpStatusCode.Conflict, (await admin.PostAsJsonAsync($"/api/demand/recommendations/{id}/decision", new { decision = "REJECTED" })).StatusCode);
        await RunForecast(admin);
        var listed = await Json(await admin.GetAsync("/api/demand/recommendations?status=APPROVED"));
        var again = Assert.Single(listed.GetProperty("items").EnumerateArray(), r => r.GetProperty("id").GetInt32() == id);
        Assert.Equal("Order one more printer", again.GetProperty("decisionNote").GetString());
        Assert.False(IsNull(again, "decidedBy"));
    }
}
