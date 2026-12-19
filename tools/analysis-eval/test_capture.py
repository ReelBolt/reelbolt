import json
import unittest

import capture


class FollowPagesTests(unittest.TestCase):
    def test_follows_cursors_to_the_end(self):
        pages = {None: {"items": [1, 2], "nextCursor": "a"}, "a": {"items": [3], "nextCursor": "b"}, "b": {"items": [4]}}
        seen = []

        def fetch(cursor):
            seen.append(cursor)
            return pages[cursor]

        result = capture.follow_pages(fetch)
        self.assertEqual(seen, [None, "a", "b"])
        self.assertEqual(sum(capture.count_items(p) for p in result), 4)

    def test_stops_at_the_page_cap(self):
        result = capture.follow_pages(lambda cursor: {"items": [], "nextCursor": "x"}, max_pages=3)
        self.assertEqual(len(result), 3)

    def test_single_page_without_cursor(self):
        self.assertEqual(len(capture.follow_pages(lambda cursor: {"items": [1]})), 1)


class UnwrapTests(unittest.TestCase):
    def test_parses_text_content(self):
        response = {"content": [{"type": "text", "text": json.dumps({"ok": True, "items": [1]})}], "isError": False}
        self.assertEqual(capture.unwrap_tool_result(response), {"ok": True, "items": [1]})

    def test_marks_errors(self):
        response = {"content": [{"type": "text", "text": "{\"message\":\"no\"}"}], "isError": True}
        self.assertTrue(capture.unwrap_tool_result(response)["isError"])

    def test_non_json_text_is_kept(self):
        response = {"content": [{"type": "text", "text": "plain"}]}
        self.assertEqual(capture.unwrap_tool_result(response), {"text": "plain"})


class ManifestTests(unittest.TestCase):
    def test_totals_count_pages_items_and_chars(self):
        manifest = capture.Manifest()
        manifest.record("a", "tools/a.json", 2, [{"items": [1, 2]}, {"items": [3]}], 0.5)
        manifest.record("catalog", "tools/catalog.json", 1, [[1]], 0.0)
        manifest.calls[1]["name"] = "tool_catalog"
        manifest.record("refused", "", 0, [], 0.1, "refused", "HTTP 409")
        result = manifest.to_dict()
        self.assertEqual(result["calls"][0]["items"], 3)
        self.assertEqual(result["calls"][0]["chars"], len('{"items":[1,2]}') + len('{"items":[3]}'))
        self.assertEqual(result["totals"]["pages"], 3)
        self.assertEqual(result["totals"]["tool_chars"], result["calls"][0]["chars"])
        self.assertEqual(result["calls"][2]["status"], "refused")


class DurationTests(unittest.TestCase):
    def test_uses_the_stored_duration(self):
        self.assertEqual(capture.film_duration({"silence": {"durationSec": 93.2}}), 93.2)

    def test_falls_back_to_a_large_window(self):
        self.assertEqual(capture.film_duration({}), capture.DEFAULT_DURATION_SEC)


if __name__ == "__main__":
    unittest.main()
