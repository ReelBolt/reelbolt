# Plan equivalence goldens

`master-plans.jsonl` holds the plan the retired compile executor produced for every run of `PlanToRenderHarness`, captured from
`origin/master` at commit `c17617c4ec0e0862c91620af8d6aba041bebf462`, where the executor still existed, by running the whole
`ReelBolt.WorkflowEngine.Tests` suite once with a recorder on the harness: 319 runs, 319 distinct inputs, 5 of them plans that failed.

A line carries the input hash, the status, the plan output, the failure detail and the committed run-timeline actions. The input hash covers
the analysis artifact, every step's stored config, the run brief, the step outputs the plan read, the harness's plan limits, the project files
listed, the name of the test and the occurrence of that input within the test. GUIDs, timestamps and checkout paths are normalised.

`PlanToRenderHarness` compares every plan it runs with its golden and fails the test when none was recorded, unless the test is listed in
`new-after-capture.txt` with a reason (the list is empty). `PlanEquivalenceGoldenTests` fails when a golden keyed to a class that ran was never used, and when a golden names a class that no longer exists; a filtered run checks only the classes that ran. The goldens carry the test they were recorded for.

Never regenerate these files from the new planner.
