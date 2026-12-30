using Slate.Core.Primitives;
using Slate.Engine.Kernel;
using Xunit;

namespace Slate.Tests;

public sealed class EngineTests
{
    [Fact]
    public void SlateDatabase_EndToEndHtap_ExecutesRelationalAndVectorQueries()
    {
        using var db = new SlateDatabase();

        // 1. Create table
        var createRes = db.Execute("CREATE TABLE documents (id INT PRIMARY KEY, title STRING, embedding VECTOR(4));");
        Assert.NotNull(createRes);
        Assert.True(db.Catalog.TableExists("documents"));

        // 2. Create HNSW index
        var indexRes = db.Execute("CREATE INDEX idx_emb ON documents USING HNSW (embedding);");
        Assert.NotNull(indexRes);

        // 3. Insert records
        var insertRes = db.Execute(@"
            INSERT INTO documents VALUES 
            (1, 'Database Systems', [1.0, 0.0, 0.0, 0.0]),
            (2, 'Machine Learning', [0.0, 1.0, 0.0, 0.0]),
            (3, 'Vector Search', [0.8, 0.2, 0.0, 0.0]);
        ");
        Assert.Equal(3, insertRes.RowsAffected);

        // 4. Relational query: SELECT id, title FROM documents WHERE id = 1;
        var selectRes = db.Execute("SELECT id, title FROM documents WHERE id = 1;");
        Assert.Single(selectRes.Rows);
        Assert.Equal(1L, selectRes.Rows[0][0].AsInt64());
        Assert.Equal("Database Systems", selectRes.Rows[0][1].AsString());

        // 5. Vector KNN search: ORDER BY embedding <-> [0.9, 0.1, 0.0, 0.0] LIMIT 1
        var knnRes = db.Execute("SELECT id, title FROM documents ORDER BY embedding <-> [0.9, 0.1, 0.0, 0.0] LIMIT 1;");
        Assert.Single(knnRes.Rows);
        // Nearest is ID 1 (Database Systems)
        Assert.Equal(1L, knnRes.Rows[0][0].AsInt64());

        // 6. EXPLAIN verification
        var explainRes = db.Execute("EXPLAIN SELECT id FROM documents WHERE id = 2;");
        Assert.NotNull(explainRes.ExplainPlan);
        Assert.Contains("LogicalScan", explainRes.ExplainPlan);
    }

    [Fact]
    public void SlateDatabase_TransactionRollback_DiscardsAbortedWrites()
    {
        using var db = new SlateDatabase();
        db.Execute("CREATE TABLE accounts (id INT PRIMARY KEY, balance INT);");

        // Transaction 1: Committed
        var tx1 = db.BeginTransaction();
        db.Execute("INSERT INTO accounts VALUES (101, 500);", tx1);
        db.CommitTransaction(tx1);

        // Verify account 101 exists
        var res1 = db.Execute("SELECT id, balance FROM accounts WHERE id = 101;");
        Assert.Single(res1.Rows);

        // Transaction 2: Aborted
        var tx2 = db.BeginTransaction();
        db.Execute("INSERT INTO accounts VALUES (102, 900);", tx2);
        db.AbortTransaction(tx2);

        // Verify account 102 was rolled back
        // In MVCC / ARIES rollback, aborted transaction versions are excluded
        var res2 = db.Execute("SELECT id, balance FROM accounts WHERE id = 102;");
        Assert.Empty(res2.Rows);
    }

    [Fact]
    public void SlateDatabase_GroupedAnalyticsUsesNativeAggregateBeforeOrderingAndLimit()
    {
        using var db = new SlateDatabase();
        db.Execute("CREATE TABLE observations (id INT PRIMARY KEY, region STRING, kind STRING, value BIGINT);");
        db.Execute("INSERT INTO observations VALUES (1, 'north', 'a', 10), (2, 'north', 'a', 20), (3, 'north', 'b', 100), (4, 'south', 'a', 40), (5, 'south', 'a', NULL), (6, 'south', 'b', 5);");
        var result = db.Execute("SELECT kind AS category, region, COUNT(*) AS n, COUNT(value) AS present, SUM(value) AS total, AVG(value) AS mean, MIN(value) AS low, MAX(value) AS high FROM observations WHERE id > 1 GROUP BY region, kind ORDER BY total DESC LIMIT 2;");
        Assert.Equal(2, result.Rows.Count);
        Assert.Equal(new[] {"category", "region", "n", "present", "total", "mean", "low", "high"},
            result.Schema.Columns.Select(c => c.Name).ToArray());
        Assert.Equal("b", result.Rows[0][0].AsString());
        Assert.Equal("north", result.Rows[0][1].AsString());
        Assert.Equal(100L, result.Rows[0][4].AsInt64());
        Assert.Equal("south", result.Rows[1][1].AsString());
        Assert.Equal(2L, result.Rows[1][2].AsInt64());
        Assert.Equal(1L, result.Rows[1][3].AsInt64());
        Assert.Equal(40L, result.Rows[1][4].AsInt64());
        Assert.Equal(40.0, result.Rows[1][5].AsFloat64());
        Assert.Equal(40L, result.Rows[1][6].AsInt64());
        Assert.Equal(40L, result.Rows[1][7].AsInt64());
        Assert.Contains("LogicalAggregate", result.ExplainPlan);
        var empty = db.Execute("SELECT COUNT(*) AS n, SUM(value) AS total FROM observations WHERE id > 99;");
        Assert.Single(empty.Rows);
        Assert.Equal(0L, empty.Rows[0][0].AsInt64());
        Assert.True(empty.Rows[0][1].IsNull);
    }

    [Fact]
    public void SlateDatabase_GroupedAnalyticsIntegerSumDoesNotRoundLargeIntegers()
    {
        using var db = new SlateDatabase();
        db.Execute("CREATE TABLE counts (id INT PRIMARY KEY, value BIGINT);");
        db.Execute("INSERT INTO counts VALUES (1, 9007199254740993), (2, 1);");
        var result = db.Execute("SELECT SUM(value) AS total FROM counts;");
        Assert.Single(result.Rows);
        Assert.Equal(9007199254740994L, result.Rows[0][0].AsInt64());
    }


    [Fact]
    public void SlateDatabase_GroupedAnalyticsRejectsUnsupportedOrAmbiguousQueries()
    {
        using var db = new SlateDatabase();
        db.Execute("CREATE TABLE counts (id INT PRIMARY KEY, kind STRING, value BIGINT);");
        foreach (string sql in new[] {
            "SELECT kind, COUNT(*) AS n FROM counts;",
            "SELECT COUNT(missing) AS n FROM counts;",
            "SELECT SUM(*) AS n FROM counts;",
            "SELECT COUNT() AS n FROM counts;",
            "SELECT SUM(kind) AS n FROM counts;",
            "SELECT COUNT(*) AS n FROM counts ORDER BY value;",
            "SELECT COUNT(*) AS n FROM counts WHERE COUNT(*) > 0;",
            "SELECT COUNT(*) + 1 AS n FROM counts;"
        })
            Assert.Throws<Slate.Core.Query.SemanticException>(() => db.Execute(sql));
        Assert.Throws<Slate.Core.Query.SemanticException>(() => db.Execute("INSERT INTO counts VALUES (NULL, 'x', 1);"));
        db.Execute("CREATE TABLE required (id INT PRIMARY KEY, value BIGINT NOT NULL);");
        Assert.Throws<Slate.Core.Query.SemanticException>(() => db.Execute("INSERT INTO required VALUES (1, NULL);"));
        db.Execute("INSERT INTO counts VALUES (1, 'x', 9223372036854775807), (2, 'x', 1);");
        Assert.Throws<OverflowException>(() => db.Execute("SELECT SUM(value) AS n FROM counts;"));
    }


    [Fact]
    public void SlateDatabase_GroupedFilterDoesNotDropCompoundOrUnaryPredicates()
    {
        using var db = new SlateDatabase();
        db.Execute("CREATE TABLE observations (id INT PRIMARY KEY, kind STRING, value BIGINT);");
        db.Execute("INSERT INTO observations VALUES (1, 'a', 10), (2, 'a', NULL), (3, 'b', 90), (4, 'b', 30);");
        var filtered = db.Execute("SELECT COUNT(*) AS n, SUM(value) AS total FROM observations WHERE kind = 'a' AND id > 0;");
        Assert.Equal(2L, filtered.Rows[0][0].AsInt64());
        Assert.Equal(10L, filtered.Rows[0][1].AsInt64());
        Assert.Contains("LogicalFilter", filtered.ExplainPlan);
        var any = db.Execute("SELECT COUNT(*) AS n FROM observations WHERE id = 1 OR id = 4;");
        Assert.Equal(2L, any.Rows[0][0].AsInt64());
        var missing = db.Execute("SELECT COUNT(*) AS n FROM observations WHERE value IS NULL;");
        Assert.Equal(1L, missing.Rows[0][0].AsInt64());
    }
}
