# cut-audit

Developer tooling. It states facts about where an edit's cuts land; it takes no quality input and produces no verdict.
Nothing in the product references it, and it is not registered anywhere.

For one finished run it reports, as a Markdown table plus a JSON file:

* every kept span: source in/out, output in/out, the words it keeps (first and last few), and whether it starts or ends mid-sentence;
* every cut edge: inside a sentence, between sentences, between clauses or pauses, in silence, on a shot change, or inside a word;
* the ending: the last span's end against the last spoken unit of its source, and the speech left after it;
* order: the editor's keep list against the output order (how many segments are out of the editor's order, which editor spans vanished, which segments the editor never listed);
* coverage: how much of the source's speech is kept, the longest dropped stretch, the longest dropped run of speech;
* cues at each cut: the shot motion on both sides and the per-cut treatment the timeline names.

Sentence units use the same rule as the engine's `SentenceBoundaries` (punctuation, clause pauses of 0.25 s, pause-only breaks of 0.40 s), restated in Python so the audit judges cuts by the engine's own notion of a sentence.

## Use

```
python3 export_runs.py --runs runs.json --out-dir bundles/      # needs the local staging stack up; read-only
python3 cut_audit.py --bundle bundles/*.bundle.json --out-dir reports/
python3 -m unittest test_cut_audit -v
```

A bundle is one JSON object: `film`, `runId`, `request`, `analysis` (the video-analysis artifact), `edl` (the compile step's EDL),
`compileOutput` (the compile step output), optional `editorKeep` (the editor step's keep list) and optional `timeline`.
`export_runs.py` reads those from the stack with SELECTs and object GETs only, and for the executions named in `runs.json` only.
