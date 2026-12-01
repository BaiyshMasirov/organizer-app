using System.Data;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using organaizer.Domain;

namespace organaizer.Infrastructure;

public sealed class LoanService(FinanceDbContext db)
{
    public const string ReceivedTypeCode = "LOAN_RECEIVED";
    public const string IssuedTypeCode = "LOAN_ISSUED";
    public const string RepaidTypeCode = "LOAN_REPAID";
    public const string RepaymentReceivedTypeCode = "LOAN_REPAYMENT_RECEIVED";

    public static bool IsPrincipal(string code) => code is ReceivedTypeCode or IssuedTypeCode;
    public static decimal CashAmount(TradeOperation operation) => operation.BuyAmount + operation.SellAmount;

    public static IQueryable<TradeOperation> Loans(FinanceDbContext db, Guid companyId) =>
        db.Operations.Where(x => x.CompanyId == companyId && (x.TypeCode == ReceivedTypeCode || x.TypeCode == IssuedTypeCode));

    public static Task<bool> IsAvailableAsync(FinanceDbContext db, Guid companyId, CancellationToken ct = default) =>
        db.Companies.AsNoTracking().AnyAsync(x => x.Id == companyId && x.Kind == CompanyKind.LiquidityProvider, ct);

    public async Task<Guid> CreateAsync(Guid companyId, Guid counterpartyId, Guid accountId,
        string typeCode, decimal amount, DateTime occurredAt, DateTime? dueAt, string? note,
        CancellationToken ct = default)
    {
        if (!IsPrincipal(typeCode)) throw new ArgumentException("Откройте карточку займа, чтобы внести возврат.");
        ValidateMovement(amount, occurredAt, note);
        await RequireAvailableAsync(companyId, ct);
        if (!await db.Counterparties.AnyAsync(x => x.Id == counterpartyId && x.CompanyId == companyId && x.IsActive, ct))
            throw new ArgumentException("Выберите действующего контрагента своей компании.");
        var account = await GetAccountAsync(companyId, accountId, ct);
        var operation = AddMovement(Guid.NewGuid(), companyId, counterpartyId, account, typeCode,
            amount, AtDate(occurredAt), note, typeCode == ReceivedTypeCode);
        operation.DueAt = dueAt.HasValue ? AtDate(dueAt.Value) : null;
        await db.SaveChangesAsync(ct);
        return operation.Id;
    }

    public Task RepayAsync(Guid companyId, Guid loanId, Guid paymentId, Guid accountId, DateTime date,
        decimal paymentPrincipal, decimal interest, decimal? convertedPrincipal, string? note, CancellationToken ct = default) =>
        ChangeRepaymentAsync(companyId, loanId, async loan =>
        {
            if (paymentId == Guid.Empty) throw new ArgumentException("Обновите форму возврата.");
            if (await db.Operations.AnyAsync(x => x.Id == paymentId && x.LoanId == loanId && x.CompanyId == companyId, ct))
                return;

            ValidateMovement(paymentPrincipal, date, note);
            if (interest < 0 || interest >= 10000000000000000m || decimal.Round(interest, 8) != interest ||
                paymentPrincipal + interest >= 10000000000000000m)
                throw new ArgumentException("Проверьте сумму процентов и общую сумму платежа.");
            var account = await GetAccountAsync(companyId, accountId, ct);
            var principal = account.Currency == loan.BuyCurrency ? paymentPrincipal : convertedPrincipal.GetValueOrDefault();
            if (principal <= 0 || decimal.Round(principal, 8) != principal)
                throw new ArgumentException($"Укажите, сколько основного долга погашено в {loan.BuyCurrency}.");
            var at = AtDate(date);
            await ValidateRepaymentAsync(loan, principal, at, ct);
            var incoming = loan.TypeCode == IssuedTypeCode;
            var operation = AddMovement(paymentId, companyId, loan.CounterpartyId, account,
                incoming ? RepaymentReceivedTypeCode : RepaidTypeCode, paymentPrincipal + interest, at, note, incoming);
            operation.LoanId = loanId;
            operation.LoanPrincipalRepaid = principal;
            operation.LoanInterestAmount = interest;
        }, ct);

    public Task LinkExistingRepaymentAsync(Guid companyId, Guid loanId, Guid paymentId, CancellationToken ct = default) =>
        ChangeRepaymentAsync(companyId, loanId, async loan =>
        {
            if (loan.TypeCode != ReceivedTypeCode)
                throw new ArgumentException("Этот платёж относится к возврату полученного займа.");
            var payment = await db.Operations.SingleOrDefaultAsync(x => x.Id == paymentId && x.CompanyId == companyId &&
                x.TypeCode == RepaidTypeCode && x.Status == OperationStatus.Settled && x.LoanId == null &&
                x.CounterpartyId == loan.CounterpartyId && x.SellCurrency == loan.BuyCurrency, ct)
                ?? throw new ArgumentException("Платёж уже привязан или не подходит к этому займу.");
            await ValidateRepaymentAsync(loan, payment.SellAmount, payment.OccurredAt, ct);
            payment.LoanId = loan.Id;
            payment.LoanPrincipalRepaid = payment.SellAmount;
        }, ct);

