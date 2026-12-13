# Compile reference goldens

These files are the delivered audio of the retired v1 compile, captured once from `origin/master` at commit
`72b7a4e4505ef3ac39ac578de51259608c0ade57`, where the compile still existed, by running the compile side of
`ChannelLayoutParityRealFfmpegTests` and `RunTimelinePlannerMultiSourceLayoutTests` with real ffmpeg.

`compile-reference.jsonl` holds one JSON line per case. A `delivered` line carries the channel count, layout, integrated
loudness and true peak. A `film` line carries the channel count, layout, the shorter of the film and compile lengths and the mean level of every channel
over the first and last window of the film. The case key names the inputs (source layout, loudness target, transition
policy, seam word, shot count).

Never regenerate these files from the new engine: they are the compile's output, and the tests prove the timeline render matches it.
The many-seams entry also carries audioRampSkipped, read from the compile's own output node on master.
