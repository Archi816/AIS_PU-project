using System.ComponentModel.DataAnnotations;

namespace Lems;

// =====================================================================================
//  Demand forecasting module - OPS database tables (Assignment 2, member 3).
//  Like the other Ops tables they hold plain ids into CORE (no cross-database keys).
// =====================================================================================

public static class DemandResult
{
    public const string Accepted = "ACCEPTED";                       // a slot was allocated (booking created)
    public const string SlotUnavailable = "SLOT_UNAVAILABLE";        // valid request, but the hour was taken
    public const string MaintenanceUnavailable = "MAINTENANCE_UNAVAILABLE";
}

public static class DemandSource
{
    public const string Real = "real";           // recorded by LEMS itself
    public const string Synthetic = "synthetic"; // simulated (demand-data/); never written to these tables by LEMS
}

public static class RecType
{
    public const string Alternative = "ALTERNATIVE";                 // another time or compatible equipment
    public const string MaintenanceWindow = "MAINTENANCE_WINDOW";    // preventive maintenance at low demand
    public const string CapacityIncrease = "CAPACITY_INCREASE";      // repeated deficit
}

public static class RecStatus
{
    public const string Pending = "PENDING";
    public const string Approved = "APPROVED";
    public const string Rejected = "REJECTED";
    public const string Superseded = "SUPERSEDED";   // replaced by a newer forecast run before the admin decided
}

/// <summary>One valid initial booking intent (also when the slot was already taken), so that total demand is not
/// limited by capacity. The same user asking again for the same equipment and hour is counted once.</summary>
public class DemandRequest
{
    public int Id { get; set; }
    public int UserId { get; set; }                  // -> Core.Users.Id
    public int EquipmentId { get; set; }             // -> Core.Equipment.Id
    public DateTime RequestedStart { get; set; }
    public DateTime RequestedEnd { get; set; }
    [MaxLength(30)] public string Result { get; set; } = DemandResult.Accepted;
    [MaxLength(20)] public string DataSource { get; set; } = DemandSource.Real;
    public DateTime CreatedAt { get; set; } = DateTime.Now;
}

/// <summary>Forecast of total demand (hourly booking requests) for one equipment TYPE on one day, together with the
/// real capacity at the time of the run. The model predicts per type, so there is one row per type and day.</summary>
public class DemandForecast
{
    public int Id { get; set; }
    [MaxLength(32)] public string RunId { get; set; } = "";
    [MaxLength(10)] public string EquipmentType { get; set; } = "";   // PC, LAP, PRN, ROB, ARD, RPI, MUL
    public DateOnly ForecastDate { get; set; }
    public int PredictedDemand { get; set; }         // hourly requests
    public int CapacityHours { get; set; }           // available units x open hours (minus planned maintenance)
    public int AvailableUnits { get; set; }
    public int DeficitHours { get; set; }            // max(0, predicted - capacity)
    [MaxLength(50)] public string Model { get; set; } = "";
    [MaxLength(30)] public string ModelVersion { get; set; } = "";
    [MaxLength(20)] public string DataSource { get; set; } = DemandSource.Synthetic;
    public int CreatedBy { get; set; }               // -> Core.Users.Id (the administrator who started the run)
    public DateTime CreatedAt { get; set; } = DateTime.Now;
}

public class DemandRecommendation
{
    public int Id { get; set; }
    [MaxLength(32)] public string RunId { get; set; } = "";
    [MaxLength(30)] public string RecType { get; set; } = Lems.RecType.Alternative;
    [MaxLength(10)] public string EquipmentType { get; set; } = "";
    public int? EquipmentId { get; set; }            // device concerned (maintenance) or representative device of the type
    public int? AlternativeEquipmentId { get; set; } // proposed compatible device (ALTERNATIVE)
    public DateOnly TargetDate { get; set; }         // day the recommendation is about
    public DateTime? WindowStart { get; set; }       // proposed maintenance window / alternative time
    public DateTime? WindowEnd { get; set; }
    [MaxLength(100)] public string Title { get; set; } = "";
    [MaxLength(1000)] public string Rationale { get; set; } = "";
    public string Factors { get; set; } = "{}";      // JSON: the numbers and rules behind the recommendation
    public int PredictedDemand { get; set; }
    public int CapacityHours { get; set; }
    public int DeficitHours { get; set; }
    [MaxLength(20)] public string Status { get; set; } = RecStatus.Pending;
    public int? DecidedBy { get; set; }              // -> Core.Users.Id
    public DateTime? DecidedAt { get; set; }
    [MaxLength(500)] public string? DecisionNote { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.Now;
}

/// <summary>Configuration section "Demand". Thresholds are ratios of predicted demand to capacity (both in hourly slots).</summary>
public class DemandOptions
{
    public double HighDemandRatio { get; set; } = 0.85;        // at or above: high demand -> alternatives
    public double LowDemandRatio { get; set; } = 0.40;         // at or below: low demand -> maintenance window
    public double AlternativeMaxRatio { get; set; } = 0.60;    // an alternative day/device must be calmer than this
    public int RepeatedDeficitDays { get; set; } = 3;          // deficit days (horizon + history) that count as "repeated"
    public int HistoryDays { get; set; } = 14;                 // look-back for repeated deficit
    public int MaintenanceWindowHours { get; set; } = 3;       // length of a proposed preventive-maintenance window
    public int MaxAlternativeDays { get; set; } = 3;           // alternative recommendations per equipment type and run
    /// <summary>Optional price of one extra unit per equipment type (EUR), e.g. Demand__UnitCostEur__PRN=250.
    /// LEMS does not track costs; without a value the recommendation says that the cost is not known.</summary>
    public Dictionary<string, decimal> UnitCostEur { get; set; } = new();
}
