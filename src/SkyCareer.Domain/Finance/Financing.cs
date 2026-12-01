using SkyCareer.Domain.Aircraft;
using SkyCareer.Domain.Career;

namespace SkyCareer.Domain.Finance;

/// <summary>How a purchase is financed: the share paid up front and the loan term in years.</summary>
public sealed record FinanceTerms(decimal DownPaymentShare, int TermYears);

/// <summary>What a financed purchase costs: down payment, loan and the installment per block hour at the start.</summary>
public sealed record LoanQuote(decimal Price, decimal DownPayment, decimal Loan, double TermBlockHours,
    decimal PrincipalPerBlockHour, decimal InterestPerBlockHour, decimal AnnualInterestRate)
{
    public decimal InstallmentPerBlockHour => PrincipalPerBlockHour + InterestPerBlockHour;
}

/// <summary>
/// Aircraft financing: a down payment and a loan repaid per block hour (game time only advances through flights, so a
/// monthly annuity would hardly cost anything per flight). The term in years is turned into block hours with
/// <see cref="FleetEconomics.UtilizationHoursPerMonth"/>; interest accrues on the balance per block hour.
/// </summary>
public static class Financing
{
    public const decimal MinDownPaymentShare = 0.2m;
    public const decimal AnnualInterestRate = 0.06m;
    public static IReadOnlyList<decimal> DownPaymentShares { get; } = [0.2m, 0.3m, 0.5m];
    public static IReadOnlyList<int> TermsYears { get; } = [5, 10];
    public static FinanceTerms Default { get; } = new(0.2m, 10);

    public static double TermBlockHours(AircraftProfile a, int years) => FleetEconomics.UtilizationHoursPerMonth(a) * 12 * years;

    /// <summary>Interest per block hour on a balance.</summary>
    public static decimal InterestPerBlockHour(AircraftProfile a, decimal balance, decimal annualRate) =>
        Math.Round(balance * annualRate / (decimal)(FleetEconomics.UtilizationHoursPerMonth(a) * 12), 2);

    public static LoanQuote Quote(AircraftProfile a, decimal price, FinanceTerms terms)
    {
        decimal share = Math.Clamp(terms.DownPaymentShare, MinDownPaymentShare, 1m);
        decimal down = Math.Round(price * share, 0);
        decimal loan = price - down;
        double hours = TermBlockHours(a, Math.Max(1, terms.TermYears));
        return new LoanQuote(price, down, loan, hours, Math.Round(loan / (decimal)hours, 2),
            InterestPerBlockHour(a, loan, AnnualInterestRate), AnnualInterestRate);
    }

    /// <summary>
    /// How much the bank lends in total: the airline's equity (cash plus the market value of owned aircraft minus their
    /// loans) times 1 + 4 × reputation/100, so 1.4 × equity at the starting reputation and 5 × at reputation 100.
    /// </summary>
    public static decimal CreditLimit(decimal cash, decimal ownedMarketValue, decimal debt, int reputation)
    {
        decimal equity = Math.Max(0, cash + ownedMarketValue - debt);
        return Math.Round(equity * (1m + 4m * Math.Clamp(reputation, 0, 100) / 100m), 0);
    }

    /// <summary>Interest and principal for some block hours flown; the principal never exceeds the balance.</summary>
    public static (decimal Interest, decimal Principal) Installment(AircraftProfile a, FleetAircraft f, double blockHours)
    {
        if (f.LoanBalance <= 0 || blockHours <= 0) return (0, 0);
        var h = (decimal)blockHours;
        decimal interest = Math.Round(InterestPerBlockHour(a, f.LoanBalance, f.LoanInterestRate) * h, 2);
        decimal principal = Math.Min(f.LoanBalance, Math.Round(f.LoanPrincipalPerBlockHour * h, 2));
        return (interest, principal);
    }
}
