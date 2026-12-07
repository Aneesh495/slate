# Slate Python client

The SDK connects to a running Slate server; the wheel does not include the server.
From a checkout, install with `python -m pip install ./python`.

```python
from slate import SlateClient

client = SlateClient("http://127.0.0.1:8080")
print(client.status())
```

`client.query(sql)` returns a `QueryResult`. The optional `analytics` extra
adds the dependencies for converting results to Pandas, PyArrow, or NumPy.
The client is distributed under the MIT license included in the wheel.
