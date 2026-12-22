using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.Mvc.Routing;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using OfficeOpenXml;
using organaizer.Application;
using organaizer.Domain;
using organaizer.Infrastructure;

ExcelPackage.License.SetNonCommercialOrganization("Finance Flow Tests");
var accessor=new HttpContextAccessor { HttpContext=new DefaultHttpContext { Session=new TestSession() } };
using var db=new FinanceDbContext(new DbContextOptionsBuilder<FinanceDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString())
    .ConfigureWarnings(warnings => warnings.Ignore(InMemoryEventId.TransactionIgnoredWarning)).Options,accessor);
var company=new Company { Id=Guid.NewGuid(),Name="Orient",Kind=CompanyKind.Broker };
var other=new Company { Id=Guid.NewGuid(),Name="Other",Kind=CompanyKind.LiquidityProvider };
MoneyAccount Account(string name,string currency,decimal opening,Guid? owner=null) => new() {
    Id=Guid.NewGuid(),CompanyId=owner??company.Id,Name=name,Currency=currency,OpeningBalance=opening };
var a=Account("BAKAI","USD",1000);var b=Account("H&H","USD",50);var c=Account("Reserve","USD",100);
var rub=Account("RUB","RUB",10000);var foreign=Account("Foreign","USD",1000,other.Id);
db.AddRange(company,other,a,b,c,rub,foreign);
db.Operations.Add(new TradeOperation { Id=Guid.NewGuid(),CompanyId=company.Id,TypeCode="OTHER_INCOME_COMMISSION",
    OccurredAt=new DateTimeOffset(2026,10,9,0,0,0,TimeSpan.Zero),SellAmount=0,BuyAmount=25,SellCurrency="USD",
    BuyCurrency="USD",BaseCurrencyProfit=25,Status=OperationStatus.Settled });
await db.SaveChangesAsync();
var active=new ActiveCompany(accessor,db);active.Select(company.Id);
void Check(bool condition,string message) { if(!condition) throw new Exception(message);Console.WriteLine("PASS: "+message); }
async Task Reject(Func<Task> action,string message) { try { await action(); } catch(ArgumentException) { Check(true,message);return; } throw new Exception(message); }
var service=new TransferService(db);var date=new DateTime(2026,10,9);
var from=new DateTimeOffset(2026,10,1,0,0,0,TimeSpan.Zero);var to=from.AddMonths(1);
var before=await new MonthlyReportHandler(db).Handle(new(company.Id,from,to),default);
await Reject(async()=>{await service.CreateAsync(company.Id,a.Id,a.Id,10,date,null,"test");},"Same-account transfer rejected");
await Reject(async()=>{await service.CreateAsync(company.Id,a.Id,rub.Id,10,date,null,"test");},"Mixed currencies rejected");
await Reject(async()=>{await service.CreateAsync(company.Id,a.Id,foreign.Id,10,date,null,"test");},"Other company account rejected");
var id=await service.CreateAsync(company.Id,a.Id,b.Id,300,date,"Initial comment","alice");
Check(await BalanceCalculator.GetAsync(db,a.Id)==700 && await BalanceCalculator.GetAsync(db,b.Id)==350,"Creation moves balances once");
Check(await db.Settlements.CountAsync()==0 && await db.AccountMovements.CountAsync()==2,"Transfer uses two cash movements and no trade settlements");
var revision0=await db.TransferRevisions.SingleAsync(x=>x.TransferId==id);
Check(revision0.Amount==300 && revision0.Actor=="alice" && revision0.Action=="Создан","Original version and author preserved");
var page=new organaizer.Pages.Operations.IndexModel(db,new Dispatcher(new ServiceCollection().BuildServiceProvider()),active);
await page.OnGetAsync("BAKAI",null,TransferService.TypeCode,OperationStatuses.Completed,date,date,null);
Check(page.TotalCount==1 && page.Items.Single().Id==id,"Transfer appears in common list with account, type, status and local-date filters");
var export=(FileContentResult)await page.OnGetExportAsync(null,TransferService.TypeCode,null,date,date,null);
using(var package=new ExcelPackage(new MemoryStream(export.FileContents)))
{
    var sheet=package.Workbook.Worksheets[0];
    Check(sheet.Cells[2,3].Text.Contains(TransferService.Title) && sheet.Cells[2,6].Text=="BAKAI" && sheet.Cells[2,9].Text=="H&H","Transfer export contains both accounts and its type");
    Check(sheet.Cells[2,11].Value is null && sheet.Cells[2,10].Text=="—","Transfer export has no profit or exchange rate");
}
await service.UpdateAsync(company.Id,id,0,a.Id,c.Id,450,date.AddDays(1),new string('x',500),"bob");
Check(await BalanceCalculator.GetAsync(db,a.Id)==550 && await BalanceCalculator.GetAsync(db,b.Id)==50 && await BalanceCalculator.GetAsync(db,c.Id)==550,"Editing replaces both sides and refunds old destination");
var rows=await db.AccountMovements.Where(x=>x.GroupId==id).ToListAsync();
Check(rows.Count==2 && rows.Sum(x=>x.Amount)==0 && rows.All(x=>x.Revision==1 && x.Note!.Length==500 && x.OccurredAt.Offset==TimeSpan.Zero),"Edited pair remains balanced, UTC and at one revision");
Check(revision0.Amount==300 && revision0.Note=="Initial comment" && await db.TransferRevisions.CountAsync(x=>x.TransferId==id)==2,"Editing retains immutable original snapshot");
try { await service.UpdateAsync(company.Id,id,0,a.Id,b.Id,10,date,null,"stale");throw new Exception("Stale edit accepted"); }
catch(DbUpdateConcurrencyException) { Check(true,"Stale editor cannot overwrite a newer version"); }
await Reject(()=>service.CancelAsync(other.Id,id,1,"foreign"),"Other company cannot cancel transfer");
var after=await new MonthlyReportHandler(db).Handle(new(company.Id,from,to),default);
Check(after.Profit==before.Profit && after.Expenses==before.Expenses && after.Operations.Sum(x=>x.Count)==before.Operations.Sum(x=>x.Count)
    && after.Flows.SequenceEqual(before.Flows),"Transfer does not change income, expense, profit or trading report flows");
