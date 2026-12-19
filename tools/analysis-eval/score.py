#!/usr/bin/env python3
"""Score what an analysis dump (from capture.py) gives an agent against a hand-made ground truth. Developer tooling only.

    python3 score.py --ground-truth gt.json --dump dump/ [--edit edit.json] --out score.json

Every metric carries numerator and denominator. A metric whose input is missing from the dump is reported as
{"notMeasured": <reason>}, never as zero.
"""
from __future__ import annotations

import argparse
import json
import os
import re
import statistics
import sys
import unicodedata

DEFAULT_FPS = 25.0
TEXT_OVERLAP = 0.6
CLEAN_WINDOW_S = 0.15
EPS = 1e-9
TEXT_KEYS = {"text", "label", "summary", "subjects", "caption", "title", "mood", "description", "content"}
START_KEYS = ("startSec", "sourceSec", "outputSec")


def ratio(num, den):
    return {"num": num, "den": den, "value": (num / den) if den else None}


def not_measured(reason):
    return {"notMeasured": reason}


def load_json(path):
    with open(path, encoding="utf-8") as handle:
        return json.load(handle)


UNTRUSTED_TAG = re.compile(r"</?untrusted>", re.IGNORECASE)


def normalise_tokens(text):
    text = unicodedata.normalize("NFKC", UNTRUSTED_TAG.sub(" ", str(text))).lower()
    cleaned = "".join(" " if unicodedata.category(ch)[0] in "PSZC" else ch for ch in text)
    return cleaned.split()


class Dump:
    def __init__(self, root):
        self.root = root

    def read(self, rel):
        path = os.path.join(self.root, rel)
        return load_json(path) if os.path.isfile(path) else None

    def files(self, folder):
        path = os.path.join(self.root, folder)
        if not os.path.isdir(path):
            return []
        return sorted(f"{folder}/{name}" for name in os.listdir(path) if name.endswith(".json"))

    def tool_items(self, rel):
        data = self.read(rel)
        if not isinstance(data, dict):
            return None
        pages = [p for p in data.get("pages", []) if isinstance(p, dict)]
        return pages

    def tool_list(self, rel, key):
        pages = self.tool_items(rel)
        if pages is None:
            return None
        return [item for page in pages for item in page.get(key, []) if isinstance(item, dict)]


def match_times(truth, tool, tolerance):
    pairs = sorted((abs(t - u), i, j) for i, t in enumerate(truth) for j, u in enumerate(tool) if abs(t - u) <= tolerance + EPS)
    used_t, used_u, matched = set(), set(), []
    for _, i, j in pairs:
        if i not in used_t and j not in used_u:
            used_t.add(i)
            used_u.add(j)
            matched.append((i, j))
    return matched, used_t, used_u


def frame_rate(truth):
    video = truth.get("video") if isinstance(truth.get("video"), dict) else {}
    for key in ("fps", "frameRate", "frameRateFps"):
        if isinstance(video.get(key), (int, float)) and video[key] > 0:
            return float(video[key])
    return DEFAULT_FPS


def prf(matched, tool_count, truth_count):
    precision = ratio(matched, tool_count)
    recall = ratio(matched, truth_count)
    f1 = (2 * matched / (tool_count + truth_count)) if (tool_count + truth_count) else None
    return precision, recall, f1


def score_shots(truth, dump):
    items = dump.tool_list("tools/GetMediaAnalysis_shots.json", "items")
    if not items:
        return not_measured("no shots tool output in the dump")
    shots = sorted(truth.get("shots", []), key=lambda s: s["startS"])
    truth_cuts = [s["startS"] for s in shots[1:]]
    kinds = [s.get("transitionIn") for s in shots[1:]]
    tool_cuts = sorted(i["startSec"] for i in items if isinstance(i.get("startSec"), (int, float)))[1:]
    fps = frame_rate(truth)
    result = {"fps": fps, "tolerances": {}}
    for frames in (1, 2):
        matched, used_t, used_u = match_times(truth_cuts, tool_cuts, frames / fps)
        precision, recall, f1 = prf(len(matched), len(tool_cuts), len(truth_cuts))
        result["tolerances"][f"{frames}frame" + ("s" if frames > 1 else "")] = {
            "matched": len(matched),
            "toolBoundaries": len(tool_cuts),
            "truthBoundaries": len(truth_cuts),
            "precision": precision,
            "recall": recall,
            "f1": f1,
            "missed": [{"timeS": truth_cuts[i], "transitionIn": kinds[i]} for i in range(len(truth_cuts)) if i not in used_t],
            "spurious": [{"timeS": tool_cuts[j]} for j in range(len(tool_cuts)) if j not in used_u],
        }
    return result


