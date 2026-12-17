using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.EntityFrameworkCore;
using organaizer.Domain;
using organaizer.Infrastructure;

namespace organaizer.Pages.Operations.Loans;

public sealed class CreateModel(FinanceDbContext db, ActiveCompany active) : PageModel
{
    [BindProperty(SupportsGet = true)] public string? ReturnUrl { get; set; }
    public string ReturnTarget => Url.IsLocalUrl(ReturnUrl) ? ReturnUrl! : "/Operations/Loans";
    [BindProperty] public LoanInput Input { get; set; } = new();
    public List<SelectListItem> Counterparties { get; private set; } = [];
    public List<MoneyAccount> Accounts { get; private set; } = [];

    public async Task<IActionResult> OnGetAsync()
    {
        if (!await LoanService.IsAvailableAsync(db, active.RequiredId)) return NotFound();
        await LoadAsync();
        return Page();
    }

    public async Task<IActionResult> OnPostAsync()
    {
        if (!await LoanService.IsAvailableAsync(db, active.RequiredId)) return NotFound();
        if (ModelState.IsValid)
        {
            try
            {
                await new LoanService(db).CreateAsync(active.RequiredId, Input.CounterpartyId, Input.AccountId,
                    Input.TypeCode, Input.Amount, Input.OccurredAt, Input.DueAt, Input.Note);
                TempData["Message"] = Input.TypeCode == LoanService.ReceivedTypeCode
                    ? "Получение займа сохранено и зачислено на баланс"
                    : "Выдача займа сохранена и списана с баланса";
                return LocalRedirect(ReturnTarget);
            }
            catch (ArgumentException ex) { ModelState.AddModelError(string.Empty, ex.Message); }
        }
        await LoadAsync();
        return Page();
    }

    private async Task LoadAsync()
    {
        Counterparties = await db.Counterparties.AsNoTracking().Where(x => x.CompanyId == active.RequiredId && x.IsActive)
            .OrderBy(x => x.Name).Select(x => new SelectListItem(x.Name, x.Id.ToString())).ToListAsync();
        Accounts = await db.Accounts.AsNoTracking().Include(x => x.FinancialInstitution)
            .Where(x => x.CompanyId == active.RequiredId && x.IsActive).OrderBy(x => x.Name).ThenBy(x => x.Currency).ToListAsync();
    }

}