await service.CancelAsync(company.Id,id,1,"carol");
Check(await BalanceCalculator.GetAsync(db,a.Id)==1000 && await BalanceCalculator.GetAsync(db,b.Id)==50 && await BalanceCalculator.GetAsync(db,c.Id)==100,"Cancellation removes both effects from balances");
Check(await db.AccountMovements.CountAsync()==2 && rows.All(x=>x.IsCancelled) && await db.TransferRevisions.CountAsync()==3,"Cancellation preserves movement rows and creates an audit version");
await service.CancelAsync(company.Id,id,2,"carol");
Check(await db.TransferRevisions.CountAsync()==3,"Repeated cancellation creates no extra audit or cash effect");
await Reject(()=>service.UpdateAsync(company.Id,id,2,a.Id,b.Id,10,date,null,"bob"),"Cancelled transfer cannot be edited");
await page.OnGetAsync(null,null,TransferService.TypeCode,OperationStatuses.Cancelled,null,null,null);
Check(page.TotalCount==1,"Cancelled transfer remains visible in operations");
var history=new organaizer.Pages.Balance.HistoryModel(db,active);
await history.OnGetAsync();
Check(history.Items.All(x=>x.Type!="Перевод"),"Cancelled cash effects are excluded from balance history");
var dashboard=await new DashboardHandler(db).Handle(new(company.Id,from,to),default);
Check(dashboard.Balances.Single(x=>x.Account=="BAKAI").Balance==1000 && dashboard.NetProfit==before.NetProfit,"Dashboard balances and profit remain correct after cancellation");

var copySource=await db.Operations.SingleAsync(x=>x.Id==id);
var copyRows=await db.AccountMovements.Where(x=>x.GroupId==id).ToListAsync();
var movementCount=await db.AccountMovements.CountAsync();
var copy=new organaizer.Pages.Operations.Transfers.CreateModel(db,active);
Check(await copy.OnGetAsync(id) is Microsoft.AspNetCore.Mvc.RazorPages.PageResult && copy.IsCopy,
    "Existing transfer opens a new transfer copy, including cancelled sources");
Check(copy.Input.FromAccountId==copyRows.Single(x=>x.Amount<0).AccountId && copy.Input.ToAccountId==copyRows.Single(x=>x.Amount>0).AccountId &&
    copy.Input.Amount==copySource.SellAmount && copy.Input.Note==copySource.Note && copy.Input.Revision==0,
    "Transfer copy preserves accounts, amount and comment without source revision");
Check(copy.Input.OccurredAt==new organaizer.Pages.Operations.Transfers.TransferForm().OccurredAt && await db.AccountMovements.CountAsync()==movementCount,
    "Transfer copy defaults to today and creates no movements before saving");
active.Select(other.Id);
Check(await new organaizer.Pages.Operations.Transfers.CreateModel(db,active).OnGetAsync(id) is NotFoundResult,
    "Transfer copy cannot read a different company's transfer");
active.Select(company.Id);

