# Mason’s coding test

Run this from **Models → Your library** or with `/models test [NUMBER or NAME]`. Mason makes a disposable copy of the chores page and sends the same Build request in Auto mode. The scoring file stays outside the working copy.

Mason checks each scenario in a fresh browser page at both widths. Each scenario earns one point only if it passes at both widths.

| Check | Expected behavior |
| --- | --- |
| count | Start with one unfinished chore. Check it, then uncheck another and verify both count changes. |
| clear | Remove the two completed chores and keep Feed the cat. |
| add | Submit a new chore, verify its text and check that two chores are left. |
| empty | Finish and clear all chores, show Nothing to do, then add another chore and hide the message. |

A finished run requires a completed agent session within 20 minutes and all four points. A partial score shows what worked. Tool counts include failed, denied and skipped calls. Repairs count explicit recovery events. Another successful call of the same tool does not erase a failure.

The latest result lives in `model-records.json` under `models[key].jobs.test`. Revision 2 records failed scenario IDs and retains the run count. Earlier scores need a retest. Use `/models tests` to compare results without accessing the model catalog. This measures one small browser task, not general coding ability.
