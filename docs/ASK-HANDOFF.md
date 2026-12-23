# Ask the transcript handoff

This checkpoint is on `master` and uses `ae9b86c` as the comparison baseline. Find the commit that added this handoff with `git log -1 --diff-filter=A -- docs/ASK-HANDOFF.md`. From that checkout, inspect the change with `git diff ae9b86c..HEAD`. The work is a source checkpoint. The installed app remains on its pre-checkpoint build.

## At the checkpoint

- Ask uses topic-aware retrieval with separate relevance rank and prompt order. Routing, speaker names, follow-up context, and actor attribution have regression coverage. The answer validator keeps unsupported claims out of follow-up history, checks citations against shown evidence, and keeps the original transcript available when reviewing a processed version.
- Search more offers broader coverage on request. Long summaries retry an invalid section note once. If validation still blocks the summary, Continue resumes the same chat row from previously accepted notes and discloses omitted intervals in the panel and copied result.
- The product lab exercises the app command path. The retrieval scorer counts every required fact and alternatives, alongside its legacy any-overlap score. The open Bob follow-up now credits a new remark at S5 or S10 after the preceding answer covers the supplier facts at S2 and S8. Earlier reports retain their original labels.
- Hybrid embeddings are opt-in on the local `retrieve` command. Follow-up rewriting and independent claim checking are separate loopback-only experiments. The standard app uses lexical retrieval and its built-in routing and validation.

Start with [ASK-EVALUATION.md](ASK-EVALUATION.md), [ASK-MODEL-LAB.md](ASK-MODEL-LAB.md), and the current behavior summary in [V2-ASK-THE-TRANSCRIPT.md](V2-ASK-THE-TRANSCRIPT.md). Fixtures live in `tests/fixtures/ask-evaluation/`. Actor regressions are in `tests/Parakeet.App.Tests/AskChatGroundingTests.cs`.

## Verification and limits

- The latest integrated actor build passed 2,325 .NET tests with 12 skipped and zero failures. The scripted product suite passed at depths 4, 6, and 8. The model lab passed 47 tests, including the compiled-CLI interoperability check.
- At all three depths, Atlas Ask retrieval held at 5/6 questions with any hit and improved from 4/6 to 5/6 with all required facts. The lexical ASR paraphrase remained a miss. A small separate Qwen3 embedding pilot retrieved 4/5 labelled positive passages with hybrid and 1/5 with lexical retrieval.
- The pre-actor paired CPU run with Gemma 4 12B QAT and MTP took roughly 67–69 seconds on the archived build and 78–79 seconds on the candidate over five warm Ask turns. It answered both Atlas facts, but treated Leila's later report as the answer to who approved the pilot and used Leila as the next speaker reference. The new actor code has scripted regressions for this distinction. Live verification of that code is pending.
- A separate live 12B lab run supported the resumed S1 and S80 claims, flagged the wrong-sign claim citing S11, and handled the uncited claim as an insufficient-evidence precheck. Its Bob rewrite narrowed an open follow-up back to suppliers, and its pricing rewrite requested clarification despite receiving a stored speaker. These runs checked the local data path and exposed specific model limitations.
- Linux RSS numbers from the paired timings undercount the process tree. `linux_rss_bytes()` in `scripts/measure-ask-product.py` reads only the main thread's procfs children. A child launched on another thread was omitted in a small reproduction. The correction and paired rerun were interrupted before reaching the working tree. Treat those RSS figures as unusable for comparison.

## Resume here

1. Run the scripted checks with the cached .NET 10 SDK dependencies and existing Python and PowerShell. Choose a fresh output directory.

   ```sh
   dotnet restore Uindosill.slnx --source "${NUGET_PACKAGES:-$HOME/.nuget/packages}" -p:NuGetAudit=false
   dotnet test Uindosill.slnx -c Release --no-restore
   python3 scripts/measure-ask-product.py --no-build --verify --output runs/ask-checkpoint
   pwsh -NoProfile -File scripts/test-measure-answer-recall.ps1
   UINDOSILL_ASK_LAB_PRODUCT_RESULTS=runs/ask-checkpoint/arm-03/results.json \
   UINDOSILL_ASK_LAB_PRODUCT_CLI=src/Parakeet.Cli/bin/Release/net10.0/uindosill \
       python3 -m unittest discover -s scripts/tests -p 'test_ask*lab*.py'
   ```

2. Fix Linux RSS sampling first if measuring resources. Discover children created by every thread or use a procfs parent-PID snapshot, deduplicate process IDs, and add a regression that spawns a child from a worker thread. Check the child is included before collecting model memory data.
3. Rerun the current actor build and archived baseline with the same current harness and fixture. Use `--case atlas-multifact --case history --depth 8 --mode Automatic --backend Cpu --draft` and the installed 12B QAT model and CPU server paths described in the evaluation guide. Check Atlas approval and budget, Maria as the approving speaker, Leila as the reporter, the subsequent pronoun reference, and the new Bob remark. Compare warm elapsed time and corrected RSS on like-for-like runs. Keep the old and new label results identified separately.