def align(reference, hypothesis):
    rows, cols = len(reference) + 1, len(hypothesis) + 1
    cost = [[0] * cols for _ in range(rows)]
    for i in range(rows):
        cost[i][0] = i
    for j in range(cols):
        cost[0][j] = j
    for i in range(1, rows):
        for j in range(1, cols):
            same = 0 if reference[i - 1] == hypothesis[j - 1] else 1
            cost[i][j] = min(cost[i - 1][j - 1] + same, cost[i - 1][j] + 1, cost[i][j - 1] + 1)
    i, j, equal = rows - 1, cols - 1, []
    while i > 0 and j > 0:
        same = 0 if reference[i - 1] == hypothesis[j - 1] else 1
        if cost[i][j] == cost[i - 1][j - 1] + same:
            if not same:
                equal.append((i - 1, j - 1))
            i, j = i - 1, j - 1
        elif cost[i][j] == cost[i - 1][j] + 1:
            i -= 1
        else:
            j -= 1
    return cost[-1][-1], equal[::-1]


def truth_words(truth):
    words = []
    for segment in truth.get("transcript", []):
        for word in segment.get("words", []):
            for token in normalise_tokens(word.get("w", "")):
                words.append((token, word.get("startS")))
    return words


def percentile(values, fraction):
    ordered = sorted(values)
    return ordered[min(len(ordered) - 1, int(round(fraction * (len(ordered) - 1))))]


def tool_transcript_words(dump):
    items = dump.tool_list("tools/ReadProjectTranscript.json", "words")
    if items:
        return items, "tools/ReadProjectTranscript.json"
    raw = dump.read("raw/transcript.json")
    if isinstance(raw, dict) and raw.get("words"):
        return [w for w in raw["words"] if isinstance(w, dict)], "raw/transcript.json"
    return None, None


def dedupe_words(words):
    seen, unique = set(), []
    for word in words:
        key = (round(word.get("startSec", 0) or 0, 3), str(word.get("text", "")))
        if key not in seen:
            seen.add(key)
            unique.append(word)
    return unique


def wer_and_timing(reference, hypothesis):
    errors, equal = align([r[0] for r in reference], [h[0] for h in hypothesis])
    result = {"wer": ratio(errors, len(reference)), "toolWords": len(hypothesis)}
    deltas = [abs(reference[i][1] - hypothesis[j][1]) for i, j in equal
              if isinstance(reference[i][1], (int, float)) and isinstance(hypothesis[j][1], (int, float))]
    if deltas:
        result["timing"] = {"alignedWords": len(deltas), "medianAbsErrorS": statistics.median(deltas),
                            "p90AbsErrorS": percentile(deltas, 0.9)}
    else:
        result["timing"] = not_measured("no aligned equal words")
    return result


def score_transcript(truth, dump):
    words, source = tool_transcript_words(dump)
    if not words:
        return not_measured("no transcript tool output in the dump")
    reference = truth_words(truth)
    if not reference:
        return not_measured("ground truth has no transcript words")
    hypothesis = [(token, w.get("startSec")) for w in dedupe_words(words) for token in normalise_tokens(w.get("text", ""))]
    result = wer_and_timing(reference, hypothesis)
    result["source"] = source
    return result


def text_fields(node, path, inherited, found):
    if isinstance(node, dict):
        start = next((node[k] for k in START_KEYS if isinstance(node.get(k), (int, float))), None)
        end = node.get("endSec") if isinstance(node.get("endSec"), (int, float)) else None
        here = (start, end) if start is not None else inherited
        for key, value in node.items():
            if key in TEXT_KEYS:
                strings = value if isinstance(value, list) else [value]
                for text in strings:
                    if isinstance(text, str):
                        found.append((key, text, here))
            elif isinstance(value, (dict, list)):
                text_fields(value, path, here, found)
    elif isinstance(node, list):
        for value in node:
            text_fields(value, path, inherited, found)


def overlaps(span, start, end):
    if span is None or span[0] is None:
        return True
    item_end = span[1] if span[1] is not None else span[0]
    return span[0] <= end + EPS and item_end >= start - EPS


