#!/usr/bin/env python3
"""Per-film cut audit: facts about where an edit's cuts land. Developer tooling only.

Input: one run bundle (JSON) with the compile EDL, the video-analysis artifact, the editor's keep list, the compile
step output and the run's request text. Output: one Markdown report and one JSON file per film.

The tool states facts about cut placement. It takes no quality input and produces no verdict: nothing in it reads
a score, and nothing in the product reads it.

    python3 cut_audit.py --bundle run.json --out-dir out/
"""
from __future__ import annotations

import argparse
import json
import os
import re
import sys

EPS = 0.002
CLAUSE_PAUSE_SEC = 0.25
PAUSE_ONLY_SEC = 0.40
SILENCE_REACH_SEC = 0.02
# An edge this close to a word's own start or end is not "inside" that word (frame rounding).
WORD_EDGE_SLACK_SEC = 0.02
# An edge this close to a unit boundary counts as on it.
UNIT_EDGE_SLACK_SEC = 0.03
# An edge this close to a shot boundary counts as on a shot change.
SHOT_EDGE_SLACK_SEC = 0.12
# A word gap at least this long counts as silence at an edge.
SILENCE_GAP_SEC = 0.15

_CLOSERS = "\"'”’»)]}›“"
_ABBREVIATIONS = {
    "dr", "mr", "mrs", "ms", "prof", "vs", "etc", "eg", "ie", "inc", "ltd", "jr", "sr",
    "sig", "sigg", "dott", "dr.ssa", "ing", "avv", "ecc", "pag", "art", "cap", "tel", "ca",
}
SENTENCE, CLAUSE = "Sentence", "Clause"


# ---------------------------------------------------------------- speech units (the product's own rule, restated)

def _starts_lowercase(word):
    if word is None:
        return False
    for ch in word:
        if ch.isalpha():
            return ch.islower()
        if ch.isdigit():
            return False
    return False


def _is_abbreviation_or_initial(core):
    token = core.rstrip(".")
    space = token.rfind(" ")
    if space >= 0:
        token = token[space + 1:]
    token = token.strip("([\"“'")
    if len(token) == 1 and token.isalpha():
        return True
    return token.lower() in _ABBREVIATIONS or "." in token


def _pause_after(word, nxt, silences):
    gap = max(0.0, nxt["start"] - word["end"])
    lo = word["end"] - SILENCE_REACH_SEC
    hi = nxt["start"] + SILENCE_REACH_SEC
    for s in silences:
        if s["end"] > lo and s["start"] < hi:
            gap = max(gap, s["end"] - s["start"])
    return gap


def _end_of(text, next_text, pause, last):
    core = text.rstrip(_CLOSERS).rstrip()
    if core:
        c = core[-1]
        ellipsis = c == "…" or core.endswith("...")
        if ellipsis and not last and _starts_lowercase(next_text):
            return CLAUSE if pause >= PAUSE_ONLY_SEC else None
        if c in ".!?…":
            abbreviation = c == "." and _is_abbreviation_or_initial(core)
            if not abbreviation or pause >= CLAUSE_PAUSE_SEC:
                return SENTENCE
        elif c in ",;:—–" or (c == "-" and len(core) > 1 and core[-2] == " "):
            if pause >= CLAUSE_PAUSE_SEC:
                return CLAUSE
    if last:
        return SENTENCE
    return CLAUSE if pause >= PAUSE_ONLY_SEC else None


def resolve_units(words, silences, duration):
    """Speech units of one source: [{start, end, kind}] split at sentence ends, clause ends and long pauses."""
    usable = sorted((w for w in words if w["end"] > w["start"]), key=lambda w: (w["start"], w["end"]))
    if not usable:
        return _units_from_pauses(silences, duration) if not words else []
    units = []
    unit_start = usable[0]["start"]
    for i, w in enumerate(usable):
        last = i == len(usable) - 1
        pause = float("inf") if last else _pause_after(w, usable[i + 1], silences)
        kind = _end_of(w["text"], None if last else usable[i + 1]["text"], pause, last)
        if kind is None:
            continue
        units.append({"start": unit_start, "end": w["end"], "kind": kind, "lastText": w["text"]})
        if not last:
            unit_start = usable[i + 1]["start"]
    return units


def _units_from_pauses(silences, duration):
    units = []
    if not duration or duration <= 0:
        return units
    cursor = 0.0
    for s in sorted((s for s in silences if s["end"] - s["start"] >= PAUSE_ONLY_SEC), key=lambda s: s["start"]):
        if s["start"] > cursor:
            units.append({"start": cursor, "end": min(s["start"], duration), "kind": CLAUSE})
        cursor = max(cursor, s["end"])
    if cursor < duration:
        units.append({"start": cursor, "end": duration, "kind": CLAUSE})
    return units


