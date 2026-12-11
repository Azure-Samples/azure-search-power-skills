import importlib.util
import unittest

import function_app
from Watchdog.PreprocessData import normalize_text, truncate_text


class FakeScorer:
    def __init__(self, result=0, error=None):
        self.result = result
        self.error = error
        self.texts = []

    def score(self, text):
        self.texts.append(text)
        if self.error:
            raise self.error
        return self.result


class HandleRequestTests(unittest.TestCase):
    def test_rejects_invalid_envelope(self):
        for body in (None, [], {}, {"values": {}}, {"values": [{"recordId": 1, "data": {}}]}, {"values": [{"recordId": "1"}]}):
            status, _ = function_app.handle_request(body, FakeScorer)
            self.assertEqual(400, status, body)

    def test_scores_each_record(self):
        scorer = FakeScorer(result=1)
        status, result = function_app.handle_request(
            {"values": [{"recordId": "a", "data": {"text": "one"}}, {"recordId": "b", "data": {"text": "two"}}]},
            lambda: scorer,
        )
        self.assertEqual(200, status)
        self.assertEqual(["a", "b"], [record["recordId"] for record in result["values"]])
        self.assertEqual([{"text_quality_warning": 1}] * 2, [record["data"] for record in result["values"]])
        self.assertEqual(["one", "two"], scorer.texts)

    def test_record_problems_dont_fail_other_records(self):
        scorer = FakeScorer(result=0)
        _, result = function_app.handle_request(
            {
                "values": [
                    {"recordId": "bad-type", "data": {"text": 5}},
                    {"recordId": "empty", "data": {"text": "  "}},
                    {"recordId": "missing", "data": {}},
                    {"recordId": "ok", "data": {"text": "fine"}},
                ]
            },
            lambda: scorer,
        )
        records = {record["recordId"]: record for record in result["values"]}
        self.assertEqual("Input 'text' must be a string.", records["bad-type"]["errors"][0]["message"])
        self.assertEqual([], records["empty"]["errors"])
        self.assertEqual(1, len(records["empty"]["warnings"]))
        self.assertEqual(1, len(records["missing"]["warnings"]))
        self.assertEqual({"text_quality_warning": 0}, records["ok"]["data"])
        self.assertEqual(["fine"], scorer.texts)

    def test_scoring_errors_are_reported_per_record(self):
        with self.assertLogs(function_app.logger, "ERROR"):
            _, result = function_app.handle_request(
                {"values": [{"recordId": "a", "data": {"text": "secret text"}}]},
                lambda: FakeScorer(error=RuntimeError("secret text")),
            )
        record = result["values"][0]
        self.assertEqual({}, record["data"])
        self.assertEqual("Unexpected error while scoring the text.", record["errors"][0]["message"])


class PreprocessTests(unittest.TestCase):
    def test_normalizes_punctuation_whitespace_and_case(self):
        self.assertEqual("hello, world! ...", normalize_text("Hello,,  World!!!!\t\n....."))

    def test_truncates_to_whitespace_tokens(self):
        self.assertEqual("a b", truncate_text("a b c d", 2))
        self.assertEqual("a b", truncate_text("a b", 2))


@unittest.skipUnless(
    importlib.util.find_spec("onnxruntime") and importlib.util.find_spec("tokenizers"),
    "onnxruntime and tokenizers aren't installed.",
)
class ModelTests(unittest.TestCase):
    def test_model_flags_garbled_text_and_accepts_clean_text(self):
        scorer = function_app.Scorer()
        self.assertEqual(0, scorer.score("The quarterly report shows that revenue grew by ten percent compared to last year."))
        self.assertEqual(1, scorer.score("w w w. di xi -b al le np re ss en .d e tr us t i n ex pe rie nc e 8seiter_slk_28_11 gb"))


if __name__ == "__main__":
    unittest.main()
