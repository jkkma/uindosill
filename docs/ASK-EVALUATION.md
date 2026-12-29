# Ask the transcript evaluation

## Offline product suite

Run this from the checkout with Python 3 and the .NET 10 SDK. The restore uses the existing local NuGet cache, or a cache set in `NUGET_PACKAGES`. The lab uses generated transcripts and runs without model weights, a GPU, or network services.

```sh
python3 scripts/measure-ask-product.py --verify --output /tmp/uindosill-ask-candidate
pwsh -NoProfile -File scripts/test-measure-answer-recall.ps1
```

The lab drives the Ask panel's command through its view model. It records the selected evidence and history, calls the product prompt builder, and sends fixture replies through the same parser, validator, history and summary code used in the app. Scripted replies let the lab test a bad citation, rejected history and summary recovery reliably. For model generation use the live mode below.

The checked-in labels cover the Atlas decision and the $40,000 budget at 10:50, a proposal with a later reversal, a paraphrase of ASR text, speaker changes, a false premise, a partially answerable question, an unanswerable question, Spanish and Japanese, and a long transcript. The summary cases exercise a normal full read, correction after an invalid note, a pre-authorized partial summary, and an explicit Continue action after a section fails validation twice. The Continue case records whether the same chat entry finishes, which sections it rereads, whether the model reloads, and which omission appears in both the panel and copied answer. The broader search case runs the app's reader-triggered retry.

`--case` selects a whole conversation, including prerequisite turns. Repeat it to combine cases. `--depth` selects 4, 6 or 8. The default evaluates all three. `--mode` compares Automatic, Retrieval and WholeTranscript. The `--verify` assertions are for Automatic with scripted replies. Use `--fixtures-only` to write only the pinned retrieval inputs.

Each arm writes `results.json` and a local `test.log`. The top-level `index.json` lists the arms and abstention counts. A turn includes the raw reply and every displayed claim, raw citation tokens and parsed citation ranges, syntax resolution and playback-chip results, selected fact coverage, and the fraction of labelled facts referenced by citations. These coverage numbers measure evidence selection and citation placement. Human fields for factual completeness, semantic correctness, citation precision, speaker and follow-up accuracy, language and summary quality begin as JSON null. An annotator should assign the facts actually expressed, inspect whether passages support each claim, and record their judgement in a copy of the run. In the published product arm, `conversations[].turns[]` contains each primary turn directly, with label text in `gold.facts`. A completed Continue observation is under that turn's `continuation.result`; the primary turn retains its blocked disposition. The raw C# harness uses a wrapper with the primary observation under `result`. The generated RecallOnly question sets instead use `gold.requiredFacts`. The recorded language hint is the expected answer language passed to the prompt.

The abstention report counts explicit product abstentions. A reply with only unwarranted claims is classified as unverified when the product exposes a caveat or lacks a playable citation for each displayed claim. An engine error has its own disposition. The intentionally scripted faults are recorded for regression testing. The abstention rates for scripted arms describe the fixture behavior.

## Recall and ranking

Build the CLI in Release or supply its path with `-CliPath`. The scorer uses the same synthetic labels as the product evaluation for standalone retrieval questions.

```sh
dotnet restore src/Parakeet.Cli --source "${NUGET_PACKAGES:-$HOME/.nuget/packages}" -p:NuGetAudit=false
dotnet build src/Parakeet.Cli -c Release --no-restore
fixture=/tmp/uindosill-ask-candidate/fixtures
pwsh -NoProfile -File scripts/measure-answers.ps1 -RecallOnly \
    -TranscriptPath "$fixture/atlas.json" -QuestionsPath "$fixture/atlas-questions.json"
pwsh -NoProfile -File scripts/measure-answers.ps1 -RecallOnly -Retrieval bm25 \
    -TranscriptPath "$fixture/atlas.json" -QuestionsPath "$fixture/atlas-questions.json"
```

`gold.requiredFacts` is an array of fact groups, each with a unique `id` and one or more `alternatives` in the inclusive `[firstSegment, lastSegment]` format. The union of selected windows must cover an entire alternative to earn that fact. A question passes `allRequired` when every group is covered, and `fractionCovered` reports partial coverage. Legacy `gold.segments` alone keeps the any-overlap rule. The original `hit`, `firstHitRank` and `overallHits` fields continue to describe any overlap, with `firstHitRank` retaining its positional meaning. `firstHitRelevanceRank` uses the explicit relevance score order from the CLI and can be null on old Ask builds. Per-hit `promptOrder` describes the sequence the model would see. Depth counts evidence windows. The top-level result uses 8 windows by default and `byDepth` includes 4, 6 and 8.

