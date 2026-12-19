import json
import os
import tempfile
import unittest

import score


def write(root, rel, data):
    path = os.path.join(root, rel)
    os.makedirs(os.path.dirname(path), exist_ok=True)
    with open(path, "w", encoding="utf-8") as handle:
        json.dump(data, handle)


def make_dump(root, shots=None, words=None, items=None):
    if shots is not None:
        write(root, "tools/GetMediaAnalysis_shots.json", {"tool": "GetMediaAnalysis", "pages": [{"items": [{"startSec": a, "endSec": b} for a, b in shots]}]})
    if words is not None:
        write(root, "tools/ReadProjectTranscript.json", {"tool": "ReadProjectTranscript", "pages": [{"words": [{"text": t, "startSec": s, "endSec": s + 0.2} for t, s in words]}]})
    if items is not None:
        for rel, data in items.items():
            write(root, rel, data)
    write(root, "manifest.json", {"calls": [
        {"name": "GetMediaAnalysis_shots", "file": "tools/GetMediaAnalysis_shots.json", "status": "ok", "pages": 2, "chars": 100},
        {"name": "GetMediaAnalysis_shots", "file": "x", "status": "ok", "pages": 1, "chars": 50},
    ]})


GROUND_TRUTH = {
    "video": {"fps": 10},
    "shots": [
        {"startS": 0, "endS": 5, "transitionIn": "start"},
        {"startS": 5, "endS": 9, "transitionIn": "cut"},
        {"startS": 9, "endS": 12, "transitionIn": "dissolve"},
        {"startS": 12, "endS": 20, "transitionIn": "wipe"},
    ],
    "onScreenText": [{"startS": 1, "endS": 3, "text": "Grande Offerta Oggi"}],
    "transcript": [{"startS": 0, "endS": 2, "speaker": "a", "text": "ciao a tutti", "words": [
        {"w": "Ciao", "startS": 0.0, "endS": 0.3}, {"w": "a", "startS": 0.5, "endS": 0.6}, {"w": "tutti!", "startS": 1.0, "endS": 1.4}]}],
    "editorJudgement": {
        "cleanCutPointsS": [5.0, 9.0],
        "badCutPointsS": [{"startS": 14.0, "endS": 15.0}],
        "bestMoments": [{"startS": 0, "endS": 10}],
        "thirtySecondCutdown": [{"startS": 0, "endS": 10}],
    },
}


class ShotTests(unittest.TestCase):
    def test_precision_recall_missed_and_spurious(self):
        with tempfile.TemporaryDirectory() as root:
            make_dump(root, shots=[(0, 5.05), (5.05, 12.0), (12.0, 13.0), (13.0, 20)])
            result = score.score_shots(GROUND_TRUTH, score.Dump(root))
        one = result["tolerances"]["1frame"]
        self.assertEqual((one["matched"], one["toolBoundaries"], one["truthBoundaries"]), (2, 3, 3))
        self.assertAlmostEqual(one["precision"]["value"], 2 / 3)
        self.assertEqual(one["missed"], [{"timeS": 9.0, "transitionIn": "dissolve"}])
        self.assertEqual(one["spurious"], [{"timeS": 13.0}])

    def test_wider_tolerance_matches_more(self):
        with tempfile.TemporaryDirectory() as root:
            make_dump(root, shots=[(0, 5.15), (5.15, 20)])
            result = score.score_shots(GROUND_TRUTH, score.Dump(root))
        self.assertEqual(result["tolerances"]["1frame"]["matched"], 0)
        self.assertEqual(result["tolerances"]["2frames"]["matched"], 1)

    def test_missing_input_is_not_measured(self):
        with tempfile.TemporaryDirectory() as root:
            make_dump(root)
            result = score.score_shots(GROUND_TRUTH, score.Dump(root))
        self.assertEqual(result["notMeasured"], "no shots tool output in the dump")


