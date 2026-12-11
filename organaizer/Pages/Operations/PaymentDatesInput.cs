using Microsoft.AspNetCore.Mvc.ModelBinding;

namespace organaizer.Pages.Operations;

public sealed class PaymentDatesInput
{
    public DateTime? SellDate { get; set; }
    public DateTime? BuyDate { get; set; }
    [BindNever] public bool Expanded { get; set; }
    [BindNever] public bool MultipleSellPayments { get; set; }
    [BindNever] public bool MultipleBuyPayments { get; set; }
}
