using Slate.Core.Execution;
using Slate.Core.Primitives;
using Xunit;

namespace Slate.Tests;

public sealed class AggregateTests
{
    private (TableSchema, VectorBatch) CreateSalesData()
    {
        var schema = new TableSchema("sales", new[]
        {
            new ColumnDescriptor("dept", DataType.String, isNullable: false, ordinal: 0),
            new ColumnDescriptor("amount", DataType.Float64, isNullable: false, ordinal: 1)
        });

        var colDept = new ColumnVector(DataType.String, 5);
        var colAmount = new ColumnVector(DataType.Float64, 5);

        // Engineering: 100, 200, 300
        colDept.AppendString("Engineering"); colAmount.AppendDouble(100.0);
        colDept.AppendString("Engineering"); colAmount.AppendDouble(200.0);
        colDept.AppendString("Engineering"); colAmount.AppendDouble(300.0);

        // Marketing: 50, 150
        colDept.AppendString("Marketing"); colAmount.AppendDouble(50.0);
        colDept.AppendString("Marketing"); colAmount.AppendDouble(150.0);

        return (schema, new VectorBatch(schema, new[] { colDept, colAmount }, 5));
    }

    [Fact]
    public void AggregateOperator_GlobalAggregates_ComputesAccurateMetrics()
    {
        var (schema, batch) = CreateSalesData();
        using var scan = new TableScanOperator(schema, new[] { batch });

        var aggs = new List<AggregateSpec>
        {
            new AggregateSpec(AggregateType.Count, null, "cnt"),
            new AggregateSpec(AggregateType.Sum, "amount", "total"),
            new AggregateSpec(AggregateType.Avg, "amount", "mean"),
            new AggregateSpec(AggregateType.Min, "amount", "min_val"),
            new AggregateSpec(AggregateType.Max, "amount", "max_val")
        };

        using var aggOp = new AggregateOperator(scan, groupByColumns: null, aggs);
        var ctx = new QueryExecutionContext();
        aggOp.Open(ctx);

        var result = aggOp.Next();
        Assert.NotNull(result);
        Assert.Equal(1, result.RowCount);
        Assert.Equal(5, result.Schema.ColumnCount);

        // Count = 5
        Assert.Equal(5L, result.GetValue(0, 0).AsInt64());
        // Sum = 800.0
        Assert.Equal(800.0, result.GetValue(1, 0).AsFloat64(), precision: 2);
        // Avg = 160.0
        Assert.Equal(160.0, result.GetValue(2, 0).AsFloat64(), precision: 2);
        // Min = 50.0
        Assert.Equal(50.0, result.GetValue(3, 0).AsFloat64(), precision: 2);
        // Max = 300.0
        Assert.Equal(300.0, result.GetValue(4, 0).AsFloat64(), precision: 2);

        Assert.Null(aggOp.Next());
        aggOp.Close();
    }

