"""Fixture tests for cut_audit: synthetic runs whose cut placements are known by construction."""
import json
import os
import re
import sys
import tempfile
import unittest

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import cut_audit as ca  # noqa: E402


def W(i, a, b, text):
    return {"id": f"w{i}", "startSec": a, "endSec": b, "text": text, "sourceIndex": 0}


# 0-6 s of speech. Sentence 1: 0.0-1.5; pause; sentence 2: 2.1-4.0 (a gap inside it at 3.2-3.3); pause; sentence 3: 4.8-6.0.
WORDS = [
    W(0, 0.0, 0.5, "Hello"), W(1, 0.5, 1.0, "there"), W(2, 1.0, 1.5, "friend."),
    W(3, 2.1, 2.4, "How"), W(4, 2.4, 2.7, "are"), W(5, 2.7, 3.2, "you"), W(6, 3.3, 4.0, "today?"),
    W(7, 4.8, 5.2, "I"), W(8, 5.2, 5.5, "am"), W(9, 5.5, 6.0, "fine."),
]
SHOTS = [
    {"id": "s0", "startSec": 0.0, "endSec": 2.0, "sourceIndex": 0, "visual": {"motionClass": "Static", "cameraMove": "Static", "headMotion": 0.1, "tailMotion": 0.2}},
    {"id": "s1", "startSec": 2.0, "endSec": 8.0, "sourceIndex": 0, "visual": {"motionClass": "Subtle", "cameraMove": "Pan", "headMotion": 0.3, "tailMotion": 0.4}},
]


def analysis(words=WORDS, duration=8.0):
    return {"version": 2, "media": {"durationSec": duration}, "shots": SHOTS,
            "silenceSpans": [{"id": "g0", "startSec": 1.5, "endSec": 2.1, "sourceIndex": 0}], "segments": [], "words": words,
            "sources": [{"sourceIndex": 0, "storageKey": "k", "media": {"durationSec": duration}}]}


def seg(i, a, b):
    return {"index": i, "requestedStartSec": a, "requestedEndSec": b, "snappedStartSec": a, "snappedEndSec": b, "sourceIndex": 0}


def bundle(segments, keep=None, words=WORDS):
    return {"film": "F", "runId": "R", "request": "keep the best part", "analysis": analysis(words),
            "edl": {"segments": [seg(i, a, b) for i, (a, b) in enumerate(segments)]}, "compileOutput": {}, "editorKeep": keep}


class UnitTests(unittest.TestCase):
    def test_units_split_on_terminal_punctuation(self):
        src = ca.Source(0, analysis())
        self.assertEqual([(u["start"], u["end"], u["kind"]) for u in src.units],
                         [(0.0, 1.5, "Sentence"), (2.1, 4.0, "Sentence"), (4.8, 6.0, "Sentence")])
        self.assertEqual(len(src.sentences), 3)

    def test_unpunctuated_transcript_splits_on_pauses_only(self):
        words = [W(0, 0, 0.4, "so"), W(1, 0.4, 0.8, "yeah"), W(2, 1.5, 1.9, "and"), W(3, 1.9, 2.3, "then")]
        a = analysis(words)
        a["silenceSpans"] = []
        units = ca.Source(0, a).units
        self.assertEqual([(u["start"], u["end"], u["kind"]) for u in units], [(0, 0.8, "Clause"), (1.5, 2.3, "Sentence")])

    def test_abbreviation_and_ellipsis_do_not_end_a_sentence(self):
        words = [W(0, 0, 0.3, "Dr."), W(1, 0.3, 0.6, "Smith"), W(2, 0.6, 0.9, "was..."), W(3, 0.9, 1.2, "thinking.")]
        units = ca.Source(0, analysis(words)).units
        self.assertEqual(len(units), 1)

    def test_transcript_carried_only_by_segments_is_used_as_words(self):
        a = analysis(words=[])
        a["segments"] = [{"id": "t0", "startSec": 0, "endSec": 0.5, "text": "Hi.", "sourceIndex": 0}]
        src = ca.Source(0, a)
        self.assertEqual((src.word_source, len(src.words)), ("segments", 1))