    public async Task<bool> SetCancelledAsync(Guid companyId, Guid id, bool cancelled, CancellationToken ct)
    {
        try
        {
            await using var transaction = db.Database.IsRelational()
                ? await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct) : null;
            var movement = await db.Operations.SingleAsync(x => x.Id == id && x.CompanyId == companyId, ct);
            if (!cancelled && movement.Status != OperationStatus.Cancelled) return false;
            if (cancelled && IsPrincipal(movement.TypeCode) &&
                await db.Operations.AnyAsync(x => x.LoanId == id && x.Status == OperationStatus.Settled, ct))
                return false;
            if (!cancelled && movement.LoanId is Guid loanId)
            {
                var loan = await GetActiveLoanAsync(companyId, loanId, ct);
                await ValidateRepaymentAsync(loan, movement.LoanPrincipalRepaid, movement.OccurredAt, ct);
            }
            movement.Status = cancelled ? OperationStatus.Cancelled : OperationStatus.Settled;
            await db.SaveChangesAsync(ct);
            if (transaction is not null) await transaction.CommitAsync(ct);
            return true;
        }
        catch (ArgumentException) { return false; }
        catch (Exception ex) when (IsConflictingWrite(ex)) { return false; }
    }

    private async Task ChangeRepaymentAsync(Guid companyId, Guid loanId, Func<TradeOperation, Task> change, CancellationToken ct)
    {
        await RequireAvailableAsync(companyId, ct);
        try
        {
            await using var transaction = db.Database.IsRelational()
                ? await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct) : null;
            var loan = await GetActiveLoanAsync(companyId, loanId, ct);
            await change(loan);
            await db.SaveChangesAsync(ct);
            if (transaction is not null) await transaction.CommitAsync(ct);
        }
        catch (Exception ex) when (IsConflictingWrite(ex))
        {
            throw new ArgumentException("Платёж или займ уже изменился. Проверьте историю возвратов перед повторной отправкой.", ex);
        }
    }

    private async Task<TradeOperation> GetActiveLoanAsync(Guid companyId, Guid loanId, CancellationToken ct) =>
        await Loans(db, companyId).AsNoTracking().SingleOrDefaultAsync(
            x => x.Id == loanId && x.Status == OperationStatus.Settled, ct)
        ?? throw new ArgumentException("Действующий займ не найден.");

    private async Task ValidateRepaymentAsync(TradeOperation loan, decimal principal, DateTimeOffset date, CancellationToken ct)
    {
        if (date < loan.OccurredAt) throw new ArgumentException("Дата возврата не может быть раньше даты займа.");
        var repaid = await db.Operations.Where(x => x.LoanId == loan.Id && x.Status == OperationStatus.Settled)
            .SumAsync(x => x.LoanPrincipalRepaid, ct);
        if (principal <= 0 || principal > CashAmount(loan) - repaid)
            throw new ArgumentException($"Сумма погашения основного долга превышает остаток ({CashAmount(loan) - repaid:N8} {loan.BuyCurrency}).");
    }

    private TradeOperation AddMovement(Guid id, Guid companyId, Guid? counterpartyId, MoneyAccount account,
        string typeCode, decimal amount, DateTimeOffset at, string? note, bool incoming)
    {
        var operation = new TradeOperation
        {
            Id = id, CompanyId = companyId, CounterpartyId = counterpartyId,
            TypeCode = typeCode, CreatedAt = DateTimeOffset.UtcNow, OccurredAt = at,
            SellCurrency = account.Currency, SellAmount = incoming ? 0 : amount,
            BuyCurrency = account.Currency, BuyAmount = incoming ? amount : 0,
            Status = OperationStatus.Settled, Note = note?.Trim(),
            SourceAccount = incoming ? null : account.Name,
            DestinationAccount = incoming ? account.Name : null
        };
        db.Operations.Add(operation);
        db.Settlements.Add(new Settlement
        {
            Id = Guid.NewGuid(), OperationId = id, AccountId = account.Id,
            OccurredAt = at, Amount = incoming ? amount : -amount, Currency = account.Currency,
            Note = OperationTypes.All[typeCode]
        });
        return operation;
    }

    private async Task RequireAvailableAsync(Guid companyId, CancellationToken ct)
    {
        if (!await IsAvailableAsync(db, companyId, ct))
            throw new ArgumentException("Журнал займов доступен только для компании A&A.");
    }

    private async Task<MoneyAccount> GetAccountAsync(Guid companyId, Guid accountId, CancellationToken ct) =>
        await db.Accounts.AsNoTracking().SingleOrDefaultAsync(
            x => x.Id == accountId && x.CompanyId == companyId && x.IsActive, ct)
        ?? throw new ArgumentException("Выберите действующий счёт своей компании.");

    private static void ValidateMovement(decimal amount, DateTime date, string? note)
    {
        if (amount <= 0 || amount >= 10000000000000000m || decimal.Round(amount, 8) != amount || date == default)
            throw new ArgumentException("Укажите дату и положительную сумму с точностью до 8 знаков после запятой.");
        if (note?.Length > 500) throw new ArgumentException("Комментарий должен быть не длиннее 500 символов.");
    }

    private static DateTimeOffset AtDate(DateTime date) => new(DateTime.SpecifyKind(date.Date, DateTimeKind.Utc));

    private static bool IsConflictingWrite(Exception ex) =>
        (ex is PostgresException postgres ? postgres : ex.InnerException as PostgresException)?.SqlState
            is PostgresErrorCodes.SerializationFailure or PostgresErrorCodes.UniqueViolation;
}
