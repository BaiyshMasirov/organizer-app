using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using organaizer.Domain;
using organaizer.Infrastructure;

namespace organaizer.Pages.Operations.Loans;

public sealed class RepayModel(FinanceDbContext db, ActiveCompany active) : PageModel
{
    [BindProperty(SupportsGet = true)] public string? ReturnUrl { get; set; }
    [BindProperty] public PaymentInput Input { get; set; } = new();
    public string ReturnTarget => Url.IsLocalUrl(ReturnUrl) ? ReturnUrl! : "/Operations/Loans";
    public TradeOperation Loan { get; private set; } = null!;
    public List<TradeOperation> Payments { get; private set; } = [];
    public List<TradeOperation> UnlinkedRepayments { get; private set; } = [];
    public List<MoneyAccount> Accounts { get; private set; } = [];
    public bool IsIncoming => Loan.TypeCode == LoanService.IssuedTypeCode;
    public decimal Outstanding => LoanService.CashAmount(Loan) -
        Payments.Where(x => x.Status == OperationStatus.Settled).Sum(x => x.LoanPrincipalRepaid);

    public sealed class PaymentInput
    {
        public Guid PaymentId { get; set; } = Guid.NewGuid();
        public Guid AccountId { get; set; }
        public DateTime Date { get; set; } = DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(5)).Date;
        [Range(typeof(decimal), "0.00000001", "9999999999999999.99999999")]
        public decimal Principal { get; set; }
        [Range(typeof(decimal), "0", "9999999999999999.99999999")]
        public decimal Interest { get; set; }
        public decimal? ConvertedPrincipal { get; set; }
        [MaxLength(500)] public string? Note { get; set; }
    }

    public async Task<IActionResult> OnGetAsync(Guid id) => await LoadAsync(id) ? Page() : NotFound();

    public async Task<IActionResult> OnPostAsync(Guid id, CancellationToken ct)
    {
        if (ModelState.IsValid)
        {
            try
            {
                await new LoanService(db).RepayAsync(active.RequiredId, id, Input.PaymentId, Input.AccountId,
                    Input.Date, Input.Principal, Input.Interest, Input.ConvertedPrincipal, Input.Note, ct);
                TempData["Message"] = "Возврат сохранён.";
                return RedirectToPage(new { id, returnUrl = ReturnUrl });
            }
            catch (ArgumentException ex) { ModelState.AddModelError(string.Empty, ex.Message); }
        }
        return await LoadAsync(id) ? Page() : NotFound();
    }

    public async Task<IActionResult> OnPostLinkExistingAsync(Guid id, Guid existingPaymentId, CancellationToken ct)
    {
        try
        {
            await new LoanService(db).LinkExistingRepaymentAsync(active.RequiredId, id, existingPaymentId, ct);
            TempData["Message"] = "Ранее записанный возврат привязан к займу.";
            return RedirectToPage(new { id, returnUrl = ReturnUrl });
        }
        catch (ArgumentException ex) { ModelState.AddModelError(string.Empty, ex.Message); }
        return await LoadAsync(id) ? Page() : NotFound();
    }

    private async Task<bool> LoadAsync(Guid id)
    {
        var companyId = active.RequiredId;
        if (!await LoanService.IsAvailableAsync(db, companyId)) return false;
        var loan = await LoanService.Loans(db, companyId).AsNoTracking().Include(x => x.Counterparty)
            .SingleOrDefaultAsync(x => x.Id == id && x.Status == OperationStatus.Settled);
        if (loan is null) return false;

        Loan = loan;
        Payments = await db.Operations.AsNoTracking().Where(x => x.CompanyId == companyId && x.LoanId == id)
            .OrderByDescending(x => x.OccurredAt).ThenByDescending(x => x.OperationNumber).ToListAsync();
        if (Outstanding <= 0) return true;

        Accounts = await db.Accounts.AsNoTracking().Include(x => x.FinancialInstitution)
            .Where(x => x.CompanyId == companyId && x.IsActive).OrderBy(x => x.Name).ThenBy(x => x.Currency).ToListAsync();
        if (!IsIncoming)
            UnlinkedRepayments = await db.Operations.AsNoTracking().Where(x =>
                x.CompanyId == companyId && x.TypeCode == LoanService.RepaidTypeCode &&
                x.Status == OperationStatus.Settled && x.LoanId == null && x.CounterpartyId == loan.CounterpartyId &&
                x.SellCurrency == loan.BuyCurrency && x.OccurredAt >= loan.OccurredAt && x.SellAmount <= Outstanding)
                .OrderByDescending(x => x.OccurredAt).ThenByDescending(x => x.OperationNumber).ToListAsync();
        return true;
    }
}
