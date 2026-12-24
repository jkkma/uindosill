# Ask the transcript handoff

This checkpoint is on `master` and uses `ae9b86c` as the comparison baseline. Find the commit that added this handoff with `git log -1 --diff-filter=A -- docs/ASK-HANDOFF.md`. From that checkout, inspect the change with `git diff ae9b86c..HEAD`. The work is a source checkpoint. The installed app remains on its pre-checkpoint build.

## At the checkpoint

- Ask uses topic-aware retrieval with separate relevance rank and prompt order. Routing, speaker names, follow-up context, and actor attribution have regression coverage. Concise actor-first guidance sits beside the question so general prompt instructions stay cacheable, and explicit statements carrying checked evidence are recognized when tracking follow-up speakers.
- Search more offers broader coverage on request. Long summaries retry an invalid section note once, and Continue resumes the same chat row from accepted notes with an omission disclosure in the panel and copied text.
- The product lab exercises the app command path. The retrieval scorer tracks both all-required-fact coverage and legacy any-overlap hits. The open Bob follow-up credits a new remark at S5 or S10 after S2 and S8 cover the supplier decision, while older reports retain their original labels.
- Linux RSS sampling in `scripts/measure-ask-product.py` walks `/proc/<pid>/task/*/children` across all threads, retries once on thread churn, falls back to parent-PID scanning if `children` is absent, and deduplicates PIDs. `scripts/tests/test_ask_product_lab.py` covers worker-thread child inclusion, reparenting, deduplication, cycles, churn, parent-PID fallback, and logged peak sampling.
- Hybrid embeddings remain opt-in on `retrieve`, and follow-up rewriting and claim checking remain separate loopback-only experiments.

Start with [ASK-EVALUATION.md](ASK-EVALUATION.md), [ASK-MODEL-LAB.md](ASK-MODEL-LAB.md), and [V2-ASK-THE-TRANSCRIPT.md](V2-ASK-THE-TRANSCRIPT.md). Fixtures live in `tests/fixtures/ask-evaluation/`, and actor regressions live in `tests/Parakeet.App.Tests/AskChatGroundingTests.cs`.

## Verification and limits

- The integrated Release build passed 2,347 .NET tests with 12 skipped and zero failures. The scripted product suite passed `--verify` at depths 4, 6, and 8. PowerShell recall scoring checks passed, and the Python lab suite passed all 54 tests (including the 7 process-tree RSS tests and the compiled-CLI integration check).
- In the final serial paired CPU run with Gemma 4 12B QAT and MTP (depth 8, `Automatic`, `Cpu`, `--draft`, 5 live model calls per arm on the revised S5/S10 fixture), the candidate achieved `1.0` playable citation coverage on every turn. It covered both Atlas facts (`[S1, S7, S12]`, vs budget only on baseline), answered "Maria was part of the group that approved the Atlas pilot. [S1]" in 5.65 s generation time (4.73 s first content, vs Leila's `[S12]` report alone on baseline), carried `"Maria"` to the $25 pricing follow-up (`[S4]`), handled the Bob supplier reset (`[S2, S8]`), and covered both new Bob remarks (`[S5]` and `[S10]`).
- Across those five matched calls, warm turn elapsed excluding load was 62.55 s on the archived baseline and 75.20 s on the candidate (62.46 s vs 75.05 s generation, with 5.47 s of the difference on `atlas-decision-budget` where the candidate answered both facts). Corrected process-tree peak RSS was 16.08 GiB on baseline and 16.47 GiB on candidate. Live process inspection confirmed `llama-server.exe` ran on a test-host worker thread with `--spec-type draft-mtp -md .../mtp-gemma-4-12B-it.gguf -ngld 999`, though the harness does not log draft token acceptance rates.
- Earlier paired runs (the pre-actor series with invalid RSS and old S2 labels, the pre-fix 4-call abstention run, and the reporter-first 97.13 s actor run) are superseded and kept separate in [ASK-EVALUATION.md](ASK-EVALUATION.md).
- Known caveats remain limited to single-pair synthetic CPU variance, an uncited lead summary sentence before cited bullets on `history/switch-topic` on both builds, and the existing lexical miss on the fully paraphrased ASR question. See [ASK-EVALUATION.md](ASK-EVALUATION.md) for the full table, standalone retrieval numbers, and separate model-lab observations.

## Resume here

1. Reproduce the offline verification suite into a fresh ignored directory under `runs/`.

   ```sh
   dotnet restore Uindosill.slnx --source "${NUGET_PACKAGES:-$HOME/.nuget/packages}" -p:NuGetAudit=false
   dotnet test Uindosill.slnx -c Release --no-restore
   python3 scripts/measure-ask-product.py --no-build --verify --output runs/ask-checkpoint
   pwsh -NoProfile -File scripts/test-measure-answer-recall.ps1
   UINDOSILL_ASK_LAB_PRODUCT_RESULTS=runs/ask-checkpoint/arm-03/results.json \
   UINDOSILL_ASK_LAB_PRODUCT_CLI=src/Parakeet.Cli/bin/Release/net10.0/uindosill \
       python3 -m unittest discover -s scripts/tests -p 'test_ask*lab*.py'
   ```

2. Follow the paired live CPU commands in [ASK-EVALUATION.md](ASK-EVALUATION.md) whenever re-benchmarking against `ae9b86c`.
3. Review the working tree and commit when ready, decide separately whether to suppress uncited lead summary lines on `switch-topic`, and rebuild or reinstall the desktop app only when moving off the pre-checkpoint installation.
