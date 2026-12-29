using System.Globalization;
using System.Text.RegularExpressions;

namespace Accounts.Application.Commerce;

/// <summary>
/// A return or a form that the operator files again and again (<c>Marketplace:TaxTasks</c>), such as a state's sales tax
/// return or the creators' 1099 forms. The payment provider prepares it; this keeps the dates and what was filed.
/// </summary>
public sealed class TaxTask
{
    public string Id { get; set; } = "";
    public string Label { get; set; } = "";
    /// <summary>Where sales tax is collected, such as <c>US-WA</c>, to show creators' sales there. Empty: a form about what creators were paid.</summary>
    public string Region { get; set; } = "";
    /// <summary>The first day of the first period.</summary>
    public DateOnly From { get; set; }
    /// <summary>How long a period is: 1, 3 or 12 months.</summary>
    public int Months { get; set; } = 1;
    /// <summary>Days after the end of a period by which it has to be filed.</summary>
    public int DueDays { get; set; }

    public bool Valid => Regex.IsMatch(Id, @"\A[a-z0-9][a-z0-9-]{0,30}\z") && Label.Trim() is { Length: > 0 and <= 80 } &&
        (Region.Length == 0 || Regex.IsMatch(Region, @"\A[A-Z]{2}(-[A-Z0-9]{1,3})?\z")) &&
        From.Year is >= 2020 and < 2200 && From.Day == 1 && Months is 1 or 3 or 12 && DueDays is >= 0 and <= 300;

    /// <summary>Every period up to the one that <paramref name="today"/> is in, newest first.</summary>
    public IEnumerable<TaxPeriod> Periods(DateOnly today)
    {
        var periods = new List<TaxPeriod>();
        for (var start = From; start <= today; start = start.AddMonths(Months))
            periods.Add(new TaxPeriod(this, start, start.AddMonths(Months)));
        periods.Reverse();
        return periods;
    }
}

/// <param name="End">The first day after the period.</param>
public sealed record TaxPeriod(TaxTask Task, DateOnly Start, DateOnly End)
{
    public string Id => $"{Task.Id}-{Start.ToString("yyyy-MM", CultureInfo.InvariantCulture)}";
    public DateOnly Due => End.AddDays(Task.DueDays - 1);
    public string Name => Task.Months switch
    {
        12 when Start.Month == 1 => Start.Year.ToString(CultureInfo.InvariantCulture),
        1 => Start.ToString("MMMM yyyy", CultureInfo.InvariantCulture),
        _ => $"{Start.ToString("MMMM yyyy", CultureInfo.InvariantCulture)} to {End.AddDays(-1).ToString("MMMM yyyy", CultureInfo.InvariantCulture)}"
    };
}
