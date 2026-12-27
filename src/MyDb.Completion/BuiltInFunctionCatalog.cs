using System.Text;
using MyDb.Schema;

namespace MyDb.Completion;

public sealed record SqlFunctionSignature(
    string Name,
    string Arguments,
    string ReturnType,
    string Description,
    IReadOnlyList<string> Parameters,
    string Dialect = "common");

public sealed record FunctionSignatureHelp(
    string FunctionName,
    int ActiveParameterIndex,
    IReadOnlyList<SqlFunctionSignature> Signatures)
{
    public string FormatActiveSignature()
    {
        if (Signatures.Count == 0)
        {
            return $"{FunctionName}()";
        }

        SqlFunctionSignature sig = Signatures[0];
        StringBuilder sb = new();
        sb.Append(sig.Name);
        sb.Append('(');

        for (int i = 0; i < sig.Parameters.Count; i++)
        {
            if (i > 0)
            {
                sb.Append(", ");
            }

            if (i == ActiveParameterIndex)
            {
                sb.Append('[');
                sb.Append(sig.Parameters[i]);
                sb.Append(']');
            }
            else
            {
                sb.Append(sig.Parameters[i]);
            }
        }

        sb.Append(") -> ");
        sb.Append(sig.ReturnType);
        return sb.ToString();
    }
}

