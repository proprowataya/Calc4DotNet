using BenchmarkDotNet.Columns;
using BenchmarkDotNet.Helpers;
using BenchmarkDotNet.Mathematics;
using BenchmarkDotNet.Reports;
using BenchmarkDotNet.Running;
using Perfolizer.Horology;
using Perfolizer.Mathematics.Common;

namespace Calc4DotNet.Benchmark;

// Displays the mean, error, and standard deviation with exactly three decimal places.
internal sealed class FixedPrecisionColumnProvider : IColumnProvider
{
    public IEnumerable<IColumn> GetColumns(Summary summary)
    {
        foreach (var column in DefaultColumnProviders.Statistics.GetColumns(summary))
        {
            yield return column.ColumnName switch
            {
                "Mean" => new TimeColumn(column, statistics => statistics.Mean),
                "Error" => new TimeColumn(column, statistics => statistics.GetConfidenceInterval(ConfidenceLevel.L999).Margin),
                "StdDev" => new TimeColumn(column, statistics => statistics.StandardDeviation),
                _ => column,
            };
        }
    }

    private sealed class TimeColumn(IColumn column, Func<Statistics, double> getValue) : IColumn
    {
        public string Id => column.Id;
        public string ColumnName => column.ColumnName;
        public bool AlwaysShow => column.AlwaysShow;
        public ColumnCategory Category => column.Category;
        public int PriorityInCategory => column.PriorityInCategory;
        public bool IsNumeric => column.IsNumeric;
        public UnitType UnitType => column.UnitType;
        public string Legend => column.Legend;

        public bool IsAvailable(Summary summary) => column.IsAvailable(summary);
        public bool IsDefault(Summary summary, BenchmarkCase benchmarkCase) => column.IsDefault(summary, benchmarkCase);
        public string GetValue(Summary summary, BenchmarkCase benchmarkCase) => GetValue(summary, benchmarkCase, summary.Style);

        public string GetValue(Summary summary, BenchmarkCase benchmarkCase, SummaryStyle style)
        {
            Statistics? statistics = summary[benchmarkCase]?.ResultStatistics;
            if (statistics is null)
            {
                return "NA";
            }

            double value = getValue(statistics);
            if (double.IsNaN(value))
            {
                return "NA";
            }

            return UnitHelper.Format(TimeInterval.FromNanoseconds(value).ToMeasurement(style.TimeUnit),
                                     "N3", style.CultureInfo, style.PrintUnitsInContent);
        }
    }
}