def sentence_groups(units):
    """Sentences: runs of units up to and including the next unit that ends a sentence."""
    groups, cur = [], []
    for u in units:
        cur.append(u)
        if u["kind"] == SENTENCE:
            groups.append({"start": cur[0]["start"], "end": u["end"], "units": len(cur)})
            cur = []
    if cur:
        groups.append({"start": cur[0]["start"], "end": cur[-1]["end"], "units": len(cur)})
    return groups


# ---------------------------------------------------------------- artifact access

def _norm_word(w):
    return {"id": w.get("id"), "start": float(w["startSec"]), "end": float(w["endSec"]), "text": w.get("text") or ""}


class Source:
    """One source clip's words, silences, shots, units and sentences, all on the clip's own clock."""

    def __init__(self, index, analysis):
        self.index = index
        raw = analysis.get("words") or []
        # An artifact whose transcript came back as per-word segments carries no separate word list.
        self.word_source = "words" if raw else "segments"
        if not raw:
            raw = analysis.get("segments") or []
        self.words = sorted((_norm_word(w) for w in raw if int(w.get("sourceIndex") or 0) == index),
                            key=lambda w: (w["start"], w["end"]))
        self.silences = [{"id": s.get("id"), "start": float(s["startSec"]), "end": float(s["endSec"])}
                         for s in analysis.get("silenceSpans") or [] if int(s.get("sourceIndex") or 0) == index]
        self.shots = [s for s in analysis.get("shots") or [] if int(s.get("sourceIndex") or 0) == index]
        self.duration = 0.0
        for src in analysis.get("sources") or []:
            if int(src.get("sourceIndex") or 0) == index:
                self.duration = float((src.get("media") or {}).get("durationSec") or 0)
        if not self.duration:
            self.duration = float((analysis.get("media") or {}).get("durationSec") or 0) if index == 0 else 0.0
        if not self.duration and self.words:
            self.duration = self.words[-1]["end"]
        self.units = resolve_units(self.words, self.silences, self.duration)
        self.sentences = sentence_groups(self.units)

    def words_in(self, start, end):
        """Words whose midpoint is inside [start, end]."""
        return [w for w in self.words if start <= (w["start"] + w["end"]) / 2 <= end]

    def shot_at(self, t):
        for s in self.shots:
            if float(s["startSec"]) - EPS <= t <= float(s["endSec"]) + EPS:
                return s
        return None


def _id_index(analysis):
    """id -> (sourceIndex, start, end) for shots, silences, segments and words."""
    idx = {}
    for key in ("shots", "silenceSpans", "segments", "words"):
        for it in analysis.get(key) or []:
            if it.get("id") is not None:
                idx[it["id"]] = (int(it.get("sourceIndex") or 0), float(it["startSec"]), float(it["endSec"]))
    return idx


# ---------------------------------------------------------------- one edge

def classify_edge(src, t):
    """Where one cut edge (a source time) sits relative to the speech. Facts only."""
    out = {"sourceSec": round(t, 3)}
    inside_word = None
    for w in src.words:
        if w["start"] + WORD_EDGE_SLACK_SEC < t < w["end"] - WORD_EDGE_SLACK_SEC:
            inside_word = w
            break
    out["insideWord"] = inside_word["text"] if inside_word else None

    unit = None
    prev_unit = next_unit = None
    for u in src.units:
        if u["start"] + UNIT_EDGE_SLACK_SEC < t < u["end"] - UNIT_EDGE_SLACK_SEC:
            unit = u
            break
        if u["end"] - UNIT_EDGE_SLACK_SEC <= t:
            prev_unit = u
        elif next_unit is None and u["start"] + UNIT_EDGE_SLACK_SEC >= t:
            next_unit = u
    if unit is not None:
        out["position"] = "inside_sentence"
        out["detail"] = "mid_clause"
    elif not src.units:
        out["position"] = "no_speech"
        out["detail"] = "source has no speech units"
    elif prev_unit is None and next_unit is None:
        out["position"] = "no_speech"
        out["detail"] = "outside every speech unit"
    elif prev_unit is None:
        out["position"] = "between_sentences"
        out["detail"] = "before_first_speech"
    elif next_unit is None:
        out["position"] = "between_sentences"
        out["detail"] = "after_last_speech"
    elif prev_unit["kind"] == SENTENCE:
        out["position"] = "between_sentences"
        out["detail"] = "after_sentence_end"
    else:
        # A clause or pause ended the previous unit and the sentence goes on: not a sentence end.
        punct = prev_unit.get("lastText", "").rstrip(_CLOSERS)[-1:] in (",", ";", ":", "\u2014", "\u2013", "-")
        out["position"] = "between_clauses"
        out["detail"] = "after_clause_punctuation" if punct else "after_pause_only"

    gap = _word_gap_at(src, t)
    in_silence = any(s["start"] - EPS <= t <= s["end"] + EPS for s in src.silences) or gap >= SILENCE_GAP_SEC
    out["inSilence"] = bool(in_silence)
    out["wordGapSec"] = round(gap, 3)

    shot_change = None
    for s in src.shots:
        for b in (float(s["startSec"]), float(s["endSec"])):
            if 0 < b < src.duration - EPS and abs(b - t) <= SHOT_EDGE_SLACK_SEC:
                shot_change = round(b, 3)
    out["onShotChange"] = shot_change is not None
    out["shotChangeSec"] = shot_change
    return out