## Local embedding retrieval experiment

With an existing compatible local embedding GGUF and CPU llama-server, run the Ask retrieval command with `UINDOSILL_EXPERIMENTAL_EMBEDDING_MODEL` and `UINDOSILL_EXPERIMENTAL_EMBEDDING_SERVER` set to their absolute paths. Each question's `retrieval` field records which method ran. `lexical-fallback` records an unsuccessful hybrid attempt.

```sh
UINDOSILL_EXPERIMENTAL_EMBEDDING_MODEL=/path/to/Qwen3-Embedding-0.6B-Q8_0.gguf \
UINDOSILL_EXPERIMENTAL_EMBEDDING_SERVER=/path/to/cpu/llama-server \
    pwsh -NoProfile -File scripts/measure-answers.ps1 -RecallOnly \
        -TranscriptPath "$fixture/atlas.json" -QuestionsPath "$fixture/atlas-questions.json"
```

The opt-in CLI test `CompareLocalEmbeddingsWithLexicalRetrievalWhenProvided` compares two methods at four windows over five positive and five unrelated questions. Supply the same two paths as `UINDOSILL_TEST_EMBEDDING_MODEL` and `UINDOSILL_TEST_EMBEDDING_SERVER`. Use detailed console output to see per-question results.

```sh
UINDOSILL_TEST_EMBEDDING_MODEL=/path/to/Qwen3-Embedding-0.6B-Q8_0.gguf \
UINDOSILL_TEST_EMBEDDING_SERVER=/path/to/cpu/llama-server \
    dotnet test tests/Parakeet.Cli.Tests \
        --filter FullyQualifiedName~CompareLocalEmbeddingsWithLexicalRetrievalWhenProvided \
        --logger "console;verbosity=detailed"
```

The run with Qwen3-Embedding-0.6B Q8_0 found the labelled passage for 1/5 positive questions with lexical retrieval and 4/5 with hybrid retrieval. Both returned zero hits for the five unrelated questions in that test. Hybrid still missed the English question whose answer was in Japanese. The separate Atlas probe found the ASR paraphrase's S10 passage in hybrid mode. Both methods returned Atlas passages for the question about an absent insurance policy number. This is a small synthetic CLI retrieval pilot. It measured passage selection and left answer quality, latency and memory unmeasured. [Model revision used in the test](https://huggingface.co/Qwen/Qwen3-Embedding-0.6B-GGUF/blob/370f27d7550e0def9b39c1f16d3fbaa13aa67728/Qwen3-Embedding-0.6B-Q8_0.gguf)

## Installed local answering models

The live arm uses the product's llama-server answer engine. Supply existing paths. The server root is the directory containing the backend subdirectories, such as `native/linux-x64/llm`. Use separate results directories for repeated runs.

```sh
python3 scripts/measure-ask-product.py --output /tmp/uindosill-ask-models \
    --depth 8 --case atlas-multifact --case history --case unknown \
    --mode Automatic --mode WholeTranscript --backend Vulkan \
    --server-root /path/to/native/linux-x64/llm \
    --model /path/to/first-model.gguf --model /path/to/second-model.gguf
```

The lab runs arms serially and starts the built `Parakeet.App.Tests` assembly with `dotnet exec`, which avoids the `dotnet test` / VSTest wrapper. `--draft` allows the product's compatible draft-head lookup, and `--think` turns on reasoning.

Each `--model` arm runs in its own process, with its own model load and an empty `llama-server` prompt cache. Different depths and modes send many identical prompts, so an arm that followed another on the same server could skip both the load and most of the prompt processing. `--reuse-loaded-model` accepts that in exchange for a shorter run: arms sharing a model run in one process. Use it to inspect answers, and do not compare load, elapsed or first-content times from it. Even with separate processes the operating system may still hold the model file in memory from an earlier arm, so load times can depend on order.

Scripted arms share one process by default because no model is involved. Pass `--fresh-process-per-arm` to separate them, for example when the other checkout has an older copy of the lab test that runs one arm per process.

Each `index.json` row and each report's `process` section record `sharedProcess` and `batchArmPosition`. When arms share a process, `process.batchWideFields` names the memory figures that cover the whole process and are repeated in every arm. `process.elapsedSeconds` is then that arm's share, and `process.batchElapsedSeconds` is the total. In a separate process, `process.elapsedSeconds` also includes runtime startup. `process.armElapsedSeconds` is measured inside the test in both cases and includes any model load. The first arm in a shared process also pays for one-time work such as JIT compilation, so separate the scripted arms too before comparing their times.