class EdgeTests(unittest.TestCase):
    def setUp(self):
        self.src = ca.Source(0, analysis())

    def test_edge_between_sentences_in_silence(self):
        e = ca.classify_edge(self.src, 1.8)
        self.assertEqual((e["position"], e["detail"], e["inSilence"], e["insideWord"]), ("between_sentences", "after_sentence_end", True, None))

    def test_edge_mid_sentence_in_a_word_gap(self):
        e = ca.classify_edge(self.src, 3.25)
        self.assertEqual((e["position"], e["detail"]), ("inside_sentence", "mid_clause"))
        self.assertIsNone(e["insideWord"])

    def test_edge_inside_a_word(self):
        e = ca.classify_edge(self.src, 2.55)
        self.assertEqual((e["position"], e["insideWord"]), ("inside_sentence", "are"))

    def test_edge_on_a_shot_change(self):
        self.assertTrue(ca.classify_edge(self.src, 2.0)["onShotChange"])
        self.assertFalse(ca.classify_edge(self.src, 3.25)["onShotChange"])

    def test_edge_exactly_on_a_sentence_end_is_between(self):
        self.assertEqual(ca.classify_edge(self.src, 1.5)["position"], "between_sentences")


class AuditTests(unittest.TestCase):
    def test_spans_mid_sentence_flags_and_words(self):
        r = ca.audit(bundle([(0.0, 1.55), (2.4, 3.25)]))
        s0, s1 = r["spans"]
        self.assertEqual((s0["startsMidSentence"], s0["endsMidSentence"]), (False, False))
        self.assertEqual((s1["startsMidSentence"], s1["endsMidSentence"]), (True, True))
        self.assertEqual(s1["firstWords"], "are you")
        self.assertEqual(s0["firstWords"], "Hello there friend.")

    def test_output_times_accumulate(self):
        r = ca.audit(bundle([(0.0, 1.55), (2.1, 4.05)]))
        self.assertEqual([(s["outStart"], s["outEnd"]) for s in r["spans"]], [(0.0, 1.55), (1.55, 3.5)])

    def test_cut_edge_counts(self):
        r = ca.audit(bundle([(0.0, 1.55), (2.4, 3.25), (4.75, 6.05)]))
        s = r["summary"]
        self.assertEqual((s["cuts"], s["cutEdgesBetweenSentences"], s["cutEdgesInsideSentence"]), (2, 2, 2))

    def test_ending_before_last_spoken_unit(self):
        r = ca.audit(bundle([(0.0, 1.55), (2.1, 4.05)]))
        e = r["ending"]
        self.assertEqual(e["lastSpokenUnitEndSourceSec"], 6.0)
        self.assertEqual(e["lastSpanEndMinusLastSpokenUnitEndSec"], -1.95)
        self.assertEqual(e["sourceSpeechWordsAfterEnding"], 3)
        self.assertFalse(e["endsMidSentence"])

    def test_ending_mid_sentence(self):
        r = ca.audit(bundle([(0.0, 1.55), (2.1, 3.25)]))
        self.assertTrue(r["ending"]["endsMidSentence"])
        self.assertEqual(r["summary"]["endsMidSentence"], True)

    def test_coverage_and_longest_dropped(self):
        r = ca.audit(bundle([(0.0, 1.55), (4.75, 6.05)]))
        c = r["coverage"]["perSource"][0]
        self.assertEqual((c["speechWords"], c["keptSpeechWords"]), (10, 6))
        self.assertEqual((c["longestDroppedFrom"], c["longestDroppedSec"]), (1.55, 3.2))
        self.assertEqual(c["longestDroppedSpeech"]["words"], 4)
        self.assertEqual(c["longestDroppedSpeech"]["wholeSentences"], 1)

    def test_order_reordered_count(self):
        keep = [{"fromId": "w3", "toId": "w6"}, {"fromId": "w0", "toId": "w2"}, {"fromId": "w7", "toId": "w9"}]
        # output plays source order: editor order 1, 0, 2 -> one segment out of the editor's order
        r = ca.audit(bundle([(0.0, 1.55), (2.1, 4.05), (4.75, 6.05)], keep=keep))
        self.assertEqual(r["order"]["mappedSequence"], [1, 0, 2])
        self.assertEqual(r["order"]["reorderedCount"], 1)
        self.assertEqual(r["order"]["editorOutOfSourceOrder"], 1)
        self.assertEqual(r["order"]["editorSpansWithNoOutput"], [])

    def test_order_dropped_editor_span_and_added_segment(self):
        keep = [{"fromId": "w0", "toId": "w2"}, {"fromId": "w3", "toId": "w6"}]
        r = ca.audit(bundle([(0.0, 1.55), (7.0, 7.9)], keep=keep))
        self.assertEqual(r["order"]["segmentsNotFromEditorSpans"], [1])
        self.assertEqual(r["order"]["editorSpansWithNoOutput"], [1])
        self.assertEqual(r["order"]["reorderedCount"], 0)

    def test_cues_carry_shot_motion_on_both_sides(self):
        r = ca.audit(bundle([(0.0, 1.9), (2.4, 3.25)]))
        c = r["cuts"][0]
        self.assertEqual((c["outgoing"]["shot"], c["incoming"]["shot"]), ("s0", "s1"))
        self.assertEqual(c["incoming"]["cameraMove"], "Pan")

    def test_timeline_transition_is_listed_per_cut(self):
        b = bundle([(0.0, 1.55), (2.1, 4.05)])
        b["timeline"] = {"tracks": [{"type": "video", "items": [{"id": "cut-1", "transitionOut": "Dissolve"}, {"id": "cut-2"}]}]}
        self.assertEqual(ca.audit(b)["cuts"][0]["outgoingItem"]["transitionOut"], "Dissolve")

    def test_no_speech_source_has_one_unspoken_span(self):
        b = bundle([(0.0, 5.0)], words=[])
        b["analysis"]["silenceSpans"] = []
        r = ca.audit(b)
        self.assertEqual((r["summary"]["spansWithoutSpeech"], r["summary"]["cuts"]), (1, 0))

    def test_output_carries_no_judgement_fields(self):
        text = json.dumps(ca.audit(bundle([(0.0, 1.55)]))).lower()
        for banned in ("sco" + "re", "rat" + "ing", "verdict"):
            self.assertNotIn(banned, text)

    def test_main_writes_markdown_and_json(self):
        with tempfile.TemporaryDirectory() as d:
            p = os.path.join(d, "b.json")
            with open(p, "w") as f:
                json.dump(bundle([(0.0, 1.55), (2.4, 3.25)]), f)
            self.assertEqual(ca.main(["--bundle", p, "--out-dir", d]), 0)
            md = open(os.path.join(d, "F.md")).read()
            self.assertIn("## Spans", md)
            self.assertIn("are you", md)
            self.assertEqual(json.load(open(os.path.join(d, "F.json")))["summary"]["segments"], 2)

    def test_film_name_with_traversal_is_refused(self):
        for bad in ("../x", "..", ".", "a/b", ""):
            with self.assertRaises(ValueError):
                ca.safe_name(bad)
        with tempfile.TemporaryDirectory() as d:
            with self.assertRaises(ValueError):
                ca.safe_path(d, "../x.json")
            p = os.path.join(d, "b.json")
            with open(p, "w") as f:
                json.dump({**bundle([(0.0, 1.55)]), "film": "../x"}, f)
            with self.assertRaises(ValueError):
                ca.main(["--bundle", p, "--out-dir", d])

    def test_crafted_execution_id_is_refused(self):
        import export_runs as er
        with self.assertRaises(ValueError):
            er.export_one({}, "", "G01", "R", "x'::uuid; drop table projects; --")
        with self.assertRaises(ValueError):
            er.safe_name("../x")

    def test_source_names_no_governance_words(self):
        here = os.path.dirname(os.path.abspath(__file__))
        pat = re.compile("|".join([r"\b" + "CE" + "O\\b", "D" + "M-[0-9]+", "ai" + "forge", "rat" + "ing"]), re.I)
        for name in ("cut_audit.py", "export_runs.py", "README.md"):
            with open(os.path.join(here, name), encoding="utf-8") as f:
                for n, line in enumerate(f, 1):
                    self.assertIsNone(pat.search(line), f"{name}:{n}")


class PsqlOutputTests(unittest.TestCase):
    def test_the_set_tag_before_the_json_is_dropped(self):
        import export_runs as er
        captured = 'SET\n[{"step_order": 1, "output": {"keep": []}}]\n'
        self.assertEqual(json.loads(er.json_payload(captured)), [{"step_order": 1, "output": {"keep": []}}])

    def test_output_without_a_tag_is_unchanged(self):
        import export_runs as er
        self.assertEqual(er.json_payload('[1]\n'), "[1]")

    def test_a_request_text_is_not_cut(self):
        import export_runs as er
        self.assertEqual(er.json_payload("SET\nmake it short\n{}"), "make it short\n{}")


if __name__ == "__main__":
    unittest.main()