def _word_gap_at(src, t):
    """The length of the gap between words that contains t (0 when t is inside a word)."""
    prev_end, nxt_start = None, None
    for w in src.words:
        if w["end"] <= t:
            prev_end = w["end"]
        elif w["start"] >= t:
            nxt_start = w["start"]
            break
        else:
            return 0.0
    if prev_end is None and nxt_start is None:
        return 0.0
    if prev_end is None:
        return nxt_start
    if nxt_start is None:
        return max(0.0, src.duration - prev_end) if src.duration else 0.0
    return max(0.0, nxt_start - prev_end)


# ---------------------------------------------------------------- one span

def _excerpt(words, n=4):
    texts = [w["text"] for w in words]
    if len(texts) <= 2 * n:
        return " ".join(texts), ""
    return " ".join(texts[:n]), " ".join(texts[-n:])


# Words a span should not stop on or open with (English only; a language-specific heuristic, stated as such in the report).
DANGLING_END = {"and", "but", "or", "so", "the", "a", "an", "to", "of", "in", "on", "at", "with", "for", "that", "which", "because",
                "if", "when", "as", "is", "are", "was", "were", "it's", "i", "my", "your", "our", "their", "by", "from", "than", "then", "like"}
CONTINUATION_START = {"and", "but", "so", "because", "which", "that", "then", "or", "also", "plus", "cause"}


def span_facts(src, start, end):
    kept = src.words_in(start, end)
    first, last = _excerpt(kept)
    facts = {"keptWordCount": len(kept), "firstWords": first, "lastWords": last or first}
    if not kept:
        facts.update(startsMidSentence=False, endsMidSentence=False, startsMidClause=False, endsMidClause=False, speechless=True,
                     endsOnDanglingWord=False, startsWithContinuationWord=False)
        return facts
    facts["speechless"] = False
    fw, lw = kept[0], kept[-1]
    facts["startsMidSentence"] = not any(abs(s["start"] - fw["start"]) <= UNIT_EDGE_SLACK_SEC for s in src.sentences)
    facts["endsMidSentence"] = not any(abs(s["end"] - lw["end"]) <= UNIT_EDGE_SLACK_SEC for s in src.sentences)
    facts["startsMidClause"] = not any(abs(u["start"] - fw["start"]) <= UNIT_EDGE_SLACK_SEC for u in src.units)
    facts["endsMidClause"] = not any(abs(u["end"] - lw["end"]) <= UNIT_EDGE_SLACK_SEC for u in src.units)
    facts["endsOnDanglingWord"] = lw["text"].strip(" ,.;:!?\"'").lower() in DANGLING_END
    facts["startsWithContinuationWord"] = fw["text"].strip(" ,.;:!?\"'").lower() in CONTINUATION_START
    facts["lastKeptWordEndsWithTerminalPunct"] = lw["text"].rstrip(_CLOSERS).rstrip()[-1:] in (".", "!", "?", "…")
    return facts


# ---------------------------------------------------------------- order

def _lis_length(seq):
    import bisect
    tails = []
    for x in seq:
        i = bisect.bisect_right(tails, x)
        if i == len(tails):
            tails.append(x)
        else:
            tails[i] = x
    return len(tails)


def editor_spans(keep, idx):
    """The editor's keep list as ordered (sourceIndex, start, end); items whose ids do not resolve are listed as unresolved."""
    spans, unresolved = [], []
    for n, k in enumerate(keep or []):
        a, b = idx.get(k.get("fromId")), idx.get(k.get("toId"))
        if a is None or b is None:
            unresolved.append(n)
            spans.append(None)
            continue
        spans.append({"index": n, "source": a[0], "start": min(a[1], b[1]), "end": max(a[2], b[2]),
                      "fromId": k.get("fromId"), "toId": k.get("toId")})
    return spans, unresolved