var overdrawn=Account("Overdrawn","USD",-100m);
db.Accounts.Add(overdrawn);
await db.SaveChangesAsync();
var overdraftId=await service.CreateAsync(company.Id,overdrawn.Id,b.Id,10m,date,null,"test");
Check(await BalanceCalculator.GetAsync(db,overdrawn.Id)==-110m,"Transfer creation allows a negative source balance");
await service.UpdateAsync(company.Id,overdraftId,0,overdrawn.Id,b.Id,200m,date,null,"test");
Check(await BalanceCalculator.GetAsync(db,overdrawn.Id)==-300m && await BalanceCalculator.GetAsync(db,b.Id)==250m,
    "Transfer editing allows insufficient funds and updates both balances");
await service.CancelAsync(company.Id,overdraftId,1,"test");
Check(await BalanceCalculator.GetAsync(db,overdrawn.Id)==-100m && await BalanceCalculator.GetAsync(db,b.Id)==50m,
    "Cancelling an overdraft transfer restores both balances");

active.Select(other.Id);
var lender=new Counterparty { Id=Guid.NewGuid(),CompanyId=other.Id,Name="ИК Ориент Капитал" };
db.Counterparties.Add(lender);
await db.SaveChangesAsync();
var loanService=new LoanService(db);
var loanReportBefore=await new MonthlyReportHandler(db).Handle(new(other.Id,from,to),default);
var receipt1=await loanService.CreateAsync(other.Id,lender.Id,foreign.Id,LoanService.ReceivedTypeCode,1000m,date,new DateTime(2026,12,31),"Транш 1");
var receipt2=await loanService.CreateAsync(other.Id,lender.Id,foreign.Id,LoanService.ReceivedTypeCode,500m,date.AddDays(1),null,"Транш 2");
var repayment = Guid.NewGuid();
await loanService.RepayAsync(other.Id, receipt1, repayment, foreign.Id, date.AddDays(2), "USD", 400m, 0m, null, "Частичный возврат");
await loanService.RepayAsync(other.Id, receipt1, repayment, foreign.Id, date.AddDays(2), "USD", 400m, 0m, null, "Частичный возврат");
var loanIds=new[]{receipt1,receipt2,repayment};
Check(await BalanceCalculator.GetAsync(db,foreign.Id)==2100m,"Several A&A loan tranches and a repayment change the bank balance once");
Check(await db.Settlements.CountAsync(x=>loanIds.Contains(x.OperationId))==3 &&
    await db.Operations.Where(x=>loanIds.Contains(x.Id)).AllAsync(x=>x.Status==OperationStatus.Settled),
    "Every loan movement is an immediately completed one-sided cash fact");
var loanPage=new organaizer.Pages.Operations.Loans.IndexModel(db,active);
Check(await loanPage.OnGetAsync() is Microsoft.AspNetCore.Mvc.RazorPages.PageResult && loanPage.Loans.Count==2,
    "A&A shows each loan separately");
Check(loanPage.Loans.Single(x => x.Loan.Id == receipt1).Outstanding == 600m &&
    loanPage.Loans.Single(x => x.Loan.Id == receipt2).Outstanding == 500m,
    "A partial repayment reduces only the selected loan");
var repaymentPage = new organaizer.Pages.Operations.Loans.RepayModel(db, active);
Check(await repaymentPage.OnGetAsync(receipt1) is Microsoft.AspNetCore.Mvc.RazorPages.PageResult &&
    repaymentPage.Payments.Single().Id == repayment && repaymentPage.Outstanding == 600m,
    "The repayment page shows only the current loan's history");
await Reject(() => loanService.RepayAsync(other.Id, receipt1, Guid.NewGuid(), foreign.Id, date.AddDays(2),
    "USD", 601m, 0m, null, null), "Repayment beyond the principal balance is rejected");
var loanReportAfter=await new MonthlyReportHandler(db).Handle(new(other.Id,from,to),default);
Check(loanReportAfter.Profit==loanReportBefore.Profit && loanReportAfter.Expenses==loanReportBefore.Expenses &&
    loanReportAfter.Operations.Sum(x=>x.Count)==loanReportBefore.Operations.Sum(x=>x.Count) &&
    loanReportAfter.Flows.SequenceEqual(loanReportBefore.Flows),
    "A&A loans are excluded from turnover, expenses, profit and trading flows");
var loanDashboard=await new DashboardHandler(db).Handle(new(other.Id,from,to),default);
Check(loanDashboard.Balances.Single(x=>x.Account=="Foreign").Balance==2100m && loanDashboard.TradingProfit==0m,
    "A&A dashboard includes loan cash in the bank balance but not in trading profit");
await new CancelOperationHandler(db).Handle(new(repayment),default);
Check(await BalanceCalculator.GetAsync(db,foreign.Id)==2500m,"Cancelling a repayment removes only that cash movement from the balance");
await new ReactivateOperationHandler(db).Handle(new(repayment),default);
Check(await BalanceCalculator.GetAsync(db,foreign.Id)==2100m &&
    (await db.Operations.SingleAsync(x=>x.Id==repayment)).Status==OperationStatus.Settled,
    "Restoring a loan movement makes it completed immediately and restores its cash effect");