def dump_text_fields(dump):
    sources = [x for x in dump.files("tools") + dump.files("raw") if not x.endswith("catalog.json")]
    fields = []
    for rel in sources:
        found = []
        text_fields(dump.read(rel), rel, None, found)
        fields.extend((f"{rel}:{key}", text, span, rel.startswith("tools/")) for key, text, span in found)
    return fields


def score_on_screen_text(truth, dump, fields=None):
    entries = truth.get("onScreenText", [])
    if not entries:
        return not_measured("ground truth has no onScreenText")
    if fields is None:
        fields = dump_text_fields(dump)
    if not fields:
        return not_measured("no tool or raw output in the dump")
    results, roles = [], {}
    for entry in entries:
        wanted = set(normalise_tokens(entry["text"]))
        best = None
        for source, text, span, reachable in fields:
            if not wanted or not overlaps(span, entry["startS"], entry["endS"]):
                continue
            share = len(wanted & set(normalise_tokens(text))) / len(wanted)
            if share >= TEXT_OVERLAP and (best is None or share > best[0] or (share == best[0] and reachable and not best[2])):
                best = (share, source, reachable)
        role = entry.get("role", "unknown")
        bucket = roles.setdefault(role, {"found": 0, "total": 0, "throughTool": 0})
        bucket["total"] += 1
        bucket["found"] += best is not None
        bucket["throughTool"] += bool(best and best[2])
        results.append({"startS": entry["startS"], "endS": entry["endS"], "role": role, "found": best is not None,
                        "overlap": best[0] if best else None, "source": best[1] if best else None,
                        "reachableThroughTool": best[2] if best else None})
    hits = sum(1 for r in results if r["found"])
    reachable = sum(1 for r in results if r["reachableThroughTool"])
    return {"recall": ratio(hits, len(entries)), "recallThroughTool": ratio(reachable, len(entries)),
            "storedButUnreadable": hits - reachable,
            "byRole": {role: {"recall": ratio(b["found"], b["total"]), "recallThroughTool": ratio(b["throughTool"], b["total"])}
                       for role, b in sorted(roles.items())},
            "entries": results}


def score_reading_cost(dump):
    manifest = dump.read("manifest.json")
    if not isinstance(manifest, dict) or not manifest.get("calls"):
        return not_measured("no manifest in the dump")
    per_tool = {}
    for call in manifest["calls"]:
        entry = per_tool.setdefault(call.get("name", "?"), {"calls": 0, "pages": 0, "chars": 0})
        entry["calls"] += 1
        entry["pages"] += call.get("pages") or 0
        entry["chars"] += call.get("chars") or 0
    return {"perTool": per_tool, "totalChars": sum(e["chars"] for e in per_tool.values()),
            "totalCalls": sum(e["calls"] for e in per_tool.values())}


def union(spans):
    merged = []
    for start, end in sorted((s["startS"], s["endS"]) for s in spans if s["endS"] > s["startS"]):
        if merged and start <= merged[-1][1]:
            merged[-1][1] = max(merged[-1][1], end)
        else:
            merged.append([start, end])
    return merged


def length(intervals):
    return sum(e - s for s, e in intervals)


def intersection(a, b):
    total = 0.0
    for s1, e1 in a:
        for s2, e2 in b:
            total += max(0.0, min(e1, e2) - max(s1, s2))
    return total


def iou(spans_a, spans_b):
    a, b = union(spans_a), union(spans_b)
    shared = intersection(a, b)
    whole = length(a) + length(b) - shared
    return shared / whole if whole else None


CUT_TYPES = {"cut", "jump-cut"}
TARGET_DURATION_S = (28.0, 32.0)


def point_time(point):
    return point["t"] if isinstance(point, dict) else point


def point_times(points):
    return [point_time(p) for p in points or []]


def transition_spans(truth):
    spans = []
    for shot in truth.get("shots", []):
        duration = shot.get("transitionDurationS") or 0
        if duration > 0 and shot.get("transitionIn") not in CUT_TYPES and shot.get("transitionIn") != "start":
            spans.append((shot["startS"] - duration / 2, shot["startS"] + duration / 2))
    return spans