`WholeTranscript` ignores evidence-window depth, so the lab runs it once per model. A repeated `--model`, `--mode` or `--depth` also runs once. Every skipped combination is printed, and listed under `omittedDuplicates` in the `index.json` row of the arm that covers it.

`index.json` is written only when every arm finishes. If a process stops early, the lab scores the arms that did finish, writes `index.partial.json` with the error and the finished and unfinished arms, and exits with an error.

Before building or launching live CPU arms, the lab checks host `MemAvailable` against the model (and any sibling `mtp-*.gguf` draft head when `--draft` is set) and refuses clearly infeasible runs unless `--allow-low-memory` is passed. Pass `--preflight` (optionally with `--hash-models`) to inspect feasibility, planned arms and hashes without building or starting `llama-server`. The lab skips `dotnet restore` when the last restore of the test project and the projects it references succeeded and no project or package version file has changed since. `--force-restore` always restores.

Each arm records engine context allocations in tokens and load, Ask, engine-call and time-to-first-content measurements in milliseconds. Elapsed process and arm times are in seconds. On Linux, the sampled process-tree peak RSS and peak swap (`VmSwap`) are in bytes alongside pre/post host `MemAvailable` and swap usage; RSS includes shared resident pages. The sampler walks `/proc/<pid>/task/*/children` across all threads of each process, retries once on thread churn, falls back to parent-PID scanning when `children` files are unavailable, and deduplicates PIDs so worker-thread children such as `llama-server` launched by the .NET test host are counted once. Verify the sampler and preflight rules on the host with the unit suite below.

```sh
python3 -m unittest discover -s scripts/tests -p 'test_ask_product_lab.py'
```

Device memory requires separate measurement. For accurate, like-for-like timing and memory comparisons, build Release binaries ahead of time and pass `--no-build` to the timed arms, running them serially into fresh output directories. Leave out `--reuse-loaded-model`, and check that `sharedProcess` is false in every arm you compare. Record SHA-256 hashes of the model and any draft GGUF, the `llama-server` binary, `tests/fixtures/ask-evaluation/cases.json`, `tests/Parakeet.App.Tests/AskProductEvaluationTests.cs`, and `scripts/measure-ask-product.py`. Keep cold and warm loads separate by inspecting `engineLoads[].milliseconds`, warm elapsed time excluding load, and per-turn `generationMilliseconds` and `firstContentMilliseconds`. Compare timing totals only across matched call counts and workloads, since an arm that abstains before calling the model on one turn executes fewer model calls than an arm that generates on every turn. `process.serverExecutable`, `process.serverSha256`, `process.modelBytes`, and `process.draftRequested` record the configured server and whether draft lookup was requested, while confirming that a draft head was actually attached to `llama-server` requires inspecting the live server command line or server logs. The timing from scripted runs measures the harness and the product code around the fixture engine.

Follow-up rewriting and independent claim checking have a separate opt-in workflow. [Local model experiments](ASK-MODEL-LAB.md)

The interoperability check reads a scripted product arm with all conversations. The lab compares retrieval through the compiled CLI and sends model requests to a temporary loopback server that returns scripted JSON. The check covers follow-up retrieval, claim and citation binding, and the nested Continue result.

```sh
UINDOSILL_ASK_LAB_PRODUCT_RESULTS=/tmp/uindosill-ask-candidate/arm-03/results.json \
UINDOSILL_ASK_LAB_PRODUCT_CLI="$PWD/src/Parakeet.Cli/bin/Release/net10.0/uindosill" \
    python3 -m unittest discover -s scripts/tests -p test_ask_product_lab_integration.py
```

The same lab was checked with the installed CPU build of llama-server and Gemma 4 12B QAT on synthetic records. It judged the two resumed claims with citations S1 and S80 supported, flagged the wrong-sign claim citing S11 as contradictory, and stopped at the uncited-marker precheck for the billing-account claim. Its rewrite of “What else did he say?” preserved Bob but added “about the supplier.” The compiled CLI then found supplier passages S2 and S8. The rewritten query missed both passages that contain new remarks by Bob under the revised label below. A successful lab request and a resolving citation can coexist with a mistaken interpretation of a follow-up.