Check(!await new CancelOperationHandler(db).Handle(new(receipt1), default),
    "A loan with an active repayment cannot be cancelled");

var rubLoanAccount = Account("Loan RUB", "RUB", 571_000_000m, other.Id);
var aedLoanAccount = Account("Loan AED", "AED", 0m, other.Id);
db.AddRange(rubLoanAccount, aedLoanAccount);
await db.SaveChangesAsync();
var issued = await loanService.CreateAsync(other.Id, lender.Id, rubLoanAccount.Id, LoanService.IssuedTypeCode,
    571_000_000m, new(2026, 10, 22), new(2026, 11, 3), null);
var incoming = Guid.NewGuid();
var repaymentRate = decimal.Round(571_000_000m / 25_911_250.5m, 15);
await Reject(() => loanService.RepayAsync(other.Id, issued, incoming, aedLoanAccount.Id, new(2026, 11, 3),
    "AED", 25_911_250.5m, 185_265.4m, null, null), "A foreign-currency payment requires an exchange rate");
await Reject(() => loanService.RepayAsync(other.Id, issued, incoming, aedLoanAccount.Id, new(2026, 11, 3),
    "USD", 25_911_250.5m, 185_265.4m, repaymentRate, null), "The account must match the selected payment currency");
var quote = await loanService.PreviewRepaymentAsync(other.Id, issued, "AED", 25_911_250.5m, 185_265.4m, repaymentRate);
Check(quote.Principal == 571_000_000m && quote.Total == 575_082_649.09m && !quote.ExceedsOutstanding,
    "Preview shows converted principal and total with interest, rounded in the loan currency");
await loanService.RepayAsync(other.Id, issued, incoming, aedLoanAccount.Id, new(2026, 11, 3),
    "AED", 25_911_250.5m, 185_265.4m, repaymentRate, null);
Check(await BalanceCalculator.GetAsync(db, rubLoanAccount.Id) == 0m &&
    await BalanceCalculator.GetAsync(db, aedLoanAccount.Id) == 26_096_515.90m &&
    await db.Settlements.CountAsync(x => x.OperationId == incoming) == 1,
    "RUB loan issue and AED repayment each record one actual cash movement");
await repaymentPage.OnGetAsync(issued);
Check(repaymentPage.IsIncoming && repaymentPage.Outstanding == 0m &&
    repaymentPage.Payments.Single().LoanInterestAmount == 185_265.4m &&
    repaymentPage.Payments.Single().ExchangeRate == repaymentRate,
    "A cross-currency repayment closes the loan and preserves its interest and rate in history");
Check(!await new CancelOperationHandler(db).Handle(new(incoming), default) &&
    await BalanceCalculator.GetAsync(db, aedLoanAccount.Id) == 26_096_515.90m,
    "A fully repaid issued loan blocks cancellation and keeps the cash balance intact");
var repaymentDetails = new organaizer.Pages.Operations.DetailsModel(db, new Dispatcher(new ServiceCollection().BuildServiceProvider()));
Check(await repaymentDetails.OnGetAsync(incoming) is PageResult && repaymentDetails.IsRepaymentCancellationLocked,
    "The repayment details show the cancellation lock");
var aedHistory = new organaizer.Pages.Balance.HistoryModel(db, active)
    { AccountId = aedLoanAccount.Id, From = new(2026, 11, 3), To = new(2026, 11, 3) };
await aedHistory.OnGetAsync();
Check(aedHistory.Items.Count == 1 && aedHistory.PeriodSummaries.Single().Income == 26_096_515.90m,
    "The AED account history records the total payment on the actual date");
var reportWithIssuedLoan = await new MonthlyReportHandler(db).Handle(new(other.Id, from, to.AddDays(5)), default);
Check(reportWithIssuedLoan.Operations.All(x => !OperationTypes.IsLoan(x.TypeCode)),
    "Loan issue and cross-currency repayment are outside trading turnover");
Check(reportWithIssuedLoan.LoanInterest.MissingRates == 1, "An unvalued foreign-currency interest payment is flagged");
await loanPage.OnGetAsync();
Check(loanPage.Loans.All(x => x.Loan.Id != issued), "Fully repaid loans leave the open list");
loanPage.State = "all";
await loanPage.OnGetAsync();
Check(loanPage.Loans.Single(x => x.Loan.Id == issued).Outstanding == 0m, "A closed loan remains accessible");

