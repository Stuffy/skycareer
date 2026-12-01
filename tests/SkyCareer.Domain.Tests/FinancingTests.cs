using SkyCareer.Domain.Aircraft;
using SkyCareer.Domain.Career;
using SkyCareer.Domain.Finance;

namespace SkyCareer.Domain.Tests;

public class FinancingTests
{
    // Jet A, MTOW 4 t: 80 block hours a month.
    private static readonly AircraftProfile Turboprop = new()
    {
        Id = "tp", Name = "Turboprop", IcaoType = "TEST", SimMatch = ["Test"],
        OperatingEmptyKg = 2000, MaxZeroFuelKg = 4000, MaxTakeoffKg = 4000, MaxLandingKg = 4000, MaxFuelKg = 800,
        PassengerSeats = 8, MaxCargoKg = 500, CruiseKtas = 180, FuelBurnKgPerHour = 180,
        Economics = new AircraftEconomics { PurchasePriceNew = 2_400_000, LeasePerMonth = 24_000, RentPerBlockHour = 1_000, MaintenancePerFlightHour = 200, InsurancePerMonth = 1_600 }
    };

    [Fact]
    public void Monthly_rates_are_spread_over_the_typical_utilization()
    {
        Assert.Equal(80, FleetEconomics.UtilizationHoursPerMonth(Turboprop));
        Assert.Equal(50, FleetEconomics.UtilizationHoursPerMonth(Turboprop with { FuelType = FuelType.AvGas }));
        Assert.Equal(200, FleetEconomics.UtilizationHoursPerMonth(Turboprop with { MaxTakeoffKg = 70_000 }));

        var leased = new FleetAircraft { ProfileId = "tp", Registration = "D-TEST", Location = "EDDF", Ownership = Ownership.Leased, MonthlyRate = 24_000 };
        Assert.Equal(300m, FleetEconomics.LeasePerBlockHour(Turboprop, leased));
        Assert.Equal(20m, FleetEconomics.InsurancePerBlockHour(Turboprop, leased));
        var lines = FleetEconomics.FixedCostLines(Turboprop, leased, 1.5).ToList();
        Assert.Equal(450m, lines.Single(l => l.Category == LedgerCategory.Lease).Amount);
        Assert.Equal(30m, lines.Single(l => l.Category == LedgerCategory.Insurance).Amount);

        var rented = new FleetAircraft { ProfileId = "tp", Registration = "D-RENT", Location = "EDDF", Ownership = Ownership.Rented };
        Assert.Empty(FleetEconomics.FixedCostLines(Turboprop, rented, 2));
    }

    [Fact]
    public void A_loan_is_repaid_per_block_hour_with_interest_on_the_balance()
    {
        var quote = Financing.Quote(Turboprop, 2_400_000, new FinanceTerms(0.2m, 10));
        Assert.Equal(480_000m, quote.DownPayment);
        Assert.Equal(1_920_000m, quote.Loan);
        Assert.Equal(9_600, quote.TermBlockHours);              // 80 BH × 12 × 10 years
        Assert.Equal(200m, quote.PrincipalPerBlockHour);
        Assert.Equal(120m, quote.InterestPerBlockHour);         // 1.92 M € × 6 % / 960 BH a year

        // A down payment below the minimum is raised to it.
        Assert.Equal(480_000m, Financing.Quote(Turboprop, 2_400_000, new FinanceTerms(0.05m, 10)).DownPayment);

        var owned = new FleetAircraft
        {
            ProfileId = "tp", Registration = "D-LOAN", Location = "EDDF", Ownership = Ownership.Owned,
            LoanBalance = quote.Loan, LoanPrincipalPerBlockHour = quote.PrincipalPerBlockHour, LoanInterestRate = quote.AnnualInterestRate
        };
        Assert.Equal((240m, 400m), Financing.Installment(Turboprop, owned, 2));
        Assert.Equal(240m, FleetEconomics.FixedCostLines(Turboprop, owned, 2).Single(l => l.Category == LedgerCategory.Interest).Amount);

        // The last installment never exceeds the balance.
        owned.LoanBalance = 150;
        Assert.Equal(150m, Financing.Installment(Turboprop, owned, 2).Principal);
        owned.LoanBalance = 0;
        Assert.Equal((0m, 0m), Financing.Installment(Turboprop, owned, 2));
    }

    [Fact]
    public void The_credit_limit_follows_equity_and_reputation()
    {
        Assert.Equal(490_000m, Financing.CreditLimit(350_000, 0, 0, 10));
        Assert.Equal(1_750_000m, Financing.CreditLimit(350_000, 0, 0, 100));
        // An aircraft bought with a loan only adds its equity share.
        Assert.Equal(490_000m, Financing.CreditLimit(260_000, 450_000, 360_000, 10));
        Assert.Equal(0m, Financing.CreditLimit(0, 100_000, 500_000, 50));
    }
}
