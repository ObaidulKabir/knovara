"""Tests for document-processing worker authentication (WorkerTokenProvider and Api)."""

from __future__ import annotations

import importlib.util
import sys
import types
from datetime import datetime, timedelta, timezone
from pathlib import Path

try:
    import httpx
    HAS_REAL_HTTPX = True
except ModuleNotFoundError:
    HAS_REAL_HTTPX = False

    class _FakeTransportError(Exception):
        pass

    class _FakeHTTPStatusError(Exception):
        def __init__(self, message: str, request=None, response=None):
            super().__init__(message)
            self.request = request
            self.response = response

    class _FakeUrl:
        def __init__(self, full: str):
            self._full = full
            self.path = "/" + full.split("://", 1)[-1].split("/", 1)[-1].split("?")[0] if "://" in full else full

        def __str__(self) -> str:
            return self._full

    class _FakeRequest:
        def __init__(self, method: str, url: str, headers: dict[str, str] | None = None):
            self.method = method
            self.url = _FakeUrl(url)
            self.headers = headers or {}

    class _FakeResponse:
        def __init__(self, status_code: int, json=None, content: bytes = b""):
            self.status_code = status_code
            self._json = json
            self.content = content
            self.text = content.decode("utf-8", errors="replace")
            self.request = None

        def json(self):
            return self._json

        def raise_for_status(self):
            if self.status_code >= 400:
                raise _FakeHTTPStatusError(f"HTTP {self.status_code}", request=self.request, response=self)

    class _FakeMockTransport:
        def __init__(self, handler):
            self.handler = handler

    class _FakeClient:
        def __init__(self, base_url: str = "", timeout: float = 30, headers: dict[str, str] | None = None, transport=None):
            self.base_url = base_url.rstrip("/")
            self.headers = dict(headers or {})
            self.transport = transport

        def __enter__(self):
            return self

        def __exit__(self, *_exc):
            return None

        def close(self):
            return None

        def request(self, method: str, path: str, headers: dict[str, str] | None = None, **_kwargs):
            merged = {**self.headers, **(headers or {})}
            full_url = path if "://" in path else f"{self.base_url}{path}"
            req = _FakeRequest(method, full_url, merged)
            resp = self.transport.handler(req)
            resp.request = req
            return resp

        def post(self, path: str, **kwargs):
            return self.request("POST", path, **kwargs)

    httpx = types.ModuleType("httpx")
    httpx.TransportError = _FakeTransportError
    httpx.HTTPStatusError = _FakeHTTPStatusError
    httpx.Request = _FakeRequest
    httpx.Response = _FakeResponse
    httpx.MockTransport = _FakeMockTransport
    httpx.Client = _FakeClient
    sys.modules["httpx"] = httpx


def _load_worker_module():
    stub_names = [
        "pika",
        "docling",
        "docling.datamodel",
        "docling.datamodel.base_models",
        "docling.datamodel.pipeline_options",
        "docling.document_converter",
        "docling_core",
        "docling_core.types",
        "docling_core.types.doc",
        "tokenizers",
    ]
    for name in stub_names:
        if name not in sys.modules:
            sys.modules[name] = types.ModuleType(name)

    sys.modules["docling.datamodel.base_models"].InputFormat = types.SimpleNamespace(PDF="pdf")
    sys.modules["docling.datamodel.pipeline_options"].PdfPipelineOptions = object
    sys.modules["docling.document_converter"].DocumentConverter = object
    sys.modules["docling.document_converter"].PdfFormatOption = object
    sys.modules["docling_core.types.doc"].DocItemLabel = types.SimpleNamespace(
        PAGE_HEADER=1, PAGE_FOOTER=2, DOCUMENT_INDEX=3,
        PARAGRAPH=4, TEXT=5, LIST_ITEM=6, CODE=7, FORMULA=8,
        CAPTION=9, FOOTNOTE=10,
    )
    sys.modules["docling_core.types.doc"].PictureItem = object
    sys.modules["docling_core.types.doc"].SectionHeaderItem = object
    sys.modules["docling_core.types.doc"].TableItem = object
    sys.modules["docling_core.types.doc"].TitleItem = object
    sys.modules["tokenizers"].Tokenizer = object

    worker_path = Path(__file__).with_name("worker.py")
    spec = importlib.util.spec_from_file_location("knovara_worker_under_test", worker_path)
    module = importlib.util.module_from_spec(spec)
    assert spec and spec.loader
    sys.modules["knovara_worker_under_test"] = module
    spec.loader.exec_module(module)
    return module


