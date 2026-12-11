"""Chat completion custom skill for Foundry IQ (Azure AI Search).

Calls a chat model deployed in Azure OpenAI or Microsoft Foundry through the OpenAI v1 API.
The function authenticates with Microsoft Entra ID, so no model API key is stored in settings.
"""

import base64
import binascii
import json
import logging
import os
from concurrent.futures import ThreadPoolExecutor
from functools import lru_cache
from pathlib import Path
from typing import Any, Callable

import azure.functions as func
import openai
from azure.core.exceptions import ClientAuthenticationError
from azure.identity import DefaultAzureCredential, ManagedIdentityCredential, get_bearer_token_provider

logger = logging.getLogger(__name__)

TOKEN_SCOPE = "https://cognitiveservices.azure.com/.default"
SCENARIOS = ("summarization", "entity-recognition", "image-captioning")
MAX_CONCURRENCY = 8
PROMPTS_PATH = Path(__file__).with_name("custom_prompts.json")

app = func.FunctionApp(http_auth_level=func.AuthLevel.FUNCTION)


class RecordError(Exception):
    """A problem with one record that is reported in the record's errors."""


@lru_cache(maxsize=1)
def get_credential():
    # Azure sets IDENTITY_ENDPOINT when a managed identity is available.
    if os.environ.get("IDENTITY_ENDPOINT"):
        return ManagedIdentityCredential()
    return DefaultAzureCredential()


@lru_cache(maxsize=1)
def get_client() -> openai.OpenAI:
    endpoint = os.environ.get("AZURE_OPENAI_ENDPOINT", "").strip().rstrip("/")
    if not endpoint.startswith("https://"):
        raise RuntimeError("AZURE_OPENAI_ENDPOINT must be the HTTPS endpoint of the Azure OpenAI or Foundry resource.")
    timeout = float(os.environ.get("MODEL_TIMEOUT_SECONDS", "60"))
    return openai.OpenAI(
        base_url=f"{endpoint}/openai/v1/",
        api_key=get_bearer_token_provider(get_credential(), TOKEN_SCOPE),
        timeout=timeout,
        max_retries=2,
    )


@lru_cache(maxsize=1)
def load_prompts() -> dict[str, str]:
    with PROMPTS_PATH.open(encoding="utf-8") as file:
        return json.load(file)


def build_messages(scenario: str, data: dict[str, Any], prompts: dict[str, str]) -> list[dict[str, Any]]:
    if scenario in ("summarization", "entity-recognition"):
        text = data.get("text")
        if not isinstance(text, str) or not text.strip():
            raise RecordError("Input 'text' is required.")
        prompt_key = "summarize-default-system-prompt" if scenario == "summarization" else "entity-recognition-default-system-prompt"
        return [
            {"role": "system", "content": prompts[prompt_key]},
            {"role": "user", "content": text},
        ]

    image = data.get("image")
    if not isinstance(image, dict) or not isinstance(image.get("data"), str) or not isinstance(image.get("contentType", "image/jpeg"), str):
        raise RecordError("Input 'image' must contain Base64 'data' and an optional string 'contentType'.")
    image = {**image, "contentType": image.get("contentType", "image/jpeg")}
    try:
        base64.b64decode(image["data"], validate=True)
    except (binascii.Error, ValueError):
        raise RecordError("Input 'image.data' isn't valid Base64.") from None
    return [
        {"role": "system", "content": prompts["image-captioning-default-system-prompt"]},
        {
            "role": "user",
            "content": [
                {"type": "image_url", "image_url": {"url": f"data:{image['contentType']};base64,{image['data']}"}},
                {"type": "text", "text": prompts["image-captioning-user-prompt"]},
            ],
        },
    ]


