import unittest

from evaluate import display, fixtures, score


class EvaluationTests(unittest.TestCase):
    source = {"file": "a.txt", "page": 2}
    unrelated = {"file": "b.txt", "page": 2}

    def setUp(self):
        self.cases = [
            {"question": "Supported?", "answer": "yes", **self.source},
            {"question": "Unsupported?", "answer": None},
        ]
        self.rows = [
            {"question": "Supported?", "milliseconds": 50, "hits": [self.source],
             "answerSource": "document", "citations": [self.source]},
            {"question": "Unsupported?", "milliseconds": 10, "hits": [self.unrelated],
             "answerSource": "general_ai", "citations": []},
        ]

    def test_corpus_has_evidence_and_unsupported_cases(self):
        cases = fixtures()
        self.assertEqual(40, len(cases))
        self.assertEqual(10, sum(q["answer"] is None for q in cases))
        self.assertEqual(15, sum(q.get("scoped", False) for q in cases))

    def test_top_five_and_nearest_rank_latency(self):
        self.rows[0]["hits"] = [self.unrelated] * 5 + [self.source]
        metrics = score(self.cases, self.rows)
        self.assertEqual((0, 1), metrics["Retrieval hit@5"])
        self.assertEqual((1, 1), metrics["Citation accuracy"])
        self.assertEqual((1, 1), metrics["Unsupported fallback"])
        self.assertEqual(10, metrics["p50 ms"])
        self.assertEqual(50, metrics["p95 ms"])

    def test_mixed_pages_and_unsupported_citations_penalize_precision(self):
        self.rows[0]["citations"].append({"file": "a.txt", "page": 1})
        self.rows[1]["citations"].append(self.unrelated)
        metrics = score(self.cases, self.rows)
        self.assertEqual((1, 1), metrics["Retrieval hit@5"])
        self.assertEqual((0, 1), metrics["Citation accuracy"])
        self.assertEqual((1, 3), metrics["Citation precision"])
        self.assertEqual((0, 1), metrics["Unsupported fallback"])

    def test_no_citations_are_not_a_successful_document_answer(self):
        self.rows[0]["citations"] = []
        self.rows[1]["answerSource"] = "document"
        metrics = score(self.cases, self.rows)
        self.assertEqual((0, 1), metrics["Citation accuracy"])
        self.assertEqual("N/A (0 citations)", display(metrics["Citation precision"]))
        self.assertEqual((0, 1), metrics["Unsupported fallback"])

    def test_incomplete_mismatched_and_invalid_runs_are_rejected(self):
        for rows in [self.rows[:1], self.rows[::-1], self.rows * 2]:
            with self.assertRaises(ValueError):
                score(self.cases, rows)
        self.rows[1]["milliseconds"] = float("nan")
        with self.assertRaises(ValueError):
            score(self.cases, self.rows)


if __name__ == "__main__":
    unittest.main()
