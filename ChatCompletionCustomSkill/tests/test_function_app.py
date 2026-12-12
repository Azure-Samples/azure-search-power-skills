import json
import os
import sys
import unittest
from pathlib import Path
from types import SimpleNamespace
from unittest import mock

try:
    import httpx2 as httpx  # openai 3.x HTTP client
except ImportError:  # pragma: no cover
    import httpx
import openai

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import function_app  # noqa: E402


class FakeClient:
    def __init__(self, content="result", error=None, *, has_choice=True, finish_reason="stop"):
        self.calls = []
        self.content = content
        self.error = error
        self.has_choice = has_choice
        self.finish_reason = finish_reason
        self.chat = SimpleNamespace(completions=SimpleNamespace(create=self.create))

    def create(self, **options):
        self.calls.append(options)
        if self.error:
            raise self.error
        choices = [SimpleNamespace(message=SimpleNamespace(content=self.content), finish_reason=self.finish_reason)] if self.has_choice else []
        return SimpleNamespace(choices=choices)


def body(*records):
    return {"values": [{"recordId": str(index), "data": data} for index, data in enumerate(records)]}


@mock.patch.dict(os.environ, {"AZURE_OPENAI_DEPLOYMENT": "gpt-test"})
class HandleRequestTests(unittest.TestCase):
    def test_summarization_returns_summary_per_record(self):
        client = FakeClient("short summary")
        status, result = function_app.handle_request(body({"text": "long text"}), "summarization", lambda: client)

        self.assertEqual(200, status)
        self.assertEqual({"recordId": "0", "data": {"generative-summary": "short summary"}, "errors": [], "warnings": []}, result["values"][0])
        self.assertEqual("gpt-test", client.calls[0]["model"])
        self.assertEqual("long text", client.calls[0]["messages"][1]["content"])
        self.assertNotIn("temperature", client.calls[0])

    def test_entity_recognition_requests_and_parses_json(self):
        client = FakeClient('{"entities": ["Contoso", "Seattle"]}')
        _, result = function_app.handle_request(body({"text": "Contoso is in Seattle."}), "entity-recognition", lambda: client)

        self.assertEqual({"entities": ["Contoso", "Seattle"]}, result["values"][0]["data"])
        self.assertEqual({"type": "json_object"}, client.calls[0]["response_format"])

    def test_entity_recognition_reports_invalid_model_output(self):
        _, result = function_app.handle_request(body({"text": "x"}), "entity-recognition", lambda: FakeClient("Contoso, Seattle"))

        self.assertIn("entities", result["values"][0]["errors"][0]["message"])

    def test_entity_recognition_rejects_non_string_items(self):
        for entity in (None, {"name": "Contoso"}, 42, True, ["Contoso"]):
            with self.subTest(entity=entity):
                client = FakeClient(json.dumps({"entities": ["Seattle", entity]}))
                status, result = function_app.handle_request(body({"text": "source text"}), "entity-recognition", lambda: client)

                self.assertEqual(200, status)
                self.assertEqual(
                    {"recordId": "0", "data": {}, "errors": [{"message": "The model didn't return a JSON object with an 'entities' array of strings."}], "warnings": []},
                    result["values"][0],
                )

    def test_entity_recognition_accepts_an_empty_array(self):
        _, result = function_app.handle_request(body({"text": "source text"}), "entity-recognition", lambda: FakeClient('{"entities": []}'))

        self.assertEqual({"recordId": "0", "data": {"entities": []}, "errors": [], "warnings": []}, result["values"][0])

    def test_nonempty_truncated_completions_are_record_errors(self):
        inputs = {
            "summarization": ({"text": "source text"}, "Incomplete summary"),
            "image-captioning": ({"image": {"data": "aGVsbG8=", "contentType": "image/png"}}, "Incomplete caption"),
            "entity-recognition": ({"text": "source text"}, '{"entities": ["Contoso"]}'),
        }
        for scenario, (data, content) in inputs.items():
            with self.subTest(scenario=scenario):
                client = FakeClient(content, finish_reason="length")
                status, result = function_app.handle_request(body(data), scenario, lambda: client)

                self.assertEqual(200, status)
                self.assertEqual(
                    {"recordId": "0", "data": {}, "errors": [{"message": "The model response was truncated by the completion token limit."}], "warnings": []},
                    result["values"][0],
                )

    def test_image_captioning_sends_data_url(self):
        client = FakeClient("a caption")
        image = {"data": "aGVsbG8=", "contentType": "image/png"}
        _, result = function_app.handle_request(body({"image": image}), "image-captioning", lambda: client)

        self.assertEqual({"generative-caption": "a caption"}, result["values"][0]["data"])
        self.assertEqual("data:image/png;base64,aGVsbG8=", client.calls[0]["messages"][1]["content"][0]["image_url"]["url"])

    def test_empty_completions_are_record_errors(self):
        inputs = {
            "summarization": {"text": "source text"},
            "image-captioning": {"image": {"data": "aGVsbG8=", "contentType": "image/png"}},
            "entity-recognition": {"text": "source text"},
        }
        for scenario, data in inputs.items():
            for content, has_choice in ((None, True), ("", True), (" \n", True), (None, False)):
                with self.subTest(scenario=scenario, content=content, has_choice=has_choice):
                    client = FakeClient(content, has_choice=has_choice)
                    status, result = function_app.handle_request(body(data), scenario, lambda: client)

                    self.assertEqual(200, status)
                    self.assertEqual(
                        {"recordId": "0", "data": {}, "errors": [{"message": "The model returned no visible content."}], "warnings": []},
                        result["values"][0],
                    )

    def test_record_validation_errors_dont_fail_other_records(self):
        client = FakeClient("ok")
        _, result = function_app.handle_request(body({"text": ""}, {"text": "fine"}), "summarization", lambda: client)

        self.assertEqual("Input 'text' is required.", result["values"][0]["errors"][0]["message"])
        self.assertEqual({"generative-summary": "ok"}, result["values"][1]["data"])

    def test_invalid_image_is_a_record_error(self):
        _, result = function_app.handle_request(
            body({"image": {"data": "not base64!", "contentType": "image/png"}}), "image-captioning", FakeClient)

        self.assertIn("Base64", result["values"][0]["errors"][0]["message"])

    def test_provider_errors_are_sanitized(self):
        request = httpx.Request("POST", "https://example.openai.azure.com/openai/v1/chat/completions")
        throttled = openai.RateLimitError("secret body", response=httpx.Response(429, request=request), body=None)
        forbidden = openai.PermissionDeniedError("secret body", response=httpx.Response(403, request=request), body=None)

        for error, expected in ((throttled, "429"), (forbidden, "403")):
            _, result = function_app.handle_request(body({"text": "x"}), "summarization", lambda: FakeClient(error=error))
            message = result["values"][0]["errors"][0]["message"]
            self.assertIn(expected, message)
            self.assertNotIn("secret", message)

    def test_rejects_invalid_envelope_and_scenario(self):
        self.assertEqual(400, function_app.handle_request(body({"text": "x"}), None, FakeClient)[0])
        self.assertEqual(400, function_app.handle_request(body({"text": "x"}), "translate", FakeClient)[0])
        self.assertEqual(400, function_app.handle_request({"values": "nope"}, "summarization", FakeClient)[0])
        self.assertEqual(400, function_app.handle_request({"values": [{"data": {}}]}, "summarization", FakeClient)[0])
        self.assertEqual((200, {"values": []}), function_app.handle_request({"values": []}, "summarization", FakeClient))