/// <summary>
/// Curated catalog of built-in PostgreSQL and SQLite SQL functions with parameter lists,
/// return types, and descriptions for completion and live signature help.
/// </summary>
public static class BuiltInFunctionCatalog
{
    private static readonly SqlFunctionSignature[] Catalog =
    [
        // Common aggregates
        Fn("count", "expr any", "bigint", "Count non-null rows or expressions", "common"),
        Fn("sum", "expr numeric", "numeric", "Sum of non-null input values", "common"),
        Fn("avg", "expr numeric", "numeric", "Arithmetic mean of non-null input values", "common"),
        Fn("min", "expr any", "any", "Minimum value across rows", "common"),
        Fn("max", "expr any", "any", "Maximum value across rows", "common"),

        // Common conditional / string / math
        Fn("coalesce", "val1 any, val2 any, ...", "any", "Return first non-null argument", "common"),
        Fn("nullif", "val1 any, val2 any", "any", "Return NULL if val1 equals val2, else val1", "common"),
        Fn("lower", "str text", "text", "Convert string to lower case", "common"),
        Fn("upper", "str text", "text", "Convert string to upper case", "common"),
        Fn("length", "str text", "integer", "Character length of string", "common"),
        Fn("trim", "str text", "text", "Trim leading and trailing whitespace or characters", "common"),
        Fn("replace", "str text, from_str text, to_str text", "text", "Replace all occurrences of substring", "common"),
        Fn("abs", "x numeric", "numeric", "Absolute value", "common"),
        Fn("round", "x numeric, digits integer", "numeric", "Round numeric value to specified decimal places", "common"),

        // Common window functions
        Fn("row_number", "", "bigint", "Sequential row number within window partition", "common"),
        Fn("rank", "", "bigint", "Rank with gaps within window partition", "common"),
        Fn("dense_rank", "", "bigint", "Rank without gaps within window partition", "common"),
        Fn("lag", "value any, offset integer, default any", "any", "Value from a preceding row in the partition", "common"),
        Fn("lead", "value any, offset integer, default any", "any", "Value from a following row in the partition", "common"),
        Fn("first_value", "value any", "any", "Value from the first row in the window frame", "common"),
        Fn("last_value", "value any", "any", "Value from the last row in the window frame", "common"),
        Fn("ntile", "num_buckets integer", "integer", "Bucket number from 1 to num_buckets", "common"),

        // PostgreSQL aggregates
        Fn("string_agg", "value text, delimiter text", "text", "Concatenate non-null values with delimiter", "postgres"),
        Fn("array_agg", "expr any", "anyarray", "Collect input values into an array", "postgres"),
        Fn("jsonb_agg", "expr any", "jsonb", "Aggregate values into a JSONB array", "postgres"),
        Fn("jsonb_object_agg", "key any, value any", "jsonb", "Aggregate key/value pairs into a JSONB object", "postgres"),
        Fn("bool_and", "expr boolean", "boolean", "True if all non-null inputs are true", "postgres"),
        Fn("bool_or", "expr boolean", "boolean", "True if any non-null input is true", "postgres"),
        Fn("percentile_cont", "fraction double precision", "double precision", "Continuous percentile (use with WITHIN GROUP)", "postgres"),

        // PostgreSQL string functions
        Fn("concat", "val1 any, val2 any, ...", "text", "Concatenate text representations (ignoring NULLs)", "postgres"),
        Fn("concat_ws", "sep text, val1 any, ...", "text", "Concatenate with separator (ignoring NULLs)", "postgres"),
        Fn("substring", "str text, start integer, count integer", "text", "Extract substring by position or regex", "postgres"),
        Fn("left", "str text, n integer", "text", "First n characters of string", "postgres"),
        Fn("right", "str text, n integer", "text", "Last n characters of string", "postgres"),
        Fn("split_part", "str text, delimiter text, field integer", "text", "Split string on delimiter and return 1-based field", "postgres"),
        Fn("regexp_replace", "source text, pattern text, replacement text, flags text", "text", "Replace POSIX regex matches", "postgres"),
        Fn("regexp_match", "source text, pattern text, flags text", "text[]", "Return first regex capture groups", "postgres"),
        Fn("format", "formatstr text, args any, ...", "text", "Format text with %s/%I/%L placeholders", "postgres"),
        Fn("to_char", "value timestamp|numeric, format text", "text", "Format timestamp or number to text", "postgres"),
        Fn("lpad", "str text, length integer, fill text", "text", "Left-pad string to length", "postgres"),
        Fn("rpad", "str text, length integer, fill text", "text", "Right-pad string to length", "postgres"),

        // PostgreSQL date/time functions
        Fn("now", "", "timestamptz", "Current transaction start timestamp", "postgres"),
        Fn("clock_timestamp", "", "timestamptz", "Current real-time timestamp", "postgres"),
        Fn("date_trunc", "field text, source timestamp|timestamptz", "timestamptz", "Truncate timestamp to precision (day, hour, month, ...)", "postgres"),
        Fn("date_part", "field text, source timestamp|interval", "double precision", "Extract numeric subfield from timestamp or interval", "postgres"),
        Fn("extract", "field FROM source", "numeric", "Extract subfield (year, epoch, dow, ...) from timestamp", "postgres"),
        Fn("age", "ts1 timestamp, ts2 timestamp", "interval", "Subtract timestamps producing symbolic interval", "postgres"),
        Fn("to_timestamp", "epoch double precision", "timestamptz", "Convert Unix epoch seconds to timestamptz", "postgres"),
        Fn("make_interval", "years int, months int, weeks int, days int, hours int", "interval", "Construct an interval from components", "postgres"),

        // PostgreSQL JSONB functions
        Fn("jsonb_build_object", "key1 text, val1 any, ...", "jsonb", "Build a JSONB object from alternating keys and values", "postgres"),
        Fn("jsonb_build_array", "val1 any, ...", "jsonb", "Build a JSONB array from arguments", "postgres"),
        Fn("jsonb_extract_path", "from_json jsonb, path_elems text, ...", "jsonb", "Extract JSONB sub-object at path", "postgres"),
        Fn("jsonb_extract_path_text", "from_json jsonb, path_elems text, ...", "text", "Extract JSONB value at path as text", "postgres"),
        Fn("jsonb_array_elements", "from_json jsonb", "setof jsonb", "Expand JSONB array into a set of JSONB rows", "postgres"),
        Fn("jsonb_array_elements_text", "from_json jsonb", "setof text", "Expand JSONB array into a set of text rows", "postgres"),
        Fn("jsonb_each", "from_json jsonb", "setof (key text, value jsonb)", "Expand top-level JSONB object into key/value rows", "postgres"),
        Fn("jsonb_each_text", "from_json jsonb", "setof (key text, value text)", "Expand top-level JSONB object into key/text rows", "postgres"),
        Fn("jsonb_object_keys", "from_json jsonb", "setof text", "Return set of top-level keys in JSONB object", "postgres"),
        Fn("jsonb_set", "target jsonb, path text[], new_value jsonb, create_if_missing boolean", "jsonb", "Return JSONB with value replaced at path", "postgres"),
        Fn("jsonb_strip_nulls", "from_json jsonb", "jsonb", "Remove all object fields with null values", "postgres"),
        Fn("jsonb_typeof", "from_json jsonb", "text", "Return JSONB value type (object, array, string, number, boolean, null)", "postgres"),
        Fn("to_jsonb", "anyelement", "jsonb", "Convert any SQL value to JSONB", "postgres"),

        // PostgreSQL math / array / utility functions
        Fn("greatest", "val1 any, val2 any, ...", "any", "Largest value from argument list", "postgres"),
        Fn("least", "val1 any, val2 any, ...", "any", "Smallest value from argument list", "postgres"),
        Fn("ceil", "x numeric", "numeric", "Smallest integer >= x", "postgres"),
        Fn("floor", "x numeric", "numeric", "Largest integer <= x", "postgres"),
        Fn("unnest", "arr anyarray", "setof anyelement", "Expand an array into a set of rows", "postgres"),
        Fn("array_length", "arr anyarray, dimension integer", "integer", "Length of requested array dimension", "postgres"),
        Fn("generate_series", "start int|timestamp, stop int|timestamp, step int|interval", "setof int|timestamp", "Generate a series of numbers or timestamps", "postgres"),
        Fn("gen_random_uuid", "", "uuid", "Generate a random version-4 UUID", "postgres"),
        Fn("md5", "str text", "text", "Calculate MD5 hex digest", "postgres"),
        Fn("pg_size_pretty", "bytes bigint", "text", "Format byte count into human-readable size", "postgres"),
        Fn("pg_total_relation_size", "rel regclass", "bigint", "Total disk space used by table including indexes and TOAST", "postgres"),

        // SQLite-specific built-in functions
        Fn("ifnull", "x any, y any", "any", "Return x if non-null, otherwise y", "sqlite"),
        Fn("iif", "cond boolean, true_val any, false_val any", "any", "Inline conditional expression", "sqlite"),
        Fn("group_concat", "expr text, separator text", "text", "Concatenate non-null group values with separator", "sqlite"),
        Fn("strftime", "format text, timestring text, modifiers text", "text", "Format date/time value using strftime pattern", "sqlite"),
        Fn("datetime", "timestring text, modifiers text", "text", "Format as YYYY-MM-DD HH:MM:SS", "sqlite"),
        Fn("date", "timestring text, modifiers text", "text", "Format as YYYY-MM-DD", "sqlite"),
        Fn("unixepoch", "timestring text, modifiers text", "integer", "Seconds since 1970-01-01 00:00:00 UTC", "sqlite"),
        Fn("substr", "str text, start integer, length integer", "text", "Extract substring starting at 1-based index", "sqlite"),
        Fn("instr", "haystack text, needle text", "integer", "1-based index of first occurrence of needle", "sqlite"),
        Fn("printf", "format text, args any, ...", "text", "Format string using C printf syntax", "sqlite"),
        Fn("typeof", "expr any", "text", "SQLite storage class (null, integer, real, text, blob)", "sqlite"),
        Fn("total", "expr numeric", "real", "Floating-point sum returning 0.0 for empty sets", "sqlite"),
        Fn("json_extract", "json text, path text, ...", "any", "Extract value from JSON at $.path", "sqlite"),
        Fn("json_object", "label1 text, val1 any, ...", "text", "Construct a JSON object from label/value pairs", "sqlite"),
        Fn("json_array", "val1 any, ...", "text", "Construct a JSON array from arguments", "sqlite"),
        Fn("json_each", "json text, path text", "table", "Table-valued function iterating JSON elements", "sqlite"),
        Fn("json_tree", "json text, path text", "table", "Table-valued function recursively walking JSON", "sqlite"),
        Fn("last_insert_rowid", "", "integer", "Rowid of most recent successful INSERT", "sqlite"),
        Fn("changes", "", "integer", "Number of rows modified by the most recent DML statement", "sqlite"),
    ];

