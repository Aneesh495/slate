using System.Text.Json.Nodes;
using Slate.Core.Indexing;
using Slate.Engine.Kernel;

/// <summary>Bounded synthetic workload. All results are computed by the original managed Slate engine.</summary>
public static class SlateLab
{
    private static SlateDatabase Fixture()
    {
        var db = new SlateDatabase();
        db.Execute("CREATE TABLE documents (id INT PRIMARY KEY, tag STRING, views INT);");
        for (int id = 1; id <= 12; id++)
            db.Execute($"INSERT INTO documents VALUES ({id}, '{(id % 2 == 0 ? "systems" : "storage")}', {100 + id * 137});");
        return db;
    }

    private static JsonObject Result(string sql, QueryResult result)
    {
        var columns = new JsonArray();
        foreach (var column in result.Schema.Columns) columns.Add((JsonNode?)JsonValue.Create(column.Name));
        var rows = new JsonArray();
        foreach (var row in result.Rows)
        {
            var cells = new JsonArray();
            foreach (var value in row) cells.Add((JsonNode?)JsonValue.Create(value.ToString()));
            rows.Add((JsonNode)cells);
        }
        return new JsonObject { ["query"] = sql, ["columns"] = columns, ["rows"] = rows,
            ["plan"] = result.ExplainPlan ?? "No logical plan emitted by the engine" };
    }

    public static JsonObject Query(int threshold, int limit)
    {
        if (threshold < 0 || threshold > 2000 || limit < 1 || limit > 12)
            throw new ArgumentOutOfRangeException("query parameter");
        using var db = Fixture();
        string sql = $"SELECT id, tag, views FROM documents WHERE views > {threshold} ORDER BY views DESC LIMIT {limit};";
        return Result(sql, db.Execute(sql));
    }

    public static JsonObject Rollback()
    {
        using var db = Fixture();
        const string select = "SELECT id, tag, views FROM documents WHERE id = 99;";
        var tx = db.BeginTransaction();
        db.Execute("INSERT INTO documents VALUES (99, 'speculative', 9999);", tx);
        db.AbortTransaction(tx);
        var result = Result(select, db.Execute(select));
        result["aborted"] = true;
        return result;
    }

    public static JsonObject Neighbors(int x, int y, int k)
    {
        if (x < 0 || x > 100 || y < 0 || y > 100 || k < 1 || k > 8)
            throw new ArgumentOutOfRangeException("vector parameter");
        var index = new HnswIndex(2, VectorMetric.Euclidean);
        var points = new List<(int Id, float[] Vector)>();
        for (int id = 1; id <= 24; id++)
        {
            float[] v = [(id * 23 % 91 + 4) / 100f, (id * 37 % 91 + 4) / 100f];
            points.Add((id, v));
            index.Insert(id, v);
        }
        float[] target = [x / 100f, y / 100f];
        var approximate = index.KnnSearch(target, k);
        var exact = points.Select(p => (p.Id, Distance: VectorDistance.ComputeDistance(p.Vector, target, VectorMetric.Euclidean)))
            .OrderBy(p => p.Distance).ThenBy(p => p.Id).Take(k).ToArray();
        var approxIds = approximate.Select(p => p.Id).ToHashSet();
        var exactIds = exact.Select(p => p.Id).ToHashSet();
        var all = new JsonArray();
        foreach (var p in points)
            all.Add((JsonNode)new JsonObject { ["id"] = p.Id, ["x"] = p.Vector[0], ["y"] = p.Vector[1],
                ["approx"] = approxIds.Contains(p.Id), ["exact"] = exactIds.Contains(p.Id) });
        var columns = new JsonArray("id", "HNSW squared L2", "Exact top-k");
        var rows = new JsonArray();
        foreach (var item in approximate)
            rows.Add((JsonNode)new JsonArray(item.Id.ToString(), item.Distance.ToString("G9", System.Globalization.CultureInfo.InvariantCulture),
                exactIds.Contains(item.Id) ? "yes" : "no"));
        return new JsonObject { ["query"] = $"HNSW({x}/100, {y}/100, k={k})", ["columns"] = columns,
            ["rows"] = rows, ["points"] = all, ["x"] = target[0], ["y"] = target[1],
            ["recall"] = approximate.Count(p => exactIds.Contains(p.Id)) / (double)k,
            ["plan"] = "Native HnswIndex.KnnSearch; reference ranks from native VectorDistance.ComputeDistance." };
    }

    public static void Check()
    {
        var r = Query(1000, 3);
        var rows = r["rows"]!.AsArray();
        if (rows.Count != 3 || rows[0]![0]!.GetValue<string>() != "12" ||
            rows[1]![0]!.GetValue<string>() != "11" || rows[2]![0]!.GetValue<string>() != "10")
            throw new InvalidOperationException("Ordered filtered result differs from independent fixture");
        if (Query(2000, 3)["rows"]!.AsArray().Count != 0)
            throw new InvalidOperationException("Empty selection is not empty");
        if (Rollback()["rows"]!.AsArray().Count != 0)
            throw new InvalidOperationException("Aborted write visible");
        var knn = Neighbors(27, 41, 1); // fixture point id 1 is exactly (27,41)
        if (knn["rows"]!.AsArray().Count != 1 || knn["rows"]![0]![0]!.GetValue<string>() != "1")
            throw new InvalidOperationException("HNSW self-neighbor mismatch");
        try { Query(-1, 3); throw new InvalidOperationException("Invalid control accepted"); }
        catch (ArgumentOutOfRangeException) {}
    }
}
