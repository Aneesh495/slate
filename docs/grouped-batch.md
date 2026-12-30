# Installed grouped analytics batch

Slate's native `--batch-json` mode runs one JSON array of 1 to 256 XQL statement strings in an isolated, in-memory database. The file is limited to one MiB. The supported statements are CREATE TABLE, INSERT and SELECT; explicit transaction commands, update/delete, and silently ignored trailing clauses are rejected. It is not a durable multi-statement transaction or a complete SQL dialect.

```json
[
  "CREATE TABLE facts (id INT PRIMARY KEY, tag STRING, value BIGINT);",
  "INSERT INTO facts VALUES (1, 'alpha', 9007199254740993), (2, 'alpha', 1), (3, 'beta', NULL);",
  "SELECT tag, COUNT(*) AS n, SUM(value) AS total FROM facts GROUP BY tag ORDER BY total DESC;"
]
```

Save as `batch.json` and run from the repository:

```sh
dotnet publish src/Slate.Cli/Slate.Cli.csproj -c Release --no-self-contained -o /tmp/slate-batch
dotnet /tmp/slate-batch/Slate.Cli.dll --batch-json batch.json
python3 tools/verify_batch_cli.py /tmp/slate-batch
```

The command writes a single `slate-batch-v1` JSON report with statement sequence, named typed columns, rows and rows affected. Integers (including timestamp microseconds) are decimal strings, so a consumer cannot silently round a 64-bit aggregate through binary64. Floating point values are JSON numbers, null values are JSON null, and binary values are base64. A syntax/input failure exits 2, an execution or serialization failure exits 1, and no partial report is printed. Run with a fresh framework-compatible .NET runtime. The independent acceptance script copies the published CLI to another directory, executes a real synthetic grouped workload, compares full typed values to literal Python aggregation, and verifies repeatability and rejected batches.

The native CI produces a framework-dependent `slate-grouped-cli-evidence` ZIP, not a universal self-contained executable. It packs the published runtime files, the verifier, license, documentation, exact source head/tree and SHA-256 manifest. The job builds the archive twice from the same published inputs and compares the bytes; then extracts and repeats the full acceptance away from the checkout.

After extracting the kit with a compatible .NET runtime installed, use:

```sh
sha256sum --check SHA256SUMS
python3 verify_batch_cli.py bin
dotnet bin/Slate.Cli.dll --batch-json batch.json
```