def order_facts(segments, editor):
    """Editor order against output order, both ways: where each output segment came from, and where each editor span went."""
    real = [e for e in editor if e]
    out = {"editorSpanCount": len(real), "outputSegmentCount": len(segments)}
    # segment -> the editor span it overlaps most
    mapped, unmatched = [], []
    for i, sg in enumerate(segments):
        best, best_ov = None, 0.0
        for e in real:
            if e["source"] != sg["source"]:
                continue
            ov = min(sg["end"], e["end"]) - max(sg["start"], e["start"])
            if ov > best_ov:
                best, best_ov = e["index"], ov
        dur = max(sg["end"] - sg["start"], 1e-9)
        if best is None or best_ov / dur < 0.5:
            unmatched.append(i)
            mapped.append(None)
        else:
            mapped.append(best)
    out["mappedSequence"] = mapped
    out["segmentsNotFromEditorSpans"] = unmatched
    # editor span -> the output segment holding most of it, and the share of the span that survives
    position, kept_share, no_output = {}, {}, []
    for e in real:
        per_seg, covered = [], []
        for i, sg in enumerate(segments):
            if sg["source"] != e["source"]:
                continue
            lo, hi = max(sg["start"], e["start"]), min(sg["end"], e["end"])
            if hi > lo:
                per_seg.append((hi - lo, i))
                covered.append((lo, hi))
        covered.sort()
        total, cur = 0.0, None
        for lo, hi in covered:
            if cur is None or lo > cur[1]:
                if cur:
                    total += cur[1] - cur[0]
                cur = [lo, hi]
            else:
                cur[1] = max(cur[1], hi)
        if cur:
            total += cur[1] - cur[0]
        share = total / max(e["end"] - e["start"], 1e-9)
        kept_share[e["index"]] = round(share, 2)
        if per_seg and total >= 0.2:
            position[e["index"]] = max(per_seg)[1]
        else:
            no_output.append(e["index"])
    out["editorSpansWithNoOutput"] = no_output
    out["editorSpanKeptShare"] = kept_share
    seq = [position[e["index"]] for e in real if e["index"] in position]
    out["reorderedCount"] = len(seq) - _lis_length(seq) if seq else 0
    out["editorSpanOutputPosition"] = position
    out["editorOutOfSourceOrder"] = sum(1 for a, b in zip(real, real[1:]) if b["source"] == a["source"] and b["start"] < a["start"])
    out["outputOutOfSourceOrder"] = sum(
        1 for a, b in zip(segments, segments[1:]) if a["source"] == b["source"] and b["start"] < a["start"])
    out["editorDuplicateMapped"] = len([m for m in mapped if m is not None]) - len({m for m in mapped if m is not None})
    return out


# ---------------------------------------------------------------- coverage

def coverage_facts(sources, segments):
    res = {"perSource": []}
    total_words = kept_words = 0
    for src in sources:
        spans = sorted(((s["start"], s["end"]) for s in segments if s["source"] == src.index))
        if not src.words and not spans:
            continue
        kept = [w for w in src.words if any(a <= (w["start"] + w["end"]) / 2 <= b for a, b in spans)]
        total_words += len(src.words)
        kept_words += len(kept)
        speech_sec = sum(w["end"] - w["start"] for w in src.words)
        kept_sec = sum(w["end"] - w["start"] for w in kept)
        # longest stretch of source time no span covers
        merged = []
        for a, b in spans:
            if merged and a <= merged[-1][1]:
                merged[-1][1] = max(merged[-1][1], b)
            else:
                merged.append([a, b])
        gaps, cursor = [], 0.0
        for a, b in merged:
            if a > cursor:
                gaps.append((cursor, a))
            cursor = max(cursor, b)
        if src.duration and cursor < src.duration:
            gaps.append((cursor, src.duration))
        longest = max(gaps, key=lambda g: g[1] - g[0]) if gaps else None
        # longest run of dropped words
        run, best_run = [], []
        kept_ids = {id(w) for w in kept}
        for w in src.words:
            if id(w) in kept_ids:
                if len(run) > len(best_run):
                    best_run = run
                run = []
            else:
                run.append(w)
        if len(run) > len(best_run):
            best_run = run
        entry = {
            "sourceIndex": src.index, "durationSec": round(src.duration, 2),
            "speechWords": len(src.words), "keptSpeechWords": len(kept),
            "keptSpeechWordsPct": round(100 * len(kept) / len(src.words), 1) if src.words else None,
            "keptSpeechSecPct": round(100 * kept_sec / speech_sec, 1) if speech_sec else None,
            "keptSourceSec": round(sum(b - a for a, b in merged), 2),
            "longestDroppedSec": round(longest[1] - longest[0], 2) if longest else 0.0,
            "longestDroppedFrom": round(longest[0], 2) if longest else None,
            "longestDroppedWords": len(src.words_in(longest[0], longest[1])) if longest else 0,
        }
        if best_run:
            a, b = best_run[0]["start"], best_run[-1]["end"]
            f, l = _excerpt(best_run, 5)
            whole = [g for g in src.sentences if g["start"] >= a - UNIT_EDGE_SLACK_SEC and g["end"] <= b + UNIT_EDGE_SLACK_SEC]
            entry["longestDroppedSpeech"] = {"words": len(best_run), "fromSec": round(a, 2), "toSec": round(b, 2),
                                             "spanSec": round(b - a, 2), "wholeSentences": len(whole),
                                             "first": f, "last": l or f}
        res["perSource"].append(entry)
    res["speechWords"], res["keptSpeechWords"] = total_words, kept_words
    res["keptSpeechWordsPct"] = round(100 * kept_words / total_words, 1) if total_words else None
    return res