class ClientTests(unittest.TestCase):
    def setUp(self):
        function_app.get_client.cache_clear()

    def tearDown(self):
        function_app.get_client.cache_clear()

    def test_client_uses_v1_endpoint_and_entra_token(self):
        credential = mock.Mock()
        credential.get_token.return_value = SimpleNamespace(token="entra-token", expires_on=9999999999)
        with mock.patch.dict(os.environ, {"AZURE_OPENAI_ENDPOINT": "https://contoso.openai.azure.com/"}), \
                mock.patch.object(function_app, "get_credential", return_value=credential):
            client = function_app.get_client()

        self.assertEqual("https://contoso.openai.azure.com/openai/v1/", str(client.base_url))

    def test_client_requires_https_endpoint(self):
        with mock.patch.dict(os.environ, {"AZURE_OPENAI_ENDPOINT": ""}):
            with self.assertRaises(RuntimeError):
                function_app.get_client()


class PromptTests(unittest.TestCase):
    def test_prompts_file_has_all_keys(self):
        prompts = json.loads(function_app.PROMPTS_PATH.read_text(encoding="utf-8"))
        for key in ("summarize-default-system-prompt", "entity-recognition-default-system-prompt",
                    "image-captioning-default-system-prompt", "image-captioning-user-prompt"):
            self.assertIn(key, prompts)


if __name__ == "__main__":
    unittest.main()