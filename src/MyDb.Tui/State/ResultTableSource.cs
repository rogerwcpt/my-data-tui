using System.Globalization;
using MyDb.Core.Export;
using MyDb.Core.Models;
using Terminal.Gui.Views;

namespace MyDb.Tui.State;

public enum SortDirection
{
    None,
    Ascending,
    Descending,
}

/// <summary>
/// Virtualized ITableSource over QueryResult with zero-copy client-side column sorting and NULL styling.
/// </summary>
public sealed class ResultTableSource : ITableSource
{
    private QueryResult _result;
    private readonly List<string?[]> _rows;
    private int[] _rowOrder;

    public ResultTableSource(QueryResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        _rows = [.. result.Rows];
        _result = result with { Rows = _rows };
        _rowOrder = new int[_rows.Count];
        for (int i = 0; i < _rowOrder.Length; i++)
        {
            _rowOrder[i] = i;
        }
    }

    public static ResultTableSource Empty { get; } = new(new QueryResult());

    public QueryResult Result => _result;
    public int SortColumnIndex { get; private set; } = -1;
    public SortDirection SortDirection { get; private set; } = SortDirection.None;

    public int Rows => _rowOrder.Length;
    public int Columns => _result.Columns.Count;

    public void AppendPage(QueryResult nextPage)
    {
        ArgumentNullException.ThrowIfNull(nextPage);
        if (nextPage.Rows.Count == 0)
        {
            _result = _result with { WasTruncated = nextPage.WasTruncated };
            return;
        }

        int oldCount = _rows.Count;
        _rows.AddRange(nextPage.Rows);
        _result = _result with
        {
            Rows = _rows,
            WasTruncated = nextPage.WasTruncated,
            ElapsedMs = _result.ElapsedMs + nextPage.ElapsedMs,
        };

        int[] newOrder = new int[_rows.Count];
        Array.Copy(_rowOrder, newOrder, oldCount);
        for (int i = oldCount; i < _rows.Count; i++)
        {
            newOrder[i] = i;
        }

        _rowOrder = newOrder;
        if (SortDirection != SortDirection.None && SortColumnIndex >= 0)
        {
            ApplySort();
        }
    }

    public string[] ColumnNames
    {
        get
        {
            string[] names = new string[_result.Columns.Count];
            for (int i = 0; i < _result.Columns.Count; i++)
            {
                string suffix = i == SortColumnIndex
                    ? SortDirection switch
                    {
                        SortDirection.Ascending => " ▲",
                        SortDirection.Descending => " ▼",
                        _ => string.Empty,
                    }
                    : string.Empty;
                names[i] = _result.Columns[i].Name + suffix;
            }

            return names;
        }
    }

    public object this[int row, int col]
    {
        get
        {
            string? raw = GetRawCell(row, col);
            if (raw is null)
            {
                return ResultExporter.NullDisplay;
            }

            // Keep single-line cell rendering crisp in the grid; full content is shown in Cell Inspector.
            if (raw.IndexOfAny(['\r', '\n']) >= 0)
            {
                raw = raw.Replace("\r\n", "↵", StringComparison.Ordinal)
                         .Replace("\n", "↵", StringComparison.Ordinal)
                         .Replace("\r", "↵", StringComparison.Ordinal);
            }

            return raw.Length > 120 ? raw[..119] + "…" : raw;
        }
    }

    public string? GetRawCell(int visibleRow, int col)
    {
        if (visibleRow < 0 || visibleRow >= _rowOrder.Length || col < 0 || col >= _result.Columns.Count)
        {
            return null;
        }

        string?[] dataRow = _result.Rows[_rowOrder[visibleRow]];
        return col < dataRow.Length ? dataRow[col] : null;
    }

    public string?[]? GetRawRow(int visibleRow)
    {
        if (visibleRow < 0 || visibleRow >= _rowOrder.Length)
        {
            return null;
        }

        return _result.Rows[_rowOrder[visibleRow]];
    }

    public void ToggleSort(int columnIndex)
    {
        if (columnIndex < 0 || columnIndex >= _result.Columns.Count)
        {
            return;
        }

        if (SortColumnIndex != columnIndex)
        {
            SortColumnIndex = columnIndex;
            SortDirection = SortDirection.Ascending;
        }
        else
        {
            SortDirection = SortDirection switch
            {
                SortDirection.None => SortDirection.Ascending,
                SortDirection.Ascending => SortDirection.Descending,
                _ => SortDirection.None,
            };

            if (SortDirection == SortDirection.None)
            {
                SortColumnIndex = -1;
            }
        }

        ApplySort();
    }

    private void ApplySort()
    {
        if (SortDirection == SortDirection.None || SortColumnIndex < 0)
        {
            for (int i = 0; i < _rowOrder.Length; i++)
            {
                _rowOrder[i] = i;
            }

            return;
        }

        int col = SortColumnIndex;
        bool isNumeric = _result.Columns[col].IsNumeric;
        int sign = SortDirection == SortDirection.Ascending ? 1 : -1;

        Array.Sort(_rowOrder, (idxA, idxB) =>
        {
            string? a = col < _result.Rows[idxA].Length ? _result.Rows[idxA][col] : null;
            string? b = col < _result.Rows[idxB].Length ? _result.Rows[idxB][col] : null;

            // Keep NULLs consistently at the bottom regardless of sort direction.
            if (a is null && b is null)
            {
                return idxA.CompareTo(idxB);
            }

            if (a is null)
            {
                return 1;
            }

            if (b is null)
            {
                return -1;
            }

            if (isNumeric &&
                decimal.TryParse(a, NumberStyles.Any, CultureInfo.InvariantCulture, out decimal decA) &&
                decimal.TryParse(b, NumberStyles.Any, CultureInfo.InvariantCulture, out decimal decB))
            {
                int cmp = decA.CompareTo(decB);
                return cmp != 0 ? cmp * sign : idxA.CompareTo(idxB);
            }

            int strCmp = string.Compare(a, b, StringComparison.OrdinalIgnoreCase);
            return strCmp != 0 ? strCmp * sign : idxA.CompareTo(idxB);
        });
    }
}
