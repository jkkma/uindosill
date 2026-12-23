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

The lab runs arms serially and reuses a loaded engine within each arm when the app's context settings permit it. `--draft` allows the product's compatible draft-head lookup, and `--think` turns on reasoning. Each arm records engine context allocations in tokens and load, Ask, engine-call and time-to-first-content measurements in milliseconds. The arm's elapsed process time is in seconds. On Linux, the sampled process-tree peak RSS is in bytes and includes shared resident pages. Device memory requires separate measurement. Keep cold and warm loads distinct when profiling. The timing from scripted runs measures the harness and the product code around the fixture engine.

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

### Bob follow-up label revision

The question “What else did he say?” follows Bob’s account of proposing Cedar and ultimately keeping Willow. The earlier label credited S2, which restates the proposal the previous answer already covered. The fixture now scripts both supplier facts (S2 and S8) in the previous answer and credits either new Bob remark (pricing at S5 or the backup sensor at S10) in the follow-up. The transcript, question wording, and independent supplier-reversal and speaker-reset cases retain their original scope.

The archived timing arms used the earlier labels. Applying the corrected passage rule to their stored playable citations yields 4/4 for the baseline 12B arms, 4/4 for the candidate 12B arms, and 2/2 for the candidate E4B arms on this single follow-up. Under the earlier S2 rule each group scored zero. This is a rescoring of the same outputs from the same prompts. Reproduce future paired runs with the same fixture and label revision for both builds.
