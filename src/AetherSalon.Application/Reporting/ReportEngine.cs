using System.Globalization;

namespace AetherSalon.Application.Reporting;

using Row = IReadOnlyDictionary<string, object?>;

/// <summary>
/// In-memory query engine for custom reports: filter → group → aggregate → sort → top-N.
/// Data sources hand it flat rows, so any new source automatically works with the builder UI.
/// </summary>
public static class ReportEngine
{
    public static ReportResult Run(ReportDefinition def, IReadOnlyList<ReportField> fields, IReadOnlyList<Row> rows, DateTime from, DateTime to)
    {
        var fieldMap = fields.ToDictionary(f => f.Key, StringComparer.OrdinalIgnoreCase);
        var columns = def.Columns.Where(c => fieldMap.ContainsKey(c.Field)).ToList();
        if (columns.Count == 0) columns = fields.Take(6).Select(f => new ReportColumn { Field = f.Key }).ToList();

        IEnumerable<Row> data = rows;
        foreach (var f in def.Filters.Where(f => fieldMap.ContainsKey(f.Field)))
            data = data.Where(r => Matches(r.GetValueOrDefault(f.Field), f, fieldMap[f.Field]));
        var filtered = data.ToList();

        var groupBy = def.GroupBy.Where(fieldMap.ContainsKey).ToList();
        List<object?[]> output;
        var resultFields = columns.Select(c => ResultField(c, fieldMap[c.Field], groupBy)).ToList();

        if (groupBy.Count > 0)
        {
            output = filtered
                .GroupBy(r => new GroupKey(groupBy.Select(g => r.GetValueOrDefault(g)).ToArray()))
                .Select(g => columns.Select(c =>
                {
                    var idx = groupBy.FindIndex(k => k.Equals(c.Field, StringComparison.OrdinalIgnoreCase));
                    if (idx >= 0) return g.Key.Values[idx];
                    var agg = EffectiveAggregate(c, fieldMap[c.Field]);
                    return Aggregate(g.Select(r => r.GetValueOrDefault(c.Field)), agg);
                }).ToArray())
                .ToList();
        }
        else
        {
            output = filtered.Select(r => columns.Select(c => r.GetValueOrDefault(c.Field)).ToArray()).ToList();
        }

        var sortIndex = def.SortBy is null ? -1 : columns.FindIndex(c => c.Field.Equals(def.SortBy, StringComparison.OrdinalIgnoreCase));
        if (sortIndex < 0 && groupBy.Count > 0)
        {
            // Sensible default: date/hour groups sort chronologically, everything else by the first measure.
            var first = fieldMap[groupBy[0]];
            sortIndex = first.Type is FieldType.Date or FieldType.DateTime or FieldType.Integer
                ? 0
                : resultFields.FindIndex(f => f.IsNumeric);
            if (first.Type is FieldType.Date or FieldType.DateTime or FieldType.Integer)
                output = output.OrderBy(r => r[0], ValueComparer.Instance).ToList();
            else if (sortIndex >= 0)
                output = output.OrderByDescending(r => r[sortIndex], ValueComparer.Instance).ToList();
        }
        else if (sortIndex >= 0)
        {
            output = def.SortDescending
                ? output.OrderByDescending(r => r[sortIndex], ValueComparer.Instance).ToList()
                : output.OrderBy(r => r[sortIndex], ValueComparer.Instance).ToList();
        }

        if (def.Top is > 0) output = output.Take(def.Top.Value).ToList();

        var totals = resultFields.Select((f, i) =>
        {
            if (!f.IsNumeric || f.Type == FieldType.Percent) return null;
            var agg = groupBy.Count > 0 ? EffectiveAggregate(columns[i], fieldMap[columns[i].Field]) : AggregateFunction.Sum;
            return agg switch
            {
                AggregateFunction.Average or AggregateFunction.Min or AggregateFunction.Max => null,
                _ => Aggregate(output.Select(r => r[i]), AggregateFunction.Sum)
            };
        }).ToArray();
        if (totals.Length > 0 && totals[0] is null) totals[0] = "Total";

        return new ReportResult
        {
            Title = def.Name, From = from, To = to, Columns = resultFields, Rows = output, Totals = totals, SourceRowCount = filtered.Count
        };
    }

    private static ReportField ResultField(ReportColumn c, ReportField f, List<string> groupBy)
    {
        var label = string.IsNullOrWhiteSpace(c.Label) ? f.Label : c.Label!;
        if (groupBy.Count == 0 || groupBy.Contains(c.Field, StringComparer.OrdinalIgnoreCase)) return f with { Label = label };
        var agg = EffectiveAggregate(c, f);
        var type = agg is AggregateFunction.Count or AggregateFunction.CountDistinct ? FieldType.Integer : f.Type;
        if (string.IsNullOrWhiteSpace(c.Label) && agg is AggregateFunction.Count or AggregateFunction.CountDistinct or AggregateFunction.Average)
            label = agg switch { AggregateFunction.Average => $"Avg {f.Label}", AggregateFunction.CountDistinct => $"# {f.Label}", _ => $"Count" };
        return new ReportField(c.Field, label, type, agg);
    }