# ---------------------------------------------------------------- cues at the cuts

def _shot_visual(src, t):
    s = src.shot_at(t)
    if not s:
        return None
    v = s.get("visual") or {}
    return {"shot": s.get("id"), "motionClass": v.get("motionClass"), "cameraMove": v.get("cameraMove"),
            "headMotion": v.get("headMotion"), "tailMotion": v.get("tailMotion")}


def _find_cues(node, path=""):
    """Names of keys in a compile output / EDL subtree that carry speed, flash or transition information."""
    found = {}
    if isinstance(node, dict):
        for k, v in node.items():
            kl = k.lower()
            p = f"{path}.{k}" if path else k
            if any(w in kl for w in ("speed", "flash", "whip", "punch", "ramp", "transition", "dip")):
                found[p] = v
            elif isinstance(v, (dict, list)):
                found.update(_find_cues(v, p))
    elif isinstance(node, list):
        for i, v in enumerate(node[:200]):
            found.update(_find_cues(v, f"{path}[{i}]"))
    return found


def timeline_cuts(timeline):
    """The video track's items in order, with the per-item fields that describe a cut treatment."""
    for tr in (timeline or {}).get("tracks") or []:
        if tr.get("type") == "video":
            return [{k: it.get(k) for k in ("id", "transitionOut", "colorGrade", "speed", "flash") if k in it}
                    for it in tr.get("items") or []]
    return []


def cut_cues(sources, segments, edl, compile_out, timeline=None):
    """Per cut (between output segment i and i+1): the shot motion on both sides, plus any per-cut treatment the EDL names."""
    by_index = {s.index: s for s in sources}
    per_cut = []
    treatments = timeline_cuts(timeline) or None
    for i in range(len(segments) - 1):
        a, b = segments[i], segments[i + 1]
        c = {"cut": i + 1,
             "outgoing": _shot_visual(by_index[a["source"]], a["end"] - 0.02) if a["source"] in by_index else None,
             "incoming": _shot_visual(by_index[b["source"]], b["start"] + 0.02) if b["source"] in by_index else None}
        if treatments and i < len(treatments):
            c["outgoingItem"] = treatments[i]
        per_cut.append(c)
    summary = {}
    for name, node in (("edlTransitions", (edl or {}).get("transitions")), ("outputTransitions", (compile_out or {}).get("transitions"))):
        if node:
            summary[name] = node
    other = {}
    for name, node in (("edl", edl or {}), ("output", compile_out or {})):
        for k, v in _find_cues({kk: vv for kk, vv in node.items() if kk not in ("transitions", "segments", "captions")}).items():
            other[f"{name}.{k}"] = v
    return per_cut, summary, other


# ---------------------------------------------------------------- the audit

