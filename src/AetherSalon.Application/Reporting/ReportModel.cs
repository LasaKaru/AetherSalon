namespace AetherSalon.Application.Reporting;

public enum FieldType { Text, Integer, Number, Money, Percent, Date, DateTime }

public enum AggregateFunction { None, Sum, Average, Count, CountDistinct, Min, Max }

public enum FilterOperator { Equals, NotEquals, Contains, GreaterThan, GreaterOrEqual, LessThan, LessOrEqual, In, IsEmpty, IsNotEmpty }

public sealed record ReportField(string Key, string Label, FieldType Type, AggregateFunction DefaultAggregate = AggregateFunction.None)
{
    public bool IsNumeric => Type is FieldType.Integer or FieldType.Number or FieldType.Money or FieldType.Percent;
}

public sealed class ReportFilter
{
    public string Field { get; set; } = "";
    public FilterOperator Operator { get; set; } = FilterOperator.Equals;
    /// <summary>For In: comma-separated values.</summary>
    public string Value { get; set; } = "";
}

public sealed class ReportColumn
{
    public string Field { get; set; } = "";
    public AggregateFunction Aggregate { get; set; } = AggregateFunction.None;
    public string? Label { get; set; }
}

public static class DatePresets
{
    public const string Today = "Today";
    public const string Yesterday = "Yesterday";
    public const string ThisWeek = "This week";
    public const string LastWeek = "Last week";
    public const string ThisMonth = "This month";
    public const string LastMonth = "Last month";
    public const string Last30Days = "Last 30 days";
    public const string Last90Days = "Last 90 days";
    public const string ThisQuarter = "This quarter";
    public const string ThisYear = "This year";
    public const string Custom = "Custom";

    public static readonly string[] All = { Today, Yesterday, ThisWeek, LastWeek, ThisMonth, LastMonth, Last30Days, Last90Days, ThisQuarter, ThisYear, Custom };

    public static (DateTime From, DateTime To) Resolve(string preset, DateTime today, DateTime? from = null, DateTime? to = null)
    {
        var monday = today.AddDays(-(((int)today.DayOfWeek + 6) % 7));
        var month = new DateTime(today.Year, today.Month, 1);
        var quarter = new DateTime(today.Year, (today.Month - 1) / 3 * 3 + 1, 1);
        return preset switch
        {
            Today => (today, today.AddDays(1)),
            Yesterday => (today.AddDays(-1), today),
            ThisWeek => (monday, monday.AddDays(7)),
            LastWeek => (monday.AddDays(-7), monday),
            ThisMonth => (month, month.AddMonths(1)),
            LastMonth => (month.AddMonths(-1), month),
            Last30Days => (today.AddDays(-29), today.AddDays(1)),
            Last90Days => (today.AddDays(-89), today.AddDays(1)),
            ThisQuarter => (quarter, quarter.AddMonths(3)),
            ThisYear => (new DateTime(today.Year, 1, 1), new DateTime(today.Year + 1, 1, 1)),
            _ => ((from ?? today).Date, (to ?? today).Date.AddDays(1))
        };
    }
}

/// <summary>A saved, user-editable report: data source + columns + filters + grouping + sort.</summary>
public sealed class ReportDefinition
{
    public string Name { get; set; } = "New report";
    public string Description { get; set; } = "";
    public string Category { get; set; } = "Custom";
    public string DataSource { get; set; } = "sales";
    public List<ReportColumn> Columns { get; set; } = new();
    public List<ReportFilter> Filters { get; set; } = new();
    public List<string> GroupBy { get; set; } = new();
    public string? SortBy { get; set; }
    public bool SortDescending { get; set; } = true;
    public int? Top { get; set; }
    public string DatePreset { get; set; } = DatePresets.ThisMonth;
    public DateTime? From { get; set; }
    public DateTime? To { get; set; }
    /// <summary>"None", "Bar" or "Line" — the first text column is the axis, the first numeric column the value.</summary>
    public string Chart { get; set; } = "Bar";
}

public sealed class ReportResult
{
    public required string Title { get; init; }
    public required DateTime From { get; init; }
    public required DateTime To { get; init; }
    public required IReadOnlyList<ReportField> Columns { get; init; }
    public required IReadOnlyList<object?[]> Rows { get; init; }
    public required object?[] Totals { get; init; }
    public int SourceRowCount { get; init; }
}
