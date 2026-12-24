import io
import unittest
from unittest.mock import patch
from urllib.error import HTTPError

from slate.client import QueryResult, SlateClient, SlateError

class TestQueryResult(unittest.TestCase):
    def test_query_result_formatting_and_dict(self):
        cols = ["id", "name", "embedding"]
        rows = [
            [1, "Alice", [0.1, 0.2, 0.3]],
            [2, "Bob", [0.4, 0.5, 0.6]]
        ]
        res = QueryResult(cols, rows, rows_affected=2, execution_time_ms=1.45)

        self.assertEqual(len(res), 2)
        d = res.to_dict()
        self.assertEqual(d["id"], [1, 2])
        self.assertEqual(d["name"], ["Alice", "Bob"])
        self.assertEqual(d["embedding"][0], [0.1, 0.2, 0.3])

    def test_to_dict_rejects_rows_wider_than_the_schema(self):
        result = QueryResult(["value"], [[1, 2]], 1, 0.0)
        with self.assertRaisesRegex(ValueError, "more values than columns"):
            result.to_dict()

    def test_to_dict_rejects_duplicate_column_names(self):
        result = QueryResult(["value", "value"], [[1, 2], [3, 4]], 2, 0.0)
        self.assertEqual(list(result), [[1, 2], [3, 4]])
        with self.assertRaisesRegex(ValueError, "Duplicate column name 'value'.*alias"):
            result.to_dict()

    def test_numpy_rejects_ambiguous_vector_column(self):
        result = QueryResult(["embedding", "embedding"], [[[1, 2], [3, 4]]], 1, 0.0)
        numpy = unittest.mock.Mock()
        with patch.dict("sys.modules", {"numpy": numpy}):
            with self.assertRaisesRegex(ValueError, "Duplicate column name 'embedding'.*alias"):
                result.to_numpy_vectors("embedding")
        numpy.array.assert_not_called()

    def test_numpy_uses_the_aliased_vector_column(self):
        result = QueryResult(["first", "second"], [[[1, 2], [3, 4]], [[5, 6], None]], 2, 0.0)
        numpy = unittest.mock.Mock()
        numpy.array.return_value.ndim = 2
        with patch.dict("sys.modules", {"numpy": numpy}):
            self.assertIs(result.to_numpy_vectors("second"), numpy.array.return_value)
        numpy.array.assert_called_once_with([[3, 4]], dtype=numpy.float32)

    def test_numpy_treats_a_short_row_like_an_explicit_null(self):
        result = QueryResult(["id", "embedding"], [[1], [2, None], [3, [4, 5]], []], 4, 0.0)
        numpy = unittest.mock.Mock()
        numpy.array.return_value.ndim = 2
        with patch.dict("sys.modules", {"numpy": numpy}):
            self.assertIs(result.to_numpy_vectors("embedding"), numpy.array.return_value)
        numpy.array.assert_called_once_with([[4, 5]], dtype=numpy.float32)

    def test_numpy_rejects_scalar_or_nested_matrix_columns(self):
        for values, rank in (([[0.5], [1.5]], 1), ([ [[[1, 2], [3, 4]]] ], 3)):
            with self.subTest(rank=rank):
                result = QueryResult(["embedding"], values, len(values), 0.0)
                numpy = unittest.mock.Mock()
                numpy.array.return_value.ndim = rank
                with patch.dict("sys.modules", {"numpy": numpy}):
                    with self.assertRaisesRegex(ValueError, "one-dimensional vectors"):
                        result.to_numpy_vectors("embedding")

    def test_numpy_keeps_an_empty_embedding_result_two_dimensional(self):
        numpy = unittest.mock.Mock()
        with patch.dict("sys.modules", {"numpy": numpy}):
            for rows in ([], [[None], [None]]):
                with self.subTest(rows=rows):
                    result = QueryResult(["embedding"], rows, len(rows), 0.0)
                    self.assertIs(result.to_numpy_vectors("embedding"), numpy.empty.return_value)
        self.assertEqual(numpy.empty.call_args_list, [
            unittest.mock.call((0, 0), dtype=numpy.float32),
            unittest.mock.call((0, 0), dtype=numpy.float32),
        ])

    def test_query_result_iteration(self):
        cols = ["x"]
        rows = [[10], [20], [30]]
        res = QueryResult(cols, rows, rows_affected=3, execution_time_ms=0.5)

        collected = [r[0] for r in res]
        self.assertEqual(collected, [10, 20, 30])

    def test_slate_error_exception(self):
        with self.assertRaises(SlateError):
            raise SlateError("Table not found")

