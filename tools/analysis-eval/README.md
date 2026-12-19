# analysis-eval

Developer tooling that dumps exactly what an agent's analysis read tools return for one video on a running stack.
It is not part of the product and never a runtime gate: nothing in the product reads its output.

## What it does

1. Logs in (`POST /api/v1/auth/token`) or takes a bearer token.
2. Finds or creates a project (`POST /api/v1/projects`) and uploads the video (`POST /api/v1/projects/{id}/files`, field `file`).
3. Requests analysis kinds (`POST .../media/file:{id}/analysis`) and polls `GET .../analysis` until they settle.
4. Writes, one JSON file per call:
   - `raw/<kind>.json`: the stored data of every ready kind (`GET .../analysis/{kind}`).
   - `tools/GetMediaAnalysis_<kind>.json`, `tools/ReadProjectTranscript.json`, `tools/GetMusicBeats.json`, and
     `tools/GetOutput.json` when `--output-id` is given: the read tools called through the tool bridge
     (`POST /api/v1/assistant/tool-call`), with `nextCursor` paging followed to the end.
   - `tools/catalog.json`: name, description and input schema of those tools from `GET /api/v1/assistant/tool-catalog`.
   - `states.json` and `manifest.json`: per-kind states, and every call with pages, items, bytes, characters,
     wall time, the estimate and start answers of each request, and the stored kinds that have no read tool.

Credentials and tokens are never written to disk. A refused call is recorded with its exact response and the run goes on.

## Usage

    python3 tools/analysis-eval/capture.py --base-url http://localhost:8080 \
        --email you@example.com --password '...' --create-project analysis-eval \
        --file film.mp4 --out dump/

Credentials may also come from `ANALYSIS_EVAL_URL`, `ANALYSIS_EVAL_EMAIL`, `ANALYSIS_EVAL_PASSWORD` or
`ANALYSIS_EVAL_TOKEN`. Use `--project <id>` to reuse a project instead of `--create-project <name>`.

`--kinds` is a comma list (default: all free kinds). The metered kinds, `transcript` and `shot_captions`, are only
requested with `--paid`; the estimate is printed first, and the two are sent as separate requests with
`--language` (default `it`) for the transcript.

## Tests

    python3 -m unittest discover -s tools/analysis-eval

## Score

`score.py` compares a dump with a hand-made ground-truth file (top-level keys `video`, `shots`, `onScreenText`,
`transcript`, `audio`, `editorJudgement`, `questions`) and writes one JSON file. Neither input is kept in the repo.

    python3 tools/analysis-eval/score.py --ground-truth gt.json --dump dump/ --out score.json [--edit edit.json]

Metrics, each with numerator and denominator; a metric whose input is missing from the dump is `{"notMeasured": reason}`:

- `shots`: boundary precision, recall and F1 at 1 and 2 frames (fps from `video.fps`, default 25), with the missed
  boundaries (and their `transitionIn`) and the spurious ones.
- `transcript`: WER and the median and p90 absolute word start error over aligned equal words.
- `onScreenText`: recall of ground-truth entries (token overlap >= 0.6, within the entry span when the dump item has times),
  the source field that matched, and whether it is reachable through a tool (`tools/`) or stored only in `raw/`.
- `readingCost`: calls, pages and characters per tool from `manifest.json`.
- `edit` (with `--edit {"spans":[...],"cleanCutPointsS":[...],"bestMoments":[...]}`): share of cut instants near a clean
  point (+-0.15 s), inside a bad range, inside a spoken word; IoU with the 30-second cutdown and the best moments; kept
  duration; recall of ground-truth clean points by the offered ones.

Further inputs: `--transitions <json>` (stored result of the `transitions` kind) scores boundaries at exact, 1 and 2 frames
against the ground-truth incoming-shot `startFrame` (gradual boundaries match inside `[firstFrame,lastFrame]` +-2), with strict and
compatible (`cut`~`jump-cut`) type accuracy, missed and spurious lists, and `edgeTransitions` (fade-in at frame 0, fade-out inside
the last shot) reported apart. `--screening <json>` scores on-screen-text recall and WER from that single answer, with its char count.
Transcript words come only from the `ReadProjectTranscript` tool pages (de-duplicated by start time), falling back to
`raw/transcript.json`; the output names the `source`. On-screen text recall is also broken down by ground-truth `role`.

`--cutpoints <json>` scores the `cutpoints` kind: per grade (clean, usable, risky, clean or usable) the count, precision against
ground-truth clean points within 0.15 s and 0.30 s, share inside a bad range and inside a word (words shrunk by 40 ms); recall of the
ground-truth clean points by clean and by clean-or-usable candidates, with the missed ones and their `why`; no-cut seconds, share of
the film, coverage of bad-range seconds and false prohibitions (clean points inside a no-cut range); and a ranking measure (area
under the precision curve by score order, precision at the top 10, 20 and 30).
`--text <json>` scores the on-screen `text` kind (`{"items":[{startSec,endSec,text,role}]}`): recall by role with time overlap and anywhere
in time, precision, start and end error, role agreement and caption detection. `--screening` also counts cut rows and item-level text.