def audit(bundle):
    analysis = bundle["analysis"]
    edl = bundle.get("edl") or {}
    compile_out = bundle.get("compileOutput") or {}
    n_sources = max([int(w.get("sourceIndex") or 0) for w in analysis.get("words") or []]
                    + [int(s.get("sourceIndex") or 0) for s in analysis.get("sources") or []]
                    + [int(s.get("sourceIndex") or 0) for s in edl.get("segments") or []] + [0]) + 1
    sources = [Source(i, analysis) for i in range(n_sources)]
    by_index = {s.index: s for s in sources}

    segments, t_out = [], 0.0
    for s in edl.get("segments") or []:
        start = float(s.get("snappedStartSec", s.get("requestedStartSec")))
        end = float(s.get("snappedEndSec", s.get("requestedEndSec")))
        segments.append({"index": int(s.get("index", len(segments))), "source": int(s.get("sourceIndex") or 0),
                         "start": start, "end": end, "outStart": round(t_out, 3), "outEnd": round(t_out + (end - start), 3)})
        t_out += end - start

    spans = []
    for s in segments:
        src = by_index.get(s["source"]) or Source(s["source"], analysis)
        facts = span_facts(src, s["start"], s["end"])
        spans.append({**s, "durationSec": round(s["end"] - s["start"], 3), "startEdge": classify_edge(src, s["start"]),
                      "endEdge": classify_edge(src, s["end"]), **facts})

    ending = _ending(by_index, segments, spans, compile_out, edl)
    idx = _id_index(analysis)
    editor, unresolved = editor_spans(bundle.get("editorKeep"), idx) if bundle.get("editorKeep") is not None else ([], [])
    order = order_facts(segments, editor) if bundle.get("editorKeep") is not None else None
    if order is not None:
        order["editorItemsUnresolved"] = unresolved
        order["editorSpans"] = [{k: (round(v, 2) if isinstance(v, float) else v) for k, v in e.items()} if e else None for e in editor]
    coverage = coverage_facts(sources, segments)
    per_cut, tsummary, other_cues = cut_cues(sources, segments, edl, compile_out, bundle.get("timeline"))

    words_total = sum(len(s.words) for s in sources)
    word_source = sources[0].word_source if sources else "words"
    punct = sum(1 for s in sources for w in s.words if w["text"].rstrip(_CLOSERS)[-1:] in (".", "!", "?", "…", ",", ";", ":"))
    transcript = {"wordSource": word_source, "words": words_total, "wordsWithPunctuationPct": round(100 * punct / words_total, 1) if words_total else None,
                  "wordsLongerThan1Sec": sum(1 for s in sources for w in s.words if w["end"] - w["start"] > 1.0),
                  "zeroLengthWords": sum(1 for s in sources for w in s.words if w["end"] <= w["start"]),
                  "longestWordSec": round(max([w["end"] - w["start"] for s in sources for w in s.words] or [0.0]), 2),
                  "units": sum(len(s.units) for s in sources), "sentences": sum(len(s.sentences) for s in sources),
                  "sentenceUnits": sum(1 for s in sources for u in s.units if u["kind"] == SENTENCE),
                  "clauseUnits": sum(1 for s in sources for u in s.units if u["kind"] == CLAUSE)}

    punctuated = bool(words_total) and 100 * punct / words_total >= 5.0
    edges = [e for sp in spans for e in (sp["startEdge"], sp["endEdge"])]
    # the first start and the last end are the film's own opening and closing, not cuts between spans
    inner = [sp["endEdge"] for sp in spans[:-1]] + [sp["startEdge"] for sp in spans[1:]]
    summary = {
        "film": bundle.get("film"), "runId": bundle.get("runId"),
        "segments": len(spans), "cuts": max(0, len(spans) - 1),
        "outputDurationSec": round(t_out, 2), "reportedOutputDurationSec": compile_out.get("outputDurationSec"),
        "cutEdgesInsideSentence": sum(1 for e in inner if e["position"] == "inside_sentence"),
        "cutEdgesMidClause": sum(1 for e in inner if e["detail"] == "mid_clause"),
        "cutEdgesBetweenSentences": sum(1 for e in inner if e["position"] == "between_sentences"),
        "cutEdgesBetweenClauses": sum(1 for e in inner if e["position"] == "between_clauses"),
        "cutEdgesAfterPauseOnly": sum(1 for e in inner if e["detail"] == "after_pause_only"),
        "cutEdgesInSilence": sum(1 for e in inner if e["inSilence"]),
        "cutEdgesOnShotChange": sum(1 for e in inner if e["onShotChange"]),
        "cutEdgesInsideWord": sum(1 for e in edges if e["insideWord"]),
        "transcriptPunctuated": punctuated,
        "spansStartingMidUnit": sum(1 for sp in spans if sp.get("startsMidClause")),
        "spansEndingMidUnit": sum(1 for sp in spans if sp.get("endsMidClause")),
        "spansStartingMidSentence": sum(1 for sp in spans if sp.get("startsMidSentence")) if punctuated else None,
        "spansEndingMidSentence": sum(1 for sp in spans if sp.get("endsMidSentence")) if punctuated else None,
        "spansEndingOnDanglingWord": sum(1 for sp in spans if sp.get("endsOnDanglingWord")),
        "spansStartingWithContinuationWord": sum(1 for sp in spans if sp.get("startsWithContinuationWord")),
        "spansWithoutSpeech": sum(1 for sp in spans if sp.get("speechless")),
        "endsMidSentence": ending.get("endsMidSentence") if punctuated else None,
        "endsMidUnit": ending.get("endsMidClause"),
        "reorderedCount": order["reorderedCount"] if order else None,
        "keptSpeechWordsPct": coverage["keptSpeechWordsPct"],
    }
    return {"summary": summary, "request": bundle.get("request"), "transcript": transcript, "spans": spans,
            "ending": ending, "order": order, "coverage": coverage, "cuts": per_cut,
            "cueSummary": tsummary, "otherCues": other_cues,
            "compileNotes": {k: compile_out.get(k) for k in ("spanNormalization", "speechSafeCuts", "sentenceCheck", "speechCoverage", "length", "keepOrder")
                             if compile_out.get(k) is not None}}


