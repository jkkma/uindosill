"""Exercise the model lab with an actual scripted product report and Release retrieve CLI."""

import json
import os
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest

from test_ask_model_lab import FakeLlamaServer, REPO_ROOT, SCRIPT_PATH, chat_response

RESULTS_ENV = "UINDOSILL_ASK_LAB_PRODUCT_RESULTS"
CLI_ENV = "UINDOSILL_ASK_LAB_PRODUCT_CLI"
FOLLOWUP = "history/followup-after-switch"
TURNS = [
    "history/switch-topic",
    FOLLOWUP,
    "partial/partial-known",
    "unknown/unknown-amount",
    "contradiction/wrong-signed-quote",
    "breadth/broader-scope",
    "long-summary/long-resume",
]


def scripted_reply(request, standalone_question):
    content = request["messages"][-1]["content"]
    if "CURRENT_QUESTION" in content:
        if "What else did he say?" not in content or "Bob" not in content:
            raise AssertionError("Missing the expected follow-up question or speaker")
        return chat_response({"action": "standalone", "question": standalone_question,
                              "uncertainties": []})
    if "CLAIM_TEXT" not in content or "CITED_EVIDENCE_01" not in content:
        raise AssertionError("Expected a claim and cited source")
    outcome = "contradiction" if "Returns rose." in content else "support"
    return chat_response({"outcome": outcome, "explanation": "Scripted response.", "uncertainties": [],
                          "evidenceQuotes": []})


class AskProductLabIntegrationTests(unittest.TestCase):
    def test_product_report_and_cli_interoperate_with_the_model_lab(self):
        results, cli = (os.environ.get(name) for name in (RESULTS_ENV, CLI_ENV))
        if not results and not cli:
            self.skipTest(f"Set {RESULTS_ENV} and {CLI_ENV} to run against a scripted product arm")
        self.assertTrue(results and cli, f"Set both {RESULTS_ENV} and {CLI_ENV}")
        results, cli = Path(results).resolve(), Path(cli).resolve()
        self.assertTrue(results.is_file())
        self.assertTrue(cli.is_file() and cli.suffix.lower() != ".py")

        original = results.read_bytes()
        product = json.loads(original)
        self.assertEqual(product["model"]["backend"], "scripted")
        history = next(case for case in product["conversations"] if case["id"] == "history")
        followup = next(turn for turn in history["turns"] if turn["id"] == "followup-after-switch")
        supplier = next(turn for turn in history["turns"] if turn["id"] == "switch-topic")
        facts = followup["gold"]["facts"]
        self.assertEqual(len(facts), 1)
        fact = facts[0]
        # Keep historical reports usable without treating the superseded supplier fact as new.
        if fact["id"] == "cedar":
            self.assertEqual(fact["alternatives"], [[2, 2]])
            standalone = "What did Bob propose about the supplier Cedar?"
            target_citation = "S2"
        else:
            self.assertEqual(fact["id"], "other-bob-remark")
            self.assertEqual(fact["alternatives"], [[5, 5], [10, 10]])
            self.assertEqual({c for claim in supplier["claims"] for c in claim["rawCitations"]}, {"S2", "S8"})
            self.assertEqual({c for claim in followup["claims"] for c in claim["rawCitations"]}, {"S5"})
            standalone = "What did Bob say about pricing?"
            target_citation = "S5"
        with tempfile.TemporaryDirectory(prefix="ask-product-lab-") as directory, FakeLlamaServer(
            lambda request: scripted_reply(request, standalone)
        ) as server:
            work = Path(directory)
            # Exercise the current Python-published shape and the raw harness wrapper recognized by the lab.
            # The latter uses the RecallOnly key to also verify the lab's fact-label compatibility.
            shaped = json.loads(original)
            for conversation in shaped["conversations"]:
                wrapped = []
                for turn in conversation["turns"]:
                    broader = turn.pop("broader")
                    continuation = turn.pop("continuation")
                    if "facts" in turn["gold"]:
                        turn["gold"]["requiredFacts"] = turn["gold"].pop("facts")
                    wrapped.append({"result": turn, "broader": broader, "continuation": continuation})
                conversation["turns"] = wrapped
            wrapped_input = work / "wrapped.json"
            wrapped_input.write_text(json.dumps(shaped), encoding="utf-8")

            outcomes = []
            for name, source in (("flat", results), ("wrapped", wrapped_input)):
                with self.subTest(shape=name):
                    env = os.environ.copy()
                    env.pop("LLAMA_API_KEY", None)
                    output = work / name
                    command = [sys.executable, str(SCRIPT_PATH), "--results", str(source), "--server-url", server.url,
                               "--model", "test-model", "--cli", str(cli), "--output", str(output), "--rewrite",
                               "--claim-check", "--request-timeout", "5", "--cli-timeout", "15"]
                    for turn in TURNS:
                        command.extend(("--turn", turn))
                    run = subprocess.run(command, cwd=REPO_ROOT, capture_output=True, text=True, env=env, timeout=60)
                    self.assertEqual(run.returncode, 0, run.stdout + run.stderr)
                    lab = json.loads((output / "lab.json").read_text(encoding="utf-8"))
                    self.assertEqual(lab["failures"], [])
                    with self.subTest(field="ignoredBroaderResults"):
                        self.assertEqual(lab["config"]["selection"]["ignoredBroaderResults"], 1)
                    turns = {turn["turnId"]: turn for turn in lab["turns"]}

                    resume = turns["long-resume"]
                    self.assertEqual((resume["resultSource"], resume["disposition"]), ("continuation", "answered"))
                    with self.subTest(field="primaryDisposition"):
                        self.assertEqual(resume["primaryDisposition"], "failed")
                    self.assertEqual([claim["syntactic"]["rawCitations"] for claim in resume["claims"]], [["S1"], ["S80"]])
                    for claim in resume["claims"]:
                        self.assertEqual([source["citation"] for source in claim["citedEvidence"]["shownAndCited"]],
                                         claim["syntactic"]["rawCitations"])
                        self.assertIsNone(claim["harness"]["semanticCorrectness"])

                    self.assertEqual(turns["unknown-amount"]["disposition"], "abstained")
                    uncited = turns["partial-known"]["claims"][1]
                    self.assertEqual(uncited["semantic"]["reason"], "uncited_marker_only")
                    self.assertFalse(uncited["semantic"]["modelCalled"])
                    contradiction = turns["wrong-signed-quote"]["claims"][0]
                    self.assertEqual(contradiction["semantic"]["outcome"], "contradiction")
                    self.assertEqual(contradiction["syntactic"]["syntacticallyResolved"], 1)

                    comparison = turns["followup-after-switch"]["retrievalComparison"]
                    self.assertEqual((comparison["status"], comparison["selection"]), ("ok", "ask"))
                    self.assertEqual(comparison["command"][0], str(cli))
                    hits = comparison["rewritten"]["hits"]
                    target = next(hit for hit in hits if hit["citation"] == target_citation)
                    self.assertGreater(target["promptOrder"], 0)
                    self.assertGreater(target["relevanceRank"], 0)
                    metrics = comparison["rewritten"]["metrics"]
                    self.assertEqual(metrics["goldFacts"], [{"id": fact["id"], "covered": True}])
                    self.assertEqual(metrics["firstGoldOverlapRelevanceRank"], target["relevanceRank"])
                    outcomes.append(metrics)
            if len(outcomes) == 2:
                self.assertEqual(outcomes[0], outcomes[1])
        self.assertEqual(results.read_bytes(), original)
