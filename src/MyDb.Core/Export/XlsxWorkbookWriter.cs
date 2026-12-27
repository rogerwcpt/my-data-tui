using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Xml;
using MyDb.Core.Models;

namespace MyDb.Core.Export;

/// <summary>
/// Zero-dependency, Native AOT-compatible, O(1)-memory streaming OOXML (.xlsx) writer.
/// Writes valid ECMA-376 SpreadsheetML workbooks with frozen bold headers, AutoFilter,
/// typed numeric/boolean cells, XML 1.0 sanitization, and automatic multi-sheet overflow
/// beyond Excel's 1,048,576-row worksheet limit.
/// </summary>
public sealed class XlsxWorkbookWriter : IDisposable
{
    public const int MaxRowsPerSheet = 1_048_576;
    public const int MaxCellTextLength = 32_767;

    private const string MainNamespace = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private const string RelationshipsNamespace = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private const string PackageRelationshipsNamespace = "http://schemas.openxmlformats.org/package/2006/relationships";
    private const string ContentTypesNamespace = "http://schemas.openxmlformats.org/package/2006/content-types";

    private static readonly XmlWriterSettings XmlSettings = new()
    {
        Encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
        Indent = false,
        CheckCharacters = false,
    };

    private readonly ZipArchive _archive;
    private readonly IReadOnlyList<ColumnMetadata> _columns;
    private readonly string[] _columnLetters;
    private readonly bool[] _isBooleanColumn;
    private readonly string _baseSheetName;
    private readonly List<string> _sheetNames = [];

    private Stream? _currentSheetStream;
    private XmlWriter? _currentSheetWriter;
    private int _currentSheetRow;
    private bool _completed;
    private bool _disposed;

    public XlsxWorkbookWriter(
        Stream outputStream,
        IReadOnlyList<ColumnMetadata> columns,
        string sheetName = "Results",
        bool leaveOpen = false)
    {
        ArgumentNullException.ThrowIfNull(outputStream);
        ArgumentNullException.ThrowIfNull(columns);

        _archive = new ZipArchive(outputStream, ZipArchiveMode.Create, leaveOpen: leaveOpen);
        _columns = columns;
        _baseSheetName = SanitizeSheetName(sheetName);
        _columnLetters = new string[columns.Count];
        _isBooleanColumn = new bool[columns.Count];

        for (int i = 0; i < columns.Count; i++)
        {
            _columnLetters[i] = ToColumnLetter(i);
            _isBooleanColumn[i] = IsBooleanType(columns[i].DataTypeName);
        }

        StartNewSheet();
    }

    public long RowsWritten { get; private set; }
    public int SheetCount => _sheetNames.Count;

    public void WriteRow(string?[] row)
    {
        ArgumentNullException.ThrowIfNull(row);
        ObjectDisposedException.ThrowIf(_disposed, this);

        if (_completed)
        {
            throw new InvalidOperationException("Cannot write rows after Complete() has been called.");
        }

        if (_currentSheetRow >= MaxRowsPerSheet)
        {
            CloseCurrentSheet();
            StartNewSheet();
        }

        _currentSheetRow++;
        XmlWriter w = _currentSheetWriter!;
        string rowIndex = _currentSheetRow.ToString(CultureInfo.InvariantCulture);

        w.WriteStartElement("row", MainNamespace);
        w.WriteAttributeString("r", rowIndex);

        int count = Math.Min(_columns.Count, row.Length);
        for (int c = 0; c < count; c++)
        {
            string? val = row[c];
            if (val is null)
            {
                continue;
            }

            string cellRef = _columnLetters[c] + rowIndex;
            WriteDataCell(w, cellRef, c, val);
        }

        w.WriteEndElement(); // </row>
        RowsWritten++;
    }

    public void Complete()
    {
        if (_completed || _disposed)
        {
            return;
        }

        _completed = true;
        CloseCurrentSheet();
        WriteStylesPart();
        WriteWorkbookPart();
        WriteWorkbookRelsPart();
        WriteRootRelsPart();
        WriteContentTypesPart();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        try
        {
            if (!_completed)
            {
                Complete();
            }
        }
        finally
        {
            _disposed = true;
            _currentSheetWriter?.Dispose();
            _currentSheetStream?.Dispose();
            _archive.Dispose();
        }
    }

