using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using organaizer.Domain;
using organaizer.Infrastructure;

namespace organaizer.Pages.Expenses;

public sealed class IndexModel(FinanceDbContext db):PageModel
{
    public sealed record ExpenseRow(Guid Id, Guid CompanyId, DateTimeOffset OccurredAt, string Category,
        string? Account, decimal Amount, string Currency, string? Note, bool IsLoanInterest);
    public Dictionary<Guid,decimal?> UsdAmounts { get; } = [];
    public List<ExpenseRow> Items{get;private set;}=[];
    public Dictionary<Guid,string> Companies{get;private set;}=[];
    public Dictionary<Guid,string> Accounts{get;private set;}=[];
    public Guid? CompanyId{get;private set;} public int? Year{get;private set;} public int? Month{get;private set;} public string? Category{get;private set;}
    public async Task OnGetAsync(Guid? companyId,int? year,int? month,string? category)
    {
        CompanyId=companyId;Year=year;Month=month;Category=category;
        Companies=await db.Companies.AsNoTracking().ToDictionaryAsync(x=>x.Id,x=>x.Name);
        Accounts=await db.Accounts.AsNoTracking().ToDictionaryAsync(x=>x.Id,x=>x.Name);
        var query=db.Expenses.AsNoTracking().AsQueryable();
        if(companyId.HasValue)query=query.Where(x=>x.CompanyId==companyId.Value);
        if(year.HasValue)query=query.Where(x=>x.OccurredAt.Year==year.Value);
        if(month is >=1 and <=12)query=query.Where(x=>x.OccurredAt.Month==month.Value);
        if(!string.IsNullOrWhiteSpace(category))query=query.Where(x=>x.Category.ToLower().Contains(category.Trim().ToLower()));
        var expenses = await query.ToListAsync();
        Items = expenses.Select(x => new ExpenseRow(x.Id, x.CompanyId, x.OccurredAt, x.Category,
            Accounts.GetValueOrDefault(x.AccountId), x.Amount, x.Currency, x.Note, false)).ToList();
        UsdAmounts.Clear();
        foreach(var item in expenses)
            UsdAmounts[item.Id] = item.ManualUsdAmount ?? (item.BaseCurrencyAmount != 0 ? item.BaseCurrencyAmount : await ExpenseValuation.CalculateAsync(db,item.CompanyId,item.Amount,item.Currency,item.OccurredAt.UtcDateTime));
        if (string.IsNullOrWhiteSpace(category) || LoanInterestValuation.ExpenseCategory.Contains(category.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            var payments = LoanInterestValuation.Payments(db).Where(x => x.TypeCode == LoanService.RepaidTypeCode);
            if (companyId.HasValue) payments = payments.Where(x => x.CompanyId == companyId.Value);
            if (year.HasValue) payments = payments.Where(x => x.OccurredAt.Year == year.Value);
            if (month is >= 1 and <= 12) payments = payments.Where(x => x.OccurredAt.Month == month.Value);
            foreach (var entry in await LoanInterestValuation.ValueAsync(db, await payments.ToListAsync()))
            {
                var payment = entry.Payment;
                Items.Add(new(payment.Id, payment.CompanyId, payment.OccurredAt, LoanInterestValuation.ExpenseCategory,
                    payment.SourceAccount, payment.LoanInterestAmount, payment.SellCurrency,
                    $"Операция возврата №{payment.OperationNumber}", true));
                UsdAmounts[payment.Id] = entry.UsdAmount;
            }
        }
        Items = Items.OrderByDescending(x => x.OccurredAt).ThenBy(x => x.Category).ToList();
    }
}