    public static AggregateFunction EffectiveAggregate(ReportColumn c, ReportField f)
    {
        if (c.Aggregate != AggregateFunction.None) return c.Aggregate;
        if (f.DefaultAggregate != AggregateFunction.None) return f.DefaultAggregate;
        return f.IsNumeric ? AggregateFunction.Sum : AggregateFunction.CountDistinct;
    }

    public static object? Aggregate(IEnumerable<object?> values, AggregateFunction fn)
    {
        var list = values.ToList();
        switch (fn)
        {
            case AggregateFunction.Count: return list.Count(v => v is not null);
            case AggregateFunction.CountDistinct: return list.Where(v => v is not null).Distinct().Count();
            case AggregateFunction.Min: return list.Where(v => v is not null).Min(ValueComparer.Instance);
            case AggregateFunction.Max: return list.Where(v => v is not null).Max(ValueComparer.Instance);
        }
        var nums = list.Select(ToDecimal).Where(d => d.HasValue).Select(d => d!.Value).ToList();
        return fn switch
        {
            AggregateFunction.Average => nums.Count == 0 ? 0m : Math.Round(nums.Average(), 2),
            _ => nums.Sum()
        };
    }

    public static decimal? ToDecimal(object? v) => v switch
    {
        null => null,
        decimal d => d,
        int i => i,
        long l => l,
        double db => (decimal)db,
        float f => (decimal)f,
        bool b => b ? 1 : 0,
        string s when decimal.TryParse(s, NumberStyles.Any, CultureInfo.InvariantCulture, out var p) => p,
        _ => null
    };

    private static bool Matches(object? value, ReportFilter f, ReportField field)
    {
        var text = Format(value);
        switch (f.Operator)
        {
            case FilterOperator.IsEmpty: return string.IsNullOrWhiteSpace(text);
            case FilterOperator.IsNotEmpty: return !string.IsNullOrWhiteSpace(text);
            case FilterOperator.Contains: return text.Contains(f.Value, StringComparison.OrdinalIgnoreCase);
            case FilterOperator.In:
                return f.Value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                    .Any(v => string.Equals(v, text, StringComparison.OrdinalIgnoreCase));
        }

        int cmp;
        if (field.IsNumeric)
        {
            var a = ToDecimal(value) ?? 0;
            var b = ToDecimal(f.Value) ?? 0;
            cmp = a.CompareTo(b);
        }
        else if (field.Type is FieldType.Date or FieldType.DateTime && value is DateTime dt && DateTime.TryParse(f.Value, CultureInfo.InvariantCulture, DateTimeStyles.None, out var fd))
        {
            cmp = dt.CompareTo(fd);
        }
        else
        {
            cmp = string.Compare(text, f.Value, StringComparison.OrdinalIgnoreCase);
        }

        return f.Operator switch
        {
            FilterOperator.Equals => cmp == 0,
            FilterOperator.NotEquals => cmp != 0,
            FilterOperator.GreaterThan => cmp > 0,
            FilterOperator.GreaterOrEqual => cmp >= 0,
            FilterOperator.LessThan => cmp < 0,
            FilterOperator.LessOrEqual => cmp <= 0,
            _ => true
        };
    }

    public static string Format(object? v) => v switch
    {
        null => "",
        DateTime d when d.TimeOfDay == TimeSpan.Zero => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        DateTime d => d.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture),
        decimal m => m.ToString("0.##", CultureInfo.InvariantCulture),
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        _ => v.ToString() ?? ""
    };

    private sealed class GroupKey : IEquatable<GroupKey>
    {
        public object?[] Values { get; }
        public GroupKey(object?[] values) => Values = values;
        public bool Equals(GroupKey? other) => other is not null && Values.SequenceEqual(other.Values);
        public override bool Equals(object? obj) => Equals(obj as GroupKey);
        public override int GetHashCode()
        {
            var h = new HashCode();
            foreach (var v in Values) h.Add(v);
            return h.ToHashCode();
        }
    }

    public sealed class ValueComparer : IComparer<object?>
    {
        public static readonly ValueComparer Instance = new();
        public int Compare(object? x, object? y)
        {
            if (x is null && y is null) return 0;
            if (x is null) return -1;
            if (y is null) return 1;
            var dx = ToDecimal(x);
            var dy = ToDecimal(y);
            if (dx.HasValue && dy.HasValue) return dx.Value.CompareTo(dy.Value);
            if (x is IComparable cx && x.GetType() == y.GetType()) return cx.CompareTo(y);
            return string.Compare(Format(x), Format(y), StringComparison.OrdinalIgnoreCase);
        }
    }
}