    public static string ToColumnLetter(int zeroBasedIndex)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(zeroBasedIndex);

        Span<char> buffer = stackalloc char[4];
        int pos = buffer.Length;
        int n = zeroBasedIndex + 1;

        while (n > 0)
        {
            n--;
            buffer[--pos] = (char)('A' + (n % 26));
            n /= 26;
        }

        return new string(buffer[pos..]);
    }

    private void StartNewSheet()
    {
        int sheetNumber = _sheetNames.Count + 1;
        string name = sheetNumber == 1
            ? _baseSheetName
            : BuildOverflowSheetName(_baseSheetName, sheetNumber);
        _sheetNames.Add(name);

        ZipArchiveEntry entry = _archive.CreateEntry(
            $"xl/worksheets/sheet{sheetNumber}.xml",
            CompressionLevel.Optimal);
        _currentSheetStream = entry.Open();
        _currentSheetWriter = XmlWriter.Create(_currentSheetStream, XmlSettings);
        _currentSheetRow = 0;

        XmlWriter w = _currentSheetWriter;
        w.WriteStartDocument();
        w.WriteStartElement("worksheet", MainNamespace);

        // Frozen top header row
        w.WriteStartElement("sheetViews", MainNamespace);
        w.WriteStartElement("sheetView", MainNamespace);
        if (sheetNumber == 1)
        {
            w.WriteAttributeString("tabSelected", "1");
        }

        w.WriteAttributeString("workbookViewId", "0");
        if (_columns.Count > 0)
        {
            w.WriteStartElement("pane", MainNamespace);
            w.WriteAttributeString("ySplit", "1");
            w.WriteAttributeString("topLeftCell", "A2");
            w.WriteAttributeString("activePane", "bottomLeft");
            w.WriteAttributeString("state", "frozen");
            w.WriteEndElement();
        }

        w.WriteEndElement(); // </sheetView>
        w.WriteEndElement(); // </sheetViews>

        w.WriteStartElement("sheetData", MainNamespace);

        if (_columns.Count > 0)
        {
            WriteHeaderRow(w);
        }
    }

    private void WriteHeaderRow(XmlWriter w)
    {
        _currentSheetRow = 1;
        w.WriteStartElement("row", MainNamespace);
        w.WriteAttributeString("r", "1");

        for (int c = 0; c < _columns.Count; c++)
        {
            string cellRef = _columnLetters[c] + "1";
            WriteInlineStringCell(w, cellRef, _columns[c].Name, styleIndex: "1");
        }

        w.WriteEndElement(); // </row>
    }

    private void WriteDataCell(XmlWriter w, string cellRef, int colIndex, string value)
    {
        if (_columns[colIndex].IsNumeric && TryFormatExcelNumber(value, out string numericText))
        {
            w.WriteStartElement("c", MainNamespace);
            w.WriteAttributeString("r", cellRef);
            w.WriteAttributeString("t", "n");
            w.WriteElementString("v", MainNamespace, numericText);
            w.WriteEndElement();
            return;
        }

        if (_isBooleanColumn[colIndex])
        {
            if (value.Equals("true", StringComparison.OrdinalIgnoreCase) || value == "1")
            {
                WriteBooleanCell(w, cellRef, true);
                return;
            }

            if (value.Equals("false", StringComparison.OrdinalIgnoreCase) || value == "0")
            {
                WriteBooleanCell(w, cellRef, false);
                return;
            }
        }

        WriteInlineStringCell(w, cellRef, value, styleIndex: null);
    }

    private static void WriteBooleanCell(XmlWriter w, string cellRef, bool value)
    {
        w.WriteStartElement("c", MainNamespace);
        w.WriteAttributeString("r", cellRef);
        w.WriteAttributeString("t", "b");
        w.WriteElementString("v", MainNamespace, value ? "1" : "0");
        w.WriteEndElement();
    }

    private static void WriteInlineStringCell(XmlWriter w, string cellRef, string text, string? styleIndex)
    {
        string sanitized = SanitizeCellText(text);

        w.WriteStartElement("c", MainNamespace);
        w.WriteAttributeString("r", cellRef);
        w.WriteAttributeString("t", "inlineStr");
        if (styleIndex is not null)
        {
            w.WriteAttributeString("s", styleIndex);
        }

        w.WriteStartElement("is", MainNamespace);
        w.WriteStartElement("t", MainNamespace);
        if (NeedsPreserveSpace(sanitized))
        {
            w.WriteAttributeString("xml", "space", null, "preserve");
        }

        w.WriteString(sanitized);
        w.WriteEndElement(); // </t>
        w.WriteEndElement(); // </is>
        w.WriteEndElement(); // </c>
    }

    private void CloseCurrentSheet()
    {
        if (_currentSheetWriter is null)
        {
            return;
        }

        XmlWriter w = _currentSheetWriter;
        w.WriteEndElement(); // </sheetData>

        if (_columns.Count > 0)
        {
            string lastCol = _columnLetters[_columns.Count - 1];
            string lastRow = Math.Max(1, _currentSheetRow).ToString(CultureInfo.InvariantCulture);
            w.WriteStartElement("autoFilter", MainNamespace);
            w.WriteAttributeString("ref", $"A1:{lastCol}{lastRow}");
            w.WriteEndElement();
        }

        w.WriteEndElement(); // </worksheet>
        w.WriteEndDocument();
        w.Flush();
        w.Dispose();
        _currentSheetWriter = null;

        _currentSheetStream?.Dispose();
        _currentSheetStream = null;
    }

    private void WriteStylesPart()
    {
        ZipArchiveEntry entry = _archive.CreateEntry("xl/styles.xml", CompressionLevel.Optimal);
        using Stream stream = entry.Open();
        using XmlWriter w = XmlWriter.Create(stream, XmlSettings);

        w.WriteStartDocument();
        w.WriteStartElement("styleSheet", MainNamespace);

        // Fonts: 0 = regular, 1 = bold header
        w.WriteStartElement("fonts", MainNamespace);
        w.WriteAttributeString("count", "2");
        w.WriteStartElement("font", MainNamespace);
        w.WriteStartElement("sz", MainNamespace);
        w.WriteAttributeString("val", "11");
        w.WriteEndElement();
        w.WriteStartElement("name", MainNamespace);
        w.WriteAttributeString("val", "Calibri");
        w.WriteEndElement();
        w.WriteEndElement();

        w.WriteStartElement("font", MainNamespace);
        w.WriteStartElement("b", MainNamespace);
        w.WriteEndElement();
        w.WriteStartElement("sz", MainNamespace);
        w.WriteAttributeString("val", "11");
        w.WriteEndElement();
        w.WriteStartElement("name", MainNamespace);
        w.WriteAttributeString("val", "Calibri");
        w.WriteEndElement();
        w.WriteEndElement();
        w.WriteEndElement(); // </fonts>

        // Fills: Excel requires index 0 = none, index 1 = gray125; index 2 = subtle header tint
        w.WriteStartElement("fills", MainNamespace);
        w.WriteAttributeString("count", "3");

        w.WriteStartElement("fill", MainNamespace);
        w.WriteStartElement("patternFill", MainNamespace);
        w.WriteAttributeString("patternType", "none");
        w.WriteEndElement();
        w.WriteEndElement();

        w.WriteStartElement("fill", MainNamespace);
        w.WriteStartElement("patternFill", MainNamespace);
        w.WriteAttributeString("patternType", "gray125");
        w.WriteEndElement();
        w.WriteEndElement();

        w.WriteStartElement("fill", MainNamespace);
        w.WriteStartElement("patternFill", MainNamespace);
        w.WriteAttributeString("patternType", "solid");
        w.WriteStartElement("fgColor", MainNamespace);
        w.WriteAttributeString("rgb", "FFE8EEF5");
        w.WriteEndElement();
        w.WriteStartElement("bgColor", MainNamespace);
        w.WriteAttributeString("indexed", "64");
        w.WriteEndElement();
        w.WriteEndElement();
        w.WriteEndElement();

        w.WriteEndElement(); // </fills>

        // Borders
        w.WriteStartElement("borders", MainNamespace);
        w.WriteAttributeString("count", "1");
        w.WriteStartElement("border", MainNamespace);
        w.WriteElementString("left", MainNamespace, string.Empty);
        w.WriteElementString("right", MainNamespace, string.Empty);
        w.WriteElementString("top", MainNamespace, string.Empty);
        w.WriteElementString("bottom", MainNamespace, string.Empty);
        w.WriteElementString("diagonal", MainNamespace, string.Empty);
        w.WriteEndElement();
        w.WriteEndElement();

        // cellStyleXfs
        w.WriteStartElement("cellStyleXfs", MainNamespace);
        w.WriteAttributeString("count", "1");
        w.WriteStartElement("xf", MainNamespace);
        w.WriteAttributeString("numFmtId", "0");
        w.WriteAttributeString("fontId", "0");
        w.WriteAttributeString("fillId", "0");
        w.WriteAttributeString("borderId", "0");
        w.WriteEndElement();
        w.WriteEndElement();

        // cellXfs: 0 = default cell, 1 = bold tinted header
        w.WriteStartElement("cellXfs", MainNamespace);
        w.WriteAttributeString("count", "2");

        w.WriteStartElement("xf", MainNamespace);
        w.WriteAttributeString("numFmtId", "0");
        w.WriteAttributeString("fontId", "0");
        w.WriteAttributeString("fillId", "0");
        w.WriteAttributeString("borderId", "0");
        w.WriteAttributeString("xfId", "0");
        w.WriteEndElement();

        w.WriteStartElement("xf", MainNamespace);
        w.WriteAttributeString("numFmtId", "0");
        w.WriteAttributeString("fontId", "1");
        w.WriteAttributeString("fillId", "2");
        w.WriteAttributeString("borderId", "0");
        w.WriteAttributeString("xfId", "0");
        w.WriteAttributeString("applyFont", "1");
        w.WriteAttributeString("applyFill", "1");
        w.WriteEndElement();

        w.WriteEndElement(); // </cellXfs>

        w.WriteStartElement("cellStyles", MainNamespace);
        w.WriteAttributeString("count", "1");
        w.WriteStartElement("cellStyle", MainNamespace);
        w.WriteAttributeString("name", "Normal");
        w.WriteAttributeString("xfId", "0");
        w.WriteAttributeString("builtinId", "0");
        w.WriteEndElement();
        w.WriteEndElement();

        w.WriteEndElement(); // </styleSheet>
        w.WriteEndDocument();
    }

    private void WriteWorkbookPart()
    {
        ZipArchiveEntry entry = _archive.CreateEntry("xl/workbook.xml", CompressionLevel.Optimal);
        using Stream stream = entry.Open();
        using XmlWriter w = XmlWriter.Create(stream, XmlSettings);

        w.WriteStartDocument();
        w.WriteStartElement("workbook", MainNamespace);
        w.WriteAttributeString("xmlns", "r", null, RelationshipsNamespace);

        w.WriteStartElement("sheets", MainNamespace);
        for (int i = 0; i < _sheetNames.Count; i++)
        {
            int id = i + 1;
            w.WriteStartElement("sheet", MainNamespace);
            w.WriteAttributeString("name", _sheetNames[i]);
            w.WriteAttributeString("sheetId", id.ToString(CultureInfo.InvariantCulture));
            w.WriteAttributeString("id", RelationshipsNamespace, $"rId{id}");
            w.WriteEndElement();
        }

        w.WriteEndElement(); // </sheets>
        w.WriteEndElement(); // </workbook>
        w.WriteEndDocument();
    }

    private void WriteWorkbookRelsPart()
    {
        ZipArchiveEntry entry = _archive.CreateEntry("xl/_rels/workbook.xml.rels", CompressionLevel.Optimal);
        using Stream stream = entry.Open();
        using XmlWriter w = XmlWriter.Create(stream, XmlSettings);

        w.WriteStartDocument();
        w.WriteStartElement("Relationships", PackageRelationshipsNamespace);

        for (int i = 0; i < _sheetNames.Count; i++)
        {
            int id = i + 1;
            w.WriteStartElement("Relationship", PackageRelationshipsNamespace);
            w.WriteAttributeString("Id", $"rId{id}");
            w.WriteAttributeString("Type", "http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet");
            w.WriteAttributeString("Target", $"worksheets/sheet{id}.xml");
            w.WriteEndElement();
        }

        int stylesRelId = _sheetNames.Count + 1;
        w.WriteStartElement("Relationship", PackageRelationshipsNamespace);
        w.WriteAttributeString("Id", $"rId{stylesRelId}");
        w.WriteAttributeString("Type", "http://schemas.openxmlformats.org/officeDocument/2006/relationships/styles");
        w.WriteAttributeString("Target", "styles.xml");
        w.WriteEndElement();

        w.WriteEndElement(); // </Relationships>
        w.WriteEndDocument();
    }

    private void WriteRootRelsPart()
    {
        ZipArchiveEntry entry = _archive.CreateEntry("_rels/.rels", CompressionLevel.Optimal);
        using Stream stream = entry.Open();
        using XmlWriter w = XmlWriter.Create(stream, XmlSettings);

        w.WriteStartDocument();
        w.WriteStartElement("Relationships", PackageRelationshipsNamespace);
        w.WriteStartElement("Relationship", PackageRelationshipsNamespace);
        w.WriteAttributeString("Id", "rId1");
        w.WriteAttributeString("Type", "http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument");
        w.WriteAttributeString("Target", "xl/workbook.xml");
        w.WriteEndElement();
        w.WriteEndElement();
        w.WriteEndDocument();
    }

    private void WriteContentTypesPart()
    {
        ZipArchiveEntry entry = _archive.CreateEntry("[Content_Types].xml", CompressionLevel.Optimal);
        using Stream stream = entry.Open();
        using XmlWriter w = XmlWriter.Create(stream, XmlSettings);

        w.WriteStartDocument();
        w.WriteStartElement("Types", ContentTypesNamespace);

        w.WriteStartElement("Default", ContentTypesNamespace);
        w.WriteAttributeString("Extension", "rels");
        w.WriteAttributeString("ContentType", "application/vnd.openxmlformats-package.relationships+xml");
        w.WriteEndElement();

        w.WriteStartElement("Default", ContentTypesNamespace);
        w.WriteAttributeString("Extension", "xml");
        w.WriteAttributeString("ContentType", "application/xml");
        w.WriteEndElement();

        w.WriteStartElement("Override", ContentTypesNamespace);
        w.WriteAttributeString("PartName", "/xl/workbook.xml");
        w.WriteAttributeString("ContentType", "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml");
        w.WriteEndElement();

        for (int i = 0; i < _sheetNames.Count; i++)
        {
            w.WriteStartElement("Override", ContentTypesNamespace);
            w.WriteAttributeString("PartName", $"/xl/worksheets/sheet{i + 1}.xml");
            w.WriteAttributeString("ContentType", "application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml");
            w.WriteEndElement();
        }

        w.WriteStartElement("Override", ContentTypesNamespace);
        w.WriteAttributeString("PartName", "/xl/styles.xml");
        w.WriteAttributeString("ContentType", "application/vnd.openxmlformats-officedocument.spreadsheetml.styles+xml");
        w.WriteEndElement();

        w.WriteEndElement(); // </Types>
        w.WriteEndDocument();
    }

    private static bool TryFormatExcelNumber(string value, out string formatted)
    {
        formatted = string.Empty;
        ReadOnlySpan<char> trimmed = value.AsSpan().Trim();
        if (trimmed.IsEmpty)
        {
            return false;
        }

        // Preserve values with leading zeros (e.g. "00123") as text rather than losing formatting.
        ReadOnlySpan<char> unsigned = trimmed[0] is '+' or '-' ? trimmed[1..] : trimmed;
        if (unsigned.Length > 1 && unsigned[0] == '0' && unsigned[1] != '.')
        {
            return false;
        }

        if (!double.TryParse(trimmed, NumberStyles.Float | NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out double d) ||
            !double.IsFinite(d))
        {
            return false;
        }

        // Excel IEEE-754 numbers only preserve 15 significant digits; store longer IDs/decimals as text.
        if (CountSignificantDigits(unsigned) > 15)
        {
            return false;
        }

        formatted = trimmed[0] == '+' ? trimmed[1..].ToString() : trimmed.ToString();
        return true;
    }

    private static int CountSignificantDigits(ReadOnlySpan<char> span)
    {
        int expIdx = span.IndexOfAny('e', 'E');
        ReadOnlySpan<char> mantissa = expIdx >= 0 ? span[..expIdx] : span;

        int sig = 0;
        bool seenNonZero = false;
        foreach (char ch in mantissa)
        {
            if (ch == '.')
            {
                continue;
            }

            if (ch < '0' || ch > '9')
            {
                return int.MaxValue;
            }

            if (!seenNonZero)
            {
                if (ch == '0')
                {
                    continue;
                }

                seenNonZero = true;
            }

            sig++;
        }

        return sig;
    }

    private static bool IsBooleanType(string dataTypeName)
        => dataTypeName.Equals("bool", StringComparison.OrdinalIgnoreCase) ||
           dataTypeName.Equals("boolean", StringComparison.OrdinalIgnoreCase);

    private static bool NeedsPreserveSpace(string text)
        => text.Length > 0 && (char.IsWhiteSpace(text[0]) || char.IsWhiteSpace(text[^1]) || text.IndexOfAny(['\r', '\n', '\t']) >= 0);

    private static string SanitizeCellText(string text)
    {
        int maxLen = Math.Min(text.Length, MaxCellTextLength);
        if (maxLen < text.Length && maxLen > 0 && char.IsHighSurrogate(text[maxLen - 1]))
        {
            maxLen--;
        }

        bool needsCopy = maxLen != text.Length;
        if (!needsCopy)
        {
            for (int i = 0; i < maxLen; i++)
            {
                char ch = text[i];
                if (!IsValidXmlChar(ch) || char.IsSurrogate(ch))
                {
                    needsCopy = true;
                    break;
                }
            }
        }

        if (!needsCopy)
        {
            return text;
        }

        StringBuilder sb = new(maxLen);
        for (int i = 0; i < maxLen; i++)
        {
            char ch = text[i];
            if (char.IsHighSurrogate(ch))
            {
                if (i + 1 < maxLen && char.IsLowSurrogate(text[i + 1]))
                {
                    sb.Append(ch);
                    sb.Append(text[++i]);
                }

                continue;
            }

            if (char.IsLowSurrogate(ch))
            {
                continue;
            }

            if (IsValidXmlChar(ch))
            {
                sb.Append(ch);
            }
        }

        return sb.ToString();
    }

    private static bool IsValidXmlChar(char ch)
        => ch == 0x09 || ch == 0x0A || ch == 0x0D || (ch >= 0x20 && ch <= 0xD7FF) || (ch >= 0xE000 && ch <= 0xFFFD);

    private static string SanitizeSheetName(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return "Results";
        }

        StringBuilder sb = new(Math.Min(name.Length, 31));
        foreach (char ch in name.Trim())
        {
            if (ch is ':' or '\\' or '/' or '?' or '*' or '[' or ']')
            {
                sb.Append('_');
            }
            else
            {
                sb.Append(ch);
            }

            if (sb.Length == 31)
            {
                break;
            }
        }

        string cleaned = sb.ToString().Trim('\'');
        return string.IsNullOrWhiteSpace(cleaned) ? "Results" : cleaned;
    }

    private static string BuildOverflowSheetName(string baseName, int sheetNumber)
    {
        string suffix = $" {sheetNumber.ToString(CultureInfo.InvariantCulture)}";
        int maxBase = Math.Max(1, 31 - suffix.Length);
        string prefix = baseName.Length > maxBase ? baseName[..maxBase] : baseName;
        return prefix + suffix;
    }
}
