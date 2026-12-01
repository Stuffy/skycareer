using SkyCareer.Domain.Aircraft;
using SkyCareer.Domain.Career;
using SkyCareer.Localization;

namespace SkyCareer.Domain.Finance;

/// <summary>Values, wear and scheduled checks of fleet aircraft.</summary>
public static class FleetEconomics
{
    /// <summary>
    /// What the market pays for an hour of this aircraft: its rental rate plus the fuel it burns at list price.
    /// Mission types pay a share of it (<c>pay.hourlyRateFactor</c>), roughly matching real charter rates
    /// (Caravan ~1.300 €/h, King Air 350 ~2.900 €/h, Citation X ~3.700 €/h before the mission's factor).
    /// </summary>
    public static decimal HourlyRate(AircraftProfile a, EconomyTables? tables = null)
    {
        var t = tables ?? new EconomyTables();
        decimal fuelPerKg = a.FuelType == FuelType.AvGas ? t.AvGasPerKg : t.JetAPerKg;
        return a.Economics.RentPerBlockHour + fuelPerKg * (decimal)a.FuelBurnKgPerHour;
    }

    /// <summary>Hours between scheduled checks: 100 h inspection for pistons, ~600 h (A-check-like) otherwise.</summary>
    public static double CheckIntervalHours(AircraftProfile a) => a.FuelType == FuelType.AvGas ? 100 : 600;

    public static decimal CheckCost(AircraftProfile a) => a.Economics.MaintenancePerFlightHour * 20;

    public static TimeSpan CheckDowntime(AircraftProfile a) =>
        a.MaxTakeoffKg switch { < 5_700 => TimeSpan.FromDays(1), < 50_000 => TimeSpan.FromDays(2), _ => TimeSpan.FromDays(3) };

    /// <summary>An aircraft is never worth less than this share of its new price.</summary>
    public const decimal MinValueShare = 0.25m;

    /// <summary>
    /// Market value: 6 % depreciation per year since it was built (new aircraft: since acquired) plus wear, never below
    /// <see cref="MinValueShare"/> of the new price. New aircraft depreciate from the price paid, used ones from the new price.
    /// </summary>
    public static decimal MarketValue(AircraftProfile a, FleetAircraft f, DateTime gameTime)
    {
        double years = Math.Max(0, (gameTime - (f.BuiltAt ?? f.AcquiredAt)).TotalDays / 365.0);
        decimal basis = f.BuiltAt is null && f.PurchasePrice > 0 ? f.PurchasePrice : a.Economics.PurchasePriceNew;
        return ValueAt(a, basis, years, f.Condition, f.AirframeHours);
    }

    /// <summary>Value of an aircraft of this type: <paramref name="basis"/> less 6 % a year, condition and 5 € per airframe hour.</summary>
    public static decimal ValueAt(AircraftProfile a, decimal basis, double years, double condition, double airframeHours)
    {
        double value = (double)basis * Math.Pow(0.94, Math.Max(0, years)) * (0.6 + 0.4 * condition / 100.0) - airframeHours * 5;
        return Math.Round((decimal)Math.Max(value, (double)(a.Economics.PurchasePriceNew * MinValueShare)), 0);
    }

    /// <summary>Selling to a dealer yields 90 % of market value.</summary>
    public static decimal SaleValue(AircraftProfile a, FleetAircraft f, DateTime gameTime) =>
        Math.Round(MarketValue(a, f, gameTime) * 0.9m, 0);

    /// <summary>Wear per flight: 0.05 per flight hour, plus damage for hard landings and over-G.</summary>
    public static double ConditionLoss(double flightHours, double touchdownFpm, double maxG)
    {
        double loss = flightHours * 0.05;
        double rate = Math.Abs(touchdownFpm);
        if (rate > 900) loss += 8;
        else if (rate > 600) loss += 2;
        if (maxG > 2.5) loss += 10;
        else if (maxG > 2.0) loss += 3;
        return loss;
    }

    /// <summary>
    /// Extra condition loss from the sim's wear during a flight: the average component loss in percent, scaled by
    /// <see cref="WearComponents.SimWearFactor"/>.
    /// </summary>
    public static double SimConditionLoss(AircraftWear delta) => delta.AverageLoss * 100 * WearComponents.SimWearFactor;

