using Slate.Core.Execution;
using Slate.Core.Primitives;
using Slate.Core.Query;
using Xunit;

namespace Slate.Tests;

public sealed class SortMergeTests
{
    private TableSchema CreateSchema() => new(
        "records",
        new[]
        {
            new ColumnDescriptor("id", DataType.Int64, isNullable: false, ordinal: 0),
            new ColumnDescriptor("val", DataType.Int64, isNullable: false, ordinal: 1)
        });

    [Fact]
    public void SortOperator_AscendingAndDescendingWithLimit_SortsAccurately()
    {
        var schema = CreateSchema();
        var colId = new ColumnVector(DataType.Int64, 5);
        var colVal = new ColumnVector(DataType.Int64, 5);

        // Unsorted values: [50, 10, 40, 20, 30]
        long[] ids = { 1, 2, 3, 4, 5 };
        long[] vals = { 50, 10, 40, 20, 30 };

        for (int i = 0; i < 5; i++)
        {
            colId.AppendInt64(ids[i]);
            colVal.AppendInt64(vals[i]);
        }
        var batch = new VectorBatch(schema, new[] { colId, colVal }, 5);

        // 1. Sort ASC on val
        using var scan1 = new TableScanOperator(schema, new[] { batch });
        using var sortAsc = new SortOperator(scan1, new List<OrderByClause>
        {
            new OrderByClause(new ColumnReferenceExpression(null, "val"), Ascending: true)
        });

        var ctx = new QueryExecutionContext();
        sortAsc.Open(ctx);
        var ascBatch = sortAsc.Next();
        Assert.NotNull(ascBatch);
        Assert.Equal(5, ascBatch.RowCount);
        Assert.Equal(10L, ascBatch.GetValue(1, 0).AsInt64());
        Assert.Equal(20L, ascBatch.GetValue(1, 1).AsInt64());
        Assert.Equal(30L, ascBatch.GetValue(1, 2).AsInt64());
        Assert.Equal(40L, ascBatch.GetValue(1, 3).AsInt64());
        Assert.Equal(50L, ascBatch.GetValue(1, 4).AsInt64());
        sortAsc.Close();

        // 2. Sort DESC on val with LIMIT 3
        using var scan2 = new TableScanOperator(schema, new[] { batch });
        using var sortDesc = new SortOperator(scan2, new List<OrderByClause>
        {
            new OrderByClause(new ColumnReferenceExpression(null, "val"), Ascending: false)
        }, limit: 3);

        sortDesc.Open(ctx);
        var descBatch = sortDesc.Next();
        Assert.NotNull(descBatch);
        Assert.Equal(3, descBatch.RowCount);
        Assert.Equal(50L, descBatch.GetValue(1, 0).AsInt64());
        Assert.Equal(40L, descBatch.GetValue(1, 1).AsInt64());
        Assert.Equal(30L, descBatch.GetValue(1, 2).AsInt64());
        sortDesc.Close();
    }

    [Fact]
    public void SortMergeJoinOperator_SortedStreams_MergesLinearly()
    {
        var schemaA = new TableSchema("a", new[]
        {
            new ColumnDescriptor("k", DataType.Int64, isNullable: false, ordinal: 0),
            new ColumnDescriptor("v_a", DataType.String, isNullable: false, ordinal: 1)
        });
        var schemaB = new TableSchema("b", new[]
        {
            new ColumnDescriptor("k", DataType.Int64, isNullable: false, ordinal: 0),
            new ColumnDescriptor("v_b", DataType.String, isNullable: false, ordinal: 1)
        });

        var colKa = new ColumnVector(DataType.Int64, 3);
        var colVa = new ColumnVector(DataType.String, 3);
        colKa.AppendInt64(1); colVa.AppendString("A1");
        colKa.AppendInt64(2); colVa.AppendString("A2");
        colKa.AppendInt64(4); colVa.AppendString("A4");
        var batchA = new VectorBatch(schemaA, new[] { colKa, colVa }, 3);

        var colKb = new ColumnVector(DataType.Int64, 3);
        var colVb = new ColumnVector(DataType.String, 3);
        colKb.AppendInt64(2); colVb.AppendString("B2");
        colKb.AppendInt64(3); colVb.AppendString("B3");
        colKb.AppendInt64(4); colVb.AppendString("B4");
        var batchB = new VectorBatch(schemaB, new[] { colKb, colVb }, 3);

        using var scanA = new TableScanOperator(schemaA, new[] { batchA });
        using var scanB = new TableScanOperator(schemaB, new[] { batchB });

        using var smj = new SortMergeJoinOperator(
            leftChild: scanA,
            rightChild: scanB,
            leftJoinColumn: "k",
            rightJoinColumn: "k",
            joinType: JoinType.Inner);

        var ctx = new QueryExecutionContext();
        smj.Open(ctx);

        var result = smj.Next();
        Assert.NotNull(result);

        // Keys 2 and 4 match -> 2 rows
        Assert.Equal(2, result.RowCount);
        // Match 1: k=2
        Assert.Equal(2L, result.GetValue(0, 0).AsInt64());
        Assert.Equal("A2", result.GetValue(1, 0).AsString());
        Assert.Equal("B2", result.GetValue(3, 0).AsString());

        // Match 2: k=4
        Assert.Equal(4L, result.GetValue(0, 1).AsInt64());
        Assert.Equal("A4", result.GetValue(1, 1).AsString());
        Assert.Equal("B4", result.GetValue(3, 1).AsString());

        Assert.Null(smj.Next());
        smj.Close();
    }

