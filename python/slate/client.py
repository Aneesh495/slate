import json
import math
import urllib.request
import urllib.error
from typing import List, Dict, Any, Optional, Union

class SlateError(Exception):
    """Base exception for Slate database operations."""
    pass

class QueryResult:
    """Encapsulates the tabular and vector results of an executed XQL query."""
    def __init__(self, columns: List[str], rows: List[List[Any]], rows_affected: int, execution_time_ms: float, explain: Optional[str] = None):
        self.columns = columns
        self.rows = rows
        self.rows_affected = rows_affected
        self.execution_time_ms = execution_time_ms
        self.explain = explain

    def __len__(self) -> int:
        return len(self.rows)

    def __iter__(self):
        return iter(self.rows)

    def __repr__(self) -> str:
        return f"<QueryResult columns={self.columns} rows={len(self.rows)} time={self.execution_time_ms:.2f}ms>"

    def to_dict(self) -> Dict[str, List[Any]]:
        """Convert uniquely named columns to lists; alias duplicate names in XQL."""
        result: Dict[str, List[Any]] = {}
        for col in self.columns:
            if col in result:
                raise ValueError(f"Duplicate column name '{col}'; alias columns in the query before converting.")
            result[col] = []
        for row in self.rows:
            if len(row) > len(self.columns):
                raise ValueError("Query result row has more values than columns.")
            for idx, col in enumerate(self.columns):
                val = row[idx] if idx < len(row) else None
                result[col].append(val)
        return result

    def to_pandas(self):
        """Converts query result to a pandas.DataFrame if pandas is installed."""
        try:
            import pandas as pd
            return pd.DataFrame(self.rows, columns=self.columns)
        except ImportError:
            raise ImportError("pandas is required for to_pandas(). Install via: pip install pandas")

    def to_arrow(self):
        """Converts query result to a pyarrow.Table if pyarrow is installed."""
        try:
            import pyarrow as pa
            return pa.Table.from_pydict(self.to_dict())
        except ImportError:
            raise ImportError("pyarrow is required for to_arrow(). Install via: pip install pyarrow")

    def to_numpy_vectors(self, vector_column: str):
        """Return a 2D float32 array, or shape (0, 0) when no non-null vectors establish a width."""
        try:
            import numpy as np
        except ImportError:
            raise ImportError("numpy is required for to_numpy_vectors(). Install via: pip install numpy")

        if vector_column not in self.columns:
            raise ValueError(f"Column '{vector_column}' not found in query result.")

        if self.columns.count(vector_column) > 1:
            raise ValueError(
                f"Duplicate column name '{vector_column}'; alias columns in the query before converting."
            )
        col_idx = self.columns.index(vector_column)
        vectors = [row[col_idx] for row in self.rows if col_idx < len(row) and row[col_idx] is not None]
        if not vectors:
            return np.empty((0, 0), dtype=np.float32)
        array = np.array(vectors, dtype=np.float32)
        if array.ndim != 2:
            raise ValueError(f"Column '{vector_column}' must contain one-dimensional vectors.")
        return array


class Transaction:
    """Manages an active ACID transaction session on the Slate server."""
    def __init__(self, client: "SlateClient", tx_id: int, read_timestamp: int):
        self.client = client
        self.tx_id = tx_id
        self.read_timestamp = read_timestamp
        self.is_active = True

    def query(self, sql: str) -> QueryResult:
        if not self.is_active:
            raise SlateError(f"Transaction {self.tx_id} is no longer active.")
        return self.client.query(sql, tx_id=self.tx_id)

    def commit(self):
        if not self.is_active:
            return
        self.client._post("/v1/tx/commit", {"tx_id": self.tx_id})
        self.is_active = False

    def abort(self):
        if not self.is_active:
            return
        self.client._post("/v1/tx/abort", {"tx_id": self.tx_id})
        self.is_active = False

    def __enter__(self):
        return self

    def __exit__(self, exc_type, exc_val, exc_tb):
        if exc_type is not None:
            try:
                self.abort()
            except Exception as rollback_error:
                # Cleanup can fail too. Keep the application error catchable
                # and attach the rollback failure for diagnostics.
                raise exc_val.with_traceback(exc_tb) from rollback_error
        else:
            self.commit()


def _is_uint64(value: Any) -> bool:
    return type(value) is int and 0 <= value < 2**64


def _reject_json_constant(value: str) -> None:
    raise ValueError(f"Non-JSON numeric literal: {value}")


def _unique_object(pairs):
    result = {}
    for key, value in pairs:
        if key in result:
            raise ValueError(f"Duplicate JSON member: {key}")
        result[key] = value
    return result


def _decode_response(data: bytes) -> Dict[str, Any]:
    try:
        result = json.loads(data.decode("utf-8"), parse_constant=_reject_json_constant, object_pairs_hook=_unique_object)
    except ValueError as exc:
        raise SlateError("Invalid Slate response: expected UTF-8 JSON") from exc
    if not isinstance(result, dict):
        raise SlateError("Invalid Slate response: expected a JSON object")
    return result