class TestWireJson(unittest.TestCase):
    def test_outbound_nonfinite_value_is_rejected_before_transport(self):
        client = SlateClient()
        with patch("urllib.request.urlopen", return_value=io.BytesIO(b"{}")) as transport:
            for value in (float("nan"), float("inf"), float("-inf")):
                with self.subTest(value=value):
                    with self.assertRaisesRegex(SlateError, "payload must be valid JSON"):
                        client.query("SELECT 1", tx_id=value)
            transport.assert_not_called()
            self.assertEqual(len(client.query("SELECT 1", tx_id=42)), 0)
            self.assertEqual(transport.call_args.args[0].data, b'{"sql": "SELECT 1", "tx_id": 42}')

    def test_invalid_transaction_ids_never_reach_query_transport(self):
        client = SlateClient()
        with patch("urllib.request.urlopen", return_value=io.BytesIO(b"{}")) as transport:
            for value in (True, False, "42", -1, 1.0, 2**64, [], {}):
                with self.subTest(value=value), self.assertRaisesRegex(SlateError, "tx_id"):
                    client.query("UPDATE items SET price = 1", tx_id=value)
            transport.assert_not_called()
            self.assertEqual(len(client.query("SELECT 1", tx_id=2**64 - 1)), 0)
            self.assertIn(b'"tx_id": 18446744073709551615', transport.call_args.args[0].data)

    def test_status_rejects_non_json_numeric_literals(self):
        for literal in (b"NaN", b"Infinity", b"-Infinity"):
            with self.subTest(literal=literal):
                body = io.BytesIO(b'{"metric":' + literal + b'}')
                with patch("urllib.request.urlopen", return_value=body):
                    with self.assertRaisesRegex(SlateError, "expected UTF-8 JSON"):
                        SlateClient().status()
                self.assertTrue(body.closed)

    def test_status_accepts_normal_json_values(self):
        with patch("urllib.request.urlopen", return_value=io.BytesIO(
            b'{"metric":0.25,"label":"NaN","state":null}'
        )):
            self.assertEqual(SlateClient().status(), {"metric": 0.25, "label": "NaN", "state": None})


class TestTransactionContext(unittest.TestCase):
    def test_body_failure_remains_primary_if_rollback_also_fails(self):
        client = SlateClient()
        body_error = ValueError("invalid application input")
        rollback_error = SlateError("rollback unavailable")
        with patch.object(client, "_post", side_effect=[
            {"tx_id": 7, "read_timestamp": 42}, rollback_error,
        ]) as post:
            with self.assertRaises(ValueError) as raised:
                with client.transaction() as session:
                    raise body_error
        self.assertIs(raised.exception, body_error)
        self.assertIs(raised.exception.__cause__, rollback_error)
        self.assertTrue(session.is_active)
        self.assertEqual(post.call_args_list, [
            unittest.mock.call("/v1/tx/begin", {}),
            unittest.mock.call("/v1/tx/abort", {"tx_id": 7}),
        ])

    def test_successful_rollback_preserves_the_body_exception(self):
        client = SlateClient()
        body_error = ValueError("invalid application input")
        with patch.object(client, "_post", side_effect=[
            {"tx_id": 7, "read_timestamp": 42}, {},
        ]) as post:
            with self.assertRaises(ValueError) as raised:
                with client.transaction() as session:
                    raise body_error
        self.assertIs(raised.exception, body_error)
        self.assertIsNone(raised.exception.__cause__)
        self.assertFalse(session.is_active)
        post.assert_called_with("/v1/tx/abort", {"tx_id": 7})


