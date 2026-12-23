"""Tests for the chat server's limits and CORS, and the model retry. Gemini is never called.

Run from the repo root: python -m unittest discover agent
"""
import http.client
import json
import os
import threading
import unittest
from http.server import ThreadingHTTPServer
from unittest import mock

os.environ["GEMINI_API_KEY"] = "test"   # set first, so the real key in .env is never used

import agent
import server

PAGE_ORIGIN = "https://hazn.dev"


class ServerTests(unittest.TestCase):
    def setUp(self):
        server.recent_questions.clear()
        server.visitor_days.clear()
        server.conversations.clear()
        for patch in (mock.patch.object(server, "ALLOWED_ORIGINS", {PAGE_ORIGIN}),
                      mock.patch.object(server, "run_turn", return_value=("answer", [])),
                      mock.patch.object(server.Handler, "log_message")):
            patch.start()
            self.addCleanup(patch.stop)
        self.http = ThreadingHTTPServer(("127.0.0.1", 0), server.Handler)
        threading.Thread(target=self.http.serve_forever, daemon=True).start()
        self.addCleanup(self.http.server_close)
        self.addCleanup(self.http.shutdown)

    def request(self, method="POST", body='{"message": "hi"}', **headers):
        conn = http.client.HTTPConnection("127.0.0.1", self.http.server_port, timeout=5)
        self.addCleanup(conn.close)
        conn.request(method, "/chat", body, {k.replace("_", "-"): v for k, v in headers.items()})
        res = conn.getresponse()
        return res, res.read()

    def ask(self, visitor, **headers):
        return self.request(X_Forwarded_For=visitor, **headers)[0].status

    def test_one_visitor_is_limited_per_minute_but_others_are_not(self):
        for _ in range(server.MAX_PER_VISITOR_MINUTE):
            self.assertEqual(self.ask("1.1.1.1"), 200)
        self.assertEqual(self.ask("1.1.1.1"), 429)
        self.assertEqual(self.ask("2.2.2.2"), 200)

    def test_one_visitor_is_limited_per_day(self):
        for _ in range(server.MAX_PER_VISITOR_DAY):
            self.assertEqual(self.ask("1.1.1.1"), 200)
            server.recent_questions.clear()    # as if a minute passed
        self.assertEqual(self.ask("1.1.1.1"), 429)
        self.assertEqual(self.ask("2.2.2.2"), 200)
        server.visitor_day = "2000-01-01"      # as if the day changed
        self.assertEqual(self.ask("1.1.1.1"), 200)

    def test_everyone_together_is_limited_per_minute(self):
        for i in range(server.MAX_QUESTIONS_PER_MINUTE):
            self.assertEqual(self.ask(f"1.1.1.{i}"), 200)
        self.assertEqual(self.ask("2.2.2.2"), 429)

    def test_a_refused_question_creates_no_conversation(self):
        for _ in range(server.MAX_PER_VISITOR_MINUTE + 3):
            self.ask("1.1.1.1")
        self.assertEqual(len(server.conversations), server.MAX_PER_VISITOR_MINUTE)

    def test_the_portfolio_page_may_call_it(self):
        res, _ = self.request("OPTIONS", None, Origin=PAGE_ORIGIN)
        self.assertEqual(res.status, 204)
        self.assertEqual(res.getheader("Access-Control-Allow-Origin"), PAGE_ORIGIN)
        self.assertEqual(res.getheader("Access-Control-Allow-Headers"), "Content-Type")
        res, _ = self.request(Origin=PAGE_ORIGIN)
        self.assertEqual(res.status, 200)
        self.assertEqual(res.getheader("Access-Control-Allow-Origin"), PAGE_ORIGIN)

    def test_the_page_can_read_a_limit_error(self):
        for _ in range(server.MAX_PER_VISITOR_MINUTE):
            self.request(Origin=PAGE_ORIGIN)
        res, body = self.request(Origin=PAGE_ORIGIN)
        self.assertEqual(res.status, 429)
        self.assertEqual(res.getheader("Access-Control-Allow-Origin"), PAGE_ORIGIN)
        self.assertIn("minute", json.loads(body)["error"])

    def test_another_site_may_not_call_it(self):
        for method, body in (("OPTIONS", None), ("POST", '{"message": "hi"}')):
            res, _ = self.request(method, body, Origin="https://evil.example")
            self.assertEqual(res.status, 403)
            self.assertIsNone(res.getheader("Access-Control-Allow-Origin"))
        server.run_turn.assert_not_called()

    def test_its_own_chat_page_may_call_it(self):
        res, _ = self.request(Host="agent.hazn.dev", Origin="https://agent.hazn.dev")
        self.assertEqual(res.status, 200)

    def test_json_that_is_not_an_object_is_a_400(self):
        self.assertEqual(self.request(body="[1]")[0].status, 400)


class RetryTests(unittest.TestCase):
    def call(self, *statuses):
        replies = [mock.Mock(status_code=s) for s in statuses]
        for r in replies:
            r.json.return_value = {"choices": ["ok"]}
            if r.status_code >= 400:
                r.raise_for_status.side_effect = agent.requests.HTTPError(response=r)
        with mock.patch.object(agent.requests, "post", side_effect=replies) as post, \
             mock.patch.object(agent.budget, "check"), mock.patch.object(agent.budget, "record"), \
             mock.patch.object(agent.time, "sleep"):
            try:
                return agent.call_model([]), post.call_count
            except agent.requests.HTTPError:
                return "error", post.call_count

    def test_a_server_error_is_retried_once(self):
        self.assertEqual(self.call(503, 200), ("ok", 2))
        self.assertEqual(self.call(503, 503), ("error", 2))

    def test_a_rate_limit_is_not_retried(self):
        self.assertEqual(self.call(429), ("error", 1))


if __name__ == "__main__":
    unittest.main()