    /// <summary>
    /// Cost to restore the given components (all when <paramref name="ids"/> is null): per component the new price ×
    /// <see cref="WearComponents.ComponentRepairShare"/> × wear, rounded once for the whole job.
    /// </summary>
    public static decimal ComponentRepairCost(AircraftProfile a, AircraftWear wear, IEnumerable<int>? ids = null) =>
        Math.Round((ids ?? wear.Levels.Keys).Distinct().Where(wear.Levels.ContainsKey)
            .Sum(id => a.Economics.PurchasePriceNew * (decimal)(WearComponents.ComponentRepairShare(id) * (1 - wear.Levels[id]))), 0);

    /// <summary>Cost to restore an aircraft and its components to new.</summary>
    public static decimal RepairCost(AircraftProfile a, FleetAircraft f) => RepairCost(a, f.Condition) + ComponentRepairCost(a, f.Components);

    /// <summary>Cost to restore an aircraft to 100 % condition.</summary>
    public static decimal RepairCost(AircraftProfile a, double condition) =>
        Math.Round(a.Economics.PurchasePriceNew * 0.004m * (decimal)Math.Max(0, 100 - condition), 0);

    /// <summary>
    /// Typical block hours per month, used to turn the monthly lease rate and insurance into costs per block hour: game
    /// time only advances through flights, so monthly costs would hardly cost anything per flight.
    /// </summary>
    public static double UtilizationHoursPerMonth(AircraftProfile a) =>
        a.FuelType == FuelType.AvGas ? 50 : a.MaxTakeoffKg < 5_700 ? 80 : 200;

    /// <summary>Lease rate per block hour of a new lease of this type.</summary>
    public static decimal LeasePerBlockHour(AircraftProfile a) => Math.Round(a.Economics.LeasePerMonth / (decimal)UtilizationHoursPerMonth(a), 2);

    /// <summary>Lease rate per block hour (leased aircraft only).</summary>
    public static decimal LeasePerBlockHour(AircraftProfile a, FleetAircraft f) =>
        f.Ownership == Ownership.Leased ? Math.Round(f.MonthlyRate / (decimal)UtilizationHoursPerMonth(a), 2) : 0;

    /// <summary>Insurance per block hour for owned and leased aircraft; rentals include it.</summary>
    public static decimal InsurancePerBlockHour(AircraftProfile a, FleetAircraft f) =>
        f.Ownership == Ownership.Rented ? 0 : Math.Round(a.Economics.InsurancePerMonth / (decimal)UtilizationHoursPerMonth(a), 2);

    /// <summary>Lease, insurance and loan installment (interest + principal at the current balance) per block hour.</summary>
    public static decimal FixedCostPerBlockHour(AircraftProfile a, FleetAircraft f)
    {
        var (interest, principal) = Financing.Installment(a, f, 1);
        return LeasePerBlockHour(a, f) + InsurancePerBlockHour(a, f) + interest + principal;
    }

    /// <summary>Security deposit when leasing: two monthly rates, refunded when the aircraft is handed back.</summary>
    public static decimal LeaseDeposit(AircraftProfile a) => a.Economics.LeasePerMonth * 2;

    /// <summary>
    /// The lease, insurance and loan interest lines of a flight (positive costs, zero lines left out). The loan principal
    /// is no cost: <c>CareerService</c> books it as <see cref="LedgerCategory.LoanRepayment"/> and lowers the balance.
    /// </summary>
    public static IEnumerable<CostLine> FixedCostLines(AircraftProfile a, FleetAircraft f, double blockHours)
    {
        var h = (decimal)Math.Max(0, blockHours);
        decimal lease = Math.Round(LeasePerBlockHour(a, f) * h, 2);
        if (lease > 0) yield return new(LedgerCategory.Lease, lease, L.F("Lease rate {0:0.0} BH", blockHours));
        decimal insurance = Math.Round(InsurancePerBlockHour(a, f) * h, 2);
        if (insurance > 0) yield return new(LedgerCategory.Insurance, insurance, L.F("Insurance {0:0.0} BH", blockHours));
        var (interest, _) = Financing.Installment(a, f, blockHours);
        if (interest > 0) yield return new(LedgerCategory.Interest, interest, L.F("Loan interest {0:0.0} BH", blockHours));
    }
}