    [Fact]
    public void AggregateOperator_GroupedAggregates_GroupsByDepartment()
    {
        var (schema, batch) = CreateSalesData();
        using var scan = new TableScanOperator(schema, new[] { batch });

        var aggs = new List<AggregateSpec>
        {
            new AggregateSpec(AggregateType.Count, null, "emp_count"),
            new AggregateSpec(AggregateType.Sum, "amount", "dept_sum")
        };

        using var aggOp = new AggregateOperator(scan, groupByColumns: new List<string> { "dept" }, aggs);
        var ctx = new QueryExecutionContext();
        aggOp.Open(ctx);

        var result = aggOp.Next();
        Assert.NotNull(result);
        Assert.Equal(2, result.RowCount); // Engineering and Marketing

        var dict = new Dictionary<string, (long Count, double Sum)>();
        for (int i = 0; i < result.RowCount; i++)
        {
            string dept = result.GetValue(0, i).AsString();
            long cnt = result.GetValue(1, i).AsInt64();
            double sum = result.GetValue(2, i).AsFloat64();
            dict[dept] = (cnt, sum);
        }

        Assert.Equal(3L, dict["Engineering"].Count);
        Assert.Equal(600.0, dict["Engineering"].Sum, precision: 2);

        Assert.Equal(2L, dict["Marketing"].Count);
        Assert.Equal(200.0, dict["Marketing"].Sum, precision: 2);

        Assert.Null(aggOp.Next());
        aggOp.Close();
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AggregateOperator_NullNumericValues_DoNotCountTowardAverageOrSum(bool allNull)
    {
        var schema = new TableSchema("nullable", new[] {
            new ColumnDescriptor("v", DataType.Float64, isNullable: true, ordinal: 0)
        });
        var values = new ColumnVector(DataType.Float64, 3);
        if (allNull) values.AppendNull(); else values.AppendDouble(2.0);
        values.AppendNull();
        if (allNull) values.AppendNull(); else values.AppendDouble(4.0);
        using var scan = new TableScanOperator(schema, new[] { new VectorBatch(schema, new[] { values }, 3) });
        using var op = new AggregateOperator(scan, null, new List<AggregateSpec> {
            new(AggregateType.Count, "v", "count_v"), new(AggregateType.Sum, "v", "sum_v"),
            new(AggregateType.Avg, "v", "avg_v")
        });
        op.Open(new QueryExecutionContext());
        var result = op.Next();
        Assert.NotNull(result);
        Assert.Equal(allNull ? 0L : 2L, result.GetValue(0, 0).AsInt64());
        if (allNull) {
            Assert.True(result.GetValue(1, 0).IsNull);
            Assert.True(result.GetValue(2, 0).IsNull);
        } else {
            Assert.Equal(6.0, result.GetValue(1, 0).AsFloat64());
            Assert.Equal(3.0, result.GetValue(2, 0).AsFloat64());
        }
    }

    [Fact]
    public void AggregateOperator_CountMinMaxPermitStringsAndIgnoreNull()
    {
        var schema = new TableSchema("words", new[] {
            new ColumnDescriptor("v", DataType.String, isNullable: true, ordinal: 0)
        });
        var values = new ColumnVector(DataType.String, 3);
        values.AppendString("zeta"); values.AppendNull(); values.AppendString("alpha");
        using var scan = new TableScanOperator(schema, new[] { new VectorBatch(schema, new[] { values }, 3) });
        using var op = new AggregateOperator(scan, null, new List<AggregateSpec> {
            new(AggregateType.Count, "v", "count_v"), new(AggregateType.Min, "v", "min_v"),
            new(AggregateType.Max, "v", "max_v")
        });
        op.Open(new QueryExecutionContext());
        var result = op.Next();
        Assert.NotNull(result);
        Assert.Equal(2L, result.GetValue(0, 0).AsInt64());
        Assert.Equal("alpha", result.GetValue(1, 0).AsString());
        Assert.Equal("zeta", result.GetValue(2, 0).AsString());
    }

    [Fact]
    public void AggregateOperator_Float32SumPreservesFractionalPart()
    {
        var schema = new TableSchema("floats", new[] {
            new ColumnDescriptor("v", DataType.Float32, isNullable: false, ordinal: 0)
        });
        var values = new ColumnVector(DataType.Float32, 2);
        values.AppendDouble(1.25); values.AppendDouble(2.5);
        using var scan = new TableScanOperator(schema, new[] { new VectorBatch(schema, new[] { values }, 2) });
        using var op = new AggregateOperator(scan, null, new List<AggregateSpec> {new(AggregateType.Sum, "v", "sum_v")});
        op.Open(new QueryExecutionContext());
        var result = op.Next();
        Assert.NotNull(result);
        Assert.Equal(3.75f, result.GetValue(0, 0).AsFloat32());
    }

    [Fact]
    public void AggregateOperator_CompositeGroupKeysKeepSecondColumnAndNullSeparate()
    {
        var schema = new TableSchema("observations", new[] {
            new ColumnDescriptor("region", DataType.String, isNullable: false, ordinal: 0),
            new ColumnDescriptor("kind", DataType.String, isNullable: true, ordinal: 1)
        });
        var regions = new ColumnVector(DataType.String, 6);
        var kinds = new ColumnVector(DataType.String, 6);
        foreach (var (region, kind) in new (string, string?)[] {
            ("north", "a"), ("north", "b"), ("north", null),
            ("north", "a"), ("south", "a"), ("north", null)
        }) {
            regions.AppendString(region);
            if (kind == null) kinds.AppendNull(); else kinds.AppendString(kind);
        }
        using var scan = new TableScanOperator(schema, new[] {new VectorBatch(schema, new[] {regions, kinds}, 6)});
        using var op = new AggregateOperator(scan, new List<string> {"region", "kind"},
            new List<AggregateSpec> {new(AggregateType.Count, null, "n")}, batchSize: 2);
        op.Open(new QueryExecutionContext());
        var groups = new Dictionary<(string, string?), long>();
        VectorBatch? batch;
        while ((batch = op.Next()) != null) {
            for (int row = 0; row < batch.RowCount; row++) {
                var kind = batch.GetValue(1, row);
                groups.Add((batch.GetValue(0, row).AsString(), kind.IsNull ? null : kind.AsString()),
                    batch.GetValue(2, row).AsInt64());
            }
        }
        Assert.Equal(4, groups.Count);
        Assert.Equal(2L, groups[("north", "a")]);
        Assert.Equal(1L, groups[("north", "b")]);
        Assert.Equal(2L, groups[("north", null)]);
        Assert.Equal(1L, groups[("south", "a")]);
    }


    [Fact]
    public void AggregateOperator_GroupFloatIdentityIsExactAndHashConsistent()
    {
        var schema = new TableSchema("samples", new[] {
            new ColumnDescriptor("v", DataType.Float64, isNullable: true, ordinal: 0)
        });
        var values = new ColumnVector(DataType.Float64, 7);
        foreach (double v in new[] { -0.0, 0.0, 1.0, 1.0 + 5e-13, double.NaN, double.NaN })
            values.AppendDouble(v);
        values.AppendNull();
        using var scan = new TableScanOperator(schema, new[] {new VectorBatch(schema, new[] {values}, 7)});
        using var op = new AggregateOperator(scan, new List<string> {"v"},
            new List<AggregateSpec> {new(AggregateType.Count, null, "n")});
        op.Open(new QueryExecutionContext());
        var batch = op.Next();
        Assert.NotNull(batch);
        Assert.Equal(5, batch.RowCount);
        var counts = new List<long>();
        for (int i = 0; i < batch.RowCount; i++) counts.Add(batch.GetValue(1, i).AsInt64());
        Assert.Equal(new long[] {1, 1, 1, 2, 2}, counts.OrderBy(x => x).ToArray());
    }

}
