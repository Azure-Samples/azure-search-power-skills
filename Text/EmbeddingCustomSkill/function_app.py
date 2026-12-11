import json
import logging
import math
import os
from dataclasses import dataclass
from functools import lru_cache
from typing import Any
from urllib.parse import urlparse

import azure.functions as func
import requests
from azure.core.credentials import TokenCredential
from azure.core.exceptions import AzureError
from azure.identity import DefaultAzureCredential, ManagedIdentityCredential

app = func.FunctionApp(http_auth_level=func.AuthLevel.FUNCTION)
logger = logging.getLogger(__name__)
MAX_BATCH_SIZE = 96


@dataclass(frozen=True)
class ModelConfig:
    endpoint: str
    deployment: str
    dimensions: int
    api_version: str

    @classmethod
    def from_environment(cls) -> "ModelConfig":
        endpoint = os.environ.get("COHERE_ENDPOINT", "").strip()
        parsed = urlparse(endpoint)
        if (
            parsed.scheme != "https"
            or not parsed.hostname
            or parsed.username
            or parsed.password
            or parsed.query
            or parsed.fragment
            or not parsed.path.endswith("/providers/cohere/v2/embed")
        ):
            raise ValueError(
                "COHERE_ENDPOINT must be an HTTPS URL ending in "
                "/providers/cohere/v2/embed without credentials, query, or fragment."
            )
        deployment = os.environ.get("COHERE_DEPLOYMENT", "").strip()
        api_version = os.environ.get("COHERE_API_VERSION", "2024-05-01-preview").strip()
        if not deployment or not api_version:
            raise ValueError("COHERE_DEPLOYMENT and COHERE_API_VERSION must be nonempty.")
        try:
            dimensions = int(os.environ.get("COHERE_DIMENSIONS", "1024"))
        except ValueError as exc:
            raise ValueError("COHERE_DIMENSIONS must be a positive integer.") from exc
        if dimensions < 1:
            raise ValueError("COHERE_DIMENSIONS must be a positive integer.")
        return cls(endpoint, deployment, dimensions, api_version)


@lru_cache(maxsize=1)
def get_credential() -> TokenCredential:
    if os.environ.get("AZURE_FUNCTIONS_ENVIRONMENT") == "Development":
        return DefaultAzureCredential()
    client_id = os.environ.get("AZURE_CLIENT_ID")
    if client_id:
        return ManagedIdentityCredential(client_id=client_id)
    return ManagedIdentityCredential()


class ProviderError(RuntimeError):
    def __init__(
        self, message: str, status_code: int = 502, retry_after: str | None = None
    ) -> None:
        super().__init__(message)
        self.status_code = status_code
        self.retry_after = retry_after


def embed_texts(texts: list[str], config: ModelConfig) -> list[list[float]]:
    try:
        token = get_credential().get_token(
            "https://cognitiveservices.azure.com/.default"
        ).token
    except AzureError as exc:
        raise ProviderError("Unable to authenticate to the embedding model.", 503) from exc

    try:
        response = requests.post(
            config.endpoint,
            params={"api-version": config.api_version},
            headers={
                "Authorization": f"Bearer {token}",
                "Content-Type": "application/json",
            },
            json={
                "model": config.deployment,
                "texts": texts,
                "input_type": "search_document",
                "embedding_types": ["float"],
                "output_dimension": config.dimensions,
                "truncate": "NONE",
            },
            timeout=(5, 50),
            allow_redirects=False,
        )
    except requests.RequestException as exc:
        raise ProviderError("Embedding model transport failure.", 503) from exc

    with response:
        if response.status_code == 429 or 500 <= response.status_code <= 599:
            raise ProviderError(
                f"Embedding model temporarily unavailable (HTTP {response.status_code}).",
                429 if response.status_code == 429 else 503,
                response.headers.get("Retry-After"),
            )
        if not 200 <= response.status_code < 300:
            raise ProviderError(
                f"Embedding model rejected the request (HTTP {response.status_code})."
            )
        try:
            body = response.json()
        except ValueError as exc:
            raise ProviderError("Embedding model returned invalid JSON.") from exc

    embeddings = body.get("embeddings") if isinstance(body, dict) else None
    vectors = embeddings.get("float") if isinstance(embeddings, dict) else None
    if not isinstance(vectors, list) or len(vectors) != len(texts):
        raise ProviderError("Embedding model returned an unexpected number of vectors.")
    for vector in vectors:
        if not isinstance(vector, list) or len(vector) != config.dimensions:
            raise ProviderError("Embedding model returned an unexpected vector dimension.")
        if any(
            isinstance(value, bool)
            or not isinstance(value, (int, float))
            or not -3.4028234663852886e38 <= value <= 3.4028234663852886e38
            or not math.isfinite(value)
            for value in vector
        ):
            raise ProviderError("Embedding model returned an invalid float32 vector.")
    return vectors


def validate_request(body: Any) -> list[dict[str, Any]]:
    values = body.get("values") if isinstance(body, dict) else None
    if not isinstance(values, list) or not 1 <= len(values) <= MAX_BATCH_SIZE:
        raise ValueError(f"'values' must contain between 1 and {MAX_BATCH_SIZE} records.")
    record_ids: set[str] = set()
    for record in values:
        record_id = record.get("recordId") if isinstance(record, dict) else None
        if not isinstance(record_id, str) or not record_id.strip():
            raise ValueError("Each record must have a nonempty string recordId.")
        if record_id in record_ids:
            raise ValueError("Each recordId must be unique within the request.")
        record_ids.add(record_id)
    return values


@app.route(route="embed", methods=["POST"])
def embed(req: func.HttpRequest) -> func.HttpResponse:
    try:
        records = validate_request(req.get_json())
    except ValueError as exc:
        logger.warning("Invalid embedding skill request.")
        return func.HttpResponse(str(exc), status_code=400)

    results: list[dict[str, Any]] = []
    texts: list[str] = []
    valid_results: list[dict[str, Any]] = []
    for record in records:
        result: dict[str, Any] = {
            "recordId": record["recordId"],
            "data": {},
            "errors": None,
            "warnings": None,
        }
        data = record.get("data")
        text = data.get("text") if isinstance(data, dict) else None
        if not isinstance(text, str) or not text.strip():
            result["errors"] = [{"message": "data.text must be a nonempty string."}]
            logger.warning("Embedding skill record has missing or invalid text.")
        else:
            texts.append(text)
            valid_results.append(result)
        results.append(result)

    if texts:
        try:
            config = ModelConfig.from_environment()
        except ValueError as exc:
            logger.error("Embedding skill configuration error: %s", exc)
            return func.HttpResponse("Invalid embedding model configuration.", status_code=500)
        try:
            vectors = embed_texts(texts, config)
        except ProviderError as exc:
            logger.error("Embedding skill provider failure: %s", exc)
            headers = {"Retry-After": exc.retry_after} if exc.retry_after else None
            return func.HttpResponse(
                str(exc), status_code=exc.status_code, headers=headers
            )
        for result, vector in zip(valid_results, vectors):
            result["data"] = {"vector": vector}

    return func.HttpResponse(
        json.dumps({"values": results}, allow_nan=False),
        mimetype="application/json",
    )
