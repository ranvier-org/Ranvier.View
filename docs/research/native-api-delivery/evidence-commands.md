# Native API evidence commands

Run `.artifacts/build/build.exe evidence <command> <arguments>` from the Views checkout.
Quote paths and notes containing spaces. The collectors read completed runs and overwrite their
corresponding `<command>-runtime-evidence.json` under `docs/research/native-api-delivery`.
The memory cache probe runs WebCore directly and writes its measurements to stdout.

| Command | Positional arguments in order |
| --- | --- |
| `canvas-context`, `canvas-paths`, `canvas-state`, `canvas-paints`, `canvas-pixels`, `canvas-export` | `RUN BASELINE NATIVE-EVIDENCE` |
| `canvas-text` | `RUN NATIVE-EVIDENCE [BASELINE ...]` |
| `media-queries` | `RUN BASELINE NATIVE-EVIDENCE` |
| `string-inputs` | `RUN BASELINE FEED NATIVE-STAGE` |
| `blob-urls`, `host-strings` | `RUN-LABEL CANDIDATE CORE-NOTE VIEWS-NOTE` |
| `cascade-diagnostics` | `RUN-LABEL CORE-NOTE VIEWS-NOTE CANDIDATE BASELINE-NATIVE-COUNT BASELINE-CHROMIUM-COUNT BASELINE-NOTE` |
| `inspector-diagnostics` | `RUN-LABEL CORE-NOTE VIEWS-NOTE` |
| `coordinate-spaces` | `RUN-LABEL STACK-NOTE` |
| `pointer-input` | `RUN-LABEL` |
| `memory-cache-probe` | `WIN-X64-NATIVE-DIRECTORY [ROUNDS]` |

`RUN` and `BASELINE` are directories containing `jit.log`, `aot.log` and `chromium.log`.
Supply the repeat summaries from the same run. Canvas text takes the union of its parent baselines.
The receipts record observed failures, missing passes and exit markers where the lane collected
them. Read these fields when evaluating a run. A successful collector exit means it wrote a receipt.

### Archived workspace layout

The labeled commands resolve their historical inputs beneath `C:/wk`. Set
`RANVIER_EVIDENCE_WORKSPACE` to replay an equivalent directory tree elsewhere. The paths below
are relative to that root. A candidate selects `artifacts/<candidate>-frozen` in its producer.

| Command | Directory containing the labeled run | Views checkout receiving the receipt |
| --- | --- | --- |
| `blob-urls` | `blob-artifacts/managed` | `rv-blob` |
| `host-strings` | `str2-artifacts/managed` | `rv-strings2` |
| `cascade-diagnostics` | `cascade-artifacts/managed-c25` | `rv-cascade` |
| `inspector-diagnostics` | `inspect-artifacts/managed-h08` | `rv-inspect` |
| `coordinate-spaces` | `coords-artifacts/managed` | `rv-coords` |
| `pointer-input` | `pointer-artifacts/managed` | Current Build checkout |

The other collectors write into the current Build checkout. String inputs obtains source revisions
from that checkout, `rv-strings-core` and `native-strings` under the workspace root.

### Memory cache probe

Pass the directory containing `RanvierWebCoreHost.dll` and its dependencies. The probe runs ten
rounds per mode by default. It decodes the same URL twice and counts handler requests for the
second decode after retaining the node, releasing it, purging memory, forcing eviction, or
navigating. Each mode reports its reload counts and distinct completion outcomes. A missing
completion after 200 run-loop cycles appears as `None`.

```powershell
.artifacts/build/build.exe evidence memory-cache-probe C:/wk/h05-private/native22-final 10
```
