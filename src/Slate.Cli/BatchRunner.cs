using System.Globalization;
using System.Text.Json;
using Slate.Core.Primitives;
using Slate.Core.Query;
using Slate.Engine.Kernel;

namespace Slate.Cli;

/// <summary>Execute bounded caller-defined analytical statements in one local in-memory database.</summary>
public static class BatchRunner
{
    private const int MaxBytes = 1024 * 1024;
    private const int MaxStatements = 256;

    public static int Run(string path, TextWriter output, TextWriter errors)
    {
        string[]? statements;
        try
        {
            using var stream = File.OpenRead(path);
            if (stream.Length > MaxBytes)
                throw new ArgumentException("Batch file exceeds one MiB.");
            var bytes = new byte[MaxBytes + 1];
            int size = 0;
            while (size < bytes.Length)
            {
                int read = stream.Read(bytes, size, bytes.Length - size);
                if (read == 0) break;
                size += read;
            }
            if (size > MaxBytes)
                throw new ArgumentException("Batch file exceeds one MiB.");
            statements = JsonSerializer.Deserialize<string[]>(bytes.AsSpan(0, size));
            if (statements == null || statements.Length < 1 || statements.Length > MaxStatements)
                throw new ArgumentException("Batch must contain 1 to 256 statement strings.");
        }
        catch (Exception ex)
        {
            errors.WriteLine($"Batch input: {ex.Message}");
            return 2;
        }

        // Parse every item before executing anything. Explicit transaction
        // commands are deliberately outside this local analytical subset.
        for (int i = 0; i < statements.Length; i++)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(statements[i]))
                    throw new ArgumentException("Empty statement.");
                var parsed = XqlParser.Parse(statements[i]);
                if (parsed is not (CreateTableStatement or InsertStatement or SelectStatement))
                    throw new NotSupportedException("Only CREATE TABLE, INSERT and SELECT are supported in batch mode.");
            }
            catch (Exception ex)
            {
                errors.WriteLine($"Batch statement {i + 1}: {ex.Message}");
                return 2;
            }
        }

        using var database = new SlateDatabase();
        var results = new List<object>(statements.Length);
        for (int i = 0; i < statements.Length; i++)
        {
            try
            {
                var result = database.Execute(statements[i]);
                results.Add(new
                {
                    statement = i + 1,
                    columns = result.Schema.Columns.Select(c => new { name = c.Name, type = c.Type.ToString(), nullable = c.IsNullable }).ToArray(),
                    rows = result.Rows.Select(row => row.Select(Value).ToArray()).ToArray(),
                    rowsAffected = result.RowsAffected
                });
            }
            catch (Exception ex)
            {
                errors.WriteLine($"Batch statement {i + 1}: {ex.Message}");
                return 1;
            }
        }

        // One complete deterministic document, never a partial success report.
        // Full-width integer values use decimal strings to avoid JSON consumers
        // rounding them through binary64. Column types preserve interpretation.
        try
        {
            string json = JsonSerializer.Serialize(new { schema = "slate-batch-v1", results });
            output.WriteLine(json);
            return 0;
        }
        catch (Exception ex)
        {
            errors.WriteLine($"Batch output: {ex.Message}");
            return 1;
        }
    }

    private static object? Value(SlateValue value)
    {
        if (value.IsNull) return null;
        return value.Type switch
        {
            DataType.Boolean => value.AsBoolean(),
            DataType.Int8 or DataType.Int16 or DataType.Int32 or DataType.Int64 or DataType.TimestampUtc =>
                value.AsInt64().ToString(CultureInfo.InvariantCulture),
            DataType.Float32 => value.AsFloat32(),
            DataType.Float64 => value.AsFloat64(),
            DataType.String => value.AsString(),
            DataType.VectorFloat32 => value.AsVector(),
            DataType.Binary => Convert.ToBase64String(value.AsBinary()),
            _ => throw new NotSupportedException($"Unsupported batch result type {value.Type}.")
        };
    }
}
