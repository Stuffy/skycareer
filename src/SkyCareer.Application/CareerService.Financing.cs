using Microsoft.EntityFrameworkCore;
using SkyCareer.Data;
using SkyCareer.Domain.Aircraft;
using SkyCareer.Domain.Career;
using SkyCareer.Domain.Finance;
using SkyCareer.Localization;

namespace SkyCareer.Application;

/// <summary>The airline's loans: total debt, the bank's credit limit and what is still available.</summary>
public sealed record CreditStatus(decimal Debt, decimal CreditLimit)
{
    public decimal Available => Math.Max(0, CreditLimit - Debt);
}

// Aircraft financing: down payment plus a loan repaid per block hour (Domain/Finance/Financing).
public sealed partial class CareerService
{
    /// <summary>Debt and credit limit of the active career.</summary>
    public async Task<CreditStatus> GetCreditAsync()
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        var career = await RequireCareer(db);
        return await CreditOfAsync(db, career);
    }

    /// <summary>What financing a new aircraft of this type would cost.</summary>
    public LoanQuote QuoteFinancing(string profileId, FinanceTerms terms) =>
        Financing.Quote(Profile(profileId), Profile(profileId).Economics.PurchasePriceNew, terms);

    private async Task<CreditStatus> CreditOfAsync(SkyCareerDb db, Career career)
    {
        var owned = await db.Fleet.Where(f => f.CareerId == career.Id && f.Ownership == Ownership.Owned).ToListAsync();
        decimal debt = owned.Sum(f => f.LoanBalance);
        decimal value = owned.Sum(f => content.Aircraft.FirstOrDefault(p => p.Id == f.ProfileId) is { } p
            ? FleetEconomics.MarketValue(p, f, career.GameTime) : 0);
        return new CreditStatus(debt, Financing.CreditLimit(career.Cash, value, debt, career.Reputation));
    }

    /// <summary>
    /// Pays an owned aircraft at <paramref name="price"/>: in cash, or with <paramref name="finance"/> the down payment
    /// in cash and the rest as a loan within the credit limit. Books the full price as purchase and the loan as drawdown.
    /// </summary>
    private async Task PayForAircraftAsync(SkyCareerDb db, Career career, FleetAircraft aircraft, AircraftProfile profile,
        decimal price, FinanceTerms? finance, string description)
    {
        aircraft.PurchasePrice = price;
        if (finance is null)
        {
            if (career.Cash < price) throw new CareerException(L.F("Not enough money: {0} required.", L.Eur(price)));
            Book(db, career, LedgerCategory.AircraftPurchase, -price, description, aircraft.Id);
            return;
        }

        var quote = Financing.Quote(profile, price, finance);
        if (career.Cash < quote.DownPayment)
            throw new CareerException(L.F("Not enough money for the down payment ({0}).", L.Eur(quote.DownPayment)));
        var credit = await CreditOfAsync(db, career);
        if (quote.Loan > credit.Available)
            throw new CareerException(L.F("The bank lends at most {0} more (credit limit {1}, debt {2}).",
                L.Eur(credit.Available), L.Eur(credit.CreditLimit), L.Eur(credit.Debt)));

        aircraft.LoanBalance = quote.Loan;
        aircraft.LoanPrincipalPerBlockHour = quote.PrincipalPerBlockHour;
        aircraft.LoanInterestRate = quote.AnnualInterestRate;
        Book(db, career, LedgerCategory.AircraftPurchase, -price, description, aircraft.Id);
        Book(db, career, LedgerCategory.LoanDrawdown, quote.Loan,
            L.F("Loan {0}: {1:P0} down, {2} years", aircraft.Registration, quote.DownPayment / price, finance.TermYears), aircraft.Id);
    }

    /// <summary>Books the loan principal due for block hours flown and lowers the balance. Interest is a flight cost.</summary>
    private static void RepayLoanForHours(SkyCareerDb db, Career career, FleetAircraft aircraft, AircraftProfile profile, double blockHours, Guid? flightId = null)
    {
        var (_, principal) = Financing.Installment(profile, aircraft, blockHours);
        if (principal <= 0) return;
        Book(db, career, LedgerCategory.LoanRepayment, -principal, L.F("Loan repayment {0} {1:0.0} BH", aircraft.Registration, blockHours), aircraft.Id, flightId);
        ReduceLoan(aircraft, principal);
    }

    private static void ReduceLoan(FleetAircraft aircraft, decimal principal)
    {
        aircraft.LoanBalance = Math.Max(0, aircraft.LoanBalance - principal);
        if (aircraft.LoanBalance == 0) aircraft.LoanPrincipalPerBlockHour = 0;
    }

    /// <summary>Pays back (part of) an aircraft's loan early; null = all of it. Returns the amount paid.</summary>
    public async Task<decimal> RepayLoanAsync(Guid aircraftId, decimal? amount = null)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        var career = await RequireCareer(db);
        var aircraft = await RequireAircraft(db, aircraftId);
        if (aircraft.LoanBalance <= 0) throw new CareerException(L.F("{0} has no loan.", aircraft.Registration));
        decimal pay = Math.Min(aircraft.LoanBalance, Math.Round(amount ?? aircraft.LoanBalance, 2));
        if (pay <= 0) throw new CareerException(L.T("Please enter an amount."));
        if (career.Cash < pay) throw new CareerException(L.F("Not enough money: {0} required.", L.Eur(pay)));
        Book(db, career, LedgerCategory.LoanRepayment, -pay, L.F("Early loan repayment {0}", aircraft.Registration), aircraft.Id);
        ReduceLoan(aircraft, pay);
        await db.SaveChangesAsync();
        Changed?.Invoke();
        return pay;
    }
}
