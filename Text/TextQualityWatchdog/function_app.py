"""Text quality watchdog custom skill for Foundry IQ (Azure AI Search).

Scores extracted text with a fine-tuned BERT model (ONNX) and flags text that's likely garbled.
The model runs inside the function app, so the skill doesn't call any other service.
"""

import json
import logging
from pathlib import Path
from threading import Lock
from typing import Any, Callable

import azure.functions as func

from Watchdog.PreprocessData import normalize_text, truncate_text

logger = logging.getLogger(__name__)

MODEL_DIR = Path(__file__).parent / "Watchdog" / "Model"
MAX_TOKENS = 128

app = func.FunctionApp(http_auth_level=func.AuthLevel.FUNCTION)


class Scorer:
    """Wraps the tokenizer and ONNX session. Loaded once per worker process."""

    def __init__(self, model_dir: Path = MODEL_DIR):
        # Import here so tests that inject a fake scorer don't need the native packages.
        import onnxruntime as ort
        from tokenizers import BertWordPieceTokenizer

        self._tokenizer = BertWordPieceTokenizer(str(model_dir / "bert-base-uncased-vocab.txt"))
        self._tokenizer.enable_padding(pad_id=0, pad_token="[PAD]", length=MAX_TOKENS)
        self._tokenizer.enable_truncation(max_length=MAX_TOKENS)
        self._session = ort.InferenceSession(str(model_dir / "watchdog_model.onnx"), providers=["CPUExecutionProvider"])

    def score(self, text: str) -> int:
        from Watchdog.Predict import get_ids_and_masks, predict

        input_ids, attention_masks = get_ids_and_masks(self._tokenizer, truncate_text(normalize_text(text), MAX_TOKENS))
        return int(predict(self._session, input_ids, attention_masks)[0])


_scorer_lock = Lock()
_scorer: Scorer | None = None


def get_scorer() -> Scorer:
    global _scorer
    with _scorer_lock:
        if _scorer is None:
            _scorer = Scorer()
        return _scorer


def process_record(record: dict[str, Any], scorer_factory: Callable[[], Any]) -> dict[str, Any]:
    output: dict[str, Any] = {"recordId": record["recordId"], "data": {}, "errors": [], "warnings": []}
    text = record["data"].get("text")
    if text is not None and not isinstance(text, str):
        output["errors"].append({"message": "Input 'text' must be a string."})
        return output
    if not text or not text.strip():
        output["warnings"].append({"message": "Input 'text' is empty, so the text wasn't scored."})
        return output
    try:
        output["data"]["text_quality_warning"] = scorer_factory().score(text)
    except Exception:  # Each record reports its own failure.
        logger.exception("Unexpected error for record %s.", record["recordId"])
        output["errors"].append({"message": "Unexpected error while scoring the text."})
    return output


def handle_request(body: Any, scorer_factory: Callable[[], Any] = get_scorer) -> tuple[int, Any]:
    values = body.get("values") if isinstance(body, dict) else None
    if not isinstance(values, list) or not all(
        isinstance(record, dict) and isinstance(record.get("recordId"), str) and isinstance(record.get("data"), dict)
        for record in values
    ):
        return 400, "The request body must contain a 'values' array of records with 'recordId' and 'data'."
    return 200, {"values": [process_record(record, scorer_factory) for record in values]}


@app.route(route="text-quality-watchdog", methods=["POST"])
def text_quality_watchdog(req: func.HttpRequest) -> func.HttpResponse:
    try:
        body = req.get_json()
    except ValueError:
        return func.HttpResponse("The request body must be valid JSON.", status_code=400)
    status, result = handle_request(body)
    if status != 200:
        return func.HttpResponse(result, status_code=status)
    return func.HttpResponse(json.dumps(result, ensure_ascii=False), mimetype="application/json")
