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
    public const string ClosedLoanCancellationMessage = "Займ полностью погашен. Отмена возврата недоступна.";
    private const decimal AmountLimit = 10000000000000000m;

    public static bool IsPrincipal(string code) => code is ReceivedTypeCode or IssuedTypeCode;
    public static decimal CashAmount(TradeOperation operation) => operation.BuyAmount + operation.SellAmount;

    public static IQueryable<TradeOperation> Loans(FinanceDbContext db, Guid companyId) =>
        db.Operations.Where(x => x.CompanyId == companyId && (x.TypeCode == ReceivedTypeCode || x.TypeCode == IssuedTypeCode));

    public static IQueryable<TradeOperation> LockedRepayments(FinanceDbContext db) =>
        db.Operations.Where(payment => payment.LoanId.HasValue && payment.Status == OperationStatus.Settled &&
            db.Operations.Any(loan => loan.Id == payment.LoanId && loan.CompanyId == payment.CompanyId &&
                loan.Status == OperationStatus.Settled &&
                (loan.TypeCode == ReceivedTypeCode || loan.TypeCode == IssuedTypeCode) &&
                db.Operations.Where(x => x.LoanId == loan.Id && x.Status == OperationStatus.Settled)
                    .Sum(x => x.LoanPrincipalRepaid) >= loan.BuyAmount + loan.SellAmount));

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

    public sealed record EditConstraints(decimal Repaid, DateTimeOffset? FirstRepaymentAt)
    {
        public bool HasRepayments => FirstRepaymentAt.HasValue;
        public bool IsFullyRepaid(TradeOperation loan) => Repaid >= CashAmount(loan);
    }

    public async Task<EditConstraints> GetEditConstraintsAsync(Guid companyId, Guid loanId, CancellationToken ct = default) =>
        await db.Operations.Where(x => x.CompanyId == companyId && x.LoanId == loanId)
            .GroupBy(x => x.LoanId)
            .Select(g => new EditConstraints(
                g.Sum(x => x.Status == OperationStatus.Settled ? x.LoanPrincipalRepaid : 0m),
                g.Min(x => (DateTimeOffset?)x.OccurredAt)))
            .SingleOrDefaultAsync(ct) ?? new(0m, null);

    public async Task UpdateAsync(Guid companyId, Guid loanId, Guid counterpartyId, Guid accountId,
        string typeCode, decimal amount, DateTime occurredAt, DateTime? dueAt, string? note,
        CancellationToken ct = default)
    {
        if (!IsPrincipal(typeCode)) throw new ArgumentException("Выберите вид займа.");
        ValidateMovement(amount, occurredAt, note);
        await RequireAvailableAsync(companyId, ct);

        try
        {
            await using var transaction = db.Database.IsRelational()
                ? await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct) : null;
            var loan = await Loans(db, companyId).Include(x => x.Settlements)
                .SingleOrDefaultAsync(x => x.Id == loanId && x.Status == OperationStatus.Settled, ct)
                ?? throw new ArgumentException("Действующий займ не найден.");
            if (loan.Settlements.Count != 1)
                throw new ArgumentException("Для редактирования займа требуется одно исходное движение по счёту.");
            var movement = loan.Settlements[0];
            var constraints = await GetEditConstraintsAsync(companyId, loanId, ct);
            var fullyRepaid = constraints.IsFullyRepaid(loan);
            if (fullyRepaid && (typeCode != loan.TypeCode || counterpartyId != loan.CounterpartyId ||
                accountId != movement.AccountId || amount != CashAmount(loan) || occurredAt.Date != loan.OccurredAt.Date))
                throw new ArgumentException("У полностью погашенного займа можно изменить срок и комментарий.");
            if (constraints.HasRepayments && (typeCode != loan.TypeCode || counterpartyId != loan.CounterpartyId))
                throw new ArgumentException("После записи возврата вид займа и контрагент фиксируются.");

            if (!fullyRepaid)
            {
                var account = await GetAccountAsync(companyId, accountId, ct, allowInactive: accountId == movement.AccountId);
                if (constraints.HasRepayments && account.Currency != loan.BuyCurrency)
                    throw new ArgumentException("После записи возврата счёт должен оставаться в валюте займа.");
                if (counterpartyId != loan.CounterpartyId && !await db.Counterparties.AnyAsync(x =>
                    x.Id == counterpartyId && x.CompanyId == companyId && x.IsActive, ct))
                    throw new ArgumentException("Выберите действующего контрагента своей компании.");
                if (amount < constraints.Repaid)
                    throw new ArgumentException($"Сумма займа должна быть не меньше уже погашенного тела ({constraints.Repaid:N8} {loan.BuyCurrency}).");

                var dateChanged = occurredAt.Date != loan.OccurredAt.Date;
                var at = dateChanged ? AtDate(occurredAt) : loan.OccurredAt;
                if (constraints.FirstRepaymentAt is { } firstRepaymentAt && at > firstRepaymentAt)
                    throw new ArgumentException("Дата займа должна быть не позже первого возврата.");

                var incoming = typeCode == ReceivedTypeCode;
                loan.TypeCode = typeCode;
                loan.CounterpartyId = counterpartyId;
                loan.OccurredAt = at;
                loan.SellCurrency = loan.BuyCurrency = account.Currency;
                loan.SellAmount = incoming ? 0 : amount;
                loan.BuyAmount = incoming ? amount : 0;
                loan.SourceAccount = incoming ? null : account.Name;
                loan.DestinationAccount = incoming ? account.Name : null;

                movement.AccountId = account.Id;
                if (dateChanged) movement.OccurredAt = at;
                movement.Amount = incoming ? amount : -amount;
                movement.Currency = account.Currency;
                movement.Note = OperationTypes.All[typeCode];
            }

            loan.DueAt = dueAt.HasValue ? AtDate(dueAt.Value) : null;
            loan.Note = note?.Trim();
            await db.SaveChangesAsync(ct);
            if (transaction is not null) await transaction.CommitAsync(ct);
        }
        catch (Exception ex) when (IsConflictingWrite(ex))
        {
            throw new ArgumentException("Займ или его возвраты изменились. Обновите карточку и повторите редактирование.", ex);
        }
    }

    public Task RepayAsync(Guid companyId, Guid loanId, Guid paymentId, Guid accountId, DateTime date,
        string paymentCurrency, decimal paymentPrincipal, decimal interest, decimal? exchangeRate, string? note, CancellationToken ct = default) =>
        ChangeRepaymentAsync(companyId, loanId, async loan =>
        {
            if (paymentId == Guid.Empty) throw new ArgumentException("Обновите форму возврата.");
            if (await db.Operations.AnyAsync(x => x.Id == paymentId && x.LoanId == loanId && x.CompanyId == companyId, ct))
                return;

            ValidateMovement(paymentPrincipal, date, note);
            var account = await GetAccountAsync(companyId, accountId, ct);
            if (account.Currency != paymentCurrency)
                throw new ArgumentException("Выберите счёт в валюте платежа.");
            var at = AtDate(date);
            var outstanding = await OutstandingAsync(loan, ct);
            var amounts = await QuoteAsync(loan.BuyCurrency, paymentCurrency, paymentPrincipal, interest, exchangeRate, outstanding, ct);
            ValidateRepayment(loan, amounts.Principal, at, outstanding);
            var incoming = loan.TypeCode == IssuedTypeCode;
            var operation = AddMovement(paymentId, companyId, loan.CounterpartyId, account,
                incoming ? RepaymentReceivedTypeCode : RepaidTypeCode, paymentPrincipal + interest, at, note, incoming);
            operation.LoanId = loanId;
            operation.LoanPrincipalRepaid = amounts.Principal;
            operation.LoanInterestAmount = interest;
            operation.ExchangeRate = paymentCurrency == loan.BuyCurrency ? null : exchangeRate;
        }, ct);

    public async Task<RepaymentQuote> PreviewRepaymentAsync(Guid companyId, Guid loanId, string paymentCurrency,
        decimal principal, decimal interest, decimal? exchangeRate, CancellationToken ct = default)
    {
        var loan = await GetActiveLoanAsync(companyId, loanId, ct);
        var outstanding = await OutstandingAsync(loan, ct);
        return await QuoteAsync(loan.BuyCurrency, paymentCurrency, principal, interest, exchangeRate, outstanding, ct);
    }

    private async Task<RepaymentQuote> QuoteAsync(string loanCurrency, string paymentCurrency, decimal principal,
        decimal interest, decimal? exchangeRate, decimal outstanding, CancellationToken ct = default)
    {
        if (principal <= 0 || principal >= AmountLimit || decimal.Round(principal, 8) != principal ||
            interest < 0 || interest >= AmountLimit || decimal.Round(interest, 8) != interest || principal + interest >= AmountLimit)
            throw new ArgumentException("Проверьте суммы основного долга и процентов. Допустимо до 8 знаков после запятой.");
        if (loanCurrency == paymentCurrency) return new(principal, principal + interest, principal > outstanding);
        if (exchangeRate is not decimal rate || rate <= 0 || rate >= 1000000000000000m || decimal.Round(rate, 15) != rate)
            throw new ArgumentException("Укажите положительный курс с точностью до 15 знаков после запятой.");

        var configuredPrecision = await db.Currencies.Where(x => x.Code == loanCurrency)
            .Select(x => (int?)x.Precision).SingleOrDefaultAsync(ct) ?? 2;
        var precision = Math.Clamp(configuredPrecision, 0, 8);
        while (precision < 8 && decimal.Round(outstanding, precision) != outstanding)
            precision++;

        var convertedPrincipal = ConvertRepayment(principal, rate, precision);
        if (convertedPrincipal <= 0)
            throw new ArgumentException($"По указанному курсу сумма погашения округляется до нуля {loanCurrency}.");
        return new(convertedPrincipal, ConvertRepayment(principal + interest, rate, precision), convertedPrincipal > outstanding);
    }

    private static decimal ConvertRepayment(decimal amount, decimal rate, int precision)
    {
        try
        {
            return decimal.Round(amount * rate, precision, MidpointRounding.AwayFromZero);
        }
        catch (OverflowException ex)
        {
            throw new ArgumentException("Сумма в валюте займа слишком велика. Проверьте курс и сумму платежа.", ex);
        }
    }

    public sealed record RepaymentQuote(decimal Principal, decimal Total, bool ExceedsOutstanding);

    public Task LinkExistingRepaymentAsync(Guid companyId, Guid loanId, Guid paymentId, CancellationToken ct = default) =>
        ChangeRepaymentAsync(companyId, loanId, async loan =>
        {
            if (loan.TypeCode != ReceivedTypeCode)
                throw new ArgumentException("Этот платёж относится к возврату полученного займа.");
            var payment = await db.Operations.SingleOrDefaultAsync(x => x.Id == paymentId && x.CompanyId == companyId &&
                x.TypeCode == RepaidTypeCode && x.Status == OperationStatus.Settled && x.LoanId == null &&
                x.CounterpartyId == loan.CounterpartyId && x.SellCurrency == loan.BuyCurrency, ct)
                ?? throw new ArgumentException("Платёж уже привязан или не подходит к этому займу.");
            ValidateRepayment(loan, payment.SellAmount, payment.OccurredAt, await OutstandingAsync(loan, ct));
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
            if (cancelled && movement.LoanId.HasValue &&
                await LockedRepayments(db).AnyAsync(x => x.Id == id && x.CompanyId == companyId, ct))
                return false;
            if (!cancelled && movement.LoanId is Guid loanId)
            {
                var loan = await GetActiveLoanAsync(companyId, loanId, ct);
                ValidateRepayment(loan, movement.LoanPrincipalRepaid, movement.OccurredAt, await OutstandingAsync(loan, ct));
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

    private async Task<decimal> OutstandingAsync(TradeOperation loan, CancellationToken ct)
    {
        var repaid = await db.Operations.Where(x => x.LoanId == loan.Id && x.Status == OperationStatus.Settled)
            .SumAsync(x => x.LoanPrincipalRepaid, ct);
        return CashAmount(loan) - repaid;
    }

    private static void ValidateRepayment(TradeOperation loan, decimal principal, DateTimeOffset date, decimal outstanding)
    {
        if (date < loan.OccurredAt) throw new ArgumentException("Дата возврата не может быть раньше даты займа.");
        if (principal <= 0 || principal > outstanding)
            throw new ArgumentException($"Сумма погашения основного долга превышает остаток ({outstanding:N8} {loan.BuyCurrency}).");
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

    private async Task<MoneyAccount> GetAccountAsync(Guid companyId, Guid accountId, CancellationToken ct, bool allowInactive = false) =>
        await db.Accounts.AsNoTracking().SingleOrDefaultAsync(
            x => x.Id == accountId && x.CompanyId == companyId && (x.IsActive || allowInactive), ct)
        ?? throw new ArgumentException("Выберите действующий счёт своей компании.");

    private static void ValidateMovement(decimal amount, DateTime date, string? note)
    {
        if (amount <= 0 || amount >= AmountLimit || decimal.Round(amount, 8) != amount || date == default)
            throw new ArgumentException("Укажите дату и положительную сумму с точностью до 8 знаков после запятой.");
        if (note?.Length > 500) throw new ArgumentException("Комментарий должен быть не длиннее 500 символов.");
    }

    private static DateTimeOffset AtDate(DateTime date) => new(DateTime.SpecifyKind(date.Date, DateTimeKind.Utc));

    private static bool IsConflictingWrite(Exception ex) =>
        (ex is PostgresException postgres ? postgres : ex.InnerException as PostgresException)?.SqlState
            is PostgresErrorCodes.SerializationFailure or PostgresErrorCodes.UniqueViolation;
}
