#!/usr/bin/env python3
"""Independent acceptance for the published framework-dependent Slate CLI."""
import collections
import json
import shutil
import subprocess
import sys
import tempfile
from pathlib import Path


def run(binary_dir):
    with tempfile.TemporaryDirectory() as tmp:
        root = Path(tmp)
        installed = root / "relocated"
        shutil.copytree(binary_dir, installed)
        dll = installed / "Slate.Cli.dll"
        assert dll.exists()
        scripts = root / "queries"
        scripts.mkdir()
        data = scripts / "batch.json"

        def invoke(statements, expected_code=0):
            data.write_text(statements if isinstance(statements, str) else json.dumps(statements))
            result = subprocess.run(["dotnet", str(dll), "--batch-json", str(data)],
                                    cwd=scripts, capture_output=True, text=True, timeout=20)
            assert result.returncode == expected_code, (result.returncode, result.stdout, result.stderr)
            if expected_code:
                assert not result.stdout.strip(), result.stdout
                assert "Batch" in result.stderr and "Unhandled exception" not in result.stderr, result.stderr
                return None
            assert not result.stderr.strip(), result.stderr
            output = json.loads(result.stdout)
            assert output["schema"] == "slate-batch-v1"
            assert [r["statement"] for r in output["results"]] == list(range(1, len(statements) + 1))
            return output["results"], result.stdout

        fixtures = [
            (1, "north", "a", 9007199254740993),
            (2, "north", "a", 1),
            (3, "north", "b", 10),
            (4, "south", "a", None),
            (5, "south", "a", 40),
            (6, "south", "b", -5),
            (7, "north", None, 7),
            (8, "east", "c;d", None),
        ]
        def sql(v):
            if v is None:
                return "NULL"
            return "'"+v+"'" if isinstance(v, str) else str(v)
        insert = "INSERT INTO facts VALUES " + ", ".join("(" + ", ".join(map(sql, r)) + ")" for r in fixtures) + ";"
        statements = [
            "CREATE TABLE facts (id INT PRIMARY KEY, region STRING, kind STRING, value BIGINT);",
            insert,
            "SELECT kind AS category, region, COUNT(*) AS n, COUNT(value) AS present, SUM(value) AS total FROM facts GROUP BY region, kind;",
            "SELECT region, kind, SUM(value) AS total FROM facts WHERE id > 0 GROUP BY region, kind ORDER BY total DESC LIMIT 2;",
            "SELECT COUNT(*) AS n, SUM(value) AS total FROM facts WHERE id > 99;",
            "SELECT AVG(value) AS mean, MIN(value) AS low, MAX(value) AS high FROM facts WHERE region = 'south' AND kind = 'a';",
            "SELECT id, kind FROM facts WHERE kind = 'c;d';",
        ]
        got, text = invoke(statements)
        assert invoke(statements)[1] == text, "fresh process report was not deterministic"
        groups = collections.defaultdict(list)
        for _, region, kind, value in fixtures:
            groups[(kind, region)].append(value)
        expected = {}
        for key, values in groups.items():
            present = [v for v in values if v is not None]
            expected[key] = (str(len(values)), str(len(present)), str(sum(present)) if present else None)
        assert [c["name"] for c in got[2]["columns"]] == ["category", "region", "n", "present", "total"]
        assert [c["type"] for c in got[2]["columns"]] == ["String","String","Int64","Int64","Int64"]
        actual = {(row[0], row[1]): tuple(row[2:]) for row in got[2]["rows"]}
        assert len(got[2]["rows"]) == len(expected) and actual == expected
        ranked = sorted(((int(v[2]), k) for k, v in expected.items() if v[2] is not None), reverse=True)
        assert got[3]["rows"] == [[region, kind, str(total)] for total, (kind, region) in ranked[:2]]
        assert got[4]["rows"] == [["0", None]]
        assert got[5]["rows"] == [[40.0, "40", "40"]], got[5]
        assert got[6]["rows"] == [["8", "c;d"]]
        assert got[1]["rowsAffected"] == len(fixtures)
        for rejected in [
            "not-json", "{}","null","[null]", "[]", json.dumps([""]*257),
            json.dumps(["CREATE TABLE a (id INT PRIMARY KEY); SELECT id FROM a;"]),
            json.dumps(["BEGIN TRANSACTION;"]),
            json.dumps(["SELECT tag FROM facts GROUP BY tag HAVING COUNT(*) > 1"]),
            "[" + " "*(1024*1024) + "]",
        ]:
            invoke(rejected, 2)
        invoke(["SELECT id FROM absent;"], 1)
        invoke(["CREATE TABLE t (id INT PRIMARY KEY, v BIGINT);",
                "INSERT INTO t VALUES (1, 9223372036854775807), (2, 1);",
                "SELECT SUM(v) AS total FROM t;"], 1)
        print(f"relocated Slate CLI: {len(expected)} exact groups, {len(statements)} statements, "
              "large integers/null/order/limit/quoted-semicolon controls, 12 invalid batches rejected")


if __name__ == "__main__":
    run(Path(sys.argv[1]).resolve())