On two product-generated claims from the synthetic Atlas history, the model judged the cited statements by Leila and Maria supported. For the pricing follow-up, it asked who “she” was even though the rewrite request carried Leila as the stored speaker. The lab skipped retrieval on that clarification. Those verdicts cover each claim against its cited source. Approver attribution and follow-up speaker continuity have separate checks.

## Reproduce the archived baseline

Use a scratch directory and copy only the lab test into the archived source. The current runner supplies the same fixture labels, scorer and depths to both arms.

```sh
baseline=$(mktemp -d)
git archive ae9b86c | tar -x -C "$baseline"
cp tests/Parakeet.App.Tests/AskProductEvaluationTests.cs "$baseline/tests/Parakeet.App.Tests/"
python3 scripts/measure-ask-product.py --repo "$baseline" --output /tmp/uindosill-ask-baseline
dotnet restore "$baseline/src/Parakeet.Cli" --source "${NUGET_PACKAGES:-$HOME/.nuget/packages}" -p:NuGetAudit=false
dotnet build "$baseline/src/Parakeet.Cli" -c Release --no-restore
```

Use the release executable from the scratch directory as `-CliPath` to score baseline retrieval. The archived app lacks the broader search command and section-note retry. Build the candidate CLI with the same build settings before using the same RecallOnly input.

### Scripted baseline and candidate results

Each comparison used the same transcripts, labels and scorer. The same-row Continue case adds one question to the earlier fixture without changing the transcripts or existing labels.

| Standalone retrieval at 4, 6 and 8 windows | Archived baseline | Integrated candidate |
| --- | --- | --- |
| Atlas Ask, questions with any gold overlap | 5/6 | 5/6 |
| Atlas Ask, questions with every required fact | 4/6 | 5/6 |
| Atlas BM25, questions with every required fact | 5/6 | 5/6 |
| Japanese Ask and BM25, questions with every required fact | 1/1 | 1/1 |

At all three depths, the integrated Ask route selected evidence and produced playable citations for both the Atlas pilot decision and budget from the scripted answer. The archived build's evidence covered the budget alone. Both lexical Ask builds missed the fully paraphrased ASR question.

The normal long-summary fixture referenced all three labelled facts. After a single scripted bad note, the candidate retried and recovered three of three facts. With a persistently invalid note, the Continue fixture paused at 52 of 80 attempted segments on both builds. The candidate offered Continue, finished on the same row with two of three labelled facts and a visible and copied omission notice, and reread zero segments when continuing. Attempted coverage includes the omitted section. These results describe the application paths exercised by scripted replies.

### Paired live CPU comparison (Gemma 4 12B QAT)

Prepare the archived baseline in a scratch directory and build Release `Parakeet.App.Tests` in both checkouts first. Then run both arms serially into fresh directories with the same fixture, harness, server root, and model.

```sh
python3 scripts/measure-ask-product.py --repo "$baseline" --no-build \
    --output runs/ask-pair/baseline --case atlas-multifact --case history \
    --depth 8 --mode Automatic --backend Cpu --draft \
    --server-root /path/to/native/linux-x64/llm \
    --model /path/to/gemma-4-12B-it-qat-UD-Q4_K_XL.gguf
python3 scripts/measure-ask-product.py --repo "$PWD" --no-build \
    --output runs/ask-pair/candidate --case atlas-multifact --case history \
    --depth 8 --mode Automatic --backend Cpu --draft \
    --server-root /path/to/native/linux-x64/llm \
    --model /path/to/gemma-4-12B-it-qat-UD-Q4_K_XL.gguf
```

Historical live runs remain separate from the final paired measurement below. Earlier pre-actor runs took roughly 67–69 s warm on the baseline and 78–79 s on the earlier candidate over five turns, used the superseded S2 Bob label, and had unusable Linux RSS figures because `linux_rss_bytes()` only inspected the main thread's `children`. An intermediate pre-fix actor run used the corrected RSS sampler (16.32 GiB baseline vs 16.29 GiB candidate) but cited only Leila (`[S12]`) on `history/speaker` and abstained with zero model calls on `history/followup`, leaving four candidate calls against five baseline calls. A subsequent actor run fixed follow-up history to `"Maria"` across five matched calls (69.04 s baseline vs 97.13 s candidate warm turn elapsed, 15.49 GiB vs 16.48 GiB RSS), but still led with Leila's `[S12]` report ahead of a Maria `[S1]` bullet and incurred a 22.86 s generation on `history/speaker`. All three earlier series are now superseded.

