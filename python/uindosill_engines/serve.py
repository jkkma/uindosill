"""The sidecar's dispatch loop.

Started by the .NET host as `python -m uindosill_engines`, kept alive for a whole run, and driven
over stdin/stdout by :mod:`.protocol`. It holds the loaded models so a batch pays the diariser
load and the 1.34 GiB translator load once rather than per file. (The diariser's cost used to be
stated here as 453 MiB; that was the ONNX graph now in `attic/sortformer/`, and the resident size of
the pipeline that replaced it has not been measured.)

Nothing here decides anything. Which model to use, where the weights are, what post-processing to
apply and what to do about a speaker count the model cannot honour are all the host's business and
arrive in the request — the same division `ISpeakerLabeller` already draws on the .NET side, kept
deliberately, so that moving the engine across a process boundary does not also move the policy.
"""

from __future__ import annotations

import os
import platform
import sys
from typing import Any

from .diariser import Diariser
from .protocol import PROTOCOL_VERSION, Channel, RequestError, claim_stdout, serve
from .translator import Translator


class Session:
    """One sidecar's worth of state."""

    def __init__(self) -> None:
        self.diariser = Diariser()
        self.translator = Translator()

    # -- handlers ---------------------------------------------------------------------------

    def hello(self, message: dict[str, Any], channel: Channel) -> dict[str, Any]:
        """Identifies the sidecar before any weights are touched.

        The host calls this first and refuses a protocol number it does not know, which is what
        stops a stale bundled Python from being driven by a newer host — a failure that would
        otherwise surface as a confusing error several megabytes into a model load.
        """
        return {
            "protocol": PROTOCOL_VERSION,
            "python": platform.python_version(),
            "implementation": platform.python_implementation(),
            "platform": platform.platform(),
            "engines": ["diariser", "translator"],
        }

    def providers(self, message: dict[str, Any], channel: Channel) -> dict[str, Any]:
        """Report available and eligible ONNX providers and each engine's automatic shortlist.

        `available` lists registered providers; session creation can still fail. `usable` is
        the eligible subset. Each engine supplies its own ordered `auto` candidates.

        The diariser can use CUDA torch or a derived ONNX embedding graph. DirectML stays out
        of usable because the translator's measured output diverged from its CPU reference.
        """
        import onnxruntime as ort

        from .diariser import resolve_auto as diariser_auto
        from .translator.engine import resolve_auto as translator_auto

        available = list(ort.get_available_providers())
        usable = [
            p for p in ("WebGpuExecutionProvider", "CUDAExecutionProvider", "CPUExecutionProvider")
            if p in available
        ]
        return {
            "available": available,
            "usable": usable,
            # The engines supply ordered candidates. The loaded diariser's path informs graph availability.
            "auto": {
                "diariser": diariser_auto(
                    self.diariser.model_path if self.diariser.loaded else None
                ),
                "translator": translator_auto(),
            },
            "onnxruntime": ort.__version__,
        }

    def load(self, message: dict[str, Any], channel: Channel) -> dict[str, Any]:
        engine = message.get("engine")
        if engine == "diariser":
            capabilities = self.diariser.load(
                path=message.get("path", ""),
                model_id=message.get("modelId", ""),
                threads=int(message.get("threads", 0) or 0),
                provider=message.get("provider", "auto"),
                profile=bool(message.get("profile", False)),
                # Absent means "the model's own", which is not the same as any number this could
                # default to — so it stays None rather than acquiring a value here. The diariser
                # reads it as the checkpoint's `batch_size`.
                batch_size=(
                    int(message["batchSize"])
                    if message.get("batchSize") is not None
                    else None
                ),
            )
            return {"capabilities": capabilities}
        if engine == "translator":
            capabilities = self.translator.load(
                path=message.get("path", ""),
                model_id=message.get("modelId", ""),
                threads=int(message.get("threads", 0) or 0),
                provider=message.get("provider", "cpu"),
                graph_optimization=message.get("graphOptimization"),
                profile=bool(message.get("profile", False)),
            )
            return {"capabilities": capabilities}
        raise RequestError("request", f"unknown engine {engine!r}")

    def export_diariser_graphs(self, message: dict[str, Any], channel: Channel) -> dict[str, Any]:
        """Derives the diariser's ONNX graphs so an execution provider has something to run.

        **Here rather than in a script the user is told to run.** The graphs are the only way to the
        GPU on a machine whose torch is the CPU build, and telling somebody to run a Python script
        is not a feature — the application calls this and the Models tab shows the progress.

        Needs no loaded engine, and deliberately: it is a property of the weights on disk, not of a
        session, and asking for it while a pipeline is loaded for labelling would hold two copies of
        the checkpoints in memory for no reason.

        `parity` defaults off. The sweep is the slow half and its value is in the lab, where the
        question is whether an export route can be trusted at all; the application is re-deriving
        graphs from the same weights by the same code and has nothing new to learn from it.
        """
        from .diariser import onnx_export

        path = message.get("path", "")
        if not path or not os.path.isdir(path):
            raise RequestError("model", f"the diarisation model directory is not at {path}")

        request_id = message.get("id")

        def progress(done: int, total: int) -> None:
            channel.progress(request_id, done, total)

        manifest = onnx_export.export(
            model_dir=path,
            out_dir=message.get("out") or None,
            parity=bool(message.get("parity", False)),
            progress=progress,
        )
        return {"manifest": manifest}

    def parity(self, message: dict[str, Any], channel: Channel) -> dict[str, Any]:
        """Checks a loaded engine against its committed reference.

        The translator compares short sentences before a non-CPU engine is used. This catches
        provider failures that still produce plausible text, such as repeated decode loops.
        """
        name = message.get("engine", "diariser")
        engine, module = self._engine_for(name)
        result = module.check(engine._engine)
        result["backend"] = engine.capabilities()["backend"]
        return result

    def placement(self, message: dict[str, Any], channel: Channel) -> dict[str, Any]:
        """Where the graph actually ran, for an engine loaded with `profile: true`.

        Placement counts where the translator's ONNX nodes executed. A provider can register
        and pass parity while all nodes fall back to CPU. Run parity before reading the profile
        because ONNX Runtime records executions, and stop when the fixture cannot run.

        **No threshold is asserted.** A healthy accelerated session legitimately leaves shape
        operators on the CPU, so what counts as a good share is a per-graph question this side cannot
        answer; the counts go to the host with `ranThere` — the one unambiguous signal — beside them.
        Profiling ends here, so the cost does not follow the run.
        """
        from . import placement as placement_mod

        name = message.get("engine", "diariser")
        engine, module = self._engine_for(name)

        # The check's result is read, not just its side effect. It exists here to make the
        # profiled sessions execute, but when the parity fixture is missing it reports that
        # precisely and decodes nothing — and a discarded report turned that into the empty
        # profile below, diagnosed as "loaded without `profile: true`": a false claim
        # prescribing a reload that cannot ever fix it.
        checked = module.check(engine._engine)
        if not checked.get("available", True):
            raise RequestError(
                "request",
                f"placement needs the {name}'s parity check to run the sessions, and it could "
                f"not: {checked.get('reason', 'no reason given')}")

        inner = engine._engine
        wanted = engine.capabilities()["backend"]
        sessions = inner.sessions_by_part() if hasattr(inner, "sessions_by_part") else {"model": inner.sess}

        # Reloading with profiling can only help when there is a session to profile.
        if not sessions:
            raise RequestError(
                "request",
                f"the {name} has no ONNX Runtime session to measure: it is running entirely in "
                "torch, which `placement` cannot see into because there are no graph nodes for "
                "ONNX Runtime to have placed. Load with an execution provider first.")

        parts = {}
        failures = []
        for part, session in sessions.items():
            try:
                parts[part] = placement_mod.end(session)
            except (OSError, ValueError) as exc:
                failures.append(f"{part}: {exc}")
        if failures:
            raise RequestError("request", "could not read the ONNX Runtime profile: " + "; ".join(failures))
        if not any(parts.values()):
            raise RequestError(
                "request",
                f"the {name} reported no profile, which is what happens when it was loaded without "
                "`profile: true`. Placement cannot be measured after the fact — ONNX Runtime reads "
                "the setting when the session is built — so reload with it set.")

        # One table, because `_engine_for` above admits one engine. The diariser had the other and
        # it went to `attic/sortformer/` with the graph it described.
        from .translator.engine import PROVIDERS as TRANSLATOR_PROVIDERS
        provider_name = TRANSLATOR_PROVIDERS[wanted][0]

        return {
            "engine": name,
            "backend": wanted,
            "parts": {
                part: placement_mod.summarise(counts, provider_name)
                for part, counts in parts.items()
            },
        }

    def _engine_for(self, name: str) -> tuple[Any, Any]:
        """The loaded engine and its parity module, or the reason there is not one."""
        if name == "diariser":
            # Placement, parity and reference regeneration are translator-only operations.
            raise RequestError(
                "request",
                "the diariser is a torch pipeline with no ONNX graph: it has no execution provider "
                "to place nodes on and no second path to compare against, so it has no parity "
                "fixture. Both ops apply to the translator.",
            )

        if name == "translator":
            if not self.translator.loaded:
                raise RequestError("model", "parity was asked for before the translator was loaded")

            from .translator import parity as translator_parity

            return self.translator, translator_parity

        raise RequestError("request", f"unknown engine {name!r}")

    def write_parity_reference(self, message: dict[str, Any], channel: Channel) -> dict[str, Any]:
        """Regenerates a committed reference from the loaded engine.

        Maintenance, not a user path. The reference is what every other stack is judged against, so
        it is produced on the CPU deliberately and refuses to be produced on anything else — a
        reference taken from a diverging provider would bless its divergence and fail every faithful
        machine.
        """
        name = message.get("engine", "diariser")

        engine, module = self._engine_for(name)

        capabilities = engine.capabilities()
        backend = capabilities["backend"]
        if backend != "cpu":
            raise RequestError(
                "request",
                f"the parity reference must be produced on the cpu, not {backend}: a reference taken "
                "from a provider that diverges would bless its divergence and fail every faithful machine.")

        fixture = module.fixture_for(engine._engine)
        if fixture is None:
            raise RequestError("request", f"no parity fixture for vocabulary size {engine._engine.vocab_size}")
        produced = module.compute(engine._engine, fixture)
        path = fixture["referencePath"]

        import json as json_io

        reference = {key: fixture[key] for key in ("family", "model", "revision", "vocabSize") if key in fixture}
        if os.path.isfile(path):
            with open(path, encoding="utf-8") as handle:
                try:
                    previous = json_io.load(handle)
                except json_io.JSONDecodeError:
                    previous = None  # Regeneration can replace a damaged reference.
            # A dated run note describes only the exact outputs it was recorded with.
            if isinstance(previous, dict) and previous.get("translations") == produced and "_" in previous:
                reference["_"] = previous["_"]
        reference["translations"] = produced
        with open(path, "w", encoding="utf-8", newline="\n") as handle:
            json_io.dump(reference, handle, ensure_ascii=False, indent=1)
            handle.write("\n")
        return {"path": path, "translations": len(produced), "backend": backend}

    def label(self, message: dict[str, Any], channel: Channel) -> None:
        """Diarises one file, reporting progress as it goes.

        Replies for itself rather than returning, because progress has to interleave with the
        work: a two-and-a-half-hour recording is minutes of silence otherwise, and the window has
        a progress bar to feed.
        """
        request_id = message.get("id")
        last = [-1]

        def progress(completed: int, total: int) -> None:
            # One message per whole percent. The host reads these on a background thread and a
            # chunk-per-message on a long file is thousands of wake-ups for no extra information.
            percent = int(100 * completed / total) if total else 0
            if percent != last[0]:
                last[0] = percent
                channel.progress(request_id, completed, total)

        turns = self.diariser.label(
            wav_path=message.get("wav", ""),
            post_processing=message.get("postProcessing"),
            progress=progress,
        )
        channel.result(request_id, turns=turns)
        return None

    def translate(self, message: dict[str, Any], channel: Channel) -> dict[str, Any]:
        """Translates one already-marked source string.

        One segment per request rather than a batch, so the host can yield each translated segment
        as it arrives and a long transcript renders while it is still being written. A decode is
        about half a second and a protocol line is microseconds; there is nothing to save by
        batching and a way of streaming to lose.

        The source arrives carrying its target token — `TranslationRequest.Build` on the host is the
        only thing that constructs one — and `maxTokens` is the host's limit, sent so that a source
        it is about to refuse is not decoded first. The decision is still the host's: the count
        comes back either way.
        """
        max_tokens = message.get("maxTokens")
        return self.translator.translate(
            source=message.get("source", ""),
            max_tokens=int(max_tokens) if max_tokens is not None else None,
        )


def main(argv: list[str] | None = None) -> int:
    # Before anything imports torch: see protocol.claim_stdout for why this is the first thing.
    channel = Channel(claim_stdout())
    session = Session()
    return serve(
        channel,
        {
            "hello": session.hello,
            "providers": session.providers,
            "load": session.load,
            "label": session.label,
            "translate": session.translate,
            "parity": session.parity,
            "exportDiariserGraphs": session.export_diariser_graphs,
            "placement": session.placement,
            "writeParityReference": session.write_parity_reference,
        },
    )


if __name__ == "__main__":
    sys.exit(main())