worker = _load_worker_module()


def test_static_jwt_provider_returns_configured_token():
    provider = worker.WorkerTokenProvider(static_jwt="static-worker-jwt")
    assert provider.is_configured is True
    assert provider.can_refresh is False
    assert provider.get_token() == "static-worker-jwt"


def test_control_plane_token_provider_caches_and_refreshes():
    calls = 0

    def handler(request: httpx.Request) -> httpx.Response:
        nonlocal calls
        calls += 1
        assert str(request.url) == "http://cp.test/api/service/token"
        expires = (datetime.now(timezone.utc) + timedelta(minutes=15)).isoformat().replace("+00:00", "Z")
        return httpx.Response(200, json={"accessToken": f"jwt-{calls}", "expiresAt": expires})

    cp_client = httpx.Client(transport=httpx.MockTransport(handler))
    provider = worker.WorkerTokenProvider(
        control_plane_url="http://cp.test",
        worker_id="wrk_1",
        worker_secret="sec_1",
        client=cp_client,
    )

    assert provider.get_token() == "jwt-1"
    assert provider.get_token() == "jwt-1"
    assert calls == 1

    provider.invalidate()
    assert provider.get_token() == "jwt-2"
    assert calls == 2


def test_api_sends_bearer_token_and_retries_once_on_401():
    token_calls = 0
    api_calls: list[tuple[str, str, str | None, str | None]] = []

    def cp_handler(request: httpx.Request) -> httpx.Response:
        nonlocal token_calls
        token_calls += 1
        expires = (datetime.now(timezone.utc) + timedelta(minutes=15)).isoformat().replace("+00:00", "Z")
        return httpx.Response(200, json={"accessToken": f"tok-{token_calls}", "expiresAt": expires})

    def api_handler(request: httpx.Request) -> httpx.Response:
        auth = request.headers.get("Authorization")
        tenant = request.headers.get("X-Tenant-Id")
        api_calls.append((request.method, request.url.path, tenant, auth))
        if auth == "Bearer tok-1":
            return httpx.Response(401)
        if request.url.path.endswith("/version"):
            return httpx.Response(200, json={"changed": True})
        if request.url.path.endswith("/content"):
            return httpx.Response(200, content=b"hello")
        if request.url.path.endswith("/nodes"):
            return httpx.Response(200, json={"resourceId": "r1"})
        return httpx.Response(204)

    provider = worker.WorkerTokenProvider(
        control_plane_url="http://cp.test",
        worker_id="wrk_1",
        worker_secret="sec_1",
        client=httpx.Client(transport=httpx.MockTransport(cp_handler)),
    )
    api_client = httpx.Client(base_url="http://api.test", transport=httpx.MockTransport(api_handler))

    with worker.Api("acme", token_provider=provider, client=api_client) as api:
        assert api.version_changed("r1", "sha256:" + "a" * 64) is True
        assert api.download_upload("r1") == b"hello"
        api.submit("r1", "sha256:" + "a" * 64, [])
        api.fail("r1", "boom")

    assert token_calls == 2
    assert api_calls[0] == ("POST", "/api/resources/r1/version", "acme", "Bearer tok-1")
    assert api_calls[1] == ("POST", "/api/resources/r1/version", "acme", "Bearer tok-2")
    assert api_calls[2] == ("GET", "/api/resources/r1/content", "acme", "Bearer tok-2")
    assert api_calls[3] == ("POST", "/api/resources/r1/nodes", "acme", "Bearer tok-2")
    assert api_calls[4] == ("POST", "/api/resources/r1/failure", "acme", "Bearer tok-2")