def score_edit(truth, edit):
    judgement = truth.get("editorJudgement", {})
    spans = edit.get("spans", [])
    instants = [t for span in spans for t in (span["startS"], span["endS"])]
    clean = point_times(judgement.get("cleanCutPointsS"))
    bad = judgement.get("badCutPointsS", [])
    word_spans = [(w["startS"], w["endS"]) for seg in truth.get("transcript", []) for w in seg.get("words", [])]
    captions = [(e["startS"], e["endS"]) for e in truth.get("onScreenText", []) if e.get("role") == "caption"]
    transitions = transition_spans(truth)
    kept = length(union(spans))
    low, high = TARGET_DURATION_S
    result = {
        "cutInstants": len(instants),
        "cleanShare": ratio(sum(1 for t in instants if any(abs(t - c) <= CLEAN_WINDOW_S + EPS for c in clean)), len(instants)),
        "badShare": ratio(sum(1 for t in instants if any(b["startS"] <= t <= b["endS"] for b in bad)), len(instants)),
        "insideWordShare": ratio(sum(1 for t in instants if any(s < t < e for s, e in word_spans)), len(instants)),
        "insideTransition": ratio(sum(1 for t in instants if any(s < t < e for s, e in transitions)), len(instants)),
        "captionCut": ratio(sum(1 for t in instants if any(s < t < e for s, e in captions)), len(instants)),
        "cutdownIoU": iou(spans, judgement.get("thirtySecondCutdown", [])),
        "bestMomentsIoU": iou(edit.get("bestMoments", []), judgement.get("bestMoments", [])),
        "keptDurationS": kept,
        "targetDurationS": {"min": low, "max": high, "within": low <= kept <= high, "deltaS": 0 if low <= kept <= high else (kept - low if kept < low else kept - high)},
    }
    offered = point_times(edit.get("cleanCutPointsS")) if edit.get("cleanCutPointsS") is not None else None
    if offered is None:
        result["cleanPointRecall"] = not_measured("edit offers no cleanCutPointsS")
    else:
        result["cleanPointRecall"] = ratio(sum(1 for c in clean if any(abs(c - o) <= CLEAN_WINDOW_S + EPS for o in offered)), len(clean))
    return result


GRADUAL_PAD = 2
EDGE_SLACK = 2
COMPATIBLE_TYPES = {frozenset(("cut", "jump-cut"))}


def types_compatible(truth_type, tool_type):
    return truth_type == tool_type or frozenset((truth_type, tool_type)) in COMPATIBLE_TYPES


def is_edge_boundary(boundary, last_shot_start):
    first, last = boundary.get("firstFrame", 0), boundary.get("lastFrame", 0)
    return first <= 0 or (str(boundary.get("type", "")).startswith("fade") and first > last_shot_start + EDGE_SLACK)


def boundary_distance(frame, boundary):
    first, last = boundary["firstFrame"], boundary["lastFrame"]
    if boundary.get("type") in ("cut", "jump-cut"):
        return abs(last - frame)
    low, high = first - GRADUAL_PAD, last + GRADUAL_PAD
    return 0 if low <= frame <= high else min(abs(frame - low), abs(frame - high)) + GRADUAL_PAD


def describe(boundary, fps):
    return {"frame": boundary["lastFrame"], "firstFrame": boundary["firstFrame"], "timeS": round(boundary["lastFrame"] / fps, 3),
            "type": boundary.get("type"), "confidence": boundary.get("confidence")}


