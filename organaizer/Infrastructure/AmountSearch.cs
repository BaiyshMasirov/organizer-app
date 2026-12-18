using System.Globalization;

namespace organaizer.Infrastructure;

public readonly record struct AmountSearch(decimal Lower, decimal Upper)
{
    public bool Matches(decimal amount) => Math.Abs(amount) >= Lower && Math.Abs(amount) <= Upper;

    public static bool TryParse(string text, out AmountSearch range)
    {
        range = default;
        var value = string.Concat(text.Where(c => !char.IsWhiteSpace(c)));
        var comma = value.LastIndexOf(',');
        var dot = value.LastIndexOf('.');
        if (comma >= 0 && dot >= 0)
            value = comma > dot ? value.Replace(".", "").Replace(',', '.') : value.Replace(",", "");
        else
        {
            var separator = comma >= 0 ? ',' : '.';
            var groups = value.Split(separator);
            if (groups.Length > 2 && groups.Skip(1).All(x => x.Length == 3))
                value = string.Concat(groups);
            else
                value = value.Replace(',', '.');
        }

        if (!decimal.TryParse(value, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint,
                CultureInfo.InvariantCulture, out var amount))
            return false;
        amount = Math.Abs(amount);
        if (amount == 0 || amount >= 10000000000000000m) return false;

        // The bank history and the operations list display cents. A copied amount
        // with two decimals also finds a stored amount with extra decimal places.
        var tolerance = decimal.Round(amount, 2) == amount ? 0.005m : 0m;
        range = new(Math.Max(0m, amount - tolerance), amount + tolerance);
        return true;
    }
}