def _ending(by_index, segments, spans, compile_out, edl):
    if not segments:
        return {}
    last = spans[-1]
    src = by_index.get(last["source"])
    res = {"lastSpanSource": last["source"], "lastSpanEndSourceSec": round(last["end"], 3),
           "outputDurationSec": round(last["outEnd"], 2), "endEdge": last["endEdge"],
           "endsMidSentence": last.get("endsMidSentence"), "endsMidClause": last.get("endsMidClause"),
           "lastWords": last.get("lastWords")}
    if src and src.units:
        lu = src.units[-1]
        res["lastSpokenUnitEndSourceSec"] = round(lu["end"], 3)
        res["lastSpanEndMinusLastSpokenUnitEndSec"] = round(last["end"] - lu["end"], 3)
        res["sourceSpeechWordsAfterEnding"] = len([w for w in src.words if w["start"] >= last["end"] - EPS])
        kept = src.words_in(last["start"], last["end"])
        if kept:
            res["tailAfterLastKeptWordSec"] = round(last["end"] - kept[-1]["end"], 3)
            res["lastKeptWordEndsSource"] = kept[-1] is src.words[-1]
    pf = (compile_out or {}).get("programFade")
    if pf:
        res["programFade"] = {k: pf.get(k) for k in ("videoOutSec", "audioOutSec")}
    return res


# ---------------------------------------------------------------- rendering

