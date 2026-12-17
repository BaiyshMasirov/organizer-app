using System.ComponentModel.DataAnnotations;
using organaizer.Infrastructure;

namespace organaizer.Pages.Operations.Loans;

public sealed class LoanInput
{
    [Required] public string TypeCode { get; set; } = LoanService.ReceivedTypeCode;
    [Required] public Guid CounterpartyId { get; set; }
    [Required] public Guid AccountId { get; set; }
    [Range(typeof(decimal), "0.00000001", "9999999999999999")] public decimal Amount { get; set; }
    public DateTime OccurredAt { get; set; } = DateTime.Today;
    public DateTime? DueAt { get; set; }
    [MaxLength(500)] public string? Note { get; set; }
}