The final serial paired run evaluated the actor-first cacheable prompt against archived baseline `ae9b86c` on the same shared fixture (`cases.json` SHA-256 `730f46c1...`, revised S5/S10 Bob label), depth 8, `Automatic`, `Cpu`, `--draft`, Gemma 4 12B QAT (`gemma-4-12B-it-qat-UD-Q4_K_XL.gguf`, 6,716,356,800 B), 16,384 context tokens, and `llama-server` (`d8852334...`). Both arms executed five live model calls with zero abstentions, zero failures, and zero quote caveats.

| Paired CPU arm (5 model calls each) | Archived baseline (`ae9b86c`) | Integrated candidate |
| --- | --- | --- |
| Dispositions (`answered / abstained / failed`) | `5 / 0 / 0` | `5 / 0 / 0` |
| `atlas-decision-budget` playable coverage | `0.5` (`[S7]` budget only) | `1.0` (`[S1, S7, S12]` approval + $40,000) |
| `history/speaker` playable coverage | `0.0` (`[S12]` Leila report only) | `1.0` (`[S1]` Maria group approval) |
| `history/followup` stored speaker and $25 answer | `"Leila"` (`historyMatches` false), answered $25 `[S4]` | `"Maria"` (`historyMatches` true), answered $25 `[S4]` |
| `history/switch-topic` playable coverage | `1.0` (`[S2, S8]`, uncited lead) | `1.0` (`[S2, S8]`, uncited lead) |
| `history/followup-after-switch` (S5/S10 label) | `1.0` (`[S5]` and `[S10]`) | `1.0` (`[S5]` and `[S10]`) |
| Engine load (`engineLoads[0].milliseconds`) | `5.62 s` (`5,616.2 ms`) | `4.83 s` (`4,827.1 ms`) |
| Warm turn elapsed (sum of turns minus load) | `62.55 s` | `75.20 s` (`+12.65 s`) |
| Process elapsed excluding load (total) | `64.29 s` (`69.91 s`) | `77.07 s` (`81.90 s`) |
| Sum of `generationMilliseconds` (5 calls) | `62.46 s` | `75.05 s` (`+12.59 s`) |
| Corrected process-tree peak RSS (0.25 s) | `16.08 GiB` (`17,268,613,120 B`) | `16.47 GiB` (`17,687,613,440 B`) |

On `history/speaker`, the baseline answered "Leila stated that the Atlas pilot was approved during the opening vote [S12]." The candidate answered "Maria was part of the group that approved the Atlas pilot. [S1]" in 5.65 s generation time (4.73 s time to first content, 3,489-byte prompt vs 2,537 bytes on baseline), down from 22.86 s in the superseded reporter-first run. That wording preserves Maria's first-person plural statement without overclaiming solo approval and sets `previousTurn.speaker` to `"Maria"` for the $25 pricing follow-up.

Several caveats apply to this paired run. These numbers come from a single serial CPU pair on the synthetic Atlas fixture rather than multi-trial averages. Nearly half of the 12.59 s generation difference came from `atlas-decision-budget` (17.59 s vs 12.12 s), where the candidate retrieved and answered both Atlas facts instead of the budget alone, while `history/speaker` added 2.22 s and the other three turns added 1.47–1.86 s each. Both builds still emitted an uncited lead summary sentence (`isUncited` true) ahead of cited bullets on `history/switch-topic`. Live process inspection during both arms confirmed `llama-server.exe` (symlinked to `llama-server`) ran on a test-host worker thread holding ~16.70–16.72 GB resident memory inside the sampled process tree and launched with `--spec-type draft-mtp -md .../mtp-gemma-4-12B-it.gguf -ngld 999`, while the harness does not log draft token acceptance rates.

### Bob follow-up label revision

The question “What else did he say?” follows Bob’s account of proposing Cedar and ultimately keeping Willow. The earlier label credited S2, which restates the proposal the previous answer already covered. The fixture now scripts both supplier facts (S2 and S8) in the previous answer and credits either new Bob remark (pricing at S5 or the backup sensor at S10) in the follow-up. The transcript, question wording, and independent supplier-reversal and speaker-reset cases retain their original scope.

The archived timing arms used the earlier labels. Applying the corrected passage rule to their stored playable citations yields 4/4 for the baseline 12B arms, 4/4 for the candidate 12B arms, and 2/2 for the candidate E4B arms on this single follow-up. Under the earlier S2 rule each group scored zero. This is a rescoring of the same outputs from the same prompts. Reproduce future paired runs with the same fixture and label revision for both builds.