    private static readonly Dictionary<string, List<SqlFunctionSignature>> ByName = BuildIndex();

    public static IReadOnlyList<SqlFunctionSignature> GetForDialect(string? dialect)
    {
        string normalized = NormalizeDialect(dialect);
        return Catalog
            .Where(f => f.Dialect == "common" || f.Dialect.Equals(normalized, StringComparison.OrdinalIgnoreCase))
            .ToList();
    }

    public static IReadOnlyList<SqlFunctionSignature> FindSignatures(
        string functionName,
        SchemaSnapshot? snapshot = null,
        string? dialect = null)
    {
        if (string.IsNullOrWhiteSpace(functionName))
        {
            return [];
        }

        List<SqlFunctionSignature> matches = [];
        string normalizedDialect = NormalizeDialect(dialect);

        // User-defined functions in SchemaSnapshot take priority.
        if (snapshot is not null)
        {
            foreach (FunctionInfo fn in snapshot.Functions)
            {
                if (fn.Name.Equals(functionName, StringComparison.OrdinalIgnoreCase))
                {
                    matches.Add(new SqlFunctionSignature(
                        Name: fn.Name,
                        Arguments: fn.Arguments,
                        ReturnType: fn.ReturnType,
                        Description: $"{(fn.IsProcedure ? "procedure" : "function")} in {fn.Schema} ({fn.Language})",
                        Parameters: SplitParameters(fn.Arguments),
                        Dialect: normalizedDialect));
                }
            }
        }

        if (ByName.TryGetValue(functionName, out List<SqlFunctionSignature>? builtIns))
        {
            foreach (SqlFunctionSignature sig in builtIns)
            {
                if (sig.Dialect == "common" || sig.Dialect.Equals(normalizedDialect, StringComparison.OrdinalIgnoreCase))
                {
                    matches.Add(sig);
                }
            }
        }

        return matches;
    }

    private static SqlFunctionSignature Fn(string name, string args, string ret, string desc, string dialect)
        => new(name, args, ret, desc, SplitParameters(args), dialect);

    private static string[] SplitParameters(string args)
    {
        if (string.IsNullOrWhiteSpace(args))
        {
            return [];
        }

        return args.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
    }

    private static string NormalizeDialect(string? dialect)
        => string.Equals(dialect, "sqlite", StringComparison.OrdinalIgnoreCase) ? "sqlite" : "postgres";

    private static Dictionary<string, List<SqlFunctionSignature>> BuildIndex()
    {
        Dictionary<string, List<SqlFunctionSignature>> map = new(StringComparer.OrdinalIgnoreCase);
        foreach (SqlFunctionSignature sig in Catalog)
        {
            if (!map.TryGetValue(sig.Name, out List<SqlFunctionSignature>? list))
            {
                list = [];
                map[sig.Name] = list;
            }

            list.Add(sig);
        }

        return map;
    }
}