    [Theory]
    [InlineData(JoinType.Inner)]
    [InlineData(JoinType.Left)]
    public void SortMergeJoinOperator_NullKeysNeverMatchIncludingDuplicateRuns(JoinType joinType)
    {
        static (TableSchema, VectorBatch) Input(string name, long?[] keys, string prefix)
        {
            var schema = new TableSchema(name, new[]
            {
                new ColumnDescriptor("k", DataType.Int64, isNullable: true, ordinal: 0),
                new ColumnDescriptor("payload", DataType.String, isNullable: false, ordinal: 1)
            });
            var keyColumn = new ColumnVector(DataType.Int64, keys.Length);
            var payload = new ColumnVector(DataType.String, keys.Length);
            for (int i = 0; i < keys.Length; i++)
            {
                if (keys[i] is long key) keyColumn.AppendInt64(key);
                else keyColumn.AppendNull();
                payload.AppendString(prefix + i);
            }
            return (schema, new VectorBatch(schema, new[] { keyColumn, payload }, keys.Length));
        }

        var (ls, lb) = Input("left", new long?[] { null, null, 1, 2, 2, 4 }, "L");
        var (rs, rb) = Input("right", new long?[] { null, null, 2, 2, 3, 4 }, "R");
        using var left = new TableScanOperator(ls, new[] { lb });
        using var right = new TableScanOperator(rs, new[] { rb });
        using var join = new SortMergeJoinOperator(left, right, "k", "k", joinType, batchSize: 2);
        join.Open(new QueryExecutionContext());
        var rows = new List<(string, string?)>();
        for (var batch = join.Next(); batch != null; batch = join.Next())
        {
            for (int row = 0; row < batch.RowCount; row++)
            {
                var rv = batch.GetValue(3, row);
                rows.Add((batch.GetValue(1, row).AsString(), rv.IsNull ? null : rv.AsString()));
            }
        }
        join.Close();

        var expected = new List<(string, string?)>();
        if (joinType == JoinType.Left)
            expected.AddRange(new (string, string?)[] { ("L0", null), ("L1", null), ("L2", null) });
        expected.AddRange(new (string, string?)[]
        {
            ("L3", "R2"), ("L3", "R3"), ("L4", "R2"), ("L4", "R3"), ("L5", "R5")
        });
        Assert.Equal(expected, rows);
    }

    [Fact]
    public void SortOperator_BooleanColumn_MaterializesTypedValues()
    {
        var schema = new TableSchema("flags", new[]
        {
            new ColumnDescriptor("flag", DataType.Boolean, isNullable: true, ordinal: 0)
        });
        var flags = new ColumnVector(DataType.Boolean, 3);
        flags.AppendInt64(1);
        flags.AppendNull();
        flags.AppendInt64(0);
        var batch = new VectorBatch(schema, new[] { flags }, 3);

        using var scan = new TableScanOperator(schema, new[] { batch });
        using var sorted = new SortOperator(scan, new List<OrderByClause>
        {
            new OrderByClause(new ColumnReferenceExpression(null, "flag"), Ascending: true)
        });
        sorted.Open(new QueryExecutionContext());
        var output = sorted.Next();
        Assert.NotNull(output);
        Assert.Equal(3, output.RowCount);
        Assert.True(output.GetValue(0, 0).IsNull);
        Assert.False(output.GetValue(0, 1).AsBoolean());
        Assert.True(output.GetValue(0, 2).AsBoolean());
        Assert.Null(sorted.Next());
    }

}
