import json
import unittest
from g1_route_reconcile import parse_evidence, reconcile_rows


PREFIX = "lt_test"
NAME = PREFIX + "_s001"


def line(kind, **values):
    return "ITEXAM_" + kind + " " + json.dumps({
        "prefix": PREFIX, "username": NAME, "examId": 7, "attemptId": "9", **values
    })


ACK = line("ACK", questionId="2", revision="1", selectedId="A")
ACK2 = line("ACK", questionId="2", revision="2", selectedId="B")
RECEIPT = line("RECEIPT")


class ReconciliationTest(unittest.TestCase):
    def setUp(self):
        self.last, self.receipts, count = parse_evidence([ACK, ACK2, RECEIPT], PREFIX, 7, 1)
        self.assertEqual(count, 2)
        self.attempts = [(NAME, 9, 2, "submitted", None)]
        self.answers = [(NAME, 9, 2, 2, '{"selectedId":"B"}'), (NAME, 9, 3, 0, None)]

    def test_pass(self):
        reconcile_rows(self.last, self.receipts, self.attempts, self.answers, {2, 3})

    def test_evidence_must_be_complete_and_fixture_scoped(self):
        for evidence in ([ACK2, RECEIPT], [ACK], [RECEIPT],
                         [line("ACK", prefix="lt_other", questionId="2", revision="1", selectedId="A"), RECEIPT],
                         [ACK, RECEIPT, RECEIPT], [ACK, RECEIPT, ACK2], ["unexpected log format"]):
            with self.subTest(evidence=evidence), self.assertRaises(ValueError):
                parse_evidence(evidence, PREFIX, 7, 1)

    def test_sql_lost_answer_or_revision_fails(self):
        for rows in (self.answers[1:], [(NAME, 9, 2, 1, '{"selectedId":"A"}'), self.answers[1]],
                     [(NAME, 9, 2, 2, '{"selectedId":"A"}'), self.answers[1]],
                     [self.answers[0], (NAME, 9, 3, 1, '{"selectedId":"A"}')],
                     [self.answers[0], (NAME, 9, 3, 0, '{"selectedId":"A"}')],
                     [self.answers[0], (NAME, 9, 4, 0, None)],
                     [self.answers[0], self.answers[0]]):
            with self.subTest(rows=rows), self.assertRaises(ValueError):
                reconcile_rows(self.last, self.receipts, self.attempts, rows, {2, 3})

    def test_lost_ack_exact_replay_newer_answer_and_fresh_sibling(self):
        events = [
            ACK,
            line("ACK", questionId="3", revision="1", selectedId="A"),
            line("ACK", questionId="3", revision="2", selectedId="B"),
            line("ACK", questionId="4", revision="1", selectedId="A"),
            RECEIPT,
        ]
        latest, receipts, count = parse_evidence(events, PREFIX, 7, 1)
        self.assertEqual(count, 4)
        self.assertEqual(len(latest), 3)
        rows = [(NAME, 9, 2, 1, '{"selectedId":"A"}'),
                (NAME, 9, 3, 2, '{"selectedId":"B"}'),
                (NAME, 9, 4, 1, '{"selectedId":"A"}'),
                (NAME, 9, 5, 0, None)]
        reconcile_rows(latest, receipts, self.attempts, rows, {2, 3, 4, 5})
        for wrong in (
            [(NAME, 9, 2, 2, '{"selectedId":"A"}')] + rows[1:],  # lost ACK double-write
            rows[:1] + [(NAME, 9, 3, 1, '{"selectedId":"A"}')] + rows[2:],  # missing newer B
            rows[:2] + [(NAME, 9, 4, 0, None)] + rows[3:],  # missing sibling
        ):
            with self.subTest(wrong=wrong), self.assertRaises(ValueError):
                reconcile_rows(latest, receipts, self.attempts, wrong, {2, 3, 4, 5})

    def test_duplicate_or_unsubmitted_attempt_fails(self):
        for attempts in ([], self.attempts + self.attempts, [(NAME, 9, 1, None, None)],
                         [(NAME, 10, 2, "submitted", None)], [(NAME, 9, 2, "submitted", "voided")]):
            with self.subTest(attempts=attempts), self.assertRaises(ValueError):
                reconcile_rows(self.last, self.receipts, attempts, self.answers, {2, 3})


if __name__ == "__main__":
    unittest.main()