var legacy = new TradeOperation
{
    Id = Guid.NewGuid(), CompanyId = other.Id, CounterpartyId = lender.Id, TypeCode = LoanService.RepaidTypeCode,
    Status = OperationStatus.Settled, OccurredAt = from.AddDays(15), SellCurrency = "USD", BuyCurrency = "USD", SellAmount = 200m
};
db.Add(legacy);
db.Add(new Settlement { Id = Guid.NewGuid(), OperationId = legacy.Id, AccountId = foreign.Id,
    OccurredAt = legacy.OccurredAt, Amount = -200m, Currency = "USD" });
await db.SaveChangesAsync();
var balanceBeforeLink = await BalanceCalculator.GetAsync(db, foreign.Id);
await repaymentPage.OnGetAsync(receipt2);
Check(repaymentPage.UnlinkedRepayments.Single().Id == legacy.Id, "A compatible historical payment is offered for linking");
await loanService.LinkExistingRepaymentAsync(other.Id, receipt2, legacy.Id);
await repaymentPage.OnGetAsync(receipt2);
Check(repaymentPage.Payments.Single().Id == legacy.Id && repaymentPage.Outstanding == 300m &&
    await BalanceCalculator.GetAsync(db, foreign.Id) == balanceBeforeLink,
    "Linking a historical payment changes the outstanding debt without posting cash again");

var finalRepayment = Guid.NewGuid();
await loanService.RepayAsync(other.Id, receipt1, finalRepayment, foreign.Id, date.AddDays(3), "USD", 600m, 0m, null, null);
var cancelling = new CancelOperationHandler(db);
Check(!await cancelling.Handle(new(repayment), default) && !await cancelling.Handle(new(finalRepayment), default),
    "A fully repaid received loan locks both the earlier partial payment and the final payment");
await page.OnGetAsync(null, null, LoanService.RepaidTypeCode, null, null, null, null);
Check(page.LockedRepaymentIds.SetEquals([repayment, finalRepayment]),
    "The operations list distinguishes locked repayments from repayments on open loans");

var tradeDate = new DateTime(2026, 11, 30);
var receiptDate = tradeDate.AddDays(1);
var tradeUsd = Account("Trade USD", "USD", 1000m, other.Id);
var tradeUsdt = Account("Trade USDT", "USDT", 25m, other.Id);
db.Accounts.AddRange(tradeUsd, tradeUsdt);
await db.SaveChangesAsync();
using var operationServices = new ServiceCollection()
    .AddSingleton<ICommandHandler<CreateOperationCommand, Guid>>(new CreateOperationHandler(db))
    .AddSingleton<ICommandHandler<AddSettlementCommand, bool>>(new AddSettlementHandler(db))
    .AddSingleton<ICommandHandler<UpdateOperationCommand, bool>>(new UpdateOperationHandler(db))
    .BuildServiceProvider();
var operationDispatcher = new Dispatcher(operationServices);
void SetPageContext(PageModel pageModel)
{
    var context = accessor.HttpContext!;
    var action = new CompiledPageActionDescriptor();
    pageModel.PageContext = new PageContext { HttpContext = context, RouteData = new RouteData(), ActionDescriptor = action };
    pageModel.Url = new UrlHelper(pageModel.PageContext);
    pageModel.TempData = new TempDataDictionary(context, new TestTempDataProvider());
}

var editLoan = new organaizer.Pages.Operations.Loans.EditModel(db, active);
SetPageContext(editLoan);
Check(await editLoan.OnGetAsync(receipt2, default) is PageResult && editLoan.Constraints.Repaid == 200m &&
    editLoan.Input.AccountId == foreign.Id, "The loan editor loads the original payment and repayments");
await Reject(() => loanService.UpdateAsync(other.Id, receipt2, lender.Id, foreign.Id, LoanService.ReceivedTypeCode,
    199m, date, null, null), "Loan principal cannot be reduced below linked repayments");
await Reject(() => loanService.UpdateAsync(other.Id, receipt2, lender.Id, aedLoanAccount.Id, LoanService.ReceivedTypeCode,
    600m, date, null, null), "A loan with returns keeps its original currency");
var balanceBeforeEdit = await BalanceCalculator.GetAsync(db, foreign.Id);
editLoan.Input.Amount = 600m;
editLoan.Input.OccurredAt = date;
Check(await editLoan.OnPostAsync(receipt2, default) is RedirectToPageResult,
    "The loan edit form saves and returns to the loan card");
await repaymentPage.OnGetAsync(receipt2);
Check(repaymentPage.Outstanding == 400m && repaymentPage.Payments.Single().Id == legacy.Id &&
    await BalanceCalculator.GetAsync(db, foreign.Id) == balanceBeforeEdit + 100m &&
    await db.Settlements.CountAsync(x => x.OperationId == receipt2) == 1,
    "Editing a partially repaid loan updates only its original posting and outstanding principal");