def score_transitions(truth, transitions):
    shots = sorted((s for s in truth.get("shots", []) if "startFrame" in s), key=lambda s: s["startFrame"])
    boundaries = transitions.get("boundaries") if isinstance(transitions, dict) else None
    if len(shots) < 2 or boundaries is None:
        return not_measured("ground truth has no shot frames or the transitions answer has no boundaries")
    fps = transitions.get("fps") or frame_rate(truth)
    last_start = shots[-1]["startFrame"]
    edge = [b for b in boundaries if is_edge_boundary(b, last_start)]
    inner = [b for b in boundaries if not is_edge_boundary(b, last_start)]
    truth_cuts = shots[1:]
    result = {"fps": fps, "edgeTransitions": [describe(b, fps) for b in edge], "tolerances": {}}
    for name, tolerance in (("exact", 0), ("1frame", 1), ("2frames", 2)):
        pairs = sorted((boundary_distance(t["startFrame"], b), i, j)
                       for i, t in enumerate(truth_cuts) for j, b in enumerate(inner)
                       if boundary_distance(t["startFrame"], b) <= tolerance)
        used_t, used_b, matched = set(), set(), []
        for _, i, j in pairs:
            if i not in used_t and j not in used_b:
                used_t.add(i)
                used_b.add(j)
                matched.append((i, j))
        precision, recall, f1 = prf(len(matched), len(inner), len(truth_cuts))
        strict = sum(1 for i, j in matched if truth_cuts[i].get("transitionIn") == inner[j].get("type"))
        compatible = sum(1 for i, j in matched if types_compatible(truth_cuts[i].get("transitionIn"), inner[j].get("type")))
        result["tolerances"][name] = {
            "matched": len(matched), "toolBoundaries": len(inner), "truthBoundaries": len(truth_cuts),
            "precision": precision, "recall": recall, "f1": f1,
            "typeAccuracyStrict": ratio(strict, len(matched)),
            "typeAccuracyCompatible": ratio(compatible, len(matched)),
            "typeMismatches": [{"frame": truth_cuts[i]["startFrame"], "truthType": truth_cuts[i].get("transitionIn"),
                                "toolType": inner[j].get("type")} for i, j in matched
                               if not types_compatible(truth_cuts[i].get("transitionIn"), inner[j].get("type"))],
            "missed": [{"frame": truth_cuts[i]["startFrame"], "timeS": truth_cuts[i]["startS"], "type": truth_cuts[i].get("transitionIn")}
                       for i in range(len(truth_cuts)) if i not in used_t],
            "spurious": [describe(inner[j], fps) for j in range(len(inner)) if j not in used_b],
        }
    return result


SCREENING_TEXT_KEYS = ("text", "onScreen", "ocr")


def screening_cuts(truth, items):
    times = [i["t"] for i in items if "cut" in i and isinstance(i.get("t"), (int, float))]
    if not times:
        return not_measured("screening carries no cut rows")
    judgement = truth.get("editorJudgement", {})
    clean = point_times(judgement.get("cleanCutPointsS"))
    bad = judgement.get("badCutPointsS", [])
    words = [(w["startS"], w["endS"]) for seg in truth.get("transcript", []) for w in seg.get("words", [])]
    return candidate_stats(times, clean, bad, words)


def screening_fields(items):
    fields = []
    for item in items:
        if "t" not in item or not ("vis" in item or any(k in item for k in SCREENING_TEXT_KEYS)):
            continue
        t = item["t"]
        span = (t[0], t[1]) if isinstance(t, list) and len(t) == 2 else (t, t)
        for key in SCREENING_TEXT_KEYS:
            if key in item:
                for text in (item[key] if isinstance(item[key], list) else [item[key]]):
                    if isinstance(text, str):
                        fields.append((f"screening:{key}", text, span, True))
        for key, value in (item.get("vis") or {}).items():
            for text in (value if isinstance(value, list) else [value]):
                if isinstance(text, str):
                    fields.append((f"screening:{key}", text, span, True))
    return fields


def screening_words(items):
    words = []
    for item in items:
        asr = item.get("asr")
        for line in (asr.get("speech", []) if isinstance(asr, dict) else []):
            parts = line.split(" ", 2)
            if len(parts) < 3:
                continue
            start = parts[1].split("-")[0]
            try:
                start = float(start)
            except ValueError:
                start = None
            for token in normalise_tokens(parts[2]):
                words.append((token, start))
    return words


def score_screening(truth, screening):
    items = screening.get("items") if isinstance(screening, dict) else None
    if not items:
        return not_measured("the screening answer has no items")
    reference = truth_words(truth)
    hypothesis = screening_words(items)
    result = {"cuts": screening_cuts(truth, items), "chars": len(json.dumps(items, ensure_ascii=False, separators=(",", ":"))), "items": len(items),
              "onScreenText": score_on_screen_text(truth, None, screening_fields(items))}
    if hypothesis and reference:
        errors, _ = align([r[0] for r in reference], [h[0] for h in hypothesis])
        result["wer"] = ratio(errors, len(reference))
        result["toolWords"] = len(hypothesis)
    else:
        result["wer"] = not_measured("screening carries no speech lines or ground truth has no words")
    return result


WORD_SHRINK_S = 0.04
CUTPOINT_TOLERANCES = (("0.15", 0.15), ("0.30", 0.30))
TOP_K = (10, 20, 30)


def near_any(time, points, tolerance):
    return any(abs(time - p) <= tolerance + EPS for p in points)