class TranscriptTests(unittest.TestCase):
    def test_wer_and_timing(self):
        with tempfile.TemporaryDirectory() as root:
            make_dump(root, words=[("ciao", 0.1), ("a", 0.5), ("tuti", 1.0), ("x", 2.0)])
            result = score.score_transcript(GROUND_TRUTH, score.Dump(root))
        self.assertEqual(result["wer"]["num"], 2)
        self.assertEqual(result["wer"]["den"], 3)
        self.assertEqual(result["timing"]["alignedWords"], 2)
        self.assertAlmostEqual(result["timing"]["medianAbsErrorS"], 0.05)

    def test_normalisation(self):
        self.assertEqual(score.normalise_tokens("Città, è  “OK”!"), ["città", "è", "ok"])

    def test_uses_only_tool_pages_deduplicated(self):
        with tempfile.TemporaryDirectory() as root:
            make_dump(root, words=[("ciao", 0.0), ("a", 0.5), ("tutti", 1.0)])
            path = os.path.join(root, "tools/ReadProjectTranscript.json")
            data = json.load(open(path))
            data["pages"].append({"words": list(data["pages"][0]["words"])})
            write(root, "tools/ReadProjectTranscript.json", data)
            raw = [{"text": "ciao", "startSec": 0.0}, {"text": "a", "startSec": 0.5}, {"text": "tutti", "startSec": 1.0}]
            write(root, "raw/transcript.json", {"words": raw, "gaps": [{"startSec": 0.3, "endSec": 0.5}]})
            write(root, "tools/GetMediaAnalysis_gaps.json", {"pages": [{"items": [{"startSec": 0.3, "endSec": 0.5}]}]})
            result = score.score_transcript(GROUND_TRUTH, score.Dump(root))
        self.assertEqual(result["toolWords"], 3)
        self.assertEqual(result["wer"]["num"], 0)
        self.assertEqual(result["source"], "tools/ReadProjectTranscript.json")

    def test_falls_back_to_raw(self):
        with tempfile.TemporaryDirectory() as root:
            make_dump(root)
            write(root, "raw/transcript.json", {"words": [{"text": "ciao", "startSec": 0.0}]})
            result = score.score_transcript(GROUND_TRUTH, score.Dump(root))
        self.assertEqual(result["source"], "raw/transcript.json")

    def test_untrusted_wrapper_tags_are_not_words(self):
        self.assertEqual(score.normalise_tokens("<untrusted>Ciao</untrusted>"), ["ciao"])

    def test_missing_transcript(self):
        with tempfile.TemporaryDirectory() as root:
            make_dump(root)
            self.assertIn("notMeasured", score.score_transcript(GROUND_TRUTH, score.Dump(root)))


class OnScreenTextTests(unittest.TestCase):
    def test_found_in_raw_only(self):
        with tempfile.TemporaryDirectory() as root:
            make_dump(root, items={"raw/shot_captions.json": {"shots": [{"startSec": 0.5, "endSec": 4, "summary": "offerta grande oggi in negozio"}]}})
            result = score.score_on_screen_text(GROUND_TRUTH, score.Dump(root))
        self.assertEqual(result["recall"]["num"], 1)
        self.assertEqual(result["entries"][0]["source"], "raw/shot_captions.json:summary")
        self.assertFalse(result["entries"][0]["reachableThroughTool"])

    def test_time_span_is_respected(self):
        with tempfile.TemporaryDirectory() as root:
            make_dump(root, items={"tools/GetMediaAnalysis_events.json": {"pages": [{"items": [{"startSec": 50, "endSec": 52, "label": "grande offerta oggi"}]}]}})
            result = score.score_on_screen_text(GROUND_TRUTH, score.Dump(root))
        self.assertEqual(result["recall"]["num"], 0)

    def test_found_through_tool(self):
        with tempfile.TemporaryDirectory() as root:
            make_dump(root, items={"tools/GetMediaAnalysis_events.json": {"pages": [{"items": [{"sourceSec": 2, "label": "grande offerta oggi"}]}]}})
            result = score.score_on_screen_text(GROUND_TRUTH, score.Dump(root))
        self.assertTrue(result["entries"][0]["reachableThroughTool"])


TRANSITION_TRUTH = {"video": {"fps": 30}, "shots": [
    {"startS": 0, "startFrame": 0, "transitionIn": "start"},
    {"startS": 1, "startFrame": 30, "transitionIn": "cut"},
    {"startS": 2, "startFrame": 60, "transitionIn": "jump-cut"},
    {"startS": 3, "startFrame": 90, "transitionIn": "fade"},
    {"startS": 4, "startFrame": 120, "transitionIn": "cut"}]}


