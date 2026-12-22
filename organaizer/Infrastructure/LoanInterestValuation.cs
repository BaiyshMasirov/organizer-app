using Microsoft.EntityFrameworkCore;
using organaizer.Domain;

namespace organaizer.Infrastructure;

public static class LoanInterestValuation
{
    public const string ExpenseCategory = "Проценты по займу";

    public sealed record Entry(TradeOperation Payment, decimal? UsdAmount)
    {
        public bool IsIncome => Payment.TypeCode == LoanService.RepaymentReceivedTypeCode;
    }

    public sealed record Totals(decimal Income, decimal Expenses, int MissingRates);
    public static readonly Totals Empty = new(0m, 0m, 0);

    public static IQueryable<TradeOperation> Payments(FinanceDbContext db) =>
        db.Operations.AsNoTracking().Where(x => x.Status == OperationStatus.Settled && x.LoanInterestAmount > 0 &&
            (x.TypeCode == LoanService.RepaymentReceivedTypeCode || x.TypeCode == LoanService.RepaidTypeCode));

    public static async Task<List<Entry>> ValueAsync(FinanceDbContext db, IEnumerable<TradeOperation> payments,
        CancellationToken ct = default)
    {
        var entries = new List<Entry>();
        foreach (var payment in payments)
        {
            if (payment.Status != OperationStatus.Settled || payment.LoanInterestAmount <= 0 ||
                payment.TypeCode is not (LoanService.RepaymentReceivedTypeCode or LoanService.RepaidTypeCode))
                continue;
            var currency = payment.TypeCode == LoanService.RepaymentReceivedTypeCode
                ? payment.BuyCurrency : payment.SellCurrency;
            var usdAmount = await ExpenseValuation.CalculateAsync(db, payment.CompanyId, payment.LoanInterestAmount,
                currency, payment.OccurredAt.UtcDateTime, ct);
            entries.Add(new(payment, usdAmount));
        }
        return entries;
    }

    public static Totals Summarize(IEnumerable<Entry> entries) => new(
        entries.Where(x => x.IsIncome).Sum(x => x.UsdAmount ?? 0m),
        entries.Where(x => !x.IsIncome).Sum(x => x.UsdAmount ?? 0m),
        entries.Count(x => !x.UsdAmount.HasValue));
}