def candidate_stats(times, clean, bad, words):
    count = len(times)
    stats = {"count": count}
    for name, tolerance in CUTPOINT_TOLERANCES:
        stats[f"precision{name}"] = ratio(sum(1 for t in times if near_any(t, clean, tolerance)), count)
    stats["inBadShare"] = ratio(sum(1 for t in times if any(b["startS"] <= t <= b["endS"] for b in bad)), count)
    stats["inWordShare"] = ratio(sum(1 for t in times if any(s + WORD_SHRINK_S < t < e - WORD_SHRINK_S for s, e in words)), count)
    return stats


def clean_recall(clean_points, times):
    result = {}
    for name, tolerance in CUTPOINT_TOLERANCES:
        hit = [p for p in clean_points if near_any(p["t"], times, tolerance)]
        result[f"recall{name}"] = ratio(len(hit), len(clean_points))
        result[f"missed{name}"] = [{"t": p["t"], "why": p.get("why")} for p in clean_points if p not in hit]
    return result


def ranking(candidates, clean):
    ordered = sorted(candidates, key=lambda c: -c.get("score", 0))
    result = {}
    for name, tolerance in CUTPOINT_TOLERANCES:
        flags = [near_any(c["timeSec"], clean, tolerance) for c in ordered]
        running, curve = 0, []
        for index, flag in enumerate(flags, 1):
            running += flag
            curve.append(running / index)
        result[f"precision{name}"] = {
            "areaUnderPrecisionCurve": (sum(curve) / len(curve)) if curve else None,
            "overall": ratio(sum(flags), len(flags)),
            "top": {str(k): ratio(sum(flags[:k]), len(flags[:k])) for k in TOP_K},
        }
    return result


def no_cut_stats(truth, no_cut, clean_points, duration):
    ranges = [{"startS": r.get("startSec", r.get("start")), "endS": r.get("endSec", r.get("end")), "reason": r.get("reason")} for r in no_cut]
    merged = union(ranges)
    total = length(merged)
    bad = union(truth.get("editorJudgement", {}).get("badCutPointsS", []))
    bad_seconds = length(bad)
    false_prohibitions = []
    for point in clean_points:
        for r in ranges:
            if r["startS"] <= point["t"] <= r["endS"]:
                false_prohibitions.append({"t": point["t"], "why": point.get("why"), "rangeReason": r["reason"]})
                break
    return {"ranges": len(ranges), "seconds": total, "shareOfFilm": ratio(total, duration) if duration else not_measured("no film duration"),
            "badSecondsCovered": {"num": intersection(merged, bad), "den": bad_seconds,
                                  "value": (intersection(merged, bad) / bad_seconds) if bad_seconds else None},
            "falseProhibitions": ratio(len(false_prohibitions), len(clean_points)), "falseProhibitionList": false_prohibitions}


def score_cutpoints(truth, cutpoints):
    candidates = cutpoints.get("candidates") if isinstance(cutpoints, dict) else None
    if candidates is None:
        return not_measured("the cutpoints answer has no candidates")
    judgement = truth.get("editorJudgement", {})
    clean_points = [p if isinstance(p, dict) else {"t": p} for p in judgement.get("cleanCutPointsS", [])]
    clean = [p["t"] for p in clean_points]
    bad = judgement.get("badCutPointsS", [])
    words = [(w["startS"], w["endS"]) for seg in truth.get("transcript", []) for w in seg.get("words", [])]
    duration = cutpoints.get("durationSec") or (truth.get("video") or {}).get("durationS")
    groups = {"clean": {"clean"}, "usable": {"usable"}, "risky": {"risky"}, "cleanOrUsable": {"clean", "usable"}}
    result = {"truthCleanPoints": len(clean), "byGrade": {}, "recall": {}}
    for name, grades in groups.items():
        times = [c["timeSec"] for c in candidates if c.get("grade") in grades]
        result["byGrade"][name] = candidate_stats(times, clean, bad, words)
        if name in ("clean", "cleanOrUsable"):
            result["recall"][name] = clean_recall(clean_points, times)
    result["ranking"] = ranking(candidates, clean)
    result["noCut"] = no_cut_stats(truth, cutpoints.get("noCut", []), clean_points, duration)
    return result


