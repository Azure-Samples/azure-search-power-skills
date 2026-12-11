import json
import os
import unittest
from unittest.mock import MagicMock, Mock, patch

import azure.functions as func
import requests
from azure.core.exceptions import ClientAuthenticationError

import function_app as skill


class EmbeddingSkillTests(unittest.TestCase):
    def setUp(self):
        self.environment = patch.dict(
            os.environ,
            {
                "COHERE_ENDPOINT": (
                    "https://example.services.ai.azure.com/providers/cohere/v2/embed"
                ),
                "COHERE_DEPLOYMENT": "my-embed-v5-fast",
                "COHERE_DIMENSIONS": "3",
                "COHERE_API_VERSION": "2024-05-01-preview",
            },
            clear=True,
        )
        self.environment.start()
        self.addCleanup(self.environment.stop)
        credential = Mock()
        credential.get_token.return_value.token = "test-token"
        self.credential_patch = patch.object(skill, "get_credential", return_value=credential)
        self.credential = self.credential_patch.start()
        self.addCleanup(self.credential_patch.stop)
        self.post_patch = patch.object(skill.requests, "post")
        self.post = self.post_patch.start()
        self.addCleanup(self.post_patch.stop)
        self.provider_response = MagicMock(spec=requests.Response)
        self.provider_response.status_code = 200
        self.provider_response.headers = {}
        self.provider_response.json.return_value = {"embeddings": {"float": [[0.1, 0.2, 0.3]]}}
        self.post.return_value = self.provider_response

    def invoke(self, body):
        request = func.HttpRequest(
            method="POST",
            url="http://localhost:7071/api/embed",
            body=json.dumps(body).encode("utf-8"),
        )
        return skill.embed(request)

    def test_batch_preserves_record_ids_and_excludes_invalid_text(self):
        self.provider_response.json.return_value = {
            "embeddings": {"float": [[0.1, 0.2, 0.3], [0.4, 0.5, 0.6]]}
        }
        response = self.invoke(
            {
                "values": [
                    {"recordId": "a", "data": {"text": "first"}},
                    {"recordId": "bad", "data": {"text": "  "}},
                    {"recordId": "b", "data": {"text": "second"}},
                ]
            }
        )
        self.assertEqual(response.status_code, 200)
        self.assertEqual(
            json.loads(response.get_body()),
            {
                "values": [
                    {
                        "recordId": "a",
                        "data": {"vector": [0.1, 0.2, 0.3]},
                        "errors": None,
                        "warnings": None,
                    },
                    {
                        "recordId": "bad",
                        "data": {},
                        "errors": [{"message": "data.text must be a nonempty string."}],
                        "warnings": None,
                    },
                    {
                        "recordId": "b",
                        "data": {"vector": [0.4, 0.5, 0.6]},
                        "errors": None,
                        "warnings": None,
                    },
                ]
            },
        )
        self.post.assert_called_once_with(
            os.environ["COHERE_ENDPOINT"],
            params={"api-version": "2024-05-01-preview"},
            headers={
                "Authorization": "Bearer test-token",
                "Content-Type": "application/json",
            },
            json={
                "model": "my-embed-v5-fast",
                "texts": ["first", "second"],
                "input_type": "search_document",
                "embedding_types": ["float"],
                "output_dimension": 3,
                "truncate": "NONE",
            },
            timeout=(5, 50),
            allow_redirects=False,
        )
        self.credential.return_value.get_token.assert_called_once_with(
            "https://cognitiveservices.azure.com/.default"
        )

    def test_malformed_envelopes_do_not_call_provider(self):
        for body in (
            None,
            [],
            {},
            {"values": []},
            {"values": "invalid"},
            {"values": [None]},
            {"values": [{"recordId": 1}]},
            {"values": [{"recordId": " "}]},
            {"values": [{"recordId": "a"}, {"recordId": "a"}]},
            {"values": [{"recordId": str(i)} for i in range(97)]},
        ):
            with self.subTest(body=body):
                self.assertEqual(self.invoke(body).status_code, 400)
        self.post.assert_not_called()

    def test_invalid_json_does_not_call_provider(self):
        request = func.HttpRequest("POST", "http://localhost/api/embed", body=b"{")
        self.assertEqual(skill.embed(request).status_code, 400)
        self.post.assert_not_called()

    def test_invalid_text_produces_record_errors_without_model_call(self):
        for data in (None, {}, {"text": None}, {"text": []}, {"text": 1}, {"text": ""}):
            with self.subTest(data=data):
                response = self.invoke({"values": [{"recordId": "a", "data": data}]})
                record = json.loads(response.get_body())["values"][0]
                self.assertEqual(response.status_code, 200)
                self.assertEqual(record["data"], {})
                self.assertIn("message", record["errors"][0])
        self.post.assert_not_called()

    def test_maximum_batch_size_is_supported(self):
        self.provider_response.json.return_value = {
            "embeddings": {"float": [[0.1, 0.2, 0.3]] * 96}
        }
        response = self.invoke(
            {"values": [{"recordId": str(i), "data": {"text": "text"}} for i in range(96)]}
        )
        self.assertEqual(response.status_code, 200)
        self.assertEqual(len(json.loads(response.get_body())["values"]), 96)
        self.post.assert_called_once()

    def test_provider_http_failures_are_explicit_and_sanitized(self):
        self.provider_response.headers = {"Retry-After": "15"}
        self.provider_response.text = "private provider error"
        for provider_status, expected_status in (
            (429, 429), (500, 503), (503, 503), (401, 502), (400, 502), (302, 502)
        ):
            with self.subTest(provider_status=provider_status):
                self.provider_response.status_code = provider_status
                response = self.invoke(
                    {"values": [{"recordId": "a", "data": {"text": "text"}}]}
                )
                self.assertEqual(response.status_code, expected_status)
                self.assertNotIn(b"private provider error", response.get_body())
                if expected_status in (429, 503):
                    self.assertEqual(response.headers["Retry-After"], "15")

    def test_transport_failure_returns_retryable_status(self):
        for error in (requests.Timeout("private"), requests.ConnectionError("private")):
            with self.subTest(error=type(error)):
                self.post.side_effect = error
                response = self.invoke(
                    {"values": [{"recordId": "a", "data": {"text": "text"}}]}
                )
                self.assertEqual(response.status_code, 503)
                self.assertNotIn(b"private", response.get_body())

    def test_authentication_failure_does_not_call_provider(self):
        self.credential.return_value.get_token.side_effect = ClientAuthenticationError(
            message="private identity details"
        )
        response = self.invoke({"values": [{"recordId": "a", "data": {"text": "text"}}]})
        self.assertEqual(response.status_code, 503)
        self.assertNotIn(b"private", response.get_body())
        self.post.assert_not_called()

    def test_invalid_provider_vectors_are_not_returned_as_success(self):
        for body in (
            None,
            {},
            {"embeddings": []},
            {"embeddings": {"float": []}},
            {"embeddings": {"float": [[1, 2, 3], [4, 5, 6]]}},
            {"embeddings": {"float": [[1, 2]]}},
            {"embeddings": {"float": [[True, 2, 3]]}},
            {"embeddings": {"float": [["1", 2, 3]]}},
            {"embeddings": {"float": [[None, 2, 3]]}},
            {"embeddings": {"float": [[float("nan"), 2, 3]]}},
            {"embeddings": {"float": [[float("inf"), 2, 3]]}},
            {"embeddings": {"float": [[1e100, 2, 3]]}},
        ):
            with self.subTest(body=body):
                self.provider_response.json.return_value = body
                response = self.invoke(
                    {"values": [{"recordId": "a", "data": {"text": "text"}}]}
                )
                self.assertEqual(response.status_code, 502)
        self.provider_response.json.side_effect = ValueError("private JSON")
        response = self.invoke({"values": [{"recordId": "a", "data": {"text": "text"}}]})
        self.assertEqual(response.status_code, 502)

    def test_invalid_configuration_prevents_model_call(self):
        for name, value in (
            ("COHERE_ENDPOINT", "http://example.com/providers/cohere/v2/embed"),
            ("COHERE_ENDPOINT", "https://user:password@example.com/providers/cohere/v2/embed"),
            ("COHERE_ENDPOINT", "https://example.com/providers/cohere/v2/embed?key=secret"),
            ("COHERE_ENDPOINT", "https://example.com/embeddings"),
            ("COHERE_DEPLOYMENT", " "),
            ("COHERE_API_VERSION", ""),
            ("COHERE_DIMENSIONS", "0"),
            ("COHERE_DIMENSIONS", "-1"),
            ("COHERE_DIMENSIONS", "invalid"),
        ):
            with self.subTest(name=name, value=value), patch.dict(os.environ, {name: value}):
                response = self.invoke(
                    {"values": [{"recordId": "a", "data": {"text": "text"}}]}
                )
                self.assertEqual(response.status_code, 500)
        self.post.assert_not_called()


class CredentialSelectionTests(unittest.TestCase):
    def tearDown(self):
        skill.get_credential.cache_clear()

    def test_local_and_managed_identity_selection(self):
        for environment, expected_client_id in (
            ({}, None),
            ({"AZURE_CLIENT_ID": "user-identity-client-id"}, "user-identity-client-id"),
            ({"AZURE_FUNCTIONS_ENVIRONMENT": "Development"}, "development"),
        ):
            with (
                self.subTest(environment=environment),
                patch.dict(os.environ, environment, clear=True),
                patch.object(skill, "ManagedIdentityCredential") as managed,
                patch.object(skill, "DefaultAzureCredential") as local,
            ):
                skill.get_credential.cache_clear()
                credential = skill.get_credential()
                self.assertIs(skill.get_credential(), credential)
                if expected_client_id == "development":
                    local.assert_called_once_with()
                    managed.assert_not_called()
                elif expected_client_id:
                    managed.assert_called_once_with(client_id=expected_client_id)
                    local.assert_not_called()
                else:
                    managed.assert_called_once_with()
                    local.assert_not_called()


if __name__ == "__main__":
    unittest.main()