def _http_error(error: urllib.error.HTTPError) -> SlateError:
    with error:
        raw = error.read().decode("utf-8", errors="replace")
    try:
        body = json.loads(raw)
    except json.JSONDecodeError:
        body = None
    if isinstance(body, dict):
        message = body.get("error")
        if isinstance(message, str) and message.strip():
            return SlateError(message)
        return SlateError(f"HTTP {error.code}: {error.reason}")
    return SlateError(f"HTTP {error.code}: {raw or error.reason}")


class SlateClient:
    """Official HTTP and IPC client for the Slate HTAP database engine."""
    def __init__(self, endpoint: str = "http://127.0.0.1:8080"):
        self.endpoint = endpoint.rstrip("/")

    def _post(self, path: str, payload: Dict[str, Any]) -> Dict[str, Any]:
        url = f"{self.endpoint}{path}"
        try:
            data = json.dumps(payload, allow_nan=False).encode("utf-8")
        except (TypeError, ValueError) as exc:
            raise SlateError("Slate request payload must be valid JSON") from exc
        req = urllib.request.Request(url, data=data, headers={"Content-Type": "application/json"})
        try:
            with urllib.request.urlopen(req, timeout=30) as resp:
                return _decode_response(resp.read())
        except urllib.error.HTTPError as e:
            raise _http_error(e) from e
        except SlateError:
            raise
        except Exception as e:
            raise SlateError(f"Failed to connect to Slate server at {self.endpoint}: {e}")

    def _get(self, path: str) -> Dict[str, Any]:
        url = f"{self.endpoint}{path}"
        req = urllib.request.Request(url, headers={"Accept": "application/json"})
        try:
            with urllib.request.urlopen(req, timeout=30) as resp:
                return _decode_response(resp.read())
        except urllib.error.HTTPError as e:
            raise _http_error(e) from e
        except SlateError:
            raise
        except Exception as e:
            raise SlateError(f"Failed to connect to Slate server: {e}") from e

    def query(self, sql: str, tx_id: Optional[int] = None) -> QueryResult:
        """Executes an XQL query against Slate."""
        payload: Dict[str, Any] = {"sql": sql}
        if tx_id is not None:
            # The server ignores nonnumeric IDs, accidentally executing a
            # supposedly transactional query outside its transaction.
            if not _is_uint64(tx_id):
                raise SlateError("Slate request payload must be valid JSON: tx_id must be an unsigned 64-bit integer")
            payload["tx_id"] = tx_id

        res = self._post("/v1/query", payload)
        columns = res.get("columns", [])
        rows = res.get("rows", [])
        rows_affected = res.get("rows_affected", 0)
        execution_time_ms = res.get("execution_time_ms", 0.0)
        explain = res.get("explain")
        if not isinstance(columns, list) or not all(isinstance(c, str) for c in columns):
            raise SlateError("Invalid Slate query result: columns must be an array of strings")
        if not isinstance(rows, list) or not all(isinstance(row, list) for row in rows):
            raise SlateError("Invalid Slate query result: rows must be an array of arrays")
        if any(len(row) > len(columns) for row in rows):
            raise SlateError("Invalid Slate query result: row has more values than columns")
        if type(rows_affected) is not int:
            raise SlateError("Invalid Slate query result: rows_affected must be an integer")
        if type(execution_time_ms) not in (int, float):
            raise SlateError("Invalid Slate query result: execution_time_ms must be a number")
        try:
            finite_time = math.isfinite(execution_time_ms)
        except OverflowError:
            finite_time = False
        if not finite_time:
            raise SlateError("Invalid Slate query result: execution_time_ms must be finite")
        if explain is not None and not isinstance(explain, str):
            raise SlateError("Invalid Slate query result: explain must be a string or null")
        return QueryResult(columns, rows, rows_affected, execution_time_ms, explain)

    def begin_transaction(self) -> Transaction:
        """Begins a new ACID snapshot-isolated transaction."""
        res = self._post("/v1/tx/begin", {})
        tx_id = res.get("tx_id")
        read_timestamp = res.get("read_timestamp")
        if not _is_uint64(tx_id) or not _is_uint64(read_timestamp):
            raise SlateError("Invalid Slate transaction metadata: expected unsigned 64-bit integer tx_id and read_timestamp")
        return Transaction(self, tx_id=tx_id, read_timestamp=read_timestamp)

    def transaction(self) -> Transaction:
        """Context manager for beginning a transaction with auto-commit or auto-abort."""
        return self.begin_transaction()

    def status(self) -> Dict[str, Any]:
        """Fetches runtime server status and metrics."""
        return self._get("/v1/status")

    def catalog(self) -> List[Dict[str, Any]]:
        """Fetches catalog tables and indexes."""
        return self._get("/v1/catalog").get("tables", [])