await Reject(() => loanService.UpdateAsync(other.Id, receipt1, lender.Id, foreign.Id, LoanService.ReceivedTypeCode,
    1001m, date, null, null), "Editing cannot reopen a fully repaid loan by increasing its principal");
await loanService.UpdateAsync(other.Id, receipt1, lender.Id, foreign.Id, LoanService.ReceivedTypeCode,
    1000m, date, date.AddMonths(2), "Уточнено основание");
Check((await db.Operations.SingleAsync(x => x.Id == receipt1)).Note == "Уточнено основание" &&
    !await cancelling.Handle(new(repayment), default), "A fully repaid loan allows metadata edits and keeps the cancellation lock");

var editableLoan = await loanService.CreateAsync(other.Id, lender.Id, foreign.Id, LoanService.ReceivedTypeCode,
    100m, date, null, null);
var originalMovementId = (await db.Settlements.SingleAsync(x => x.OperationId == editableLoan)).Id;
await loanService.UpdateAsync(other.Id, editableLoan, lender.Id, aedLoanAccount.Id, LoanService.IssuedTypeCode,
    150m, date.AddDays(1), null, null);
var movedLoanPosting = await db.Settlements.SingleAsync(x => x.OperationId == editableLoan);
Check(movedLoanPosting.Id == originalMovementId && movedLoanPosting.AccountId == aedLoanAccount.Id &&
    movedLoanPosting.Amount == -150m && movedLoanPosting.OccurredAt.Date == date.AddDays(1) &&
    await BalanceCalculator.GetAsync(db, foreign.Id) == balanceBeforeEdit + 100m,
    "Before repayment the original posting follows changes to loan direction, currency, account, amount and date");

var newTrade = new organaizer.Pages.Operations.CreateModel(operationDispatcher, db, active)
{
    Input = new()
    {
        OccurredAt = tradeDate, TypeCode = "BUY_USDT_USD", ExchangeRate = 1m,
        SellAmount = 100m, SellAccountId = tradeUsd.Id, BuyAmount = 100m, BuyAccountId = tradeUsdt.Id,
        PaymentDates = new() { BuyDate = receiptDate }
    }
};
SetPageContext(newTrade);
Check(await newTrade.OnPostAsync() is LocalRedirectResult, "A trade can be saved with cash dates in different months");
var trade = await db.Operations.Include(x => x.Settlements)
    .SingleAsync(x => x.SourceAccount == tradeUsd.Name && x.DestinationAccount == tradeUsdt.Name);
var incomingPayment = trade.Settlements.Single(x => x.Amount > 0);
Check(trade.OccurredAt.Date == tradeDate && trade.Settlements.Single(x => x.Amount < 0).OccurredAt.Date == tradeDate &&
    incomingPayment.OccurredAt == TransferService.Instant(receiptDate),
    "The trade and debit stay on November 30, while the credit uses local December 1");
var november = new organaizer.Pages.Balance.HistoryModel(db, active)
    { AccountId = tradeUsdt.Id, From = tradeDate, To = tradeDate };
await november.OnGetAsync();
var december = new organaizer.Pages.Balance.HistoryModel(db, active)
    { AccountId = tradeUsdt.Id, From = receiptDate, To = receiptDate };
await december.OnGetAsync();
Check(november.Items.Count == 0 && november.PeriodSummaries.Single().Closing == 25m &&
    december.Items.Count == 1 && december.PeriodSummaries.Single().Opening == 25m &&
    december.PeriodSummaries.Single().Closing == 125m,
    "Daily cash balance excludes the December credit from November and includes it on December 1");

var editTrade = new organaizer.Pages.Operations.EditModel(operationDispatcher, db, active) { ShowPaymentDates = true };
SetPageContext(editTrade);
Check(await editTrade.OnGetAsync(trade.Id) is PageResult && editTrade.Input.PaymentDates.Expanded &&
    editTrade.Input.PaymentDates.BuyDate == receiptDate,
    "Editing shows the credit date in the local calendar");
incomingPayment.Amount = 75m;
await db.SaveChangesAsync();
editTrade.Input.PaymentDates.BuyDate = receiptDate.AddDays(2);
editTrade.Input.PaymentDates.SellDate = tradeDate.AddDays(-1);
Check(await editTrade.OnPostAsync() is LocalRedirectResult && trade.OccurredAt.Date == tradeDate &&
    trade.Settlements.Single(x => x.Amount < 0).OccurredAt == TransferService.Instant(tradeDate.AddDays(-1)) &&
    incomingPayment.OccurredAt == TransferService.Instant(receiptDate.AddDays(2)) && incomingPayment.Amount == 75m,
    "Editing the debit and credit dates preserves the trade date and the actual partially paid amount");