class TestSlateHttpErrors(unittest.TestCase):
    def test_begin_rejects_malformed_transaction_metadata(self):
        for payload in (b'{}', b'{"tx_id":true,"read_timestamp":2}',
                        b'{"tx_id":2,"read_timestamp":null}'):
            with self.subTest(payload=payload):
                with patch("slate.client.urllib.request.urlopen") as urlopen:
                    response = urlopen.return_value.__enter__.return_value
                    response.read.return_value = payload
                    with self.assertRaisesRegex(SlateError, "Invalid Slate transaction metadata"):
                        SlateClient().begin_transaction()

    def test_begin_rejects_transaction_metadata_outside_unsigned_wire_range(self):
        import json
        for field in ("tx_id", "read_timestamp"):
            for value in (-1, 2**64):
                payload = {"tx_id": 7, "read_timestamp": 42, field: value}
                with self.subTest(field=field, value=value), patch(
                    "urllib.request.urlopen", return_value=io.BytesIO(json.dumps(payload).encode())
                ):
                    with self.assertRaisesRegex(SlateError, "Invalid Slate transaction metadata"):
                        SlateClient().begin_transaction()
        with patch("urllib.request.urlopen", return_value=io.BytesIO(
            b'{"tx_id":18446744073709551615,"read_timestamp":0}'
        )):
            session = SlateClient().begin_transaction()
            self.assertEqual(session.tx_id, 2**64 - 1)
            self.assertEqual(session.read_timestamp, 0)

    def test_duplicate_json_members_are_rejected(self):
        for payload in (b'{"columns":[],"columns":["a"],"rows":[[1]]}',
                        b'{"columns":["a"],"rows":[[{"x":1,"x":2}]]}',
                        b'{"tx_id":1,"tx_id":2,"read_timestamp":3}'):
            with self.subTest(payload=payload), patch(
                "urllib.request.urlopen", return_value=io.BytesIO(payload)
            ):
                with self.assertRaisesRegex(SlateError, "Invalid Slate response"):
                    SlateClient().query("SELECT 1")

    def test_query_rejects_malformed_result_fields(self):
        for payload, field in (
            (b'{"columns":[7]}', "columns"),
            (b'{"rows":null}', "rows"),
            (b'{"rows":[{"value":1}]}', "rows"),
            (b'{"rows_affected":true}', "rows_affected"),
            (b'{"execution_time_ms":"fast"}', "execution_time_ms"),
            (b'{"execution_time_ms":1e999}', "execution_time_ms"),
            (b'{"explain":[]}', "explain"),
        ):
            with self.subTest(field=field, payload=payload):
                with patch("slate.client.urllib.request.urlopen") as urlopen:
                    urlopen.return_value.__enter__.return_value.read.return_value = payload
                    with self.assertRaisesRegex(SlateError, field):
                        SlateClient().query("SELECT 1")

    def test_query_rejects_values_without_column_names(self):
        for body in (b'{"columns":["a"],"rows":[[1,2]]}',
                     b'{"rows":[[1]]}'):
            with self.subTest(body=body), patch("urllib.request.urlopen", return_value=io.BytesIO(body)):
                with self.assertRaisesRegex(SlateError, "more values than columns"):
                    SlateClient().query("SELECT 1")

    def test_query_preserves_default_fields_and_short_rows(self):
        with patch("slate.client.urllib.request.urlopen") as urlopen:
            response = urlopen.return_value.__enter__.return_value
            response.read.return_value = b'{"columns":["a","b"],"rows":[[1]],"execution_time_ms":2}'
            result = SlateClient().query("SELECT 1")
        self.assertEqual(result.to_dict(), {"a": [1], "b": [None]})
        self.assertEqual(result.rows_affected, 0)
        self.assertEqual(result.execution_time_ms, 2)
        self.assertIsNone(result.explain)

    def assert_query_error(self, body, message):
        response = HTTPError(
            "http://127.0.0.1:8080/v1/query", 400, "Bad Request", {},
            io.BytesIO(body),
        )
        with patch("slate.client.urllib.request.urlopen", side_effect=response):
            with self.assertRaises(SlateError) as raised:
                SlateClient().query("SELECT missing")
        self.assertEqual(str(raised.exception), message)

    def test_error_response_closes_for_get_and_post(self):
        for path in ("GET", "POST"):
            with self.subTest(path=path):
                stream = io.BytesIO(b'{"error":"Unavailable"}')
                response = HTTPError(
                    "http://127.0.0.1:8080", 503, "Service Unavailable", {}, stream
                )
                client = SlateClient()
                call = client.status if path == "GET" else lambda: client.query("SELECT 1")
                with patch("slate.client.urllib.request.urlopen", side_effect=response):
                    with self.assertRaisesRegex(SlateError, "Unavailable"):
                        call()
                self.assertTrue(stream.closed)

    def test_query_uses_structured_error_message(self):
        self.assert_query_error(b'{"error":"Unknown column"}', "Unknown column")

    def test_query_falls_back_to_http_reason_when_error_field_is_missing(self):
        self.assert_query_error(b'{"detail":"Missing error field"}', "HTTP 400: Bad Request")

    def test_query_preserves_unstructured_response(self):
        self.assert_query_error(b'Bad gateway body', "HTTP 400: Bad gateway body")


if __name__ == "__main__":
    unittest.main()