def complete(client: openai.OpenAI, scenario: str, messages: list[dict[str, Any]]) -> dict[str, Any]:
    options: dict[str, Any] = {
        "model": os.environ.get("AZURE_OPENAI_DEPLOYMENT", ""),
        "messages": messages,
        "max_completion_tokens": int(os.environ.get("MAX_COMPLETION_TOKENS", "1024")),
    }
    if scenario == "entity-recognition":
        options["response_format"] = {"type": "json_object"}
    choices = client.chat.completions.create(**options).choices
    if choices and choices[0].finish_reason == "length":
        raise RecordError("The model response was truncated by the completion token limit.")
    if choices and choices[0].finish_reason == "content_filter":
        raise RecordError("The model response was blocked or truncated by content filtering.")
    content = choices[0].message.content if choices else None
    if not content or not content.strip():
        raise RecordError("The model returned no visible content.")

    if scenario == "summarization":
        return {"generative-summary": content}
    if scenario == "image-captioning":
        return {"generative-caption": content}
    try:
        entities = json.loads(content).get("entities")
    except (json.JSONDecodeError, AttributeError):
        entities = None
    if not isinstance(entities, list) or not all(isinstance(entity, str) for entity in entities):
        raise RecordError("The model didn't return a JSON object with an 'entities' array of strings.")
    return {"entities": entities}


def describe_error(error: Exception) -> str:
    # Never echo provider response bodies; they can include request content.
    if isinstance(error, RecordError):
        return str(error)
    if isinstance(error, openai.RateLimitError):
        return "The model deployment is rate limited (status 429). Retry later or increase the deployment quota."
    if isinstance(error, openai.APITimeoutError):
        return "The model request timed out."
    if isinstance(error, openai.APIStatusError):
        return f"The model request failed (status {error.status_code}). Check the endpoint, deployment name, and the identity's role assignment."
    if isinstance(error, openai.APIConnectionError):
        return "Couldn't connect to the model endpoint."
    if isinstance(error, ClientAuthenticationError):
        return "Couldn't get a Microsoft Entra token for the model endpoint."
    if isinstance(error, RuntimeError):
        return str(error)
    return "Unexpected error while calling the model."


def process_record(record: dict[str, Any], scenario: str, prompts: dict[str, str], client_factory: Callable[[], openai.OpenAI]) -> dict[str, Any]:
    output: dict[str, Any] = {"recordId": record["recordId"], "data": {}, "errors": [], "warnings": []}
    try:
        output["data"] = complete(client_factory(), scenario, build_messages(scenario, record["data"], prompts))
    except Exception as error:  # Each record reports its own failure.
        if not isinstance(error, (RecordError, openai.OpenAIError, ClientAuthenticationError, RuntimeError)):
            logger.exception("Unexpected error for record %s.", record["recordId"])
        else:
            logger.warning("Record %s failed: %s", record["recordId"], type(error).__name__)
        output["errors"].append({"message": describe_error(error)})
    return output


def handle_request(body: Any, scenario: str | None, client_factory: Callable[[], openai.OpenAI] = get_client) -> tuple[int, Any]:
    if scenario not in SCENARIOS:
        return 400, f"The 'scenario' header must be one of: {', '.join(SCENARIOS)}."
    values = body.get("values") if isinstance(body, dict) else None
    if not isinstance(values, list) or not all(
        isinstance(record, dict) and isinstance(record.get("recordId"), str) and isinstance(record.get("data"), dict)
        for record in values
    ):
        return 400, "The request body must contain a 'values' array of records with 'recordId' and 'data'."
    if not values:
        return 200, {"values": []}

    prompts = load_prompts()
    with ThreadPoolExecutor(max_workers=min(len(values), MAX_CONCURRENCY)) as executor:
        results = list(executor.map(lambda record: process_record(record, scenario, prompts, client_factory), values))
    return 200, {"values": results}


@app.route(route="custom_skill", methods=["POST"])
def custom_skill(req: func.HttpRequest) -> func.HttpResponse:
    try:
        body = req.get_json()
    except ValueError:
        return func.HttpResponse("The request body must be valid JSON.", status_code=400)
    status, result = handle_request(body, req.headers.get("scenario"))
    if status != 200:
        return func.HttpResponse(result, status_code=status)
    return func.HttpResponse(json.dumps(result), mimetype="application/json")


@app.route(route="health", methods=["GET"], auth_level=func.AuthLevel.ANONYMOUS)
def health(req: func.HttpRequest) -> func.HttpResponse:
    return func.HttpResponse(json.dumps({"status": "Healthy"}), mimetype="application/json")