using System.Globalization;
using System.Text;

namespace UserTrackerShared.Retention;

/// <summary>A history table's columns, split by the role they play in a rollup.</summary>
public sealed record HistoryColumns(
    IReadOnlyList<string> Keys,
    string? TickColumn,
    IReadOnlyList<string> Values)
{
    public const string TimestampColumn = "timestamp";
    public const string SamplesColumn = "samples";

    private static readonly HashSet<string> NumericTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "DOUBLE", "FLOAT", "LONG", "INT", "SHORT", "BYTE",
    };

    /// <summary>
    /// SYMBOL columns are the group keys; `tick` is the window start; every other numeric column
    /// is a value to average. Anything else (strings, booleans) cannot be averaged and is left out.
    /// </summary>
    public static HistoryColumns FromTableColumns(IEnumerable<(string Name, string Type)> columns)
    {
        var keys = new List<string>();
        var values = new List<string>();
        string? tick = null;
        foreach (var (name, type) in columns)
        {
            if (name == TimestampColumn || name == SamplesColumn) continue;
            if (type.Equals("SYMBOL", StringComparison.OrdinalIgnoreCase)) keys.Add(name);
            else if (name == "tick" && NumericTypes.Contains(type)) tick = name;
            else if (NumericTypes.Contains(type)) values.Add(name);
        }

        return new HistoryColumns(keys, tick, values);
    }
}

/// <summary>
/// The SQL the retention job runs. Pure string building, so every statement can be asserted in
/// tests without a database.
/// </summary>
public static class RollupSql
{
    public static string Quote(string identifier) => "\"" + identifier.Replace("\"", "\"\"") + "\"";

    public static string Literal(DateTime utc) =>
        "'" + utc.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.ffffff'Z'", CultureInfo.InvariantCulture) + "'";

    public static string Interval(TimeSpan period) =>
        period.TotalDays >= 1 && period.TotalDays % 1 == 0
            ? $"{(int)period.TotalDays}d"
            : $"{(int)period.TotalHours}h";

    public static string TableColumns(string table) =>
        $"SELECT \"column\", type FROM table_columns('{table}')";

    public static string TableExists(string table) =>
        $"SELECT count() FROM tables() WHERE table_name = '{table}'";

    /// <summary>
    /// A rollup table: the source's keys plus `tick` (the first window start in the period),
    /// `samples` (how many raw windows the row stands for) and one DOUBLE per value. DEDUP on the
    /// keys makes recomputing a period an overwrite, never a duplicate. Tiers that are later
    /// dropped are partitioned by day so a drop removes exactly one day.
    /// </summary>
    public static string CreateRollupTable(string table, HistoryColumns columns, RollupTier tier)
    {
        var sb = new StringBuilder();
        sb.Append("CREATE TABLE IF NOT EXISTS ").Append(table).Append(" (");
        foreach (var key in columns.Keys) sb.Append(Quote(key)).Append(" SYMBOL, ");
        sb.Append(Quote("tick")).Append(" LONG, ");
        sb.Append(Quote(HistoryColumns.SamplesColumn)).Append(" LONG, ");
        foreach (var value in columns.Values) sb.Append(Quote(value)).Append(" DOUBLE, ");
        sb.Append(Quote(HistoryColumns.TimestampColumn)).Append(" TIMESTAMP) TIMESTAMP(")
          .Append(Quote(HistoryColumns.TimestampColumn)).Append(") PARTITION BY ")
          .Append(tier.KeepsForever ? "MONTH" : "DAY")
          .Append(" WAL DEDUP UPSERT KEYS(")
          .Append(string.Join(", ", new[] { HistoryColumns.TimestampColumn }.Concat(columns.Keys).Select(Quote)))
          .Append(')');
        return sb.ToString();
    }

    public static string AddColumn(string table, string column) =>
        $"ALTER TABLE {table} ADD COLUMN {Quote(column)} DOUBLE";

    /// <summary>
    /// Averages [from, to) of <paramref name="source"/> into <paramref name="target"/> per
    /// <paramref name="period"/>. Raw rows each count as one sample. A rollup row stands for
    /// `samples` raw windows, so its values are weighted by that - and per column, by only the
    /// samples where the column was present, which is what avg() does on the raw rows too.
    /// </summary>
    public static string Rollup(string source, bool sourceIsRaw, string target, HistoryColumns columns, TimeSpan period, DateTime from, DateTime to)
    {
        var targetColumns = new List<string> { HistoryColumns.TimestampColumn };
        targetColumns.AddRange(columns.Keys);
        targetColumns.Add("tick");
        targetColumns.Add(HistoryColumns.SamplesColumn);
        targetColumns.AddRange(columns.Values);

        var select = new List<string> { Quote(HistoryColumns.TimestampColumn) };
        select.AddRange(columns.Keys.Select(Quote));
        select.Add(columns.TickColumn == null ? "CAST(NULL AS LONG)" : $"min({Quote(columns.TickColumn)})");
        select.Add(sourceIsRaw ? "count()" : $"sum({Quote(HistoryColumns.SamplesColumn)})");
        foreach (var value in columns.Values)
        {
            var q = Quote(value);
            select.Add(sourceIsRaw
                ? $"avg({q})"
                : $"sum({q} * {Quote(HistoryColumns.SamplesColumn)}) / nullif(sum(CASE WHEN {q} IS NULL THEN 0 ELSE {Quote(HistoryColumns.SamplesColumn)} END), 0)");
        }

        return $"INSERT INTO {target} ({string.Join(", ", targetColumns.Select(Quote))}) " +
               $"SELECT {string.Join(", ", select)} FROM {source} " +
               $"WHERE {Quote(HistoryColumns.TimestampColumn)} >= {Literal(from)} AND {Quote(HistoryColumns.TimestampColumn)} < {Literal(to)} " +
               $"SAMPLE BY {Interval(period)} ALIGN TO CALENDAR";
    }

    /// <summary>How many raw windows [from, to) of a table accounts for: rows for raw, summed samples for a rollup.</summary>
    public static string SampleCount(string table, bool isRaw, DateTime from, DateTime to) =>
        $"SELECT {(isRaw ? "count()" : $"sum({Quote(HistoryColumns.SamplesColumn)})")} FROM {table} " +
        $"WHERE {Quote(HistoryColumns.TimestampColumn)} >= {Literal(from)} AND {Quote(HistoryColumns.TimestampColumn)} < {Literal(to)}";

    public static string MinTimestamp(string table) =>
        $"SELECT min({Quote(HistoryColumns.TimestampColumn)}) FROM {table}";

    public static string Partitions(string table) =>
        $"SELECT name FROM table_partitions('{table}')";

    public static string DropPartition(string table, string partition) =>
        $"ALTER TABLE {table} DROP PARTITION LIST '{partition}'";

    public static string WalStatus(string table) =>
        $"SELECT suspended, writerTxn, sequencerTxn FROM wal_tables() WHERE name = '{table}'";

    public static string CreateStateTable(string table) =>
        $"CREATE TABLE IF NOT EXISTS {table} (target SYMBOL, done_until TIMESTAMP, timestamp TIMESTAMP) " +
        "TIMESTAMP(timestamp) PARTITION BY MONTH WAL";

    public static string ReadState(string table) =>
        $"SELECT target, done_until FROM {table} LATEST ON timestamp PARTITION BY target";

    public static string WriteState(string table, string target, DateTime doneUntil, DateTime now) =>
        $"INSERT INTO {table} VALUES ('{target}', {Literal(doneUntil)}, {Literal(now)})";
}