def render_markdown(r):
    s = r["summary"]
    L = [f"# Cut audit: {s['film']} ({s['runId']})", ""]
    if r.get("request"):
        L += ["Request: " + " ".join(str(r["request"]).split())[:600], ""]
    t = r["transcript"]
    L += [f"Transcript: {t['words']} words, {t['wordsWithPunctuationPct']}% carry punctuation, {t['units']} speech units "
          f"({t['sentenceUnits']} sentence-ended, {t['clauseUnits']} clause/pause-ended), {t['sentences']} sentences; "
          f"{t['wordsLongerThan1Sec']} words longer than 1 s (longest {t['longestWordSec']} s), {t['zeroLengthWords']} zero-length words "
          f"(word source: {t['wordSource']}).", ""]
    L += [f"Spans: {s['segments']}, cuts: {s['cuts']}, output {s['outputDurationSec']} s. "
          f"Cut edges: {s['cutEdgesInsideSentence']} inside a speech unit (mid-clause), "
          f"{s['cutEdgesBetweenSentences']} between sentences, {s['cutEdgesBetweenClauses']} between clauses/pauses ({s['cutEdgesAfterPauseOnly']} with no punctuation), {s['cutEdgesInSilence']} in silence, "
          f"{s['cutEdgesOnShotChange']} on a shot change; {s['cutEdgesInsideWord']} edges inside a word. "
          f"Spans starting mid-unit: {s['spansStartingMidUnit']}, ending mid-unit: {s['spansEndingMidUnit']} "
          f"(unit = a stretch of speech between punctuation or pauses of 0.4 s; sentence-level counts: starting {s['spansStartingMidSentence']}, ending {s['spansEndingMidSentence']}, "
          f"None when the transcript has no punctuation); ending on a dangling word: {s['spansEndingOnDanglingWord']}, opening on a continuation word: {s['spansStartingWithContinuationWord']}, "
          f"without speech: {s['spansWithoutSpeech']}.", ""]
    L += ["## Spans", "",
          "| # | src | source in-out | output in-out | start edge | end edge | kept words | first words | last words | mid-unit start/end | dangling end / continuation start |",
          "|---|---|---|---|---|---|---|---|---|---|---|"]
    for i, sp in enumerate(r["spans"]):
        def e(x):
            tags = [x["position"] + ("/" + x["detail"] if x["position"] != "no_speech" else "")]
            if x["inSilence"]:
                tags.append("silence")
            if x["onShotChange"]:
                tags.append("shot")
            if x["insideWord"]:
                tags.append("in-word '" + x["insideWord"] + "'")
            return " ".join(tags)
        L.append(f"| {i} | {sp['source']} | {sp['start']:.2f}-{sp['end']:.2f} | {sp['outStart']:.2f}-{sp['outEnd']:.2f} | "
                 f"{e(sp['startEdge'])} | {e(sp['endEdge'])} | {sp['keptWordCount']} | {sp['firstWords']} | {sp['lastWords']} | "
                 f"{'yes' if sp.get('startsMidClause') else 'no'}/{'yes' if sp.get('endsMidClause') else 'no'} | "
                 f"{'yes' if sp.get('endsOnDanglingWord') else 'no'}/{'yes' if sp.get('startsWithContinuationWord') else 'no'} |")
    en = r["ending"]
    L += ["", "## Ending", ""]
    for k, v in en.items():
        if k != "endEdge":
            L.append(f"- {k}: {v}")
    L.append(f"- endEdge: {en.get('endEdge', {}).get('position')}/{en.get('endEdge', {}).get('detail')}")
    o = r["order"]
    L += ["", "## Order", ""]
    if o is None:
        L.append("- editor keep list not supplied")
    else:
        L += [f"- editor spans: {o['editorSpanCount']}, output segments: {o['outputSegmentCount']}",
              f"- reordered (output segments out of the editor's order): {o['reorderedCount']}",
              f"- editor list out of source order: {o['editorOutOfSourceOrder']}, output out of source order: {o['outputOutOfSourceOrder']}",
              f"- output segments not from an editor span: {o['segmentsNotFromEditorSpans']}",
              f"- editor spans with no output: {o['editorSpansWithNoOutput']}",
              f"- editor span index per output segment: {o['mappedSequence']}",
              f"- output segment holding most of each editor span (editor index: segment): {o['editorSpanOutputPosition']}",
              f"- share of each editor span still in the output: {o['editorSpanKeptShare']}"]
    L += ["", "## Coverage", ""]
    for c in r["coverage"]["perSource"]:
        L.append(f"- source {c['sourceIndex']}: {c['keptSpeechWords']}/{c['speechWords']} speech words kept ({c['keptSpeechWordsPct']}%), "
                 f"{c['keptSourceSec']} s of {c['durationSec']} s kept; longest dropped stretch {c['longestDroppedSec']} s from {c['longestDroppedFrom']} "
                 f"({c['longestDroppedWords']} words)")
        d = c.get("longestDroppedSpeech")
        if d:
            L.append(f"  - longest dropped run of speech: {d['words']} words, {d['fromSec']}-{d['toSec']} s, {d['wholeSentences']} whole sentences: "
                     f"'{d['first']} ... {d['last']}'")
    L += ["", "## Cues at the cuts", ""]
    for c in r["cuts"]:
        o_, i_ = c.get("outgoing") or {}, c.get("incoming") or {}
        L.append(f"- cut {c['cut']}: out {o_.get('shot')} ({o_.get('motionClass')}, {o_.get('cameraMove')}, tail {o_.get('tailMotion')}); "
                 f"in {i_.get('shot')} ({i_.get('motionClass')}, {i_.get('cameraMove')}, head {i_.get('headMotion')})"
                 + (f"; outgoing item {json.dumps(c['outgoingItem'], sort_keys=True)}" if c.get("outgoingItem") is not None else ""))
    if r["cueSummary"]:
        L.append("- transitions: " + json.dumps(r["cueSummary"], sort_keys=True)[:900])
    if r["otherCues"]:
        L.append("- other speed/flash/transition keys: " + json.dumps(r["otherCues"], sort_keys=True)[:900])
    if r["compileNotes"]:
        L += ["", "## Compile notes", "", "```json", json.dumps(r["compileNotes"], indent=1, sort_keys=True), "```"]
    return "\n".join(L) + "\n"


_SAFE_NAME = re.compile(r"^[A-Za-z0-9._-]+$")


def safe_name(name):
    """A file stem that cannot leave the output directory."""
    if not _SAFE_NAME.match(name) or name in (".", ".."):
        raise ValueError(f"unsafe film name: {name!r}")
    return name


def safe_path(out_dir, filename):
    root = os.path.realpath(out_dir)
    path = os.path.realpath(os.path.join(root, filename))
    if os.path.dirname(path) != root:
        raise ValueError("path leaves the output directory")
    return path


def main(argv=None):
    ap = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    ap.add_argument("--bundle", required=True, nargs="+", help="run bundle JSON file(s)")
    ap.add_argument("--out-dir", required=True)
    a = ap.parse_args(argv)
    os.makedirs(a.out_dir, exist_ok=True)
    for path in a.bundle:
        with open(path, encoding="utf-8") as f:
            bundle = json.load(f)
        r = audit(bundle)
        name = safe_name(str(bundle.get("film") or os.path.splitext(os.path.basename(path))[0]))
        with open(safe_path(a.out_dir, name + ".json"), "w", encoding="utf-8") as f:
            json.dump(r, f, indent=1, sort_keys=True)
        with open(safe_path(a.out_dir, name + ".md"), "w", encoding="utf-8") as f:
            f.write(render_markdown(r))
        print(name, r["summary"]["segments"], "spans")
    return 0


if __name__ == "__main__":
    sys.exit(main())
