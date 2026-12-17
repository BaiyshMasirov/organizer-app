using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.EntityFrameworkCore;
using organaizer.Domain;
using organaizer.Infrastructure;

namespace organaizer.Pages.Operations.Loans;

public sealed class EditModel(FinanceDbContext db, ActiveCompany active) : PageModel
{
    [BindProperty(SupportsGet = true)] public string? ReturnUrl { get; set; }
    [BindProperty] public LoanInput Input { get; set; } = new();
    public TradeOperation Loan { get; private set; } = null!;
    public LoanService.EditConstraints Constraints { get; private set; } = null!;
    public bool IsFullyRepaid => Constraints.IsFullyRepaid(Loan);
    public MoneyAccount? CurrentAccount { get; private set; }
    public List<MoneyAccount> Accounts { get; private set; } = [];
    public List<SelectListItem> Counterparties { get; private set; } = [];

    public async Task<IActionResult> OnGetAsync(Guid id, CancellationToken ct) =>
        await LoadAsync(id, initialize: true, ct) ? Page() : NotFound();

    public async Task<IActionResult> OnPostAsync(Guid id, CancellationToken ct)
    {
        if (!await LoanService.IsAvailableAsync(db, active.RequiredId, ct)) return NotFound();
        if (ModelState.IsValid)
        {
            try
            {
                await new LoanService(db).UpdateAsync(active.RequiredId, id, Input.CounterpartyId, Input.AccountId,
                    Input.TypeCode, Input.Amount, Input.OccurredAt, Input.DueAt, Input.Note, ct);
                TempData["Message"] = "Изменения займа сохранены.";
                return RedirectToPage("Repay", new { id, returnUrl = ReturnUrl });
            }
            catch (ArgumentException ex) { ModelState.AddModelError(string.Empty, ex.Message); }
        }
        return await LoadAsync(id, initialize: false, ct) ? Page() : NotFound();
    }

    private async Task<bool> LoadAsync(Guid id, bool initialize, CancellationToken ct)
    {
        var companyId = active.RequiredId;
        if (!await LoanService.IsAvailableAsync(db, companyId, ct)) return false;
        var loan = await LoanService.Loans(db, companyId).AsNoTracking().Include(x => x.Counterparty)
            .Include(x => x.Settlements).ThenInclude(x => x.Account).ThenInclude(x => x!.FinancialInstitution)
            .SingleOrDefaultAsync(x => x.Id == id && x.Status == OperationStatus.Settled, ct);
        if (loan is null) return false;

        Loan = loan;
        Constraints = await new LoanService(db).GetEditConstraintsAsync(companyId, id, ct);
        var movement = loan.Settlements.Count == 1 ? loan.Settlements[0] : null;
        CurrentAccount = movement?.Account;
        if (movement is null && initialize)
            ModelState.AddModelError(string.Empty, "Для редактирования займа требуется одно исходное движение по счёту.");

        if (initialize || Constraints.HasRepayments)
        {
            Input.TypeCode = loan.TypeCode;
            Input.CounterpartyId = loan.CounterpartyId.GetValueOrDefault();
            ModelState.Remove("Input.TypeCode");
            ModelState.Remove("Input.CounterpartyId");
        }
        if (initialize || IsFullyRepaid)
        {
            Input.AccountId = movement?.AccountId ?? Guid.Empty;
            Input.Amount = LoanService.CashAmount(loan);
            Input.OccurredAt = loan.OccurredAt.Date;
            ModelState.Remove("Input.AccountId");
            ModelState.Remove("Input.Amount");
            ModelState.Remove("Input.OccurredAt");
        }
        if (initialize)
        {
            Input.DueAt = loan.DueAt?.Date;
            Input.Note = loan.Note;
        }
        if (!IsFullyRepaid)
        {
            var currentAccountId = movement?.AccountId;
            var accounts = db.Accounts.AsNoTracking().Include(x => x.FinancialInstitution)
                .Where(x => x.CompanyId == companyId && (x.IsActive || x.Id == currentAccountId));
            if (Constraints.HasRepayments) accounts = accounts.Where(x => x.Currency == loan.BuyCurrency);
            Accounts = await accounts.OrderBy(x => x.Name).ThenBy(x => x.Currency).ToListAsync(ct);
        }
        if (!Constraints.HasRepayments)
            Counterparties = await db.Counterparties.AsNoTracking()
                .Where(x => x.CompanyId == companyId && (x.IsActive || x.Id == loan.CounterpartyId))
                .OrderBy(x => x.Name).Select(x => new SelectListItem(x.Name, x.Id.ToString())).ToListAsync(ct);
        return true;
    }
}
