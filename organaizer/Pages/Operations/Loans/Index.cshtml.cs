using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.EntityFrameworkCore;
using organaizer.Domain;
using organaizer.Infrastructure;

namespace organaizer.Pages.Operations.Loans;

public sealed class IndexModel(FinanceDbContext db, ActiveCompany active) : PageModel
{
    [BindProperty(SupportsGet = true)] public Guid? CounterpartyId { get; set; }
    [BindProperty(SupportsGet = true)] public string? Currency { get; set; }
    [BindProperty(SupportsGet = true)] public string State { get; set; } = "open";
    public List<SelectListItem> Counterparties { get; private set; } = [];
    public List<SelectListItem> Currencies { get; private set; } = [];
    public List<LoanRow> Loans { get; private set; } = [];
    public List<TradeOperation> UnlinkedRepayments { get; private set; } = [];

    public sealed record LoanRow(TradeOperation Loan, decimal Repaid)
    {
        public decimal Outstanding => LoanService.CashAmount(Loan) - Repaid;
    }

    public async Task<IActionResult> OnGetAsync()
    {
        var companyId = active.RequiredId;
        if (!await LoanService.IsAvailableAsync(db, companyId)) return NotFound();
        Counterparties = await db.Counterparties.AsNoTracking().Where(x => x.CompanyId == companyId)
            .OrderBy(x => x.Name).Select(x => new SelectListItem(x.Name, x.Id.ToString())).ToListAsync();
        Currencies = await db.Currencies.AsNoTracking().OrderBy(x => x.Code)
            .Select(x => new SelectListItem(x.Code, x.Code)).ToListAsync();

        var loans = LoanService.Loans(db, companyId).AsNoTracking().Include(x => x.Counterparty)
            .Where(x => x.Status == OperationStatus.Settled);
        var unlinked = db.Operations.AsNoTracking().Include(x => x.Counterparty).Where(x =>
            x.CompanyId == companyId && x.TypeCode == LoanService.RepaidTypeCode &&
            x.LoanId == null && x.Status == OperationStatus.Settled);
        if (CounterpartyId.HasValue)
        {
            loans = loans.Where(x => x.CounterpartyId == CounterpartyId);
            unlinked = unlinked.Where(x => x.CounterpartyId == CounterpartyId);
        }
        if (!string.IsNullOrWhiteSpace(Currency))
        {
            Currency = Currency.Trim().ToUpperInvariant();
            loans = loans.Where(x => x.BuyCurrency == Currency);
            unlinked = unlinked.Where(x => x.SellCurrency == Currency);
        }

        var paid = await db.Operations.AsNoTracking()
            .Where(x => x.CompanyId == companyId && x.LoanId.HasValue && x.Status == OperationStatus.Settled)
            .GroupBy(x => x.LoanId!.Value).Select(g => new { Id = g.Key, Repaid = g.Sum(x => x.LoanPrincipalRepaid) })
            .ToDictionaryAsync(x => x.Id, x => x.Repaid);
        Loans = (await loans.OrderByDescending(x => x.OccurredAt).ThenByDescending(x => x.OperationNumber).ToListAsync())
            .Select(x => new LoanRow(x, paid.GetValueOrDefault(x.Id)))
            .Where(x => State == "all" || x.Outstanding > 0).ToList();
        UnlinkedRepayments = await unlinked.OrderByDescending(x => x.OccurredAt)
            .ThenByDescending(x => x.OperationNumber).ToListAsync();
        return Page();
    }
}