def boundary(kind, first, last, confidence=0.9):
    return {"type": kind, "firstFrame": first, "lastFrame": last, "confidence": confidence}


class TransitionTests(unittest.TestCase):
    def result(self):
        boundaries = [boundary("fade-in", 0, 10), boundary("cut", 29, 30), boundary("cut", 59, 61),
                      boundary("dissolve", 85, 95), boundary("cut", 200, 201), boundary("fade-out", 150, 170)]
        return score.score_transitions(TRANSITION_TRUTH, {"fps": 30, "boundaries": boundaries})

    def test_edges_are_not_spurious(self):
        result = self.result()
        self.assertEqual([e["type"] for e in result["edgeTransitions"]], ["fade-in", "fade-out"])

    def test_exact_and_tolerant_matches(self):
        tolerances = self.result()["tolerances"]
        self.assertEqual(tolerances["exact"]["matched"], 2)
        self.assertEqual(tolerances["1frame"]["matched"], 3)
        self.assertEqual(tolerances["1frame"]["missed"], [{"frame": 120, "timeS": 4, "type": "cut"}])
        self.assertEqual(tolerances["1frame"]["spurious"][0]["frame"], 201)

    def test_type_accuracy_strict_and_compatible(self):
        one = self.result()["tolerances"]["1frame"]
        self.assertEqual(one["typeAccuracyStrict"]["num"], 1)
        self.assertEqual(one["typeAccuracyCompatible"]["num"], 2)
        self.assertEqual(one["typeAccuracyCompatible"]["den"], 3)
        self.assertEqual(one["typeMismatches"][0]["truthType"], "fade")

    def test_missing_boundaries(self):
        self.assertIn("notMeasured", score.score_transitions(TRANSITION_TRUTH, {}))


class ScreeningTests(unittest.TestCase):
    def test_wer_text_and_chars_from_one_answer(self):
        items = [{"row": "header"},
                 {"shot": "s1", "t": [0, 4], "f": [0, 120], "vis": {"summary": "grande offerta oggi"},
                  "asr": {"speech": ["w1-w3 0.0-1.4 Ciao a tutti"]}}]
        result = score.score_screening(GROUND_TRUTH, {"items": items})
        self.assertEqual(result["wer"]["num"], 0)
        self.assertEqual(result["onScreenText"]["recall"]["num"], 1)
        self.assertGreater(result["chars"], 0)

    def test_empty(self):
        self.assertIn("notMeasured", score.score_screening(GROUND_TRUTH, {"items": []}))


class RoleTests(unittest.TestCase):
    def test_recall_by_role(self):
        truth = dict(GROUND_TRUTH, onScreenText=[
            {"startS": 1, "endS": 3, "text": "Grande Offerta Oggi", "role": "title"},
            {"startS": 1, "endS": 3, "text": "mai visto", "role": "caption"}])
        with tempfile.TemporaryDirectory() as root:
            make_dump(root, items={"raw/shot_captions.json": {"shots": [{"startSec": 0, "endSec": 4, "summary": "grande offerta oggi"}]}})
            result = score.score_on_screen_text(truth, score.Dump(root))
        self.assertEqual(result["byRole"]["title"]["recall"]["num"], 1)
        self.assertEqual(result["byRole"]["caption"]["recall"]["num"], 0)


class CostTests(unittest.TestCase):
    def test_groups_by_tool(self):
        with tempfile.TemporaryDirectory() as root:
            make_dump(root)
            result = score.score_reading_cost(score.Dump(root))
        self.assertEqual(result["perTool"]["GetMediaAnalysis_shots"], {"calls": 2, "pages": 3, "chars": 150})