def score_text(truth, text):
    items = text.get("items") if isinstance(text, dict) else None
    if not items:
        return not_measured("the text answer has no items")
    entries = truth.get("onScreenText", [])
    if not entries:
        return not_measured("ground truth has no onScreenText")
    token_sets = [set(normalise_tokens(i.get("text", ""))) for i in items]

    def share(entry_tokens, index):
        return len(entry_tokens & token_sets[index]) / len(entry_tokens) if entry_tokens else 0.0

    def time_overlaps(entry, item):
        return item["startSec"] <= entry["endS"] + EPS and item["endSec"] >= entry["startS"] - EPS

    pairs, loose_hits, roles = [], 0, {}
    for entry in entries:
        wanted = set(normalise_tokens(entry["text"]))
        scored = [(share(wanted, i), i) for i in range(len(items))]
        timed = [(sh, i) for sh, i in scored if sh >= TEXT_OVERLAP and time_overlaps(entry, items[i])]
        loose = any(sh >= TEXT_OVERLAP for sh, _ in scored)
        loose_hits += loose
        best = max(timed, key=lambda p: (p[0], -abs(items[p[1]]["startSec"] - entry["startS"])), default=None)
        role = entry.get("role", "unknown")
        bucket = roles.setdefault(role, {"strict": 0, "loose": 0, "total": 0})
        bucket["total"] += 1
        bucket["loose"] += loose
        bucket["strict"] += best is not None
        if best:
            pairs.append((entry, items[best[1]]))
    matched_items = 0
    for index, item in enumerate(items):
        if any(share(set(normalise_tokens(e["text"])), index) >= TEXT_OVERLAP and time_overlaps(e, item) for e in entries):
            matched_items += 1
    start_errors = [abs(i["startSec"] - e["startS"]) for e, i in pairs]
    end_errors = [abs(i["endSec"] - e["endS"]) for e, i in pairs]
    result = {
        "items": len(items),
        "recall": ratio(len(pairs), len(entries)),
        "recallAnywhereInTime": ratio(loose_hits, len(entries)),
        "precision": ratio(matched_items, len(items)),
        "byRole": {role: {"recall": ratio(b["strict"], b["total"]), "recallAnywhereInTime": ratio(b["loose"], b["total"])}
                   for role, b in sorted(roles.items())},
        "roleAgreement": ratio(sum(1 for e, i in pairs if i.get("role") == e.get("role")), len(pairs)),
        "captionDetection": ratio(roles.get("caption", {}).get("strict", 0), roles.get("caption", {}).get("total", 0)),
    }
    if pairs:
        result["startErrorS"] = {"median": statistics.median(start_errors), "p90": percentile(start_errors, 0.9)}
        result["endErrorS"] = {"median": statistics.median(end_errors), "p90": percentile(end_errors, 0.9)}
    return result


def score_all(truth, dump_root, edit=None, transitions=None, screening=None, cutpoints=None, text=None):
    dump = Dump(dump_root)
    result = {"shots": score_shots(truth, dump), "transcript": score_transcript(truth, dump),
              "onScreenText": score_on_screen_text(truth, dump), "readingCost": score_reading_cost(dump)}
    if edit is not None:
        result["edit"] = score_edit(truth, edit)
    if transitions is not None:
        result["transitions"] = score_transitions(truth, transitions)
    if screening is not None:
        result["screening"] = score_screening(truth, screening)
    if cutpoints is not None:
        result["cutpoints"] = score_cutpoints(truth, cutpoints)
    if text is not None:
        result["text"] = score_text(truth, text)
    return result


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--ground-truth", required=True)
    parser.add_argument("--dump", required=True)
    parser.add_argument("--edit")
    parser.add_argument("--transitions")
    parser.add_argument("--screening")
    parser.add_argument("--cutpoints")
    parser.add_argument("--text")
    parser.add_argument("--out", required=True)
    args = parser.parse_args(argv)
    result = score_all(load_json(args.ground_truth), args.dump, load_json(args.edit) if args.edit else None,
                        load_json(args.transitions) if args.transitions else None,
                        load_json(args.screening) if args.screening else None,
                        load_json(args.cutpoints) if args.cutpoints else None,
                        load_json(args.text) if args.text else None)
    os.makedirs(os.path.dirname(os.path.abspath(args.out)), exist_ok=True)
    with open(args.out, "w", encoding="utf-8") as handle:
        json.dump(result, handle, indent=1, ensure_ascii=False)
    return 0


if __name__ == "__main__":
    sys.exit(main())