editTrade.Input.PaymentDates.BuyDate = null;
editTrade.Input.Note = "Only edit the trade note";
Check(await editTrade.OnPostAsync() is LocalRedirectResult && incomingPayment.OccurredAt == TransferService.Instant(receiptDate.AddDays(2)) &&
    await db.Settlements.CountAsync(x => x.OperationId == trade.Id) == 2,
    "An unrelated edit preserves the recorded bank date and creates no duplicate movements");

trade.OperationNumber = 910001;
incomingPayment.Amount = 75.004m;
var searchDate = receiptDate.AddDays(2);
db.Settlements.Add(new Settlement
{
    Id = Guid.NewGuid(), OperationId = trade.Id, AccountId = tradeUsdt.Id,
    OccurredAt = TransferService.Instant(searchDate).AddHours(1), Currency = "USDT", Amount = 24.996m
});
await db.SaveChangesAsync();
var numberedHistory = new organaizer.Pages.Balance.HistoryModel(db, active)
    { AccountId = tradeUsdt.Id, OperationNumber = "№ 910001", From = searchDate, To = searchDate };
await numberedHistory.OnGetAsync();
Check(numberedHistory.Items.Count == 2 &&
    numberedHistory.Items.All(x => x.OperationNumber == trade.OperationNumber && x.OperationId == trade.Id),
    "Every settlement carries the original permanent operation number");
numberedHistory.Amount = "75,00";
await numberedHistory.OnGetAsync();
Check(numberedHistory.Items.Single().Amount == 75.004m &&
    numberedHistory.Items.Single().Balance == 100.004m &&
    numberedHistory.PeriodSummaries.Single().Closing == 125m,
    "Amount search matches rounded bank amounts without changing running or period balances");
var numberedExport = (FileContentResult)await numberedHistory.OnGetExportAsync();
using (var package = new ExcelPackage(new MemoryStream(numberedExport.FileContents)))
{
    var sheet = package.Workbook.Worksheets[0];
    var headerRow = Enumerable.Range(1, sheet.Dimension.Rows).Single(row => sheet.Cells[row, 1].Text == "№ п/п");
    Check(sheet.Cells[headerRow, 10].Text == "№ операции" &&
        sheet.Cells[headerRow + 1, 1].GetValue<int>() == 1 &&
        sheet.Cells[headerRow + 1, 10].GetValue<long>() == trade.OperationNumber &&
        sheet.Dimension.Rows == headerRow + 1,
        "Excel keeps the row index and exports the permanent searchable operation number and only matching movements");
}
await page.OnGetAsync(null, null, null, null, null, null, null, amount: "75,00");
Check(page.Items.Single().Id == trade.Id, "Operation amount search also matches partial settlements");
await page.OnGetAsync("№ 910001", null, null, null, null, null, null, amount: "100.00");
Check(page.Items.Single().Id == trade.Id, "Amount and exact operation number searches can be combined");
var amountExport = (FileContentResult)await page.OnGetExportAsync(null, null, null, null, null, null, amount: "75.004");
using (var package = new ExcelPackage(new MemoryStream(amountExport.FileContents)))
    Check(package.Workbook.Worksheets[0].Cells[2, 1].GetValue<long>() == trade.OperationNumber &&
        package.Workbook.Worksheets[0].Dimension.Rows == 2, "Operation export applies the amount filter");

var numberedTransferId = await service.CreateAsync(other.Id, foreign.Id, tradeUsd.Id, 250.50m, searchDate, null, "test");
var numberedTransfer = await db.Operations.SingleAsync(x => x.Id == numberedTransferId);
numberedTransfer.OperationNumber = 910002;
await db.SaveChangesAsync();
var transferHistory = new organaizer.Pages.Balance.HistoryModel(db, active)
    { OperationNumber = "910002", Amount = "-250,50", From = searchDate, To = searchDate };
await transferHistory.OnGetAsync();
Check(transferHistory.Items.Count == 2 && transferHistory.Items.Sum(x => x.Amount) == 0m &&
    transferHistory.Items.All(x => x.OperationNumber == 910002 && x.OperationId == numberedTransferId),
    "Both movements of an internal transfer carry the same permanent number and amount searches use either direction");
Check(AmountSearch.TryParse("125 000,50", out var russianAmount) && russianAmount.Matches(125000.50m) &&
    AmountSearch.TryParse("125,000.50", out var englishAmount) && englishAmount.Matches(125000.50m),
    "Amount search accepts common pasted Russian and Excel decimal formats");

var interestDate = new DateTime(2026, 11, 3);
var interestFrom = new DateTimeOffset(interestDate, TimeSpan.Zero);
db.ExchangeRates.AddRange(
    new ExchangeRate { Id = Guid.NewGuid(), Currency = "AED", EffectiveAt = interestFrom, RateToUsd = 0.25m },
    new ExchangeRate { Id = Guid.NewGuid(), Currency = "AED", EffectiveAt = interestFrom.AddDays(1), RateToUsd = 0.27m });
