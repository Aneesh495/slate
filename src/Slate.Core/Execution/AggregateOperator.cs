using Slate.Core.Primitives;
using Slate.Core.Query;

namespace Slate.Core.Execution;

public enum AggregateType
{
    Count,
    Sum,
    Avg,
    Min,
    Max
}

public sealed record AggregateSpec(
    AggregateType Type,
    string? ArgumentColumn,
    string OutputColumnName);

internal sealed class AggregateAccumulator
{
    public long Count;
    public double Sum;
    public Int128 IntegerSum;
    public SlateValue Min = SlateValue.Null;
    public SlateValue Max = SlateValue.Null;

    public void Update(SlateValue val, AggregateType type)
    {
        // Every SQL-style aggregate here ignores null arguments. COUNT(*)
        // is represented by a non-null synthetic argument by the operator.
        if (val.IsNull) return;
        Count++;

        // Only SUM and AVG need numeric conversion. COUNT and ordered extrema
        // also accept nonnumeric values, without attempting to cast them.
        switch (type)
        {
            case AggregateType.Sum:
                if (val.Type is DataType.Float64 or DataType.Float32) Sum += val.AsFloat64();
                else IntegerSum += val.AsInt64();
                break;
            case AggregateType.Avg:
                Sum += val.AsFloat64();
                break;
            case AggregateType.Min:
                if (Min.IsNull || val.CompareTo(Min) < 0) Min = val;
                break;
            case AggregateType.Max:
                if (Max.IsNull || val.CompareTo(Max) > 0) Max = val;
                break;
        }
    }

    public SlateValue Finalize(AggregateType type, DataType outputType)
    {
        switch (type)
        {
            case AggregateType.Count:
                return SlateValue.FromInt64(Count);
            case AggregateType.Sum:
                if (Count == 0) return SlateValue.Null;
                return outputType switch
                {
                    DataType.Float64 => SlateValue.FromFloat64(Sum),
                    DataType.Float32 => SlateValue.FromFloat32((float)Sum),
                    _ => SlateValue.FromInt64(checked((long)IntegerSum))
                };
            case AggregateType.Avg:
                if (Count == 0) return SlateValue.Null;
                return SlateValue.FromFloat64(Sum / Count);
            case AggregateType.Min:
                return Min;
            case AggregateType.Max:
                return Max;
            default:
                return SlateValue.Null;
        }
    }
}

// GROUP BY needs an equivalence relation and a matching hash, unlike
// approximate scalar comparison. Typed float keys use exact numeric equality
// (signed zero coalesces, NaNs share a group); binary/vector keys are structural.
internal sealed class AggregateGroupKeyComparer : IEqualityComparer<SlateValue[]>
{
    public bool Equals(SlateValue[]? left, SlateValue[]? right)
    {
        if (ReferenceEquals(left, right)) return true;
        if (left is null || right is null || left.Length != right.Length) return false;
        for (int i = 0; i < left.Length; i++)
        {
            var a = left[i];
            var b = right[i];
            if (a.IsNull || b.IsNull)
            {
                if (a.IsNull != b.IsNull) return false;
                continue;
            }
            if (a.Type != b.Type) return false;
            bool equal = a.Type switch
            {
                DataType.Float32 or DataType.Float64 => a.AsFloat64().Equals(b.AsFloat64()),
                DataType.Binary => a.AsBinary().AsSpan().SequenceEqual(b.AsBinary()),
                DataType.VectorFloat32 => a.AsVector().SequenceEqual(b.AsVector()),
                _ => a.Equals(b)
            };
            if (!equal) return false;
        }
        return true;
    }

    public int GetHashCode(SlateValue[] row)
    {
        var hash = new HashCode();
        foreach (var key in row)
        {
            if (key.IsNull) { hash.Add(0); continue; }
            hash.Add(key.Type);
            switch (key.Type)
            {
                case DataType.Float32:
                case DataType.Float64:
                    hash.Add(key.AsFloat64());
                    break;
                case DataType.Binary:
                    foreach (byte b in key.AsBinary()) hash.Add(b);
                    break;
                case DataType.VectorFloat32:
                    foreach (float value in key.AsVector()) hash.Add(value);
                    break;
                default:
                    hash.Add(key);
                    break;
            }
        }
        return hash.ToHashCode();
    }
}

/// <summary>
/// Vectorized aggregation operator computing global or grouped aggregations (COUNT, SUM, AVG, MIN, MAX).
/// </summary>
public sealed class AggregateOperator : PhysicalOperatorBase
{
    private readonly IPhysicalOperator _child;
    private readonly List<string> _groupByColumns;
    private readonly List<AggregateSpec> _aggregates;
    private readonly int _batchSize;

    private readonly Dictionary<SlateValue[], AggregateAccumulator[]> _groupedTable = new(new AggregateGroupKeyComparer());
    private AggregateAccumulator[]? _globalAccumulators;

    private List<SlateValue[]>? _materializedResults;
    private int _cursor;

    public override TableSchema Schema { get; }
    public override IReadOnlyList<IPhysicalOperator> Children => new[] { _child };

