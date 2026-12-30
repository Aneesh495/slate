using Slate.Core.Execution;
using Slate.Core.Primitives;

namespace Slate.Core.Query;

/// <summary>Bind the supported single-table aggregate subset once, for
/// both semantic checking and the native logical/physical plan.</summary>
internal sealed record AggregateQueryBinding(
    List<string> Groups,
    List<AggregateSpec> Aggregates,
    TableSchema AggregateSchema,
    List<SelectItem> Projection,
    TableSchema ProjectionSchema)
{
    private static AggregateType? Kind(string name) => name.ToUpperInvariant() switch
    {
        "COUNT" => AggregateType.Count,
        "SUM" => AggregateType.Sum,
        "AVG" => AggregateType.Avg,
        "MIN" => AggregateType.Min,
        "MAX" => AggregateType.Max,
        _ => null
    };

    private static bool ContainsAggregate(ExpressionNode expr) => expr switch
    {
        FunctionCallExpression fn => Kind(fn.FunctionName).HasValue || fn.Arguments.Any(ContainsAggregate),
        BinaryExpression binary => ContainsAggregate(binary.Left) || ContainsAggregate(binary.Right),
        UnaryExpression unary => ContainsAggregate(unary.Operand),
        VectorDistanceExpression dist => ContainsAggregate(dist.Left) || ContainsAggregate(dist.Right),
        _ => false
    };

    public static bool Applies(SelectStatement select) =>
        select.GroupBy is { Count: > 0 } ||
        select.Projections.Any(p => ContainsAggregate(p.Expression)) ||
        (select.Where != null && ContainsAggregate(select.Where)) ||
        (select.OrderBy?.Any(o => ContainsAggregate(o.Expression)) ?? false);

    public static AggregateQueryBinding Bind(SelectStatement select, TableSchema source)
    {
        if (select.Joins is { Count: > 0 })
            throw new SemanticException("Aggregate queries currently support one source table.");
        if (select.Where != null && ContainsAggregate(select.Where))
            throw new SemanticException("WHERE cannot contain aggregate functions.");

        ColumnDescriptor Resolve(ExpressionNode expr)
        {
            if (expr is not ColumnReferenceExpression column || column.ColumnName == "*")
                throw new SemanticException("Grouping and aggregate arguments require a source column.");
            if (column.TableName != null &&
                !string.Equals(column.TableName, select.FromTable, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(column.TableName, select.FromAlias, StringComparison.OrdinalIgnoreCase))
                throw new SemanticException($"Unknown source qualifier '{column.TableName}'.");
            return source.FindColumn(column.ColumnName) ??
                throw new SemanticException($"Column '{column.ColumnName}' not found.");
        }

        var groups = new List<string>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var internalColumns = new List<ColumnDescriptor>();
        foreach (var expr in select.GroupBy ?? new List<ExpressionNode>())
        {
            var column = Resolve(expr);
            if (!names.Add(column.Name))
                throw new SemanticException($"Repeated grouping column '{column.Name}'.");
            groups.Add(column.Name);
            internalColumns.Add(column);
        }

        var specs = new List<AggregateSpec>();
        var projects = new List<SelectItem>();
        var projected = new List<ColumnDescriptor>();
        var outputNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < select.Projections.Count; i++)
        {
            var item = select.Projections[i];
            string internalName;
            string outputName;
            DataType outputType;
            int dimension = 0;
            if (item.Expression is FunctionCallExpression fn && Kind(fn.FunctionName) is AggregateType type)
            {
                if (fn.Arguments.Count != 1)
                    throw new SemanticException($"Aggregate '{fn.FunctionName}' requires exactly one argument.");
                ColumnDescriptor? argument = null;
                if (fn.Arguments[0] is ColumnReferenceExpression { ColumnName: "*", TableName: null })
                {
                    if (type != AggregateType.Count)
                        throw new SemanticException("Only COUNT accepts '*'.");
                }
                else argument = Resolve(fn.Arguments[0]);
                if (type is AggregateType.Sum or AggregateType.Avg)
                {
                    if (argument == null || !argument.Type.IsNumeric() || argument.Type == DataType.Decimal128)
                        throw new SemanticException($"Aggregate '{fn.FunctionName}' requires a supported numeric column.");
                }
                if ((type is AggregateType.Min or AggregateType.Max) &&
                    (argument!.Type is DataType.Binary or DataType.VectorFloat32 or DataType.Decimal128))
                    throw new SemanticException("MIN/MAX requires an ordered scalar column.");
                internalName = $"__slate_aggregate_{i}";
                while (!names.Add(internalName)) internalName += "_";
                outputName = item.Alias ?? $"col_{i}";
                outputType = AggregateOperator.ResultType(type, argument?.Type ?? DataType.Int64);
                specs.Add(new AggregateSpec(type, argument?.Name, internalName));
                internalColumns.Add(new ColumnDescriptor(internalName, outputType, isNullable: true));
            }
            else
            {
                var column = Resolve(item.Expression);
                if (!groups.Contains(column.Name, StringComparer.OrdinalIgnoreCase))
                    throw new SemanticException($"Column '{column.Name}' must appear in GROUP BY.");
                internalName = column.Name;
                outputName = item.Alias ?? column.Name;
                outputType = column.Type;
                dimension = column.VectorDimension;
            }
            if (!outputNames.Add(outputName))
                throw new SemanticException($"Duplicate output name '{outputName}'.");
            projects.Add(new SelectItem(new ColumnReferenceExpression(null, internalName), outputName));
            projected.Add(new ColumnDescriptor(outputName, outputType, isNullable: true, vectorDimension: dimension));
        }
        foreach (var order in select.OrderBy ?? new List<OrderByClause>())
        {
            if (order.Expression is not ColumnReferenceExpression c || c.TableName != null ||
                !outputNames.Contains(c.ColumnName))
                throw new SemanticException("Aggregate ORDER BY must name a projected column or alias.");
        }
        if (internalColumns.Count == 0) throw new SemanticException("Aggregate SELECT requires at least one output.");
        return new AggregateQueryBinding(groups, specs,
            new TableSchema("aggregated", internalColumns),
            projects, new TableSchema("projected", projected));
    }
}