await db.SaveChangesAsync();
var borrowed = await loanService.CreateAsync(other.Id, lender.Id, aedLoanAccount.Id, LoanService.ReceivedTypeCode,
    1000m, interestDate.AddDays(-2), null, null);
var interestExpense = Guid.NewGuid();
var aedBeforeInterest = await BalanceCalculator.GetAsync(db, aedLoanAccount.Id);
var expensesBeforeInterest = await db.Expenses.CountAsync();
await loanService.RepayAsync(other.Id, borrowed, interestExpense, aedLoanAccount.Id, interestDate,
    "AED", 100m, 20m, null, null);
var interestReport = await new MonthlyReportHandler(db).Handle(new(other.Id, interestFrom, interestFrom.AddDays(1)), default);
Check(interestReport.LoanInterest.Income == 46316.35m && interestReport.LoanInterest.Expenses == 5m &&
    interestReport.Profit == 46316.35m && interestReport.Expenses == 5m && interestReport.NetProfit == 46311.35m,
    "Loan interest income and expenses are included in profit on the actual repayment date");
Check(interestReport.Operations.Count == 0 &&
    interestReport.Flows.Single(x => x.Currency == "AED").Incoming == 185265.4m &&
    interestReport.Flows.Single(x => x.Currency == "AED").Outgoing == 20m &&
    interestReport.Flows.Single(x => x.Currency == "AED").ProfitUsd == 46311.35m,
    "Financial currency flows include interest only, preserving trade counts and principal exclusion");
await page.OnGetAsync(null, null, LoanService.RepaymentReceivedTypeCode, null, interestDate, interestDate, null);
Check(page.Items.Single().Id == incoming && page.DisplayProfit(page.Items.Single()) == 46316.35m,
    "The operations list shows received loan interest as profit in USD");
var interestExport = (FileContentResult)await page.OnGetExportAsync(null, LoanService.RepaymentReceivedTypeCode, null, interestDate, interestDate, null);
using (var package = new ExcelPackage(new MemoryStream(interestExport.FileContents)))
    Check(package.Workbook.Worksheets[0].Cells[2, 11].GetValue<decimal>() == 46316.35m,
        "The operations workbook shows received interest in the profit column");
var interestDashboard = await new DashboardHandler(db).Handle(new(other.Id, interestFrom, interestFrom.AddDays(1)), default);
Check(interestDashboard.TradingProfit == interestReport.Profit && interestDashboard.Expenses == interestReport.Expenses &&
    interestDashboard.NetProfit == interestReport.NetProfit, "The main dashboard includes loan interest income and expenses");
var loanExpenseList = new organaizer.Pages.Expenses.IndexModel(db);
await loanExpenseList.OnGetAsync(other.Id, 2026, 11, "Проценты по займу");
Check(loanExpenseList.Items.Single().Id == interestExpense && loanExpenseList.Items.Single().IsLoanInterest &&
    loanExpenseList.UsdAmounts[interestExpense] == 5m && await db.Expenses.CountAsync() == expensesBeforeInterest &&
    await BalanceCalculator.GetAsync(db, aedLoanAccount.Id) == aedBeforeInterest - 120m,
    "Paid interest appears in the expense list with no duplicate expense document or bank movement");
Check(await cancelling.Handle(new(interestExpense), default), "A repayment of an open loan can still be cancelled");
var cancelledInterestReport = await new MonthlyReportHandler(db).Handle(new(other.Id, interestFrom, interestFrom.AddDays(1)), default);
Check(cancelledInterestReport.LoanInterest.Expenses == 0m && cancelledInterestReport.Expenses == 0m,
    "Cancelled repayments do not contribute loan interest to the financial result");

sealed class TestTempDataProvider : ITempDataProvider
{
    public IDictionary<string, object> LoadTempData(HttpContext context) => new Dictionary<string, object>();
    public void SaveTempData(HttpContext context, IDictionary<string, object> values) { }
}

sealed class TestSession : ISession
{
    private readonly Dictionary<string,byte[]> values=[];
    public bool IsAvailable=>true;public string Id=>"test";public IEnumerable<string> Keys=>values.Keys;
    public void Clear()=>values.Clear();public void Remove(string key)=>values.Remove(key);
    public void Set(string key,byte[] value)=>values[key]=value;
    public bool TryGetValue(string key,[System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out byte[]? value)=>values.TryGetValue(key,out value);
    public Task LoadAsync(CancellationToken ct=default)=>Task.CompletedTask;
    public Task CommitAsync(CancellationToken ct=default)=>Task.CompletedTask;
}
