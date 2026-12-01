using SkyCareer.Domain.Aircraft;
using SkyCareer.Domain.Career;
using SkyCareer.Domain.Finance;
using SkyCareer.Domain.World;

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

public class UsedAircraftMarketTests
{
    private static AircraftProfile Type(string id, decimal price, double runway = 800) => new()
    {
        Id = id, Name = id, IcaoType = "TEST", SimMatch = [id],
        OperatingEmptyKg = 2000, MaxZeroFuelKg = 4000, MaxTakeoffKg = 4000, MaxLandingKg = 4000, MaxFuelKg = 800,
        PassengerSeats = 8, MaxCargoKg = 500, CruiseKtas = 180, FuelBurnKgPerHour = 180, MinRunwayM = runway,
        Surfaces = [RunwaySurface.Paved],
        Economics = new AircraftEconomics { PurchasePriceNew = price, LeasePerMonth = 1, RentPerBlockHour = 1, MaintenancePerFlightHour = 1, InsurancePerMonth = 1 }
    };

    private static readonly AircraftProfile[] Types = [Type("small", 500_000), Type("big", 20_000_000, runway: 2000)];

    private static readonly Airport[] Sellers =
    [
        new("EDDF", "Frankfurt", new GeoPosition(50.03, 8.57), AirportSize.Large, 4000, [RunwaySurface.Paved]),
        new("EDFE", "Egelsbach", new GeoPosition(49.96, 8.64), AirportSize.Medium, 1400, [RunwaySurface.Paved])
    ];

    [Fact]
    public void Listings_are_reproducible_per_seed_and_week_and_priced_near_their_value()
    {
        var monday = new DateTime(2026, 11, 30, 0, 0, 0, DateTimeKind.Utc);
        var listings = UsedAircraftMarket.Listings(42, monday, Types, Sellers);
        Assert.InRange(listings.Count, UsedAircraftMarket.MinListings, UsedAircraftMarket.MaxListings);
        Assert.Equal(listings, UsedAircraftMarket.Listings(42, monday.AddDays(5), Types, Sellers));
        Assert.NotEqual(listings, UsedAircraftMarket.Listings(42, monday.AddDays(7), Types, Sellers));
        Assert.NotEqual(listings, UsedAircraftMarket.Listings(43, monday, Types, Sellers));
        Assert.Equal(listings.Count, listings.Select(l => l.Key).Distinct().Count());

        foreach (var l in listings)
        {
            var type = Types.Single(t => t.Id == l.ProfileId);
            double age = (monday - l.BuiltAt).TotalDays / 365;
            Assert.InRange(age, UsedAircraftMarket.MinAgeYears - 0.01, UsedAircraftMarket.MaxAgeYears + 0.01);
            Assert.InRange(l.Condition, UsedAircraftMarket.MinCondition, UsedAircraftMarket.MaxCondition);
            var value = FleetEconomics.ValueAt(type, type.Economics.PurchasePriceNew, age, l.Condition, l.AirframeHours);
            Assert.InRange(l.Price, Math.Min(value * 0.89m, type.Economics.PurchasePriceNew * FleetEconomics.MinValueShare), value * 1.11m);
            Assert.True(l.Price < type.Economics.PurchasePriceNew);
            if (type.Id == "big") Assert.Equal("EDDF", l.SellerIdent); // the only runway long enough
        }

        // Bought used, the market value starts at the asking price's level and keeps depreciating from the build date.
        var first = listings[0];
        var profile = Types.Single(t => t.Id == first.ProfileId);
        var aircraft = new FleetAircraft
        {
            ProfileId = first.ProfileId, Registration = "D-USED", Location = "EDDF", Ownership = Ownership.Owned, AcquiredAt = monday,
            BuiltAt = first.BuiltAt, AirframeHours = first.AirframeHours, Condition = first.Condition, PurchasePrice = first.Price
        };
        Assert.InRange(FleetEconomics.MarketValue(profile, aircraft, monday), first.Price * 0.89m, first.Price * 1.12m);
    }
}