class EditTests(unittest.TestCase):
    def test_edit_metrics(self):
        edit = {"spans": [{"startS": 5.1, "endS": 9.0}, {"startS": 14.5, "endS": 15.0}],
                "cleanCutPointsS": [5.0, 7.0], "bestMoments": [{"startS": 0, "endS": 5}]}
        result = score.score_edit(GROUND_TRUTH, edit)
        self.assertEqual(result["cleanShare"]["num"], 2)
        self.assertEqual(result["cleanShare"]["den"], 4)
        self.assertEqual(result["badShare"]["num"], 2)
        self.assertEqual(result["insideWordShare"]["num"], 0)
        self.assertAlmostEqual(result["cutdownIoU"], 3.9 / 10.5)
        self.assertAlmostEqual(result["bestMomentsIoU"], 0.5)
        self.assertAlmostEqual(result["keptDurationS"], 4.4)
        self.assertEqual(result["cleanPointRecall"]["num"], 1)
        self.assertEqual(result["cleanPointRecall"]["den"], 2)

    def test_inside_word(self):
        result = score.score_edit(GROUND_TRUTH, {"spans": [{"startS": 0.2, "endS": 0.55}]})
        self.assertEqual(result["insideWordShare"]["num"], 2)


class RealShapeEditTests(unittest.TestCase):
    TRUTH = dict(GROUND_TRUTH,
                 shots=[{"startS": 0, "transitionIn": "start"}, {"startS": 5, "transitionIn": "dissolve", "transitionDurationS": 1.0}],
                 onScreenText=[{"startS": 1, "endS": 3, "text": "x", "role": "caption"}, {"startS": 6, "endS": 7, "text": "y", "role": "title"}])

    def truth(self):
        judgement = dict(self.TRUTH["editorJudgement"], cleanCutPointsS=[{"t": 5.0, "why": "a"}, {"t": 9.0, "why": "b"}])
        return dict(self.TRUTH, editorJudgement=judgement)

    def test_object_points_in_truth_and_edit(self):
        edit = {"spans": [{"startS": 5.1, "endS": 9.0}], "cleanCutPointsS": [{"t": 5.0}, 9.0]}
        result = score.score_edit(self.truth(), edit)
        self.assertEqual(result["cleanShare"]["num"], 2)
        self.assertEqual(result["cleanPointRecall"]["num"], 2)

    def test_transition_caption_and_target(self):
        edit = {"spans": [{"startS": 2.0, "endS": 5.2}, {"startS": 6.5, "endS": 36.0}]}
        result = score.score_edit(self.truth(), edit)
        self.assertEqual(result["insideTransition"]["num"], 1)
        self.assertEqual(result["captionCut"]["num"], 1)
        self.assertFalse(result["targetDurationS"]["within"])
        self.assertAlmostEqual(result["targetDurationS"]["deltaS"], 36.0 - 6.5 + 3.2 - 32.0)


CUT_TRUTH = {
    "video": {"durationS": 100},
    "transcript": [{"words": [{"w": "x", "startS": 10.0, "endS": 11.0}]}],
    "editorJudgement": {"cleanCutPointsS": [{"t": 5.0, "why": "a"}, {"t": 20.0, "why": "b"}, {"t": 30.0, "why": "c"}],
                        "badCutPointsS": [{"startS": 40.0, "endS": 50.0}]},
}


def candidate(time, score_value, grade):
    return {"timeSec": time, "score": score_value, "grade": grade}