    public AggregateOperator(
        IPhysicalOperator child,
        List<string>? groupByColumns,
        List<AggregateSpec> aggregates,
        int batchSize = 1024)
    {
        _child = child ?? throw new ArgumentNullException(nameof(child));
        _groupByColumns = groupByColumns ?? new List<string>();
        _aggregates = aggregates ?? throw new ArgumentNullException(nameof(aggregates));
        _batchSize = batchSize > 0 ? batchSize : 1024;

        var outCols = new List<ColumnDescriptor>();
        int ord = 0;

        foreach (var grp in _groupByColumns)
        {
            var origCol = _child.Schema[grp];
            outCols.Add(new ColumnDescriptor(grp, origCol.Type, isNullable: origCol.IsNullable, ordinal: ord++, vectorDimension: origCol.VectorDimension));
        }

        foreach (var agg in _aggregates)
        {
            DataType aggType = ResultType(agg.Type, agg.ArgumentColumn != null
                ? _child.Schema[agg.ArgumentColumn].Type : DataType.Int64);

            outCols.Add(new ColumnDescriptor(agg.OutputColumnName, aggType, isNullable: true, ordinal: ord++));
        }

        Schema = new TableSchema("aggregated", outCols);
    }

    public static DataType ResultType(AggregateType type, DataType argumentType) => type switch
    {
        AggregateType.Count => DataType.Int64,
        AggregateType.Avg => DataType.Float64,
        AggregateType.Sum when argumentType is DataType.Int8 or DataType.Int16 or DataType.Int32 or DataType.Int64 => DataType.Int64,
        _ => argumentType
    };

    protected override void OnOpen()
    {
        _cursor = 0;
        _groupedTable.Clear();
        _globalAccumulators = new AggregateAccumulator[_aggregates.Count];
        for (int i = 0; i < _aggregates.Count; i++) _globalAccumulators[i] = new AggregateAccumulator();

        // Resolve argument column ordinals
        var argOrdinals = new int[_aggregates.Count];
        for (int i = 0; i < _aggregates.Count; i++)
        {
            argOrdinals[i] = _aggregates[i].ArgumentColumn != null
                ? _child.Schema[_aggregates[i].ArgumentColumn!].Ordinal
                : -1;
        }

        int[] groupOrdinals = _groupByColumns.Select(name => _child.Schema[name].Ordinal).ToArray();
        var scratchKey = new SlateValue[groupOrdinals.Length];

        // Drain child batches
        while (true)
        {
            var batch = _child.Next();
            if (batch == null) break;

            for (int r = 0; r < batch.SelectedCount; r++)
            {
                int actualRow = batch.SelectionVector != null ? batch.SelectionVector[r] : r;

                if (_groupByColumns.Count == 0)
                {
                    // Global aggregation
                    for (int a = 0; a < _aggregates.Count; a++)
                    {
                        var val = argOrdinals[a] >= 0 ? batch.Columns[argOrdinals[a]].GetValue(actualRow) : SlateValue.FromInt64(1);
                        _globalAccumulators[a].Update(val, _aggregates[a].Type);
                    }
                }
                else
                {
                    // Grouped aggregation
                    for (int g = 0; g < groupOrdinals.Length; g++)
                        scratchKey[g] = batch.Columns[groupOrdinals[g]].GetValue(actualRow);
                    if (!_groupedTable.TryGetValue(scratchKey, out var accs))
                    {
                        accs = new AggregateAccumulator[_aggregates.Count];
                        for (int i = 0; i < _aggregates.Count; i++) accs[i] = new AggregateAccumulator();
                        // Only allocate a retained key when a new group appears.
                        _groupedTable.Add((SlateValue[])scratchKey.Clone(), accs);
                    }

                    for (int a = 0; a < _aggregates.Count; a++)
                    {
                        var val = argOrdinals[a] >= 0 ? batch.Columns[argOrdinals[a]].GetValue(actualRow) : SlateValue.FromInt64(1);
                        accs[a].Update(val, _aggregates[a].Type);
                    }
                }
            }
        }

        // Finalize rows into _materializedResults
        _materializedResults = new List<SlateValue[]>();

        if (_groupByColumns.Count == 0)
        {
            var row = new SlateValue[_aggregates.Count];
            for (int a = 0; a < _aggregates.Count; a++)
            {
                row[a] = _globalAccumulators[a].Finalize(_aggregates[a].Type, Schema.Columns[a].Type);
            }
            _materializedResults.Add(row);
        }
        else
        {
            foreach (var kvp in _groupedTable)
            {
                var row = new SlateValue[Schema.ColumnCount];
                Array.Copy(kvp.Key, row, kvp.Key.Length);
                for (int a = 0; a < _aggregates.Count; a++)
                {
                    int outputOrdinal = _groupByColumns.Count + a;
                    row[outputOrdinal] = kvp.Value[a].Finalize(_aggregates[a].Type, Schema.Columns[outputOrdinal].Type);
                }
                _materializedResults.Add(row);
            }
        }
    }

    protected override VectorBatch? OnNext()
    {
        if (_materializedResults == null || _cursor >= _materializedResults.Count)
            return null;

        int count = Math.Min(_batchSize, _materializedResults.Count - _cursor);
        var cols = new ColumnVector[Schema.ColumnCount];
        for (int c = 0; c < Schema.ColumnCount; c++)
        {
            cols[c] = new ColumnVector(Schema[c].Type, count);
        }

        for (int i = 0; i < count; i++)
        {
            var row = _materializedResults[_cursor + i];
            for (int c = 0; c < Schema.ColumnCount; c++)
            {
                cols[c].AppendValue(row[c]);
            }
        }

        _cursor += count;
        return new VectorBatch(Schema, cols, count);
    }

    protected override void OnClose()
    {
        _groupedTable.Clear();
        _materializedResults = null;
        _cursor = 0;
    }
}