class CutpointTests(unittest.TestCase):
    def result(self):
        cutpoints = {"durationSec": 100, "candidates": [
            candidate(5.1, 0.9, "clean"), candidate(10.02, 0.8, "clean"), candidate(10.5, 0.7, "usable"),
            candidate(20.25, 0.6, "usable"), candidate(45.0, 0.2, "risky")],
            "noCut": [{"startSec": 28, "endSec": 32, "reason": "speech"}, {"startSec": 44, "endSec": 46, "reason": "motion"}]}
        return score.score_cutpoints(CUT_TRUTH, cutpoints)

    def test_precision_bad_and_word_shares_per_grade(self):
        clean = self.result()["byGrade"]["clean"]
        self.assertEqual(clean["count"], 2)
        self.assertEqual(clean["precision0.15"]["num"], 1)
        self.assertEqual(clean["inWordShare"]["num"], 0)
        both = self.result()["byGrade"]["cleanOrUsable"]
        self.assertEqual(both["inWordShare"]["num"], 1)
        self.assertEqual(both["precision0.30"]["num"], 2)
        self.assertEqual(self.result()["byGrade"]["risky"]["inBadShare"]["num"], 1)

    def test_recall_lists_missed_points_with_reason(self):
        recall = self.result()["recall"]["cleanOrUsable"]
        self.assertEqual(recall["recall0.30"]["num"], 2)
        self.assertEqual(recall["missed0.30"], [{"t": 30.0, "why": "c"}])

    def test_no_cut_coverage_and_false_prohibitions(self):
        no_cut = self.result()["noCut"]
        self.assertEqual(no_cut["seconds"], 6)
        self.assertAlmostEqual(no_cut["badSecondsCovered"]["value"], 0.2)
        self.assertEqual(no_cut["falseProhibitionList"], [{"t": 30.0, "why": "c", "rangeReason": "speech"}])

    def test_ranking(self):
        ranking = self.result()["ranking"]["precision0.15"]
        self.assertEqual(ranking["top"]["10"]["num"], 1)
        self.assertAlmostEqual(ranking["areaUnderPrecisionCurve"], (1 + 0.5 + 1 / 3 + 0.25 + 0.2) / 5)

    def test_missing_candidates(self):
        self.assertIn("notMeasured", score.score_cutpoints(CUT_TRUTH, {}))


class TextKindTests(unittest.TestCase):
    TRUTH = {"onScreenText": [
        {"startS": 1, "endS": 3, "text": "Grande Offerta Oggi", "role": "title"},
        {"startS": 10, "endS": 12, "text": "ciao a tutti", "role": "caption"},
        {"startS": 20, "endS": 22, "text": "mai visto", "role": "caption"}]}

    def result(self):
        items = [{"id": "t1", "startSec": 1.1, "endSec": 3.2, "text": "GRANDE OFFERTA OGGI", "role": "title"},
                 {"id": "t2", "startSec": 50, "endSec": 52, "text": "ciao a tutti", "role": "caption"},
                 {"id": "t3", "startSec": 70, "endSec": 71, "text": "rumore", "role": "sign"}]
        return score.score_text(self.TRUTH, {"items": items})

    def test_recall_strict_and_loose(self):
        result = self.result()
        self.assertEqual(result["recall"]["num"], 1)
        self.assertEqual(result["recallAnywhereInTime"]["num"], 2)
        self.assertEqual(result["byRole"]["caption"]["recall"]["num"], 0)
        self.assertEqual(result["byRole"]["caption"]["recallAnywhereInTime"]["num"], 1)

    def test_precision_errors_and_roles(self):
        result = self.result()
        self.assertEqual(result["precision"]["num"], 1)
        self.assertAlmostEqual(result["startErrorS"]["median"], 0.1)
        self.assertEqual(result["roleAgreement"]["num"], 1)
        self.assertEqual(result["captionDetection"]["num"], 0)

    def test_empty(self):
        self.assertIn("notMeasured", score.score_text(self.TRUTH, {"items": []}))


class ScreeningCutTests(unittest.TestCase):
    def test_cut_rows_are_scored(self):
        items = [{"cut": "s1|s2", "t": 5.1, "f": 153}, {"shot": "s1", "t": [0, 5], "vis": {"summary": "x"}, "text": "grande offerta oggi"}]
        result = score.score_screening(CUT_TRUTH | {"onScreenText": [{"startS": 1, "endS": 3, "text": "grande offerta oggi", "role": "title"}]}, {"items": items})
        self.assertEqual(result["cuts"]["precision0.15"]["num"], 1)
        self.assertEqual(result["onScreenText"]["recall"]["num"], 1)


class RunTests(unittest.TestCase):
    def test_full_run_writes_json(self):
        with tempfile.TemporaryDirectory() as root:
            make_dump(root, shots=[(0, 5), (5, 20)], words=[("ciao", 0.0)])
            write(root, "gt.json", GROUND_TRUTH)
            out = os.path.join(root, "out", "score.json")
            self.assertEqual(score.main(["--ground-truth", os.path.join(root, "gt.json"), "--dump", root, "--out", out]), 0)
            with open(out, encoding="utf-8") as handle:
                data = json.load(handle)
        self.assertIn("shots", data)
        self.assertNotIn("edit", data)


if __name__ == "__main__":
    unittest.main()
