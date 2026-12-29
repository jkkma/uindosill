using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Parakeet.Core.Licensing;
using Parakeet.Core.Models;

namespace Parakeet.Core.Tests;

public class ModelCatalogTests
{
    [Fact]
    public void EmbeddedCatalogueLoadsAndHasARecommendation()
    {
        var catalog = ModelCatalog.Default;

        Assert.NotEmpty(catalog.Models);
        Assert.NotNull(catalog.Recommended);

        Assert.Equal("Apache-2.0", Assert.Single(catalog.TranscriptionModels).License);
        // **The translators are asserted by id too, since 2026-09-04**, because the two are under
        // different licences and the second is the catalogue's first ShareAlike entry: CC BY-SA 4.0
        // section 3(b) binds the export this project publishes, where Apache-2.0 binds nothing of
        // the kind. An `Assert.All` over the task would have to name one and pass while the other
        // drifted.
        Assert.Equal(
            new Dictionary<string, string>
            {
                ["opus-mt-tc-bible-big-mul-en-fp32"] = "Apache-2.0",
                ["fugumt-ja-en-fp32"] = "CC-BY-SA-4.0",
            },
            catalog.TranslationModels.ToDictionary(m => m.Id, m => m.License));

        // Each diariser keeps its own licence and attribution.
        Assert.Equal(
            new Dictionary<string, string>
            {
                ["pyannote-speaker-diarization-community-1"] = "CC-BY-4.0",
                ["nemotron-3-diarization-q8_0"] = "OpenMDW-1.1",
            },
            catalog.DiarisationModels.ToDictionary(m => m.Id, m => m.License));

        var nemotron = Assert.Single(catalog.DiarisationModels, m => m.Engine == "nemotron3_diar");
        Assert.False(nemotron.Recommended);
        var weights = Assert.Single(nemotron.Files);
        Assert.Equal("Nemotron-3-Diarization-Q8_0.gguf", weights.FileName);
        Assert.Equal(108664384, weights.SizeBytes);
        Assert.Equal("8bb6dbb3de10c94f2b413e83e0219f6a7c4a86e3a9be3074e2b46e17b9770028", weights.Sha256);
        Assert.Contains("/resolve/dfb4385f5adcd8a108821404b787dbf3835b4590/", weights.Url.AbsoluteUri, StringComparison.Ordinal);
        var notice = Attributions.Get(Assert.Single(nemotron.AttributionIds)).ToPlainText();
        Assert.Contains("licences/OpenMDW-1.1.txt", notice, StringComparison.Ordinal);
        Assert.Contains("licences/Nemotron-3-Diarization-NOTICE.txt", notice, StringComparison.Ordinal);
    }

    [Fact]
    public void EveryCatalogueEntryHasAnAttributionRegistered()
    {
        // A model that ships without its notice package is a licence breach waiting to happen,
        // so the catalogue and the notices are checked against each other rather than trusted.
        foreach (var model in ModelCatalog.Default.Models)
        {
            // Every notice the entry owes, not just its first. An entry can carry two upstream
            // works under two licences, and the unchecked one is the one that goes missing.
            Assert.NotEmpty(model.AttributionIds);
            foreach (var attributionId in model.AttributionIds)
            {
                Assert.True(
                    Attributions.ById.ContainsKey(attributionId),
                    $"model '{model.Id}' names attribution '{attributionId}', which is not registered");
            }
        }
    }

    [Fact]
    public void EveryShippedEntryIsPinned()
    {
        // The catalogue used to ship entirely unpinned, so a user downloading 1.34 GiB of weights
        // had nothing to check them against and had to opt out of verification to get them at all.
        // The digests now come from the repository's LFS oids. This asserts the state rather than
        // the intention, so adding an entry without one fails here instead of at somebody's
        // download.
        Assert.NotEmpty(ModelCatalog.Default.Models);

        // **The last exemption left on 2026-08-27, and what removed it is worth recording.**
        // `pyannote/speaker-diarization-community-1` is a gated repository, and an unauthenticated
        // read of its file listing carries real sizes but masks every LFS object id — so until
        // somebody accepted the agreement there was no digest to record, and this test named that
        // one id to let it through. Accepting it does not only permit the download: the hub then
        // serves the object ids like any other repository's. Four of the five files' digests are
        // upstream's own `lfs.oid`, matching the bytes that arrived; `config.yaml`, at 444 bytes,
        // is stored as a plain git blob rather than an LFS object and was corroborated by its git
        // blob id instead. So the entry is pinned on the same footing as every other one, and
        // nothing here is excused any more.
        Assert.All(ModelCatalog.Default.Models, model =>
        {
            Assert.NotEmpty(model.Files);

            // Verified means the URL was checked against a live repository, which is a different
            // claim from "the digest is right". Every entry here is now both. The translation entry
            // was the exception until 2026-08-20, when its nine files were published and every one
            // of the published LFS oids matched the digest taken off the bytes the gate was scored
            // against; the gated pyannote entry was the last one, and it stopped being an exception
            // on 2026-08-27 for the reason above.
            Assert.True(model.Verified, $"'{model.Id}' pins a digest but is not marked verified");

            // Per file, not per entry. An entry of nine files where eight are pinned is not a
            // pinned entry, and asserting only the aggregate would let the ninth through.
            Assert.All(model.Files, file =>
            {
                Assert.NotNull(file.Sha256);
                Assert.True(ModelCatalog.IsSha256Hex(file.Sha256!), $"'{model.Id}/{file.FileName}' has a malformed digest");
                Assert.True(file.SizeBytes > 0, $"'{model.Id}/{file.FileName}' has no pinned size to compare against");
            });

            Assert.True(model.IsFullyPinned, $"'{model.Id}' is not fully pinned");
            Assert.True(model.TotalSizeBytes > 0, $"'{model.Id}' has no total size");
        });
    }

    [Fact]
    public void DeferredPinsAreRecordedAndUnreachable()
    {
        var catalog = ModelCatalog.Default;
        Assert.NotEmpty(catalog.Deferred);

        foreach (var pin in catalog.Deferred)
        {
            // Reachable by id would mean 'models download <id>' fetches a file whose licence
            // nobody has established, which is the whole reason these are not catalogue entries.
            Assert.False(catalog.TryGet(pin.Id, out _), $"deferred pin '{pin.Id}' is reachable by id");
            Assert.DoesNotContain(catalog.Models, m => string.Equals(m.Id, pin.Id, StringComparison.OrdinalIgnoreCase));

            Assert.True(ModelCatalog.IsSha256Hex(pin.Sha256));
            Assert.True(pin.SizeBytes > 0);
            Assert.NotEmpty(pin.Purpose);
        }
    }

    [Fact]
    public void DeferredPinsCarryNoLicenceClaim()
    {
        // DeferredModelPin has no licence or attribution property at all, so a pin cannot assert
        // one by being filled in carelessly. Asserted against the type rather than the data,
        // because the guarantee is structural: adding such a property is what would break it.
        var properties = typeof(DeferredModelPin).GetProperties().Select(p => p.Name).ToList();

        Assert.DoesNotContain(properties, n => n.Contains("Licen", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(properties, n => n.Contains("Attribution", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void ADeferredIdThatCollidesWithAModelIsRejected() =>
        Assert.Throws<InvalidDataException>(() => ModelCatalog.Parse("""
            {
              "schema": 1,
              "models": [
                {
                  "id": "collide", "family": "f", "displayName": "d", "quantisation": "f16",
                  "fileName": "a.gguf", "url": "https://example.invalid/a.gguf",
                  "license": "Apache-2.0", "attributionId": "cohere-transcribe-2.0",
                  "languages": ["en"]
                }
              ],
              "deferred": [
                {
                  "id": "collide", "family": "f", "fileName": "b.gguf",
                  "url": "https://example.invalid/b.gguf", "sizeBytes": 1,
                  "sha256": "0000000000000000000000000000000000000000000000000000000000000000",
                  "purpose": "p"
                }
              ]
            }
            """));

    [Fact]
    public void ADeferredPinWithoutASizeIsRejected() =>
        Assert.Throws<InvalidDataException>(() => ModelCatalog.Parse("""
            {
              "schema": 1,
              "models": [],
              "deferred": [
                {
                  "id": "no-size", "family": "f", "fileName": "b.gguf",
                  "url": "https://example.invalid/b.gguf",
                  "sha256": "0000000000000000000000000000000000000000000000000000000000000000",
                  "purpose": "p"
                }
              ]
            }
            """));

    [Fact]
    public void PinnedDigestsOnlyRepeatForSharedArtifacts()
    {
        // The two catalogued cross-URL exceptions identify the exact files and pinned bytes.
        var knownShares = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)
        {
            ["2783f25e6fa0bd93f6e621623b33f32d5ab978715fb8c9f2584252b03837a323"] =
                ["fugumt-ja-en-fp32/special_tokens_map.json", "opus-mt-tc-bible-big-mul-en-fp32/special_tokens_map.json"],
            ["2b75a55d81ba5be08d5cc971eecbb03d8efaf66382f2a4f9f0a5fe2fca2b6741"] =
                ["fugumt-ja-en-fp32/source.spm", "fugumt-ja-en-fp32/target.spm"],
        };

        var sharedDigests = ModelCatalog.Default.Models
            .SelectMany(model => model.Files.Select(file => (Model: model, File: file)))
            .Where(item => item.File.Sha256 is not null)
            .GroupBy(item => item.File.Sha256!, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() > 1);

        foreach (var group in sharedDigests)
        {
            var sameUpstreamFile = group.Select(item => item.File.Url.AbsoluteUri).Distinct(StringComparer.Ordinal).Count() == 1
                && group.Select(item => item.File.FileName).Distinct(StringComparer.OrdinalIgnoreCase).Count() == 1
                && group.Select(item => item.Model.Id).Distinct(StringComparer.Ordinal).Count() == group.Count();
            if (sameUpstreamFile)
            {
                continue;
            }

            var files = group.Select(item => $"{item.Model.Id}/{item.File.FileName}").Order(StringComparer.Ordinal).ToArray();
            Assert.True(
                knownShares.TryGetValue(group.Key, out var known) && files.SequenceEqual(known, StringComparer.Ordinal),
                $"Unexpected shared digest {group.Key}: {string.Join(", ", files)}");
        }
    }

    [Fact]
    public void ManifestWithoutModelsArrayIsRejected() =>
        Assert.Throws<InvalidDataException>(() => ModelCatalog.Parse("""{"schema":1}"""));

    [Fact]
    public void NonHttpsUrlIsRejected()
    {
        const string Json = """
            {"models":[{"id":"a","family":"f","displayName":"A","quantisation":"q","fileName":"a.gguf",
            "url":"http://example.com/a.gguf","license":"CC-BY-4.0","attributionId":"x"}]}
            """;

        Assert.Throws<InvalidDataException>(() => ModelCatalog.Parse(Json));
    }

    [Fact]
    public void MalformedDigestIsRejected()
    {
        const string Json = """
            {"models":[{"id":"a","family":"f","displayName":"A","quantisation":"q","fileName":"a.gguf",
            "url":"https://example.com/a.gguf","sha256":"nope","license":"CC-BY-4.0","attributionId":"x"}]}
            """;

        Assert.Throws<InvalidDataException>(() => ModelCatalog.Parse(Json));
    }

    [Fact]
    public void PathTraversalInFileNameIsRejected()
    {
        const string Json = """
            {"models":[{"id":"a","family":"f","displayName":"A","quantisation":"q","fileName":"../evil.gguf",
            "url":"https://example.com/a.gguf","license":"CC-BY-4.0","attributionId":"x"}]}
            """;

        Assert.Throws<InvalidDataException>(() => ModelCatalog.Parse(Json));
    }

    [Fact]
    public void DuplicateIdsAreRejected()
    {
        const string Json = """
            {"models":[
            {"id":"a","family":"f","displayName":"A","quantisation":"q","fileName":"a.gguf","url":"https://e.com/a","license":"L","attributionId":"x"},
            {"id":"A","family":"f","displayName":"A","quantisation":"q","fileName":"b.gguf","url":"https://e.com/b","license":"L","attributionId":"x"}]}
            """;

        Assert.Throws<InvalidDataException>(() => ModelCatalog.Parse(Json));
    }

    [Fact]
    public void TheDiariserTheTranslatorTheSpeechDetectorAndTheAnswerersAreTheEntriesThatDoNotTranscribe()
    {
        // An entry that loses its task would surface as a transcription model.
        var catalog = ModelCatalog.Default;

        Assert.Equal(
            new[] { "pyannote-speaker-diarization-community-1", "nemotron-3-diarization-q8_0" },
            catalog.DiarisationModels.Select(m => m.Id));
        Assert.All(catalog.DiarisationModels, m => Assert.False(m.Recommended));

        // And two translation entries: the many-to-one one added 2026-08-20 once there was a decode
        // loop to read it, and the Japanese one added 2026-09-04, one per recogniser. None of these
        // may be Recommended: that property picks the default ASR model, and a model that cannot
        // transcribe becoming the default is the failure the discriminator exists to stop.
        Assert.Equal(
            new[] { "opus-mt-tc-bible-big-mul-en-fp32", "fugumt-ja-en-fp32" },
            catalog.TranslationModels.Select(m => m.Id));
        Assert.All(catalog.TranslationModels, m => Assert.False(m.Recommended));

        // Cohere covers languages from both translators as well as unsupported languages.
        Assert.Empty(catalog.TranslationModelsFor(catalog.Recommended!.Languages));
        Assert.Empty(catalog.TranslationModelsFor(["ar"]));
        var european = catalog.TranslationModelsFor(["de"]);
        Assert.Equal(">>eng<<", Assert.Single(european).TargetToken);
        Assert.Equal("opus-mt-tc-bible-big-mul-en-fp32", european[0].Id);

        var japanese = catalog.TranslationModelsFor(["ja"]);
        Assert.Null(Assert.Single(japanese).TargetToken);
        Assert.Equal("fugumt-ja-en-fp32", japanese[0].Id);

        Assert.Empty(catalog.TranslationModelsFor([]));

        // The dense 12B matched the 26B on the labelled question set at half the memory.
        Assert.Equal(
            new[]
            {
                "gemma-4-12b-it-qat-ud-q4-k-xl",
                "gemma-4-26b-a4b-it-ud-q4-k-xl",
                            },
            catalog.AnsweringModels.Select(m => m.Id));

        // Exactly one answering entry may claim the default, and it is read per task: this is the
        // assertion that would catch a second one being marked, which would make the panel's
        // unchosen pick depend on manifest order.
        var answeringDefault = Assert.Single(catalog.AnsweringModels, m => m.Recommended);
        Assert.Equal("gemma-4-12b-it-qat-ud-q4-k-xl", answeringDefault.Id);
        Assert.Same(answeringDefault, catalog.RecommendedAnswering);

        // And it reaches no ASR path. Recommended is one flag read by two properties, so an
        // answering entry carrying it must not become the default transcription model — the same
        // failure the diarisation discriminator exists to stop, from the other direction.
        Assert.Equal(ModelTask.Transcription, catalog.Recommended?.Task);
        Assert.NotEqual("gemma-4-12b-it-qat-ud-q4-k-xl", catalog.Recommended?.Id);

        // And one speech-detection entry, added 2026-08-23 with the detector seam that reads it.
        var detector = Assert.Single(catalog.VoiceActivityModels);
        Assert.Equal("silero-vad-v5.1.2", detector.Id);
        Assert.False(detector.Recommended);
        Assert.Equal("MIT", detector.License);
        Assert.True(detector.IsFullyPinned);
        Assert.True(detector.Verified);

        // And one tidying entry, added 2026-09-02 under the decision of the day before: the E4B
        // at the quantisation and with the drafting head the tidy was measured with. Its own
        // task, so the Ask tab's picker never offers it and the tidy never loads anything else.
        var tidier = Assert.Single(catalog.TidyingModels);
        Assert.Equal("gemma-4-e4b-it-qat-ud-q4-k-xl", tidier.Id);
        Assert.Equal(ModelTask.Tidying, tidier.Task);
        Assert.Equal("llama-server", tidier.Engine);
        Assert.False(tidier.Recommended);
        Assert.True(tidier.IsFullyPinned);
        Assert.True(tidier.Verified);
        Assert.Equal(2, tidier.Files.Count);
        Assert.Equal(4215695776L + 98671936L, tidier.TotalSizeBytes);
        Assert.DoesNotContain(catalog.AnsweringModels, m => m.Id == tidier.Id);

        Assert.All(catalog.TranscriptionModels, m => Assert.Equal(ModelTask.Transcription, m.Task));
        // Every entry lands in exactly one task's list. This is the assertion that catches a new
        // ModelTask member reaching no list at all — the enum's own remark warns that nothing
        // switches on it exhaustively, so the compiler will not.
        Assert.Equal(
            catalog.Models.Count,
            catalog.TranscriptionModels.Count + catalog.DiarisationModels.Count
            + catalog.TranslationModels.Count + catalog.VoiceActivityModels.Count
            + catalog.AnsweringModels.Count + catalog.TidyingModels.Count);
    }

    [Fact]
    public void ADiarisationEntryIsKeptOutOfEveryAsrPath()
    {
        const string Json = """
            {"models":[
            {"id":"diar","task":"diarisation","family":"s","displayName":"D","quantisation":"int8","fileName":"d.onnx","url":"https://e.com/d","license":"L","attributionId":"x","recommended":true},
            {"id":"asr","family":"f","displayName":"A","quantisation":"q","fileName":"a.gguf","url":"https://e.com/a","license":"L","attributionId":"x"}]}
            """;

        var catalog = ModelCatalog.Parse(Json);

        // Listed first and marked recommended, and still not what transcribe resolves to.
        Assert.Equal("asr", catalog.Recommended?.Id);
        Assert.Equal(["asr"], catalog.TranscriptionModels.Select(m => m.Id));
        Assert.Equal(["diar"], catalog.DiarisationModels.Select(m => m.Id));
        Assert.Equal(ModelTask.Diarisation, catalog.Get("diar").Task);
        Assert.Equal(ModelTask.Transcription, catalog.Get("asr").Task);   // absent means transcription
    }

    [Fact]
    public void ATranslationEntryIsNeitherAnAsrModelNorADiariser()
    {
        // The second time this discriminator has had to hold: a translation model reads text and
        // returns text, so offering it to `transcribe` or to the speaker opt-in would load an ONNX
        // graph as GGUF weights or as a diariser. Both lists have to exclude it by construction
        // rather than by anybody remembering to filter.
        const string Json = """
            {"models":[
            {"id":"mt","task":"translation","family":"opus-mt","displayName":"T","quantisation":"int8","fileName":"t.onnx","url":"https://e.com/t","license":"L","attributionId":"x","recommended":true},
            {"id":"diar","task":"diarisation","family":"s","displayName":"D","quantisation":"int8","fileName":"d.onnx","url":"https://e.com/d","license":"L","attributionId":"x"},
            {"id":"asr","family":"f","displayName":"A","quantisation":"q","fileName":"a.gguf","url":"https://e.com/a","license":"L","attributionId":"x"}]}
            """;

        var catalog = ModelCatalog.Parse(Json);

        Assert.Equal(ModelTask.Translation, catalog.Get("mt").Task);
        Assert.Equal(["mt"], catalog.TranslationModels.Select(m => m.Id));

        // Listed first and marked recommended, and still not what an unspecified --model resolves to.
        Assert.Equal("asr", catalog.Recommended?.Id);
        Assert.DoesNotContain(catalog.TranscriptionModels, m => m.Id == "mt");
        Assert.DoesNotContain(catalog.DiarisationModels, m => m.Id == "mt");
    }

    [Theory]
    [InlineData("\"diarization\"")]      // a misspelling
    [InlineData("\"translate\"")]        // the flag's name, not the task's
    [InlineData("null")]                  // present, and not a string
    [InlineData("1")]
    [InlineData("[\"diarisation\"]")]
    public void ATaskThatIsNotOneOfTheKnownWordsIsRefusedRatherThanDefaulted(string task)
    {
        // Only absence means transcription. Defaulting a broken value would list a diarisation or
        // translation model as an ASR model, which is the one thing the field exists to stop.
        var json = $$"""
            {"models":[
            {"id":"d","task":{{task}},"family":"s","displayName":"D","quantisation":"q","fileName":"d.onnx","url":"https://e.com/d","license":"L","attributionId":"x"}]}
            """;

        var ex = Assert.Throws<InvalidDataException>(() => ModelCatalog.Parse(json));
        Assert.Contains(
            "known tasks are transcription, diarisation, translation, voice-activity, answering and tidying", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AVoiceActivityEntryIsKeptOutOfEveryOtherList()
    {
        // The fourth task word, added 2026-08-23. The same contract as the other two: parsed by
        // name, listed under its own task, never an ASR model, never a diariser, never the default.
        var json = """
            {"models":[
            {"id":"asr","family":"p","displayName":"A","quantisation":"f16","fileName":"a.gguf","url":"https://e.com/a","license":"L","attributionId":"x","recommended":true},
            {"id":"vad","task":"voice-activity","family":"silero","displayName":"V","quantisation":"fp32","fileName":"v.onnx","url":"https://e.com/v","license":"MIT","attributionId":"x","recommended":true}]}
            """;

        var catalog = ModelCatalog.Parse(json);

        Assert.Equal(["vad"], catalog.VoiceActivityModels.Select(m => m.Id));
        Assert.Equal(ModelTask.VoiceActivity, catalog.Get("vad").Task);
        Assert.Equal("asr", catalog.Recommended?.Id);
        Assert.DoesNotContain(catalog.TranscriptionModels, m => m.Id == "vad");
        Assert.DoesNotContain(catalog.DiarisationModels, m => m.Id == "vad");
        Assert.DoesNotContain(catalog.TranslationModels, m => m.Id == "vad");
    }

    [Fact]
    public void AnAnsweringEntryReachesNoOtherTasksList()
    {
        var json = """
            {"models":[
            {"id":"asr","family":"p","displayName":"A","quantisation":"f16","fileName":"a.gguf","url":"https://e.com/a","license":"L","attributionId":"x","recommended":true},
            {"id":"llm","task":"answering","family":"gemma","displayName":"Q","quantisation":"UD-Q4_K_XL","fileName":"q.gguf","url":"https://e.com/q","license":"Apache-2.0","attributionId":"x","recommended":true}]}
            """;

        var catalog = ModelCatalog.Parse(json);

        Assert.Equal(["llm"], catalog.AnsweringModels.Select(m => m.Id));
        Assert.Equal(ModelTask.Answering, catalog.Get("llm").Task);

        // The recommendation is the ASR entry's and stays there: an answering model is not a
        // recogniser, and Load must never be offered it.
        Assert.Equal("asr", catalog.Recommended?.Id);
        Assert.DoesNotContain(catalog.TranscriptionModels, m => m.Id == "llm");
        Assert.DoesNotContain(catalog.DiarisationModels, m => m.Id == "llm");
        Assert.DoesNotContain(catalog.TranslationModels, m => m.Id == "llm");
        Assert.DoesNotContain(catalog.VoiceActivityModels, m => m.Id == "llm");
    }

    [Fact]
    public void ATidyingEntryReachesNoOtherTasksList()
    {
        var json = """
            {"models":[
            {"id":"asr","family":"p","displayName":"A","quantisation":"f16","fileName":"a.gguf","url":"https://e.com/a","license":"L","attributionId":"x","recommended":true},
            {"id":"tidy","task":"tidying","family":"gemma","displayName":"T","quantisation":"UD-Q4_K_XL","fileName":"t.gguf","url":"https://e.com/t","license":"Apache-2.0","attributionId":"x"}]}
            """;

        var catalog = ModelCatalog.Parse(json);

        Assert.Equal(["tidy"], catalog.TidyingModels.Select(m => m.Id));
        Assert.Equal(ModelTask.Tidying, catalog.Get("tidy").Task);

        // Not an answering entry: the Ask tab's picker reads that list and must never see it —
        // the model has not been measured answering a question.
        Assert.Empty(catalog.AnsweringModels);
        Assert.Null(catalog.RecommendedAnswering);
        Assert.Equal("asr", catalog.Recommended?.Id);
        Assert.DoesNotContain(catalog.TranscriptionModels, m => m.Id == "tidy");
        Assert.DoesNotContain(catalog.DiarisationModels, m => m.Id == "tidy");
        Assert.DoesNotContain(catalog.TranslationModels, m => m.Id == "tidy");
        Assert.DoesNotContain(catalog.VoiceActivityModels, m => m.Id == "tidy");
    }
}

public class ModelFitTests
{
    private static ModelDescriptor Answering(long bytes) => ModelCatalog.Parse($$"""
        {"models":[{"id":"llm","task":"answering","family":"g","displayName":"Q","quantisation":"q",
        "fileName":"q.gguf","url":"https://e.com/q","sizeBytes":{{bytes}},
        "license":"Apache-2.0","attributionId":"x","recommended":true}]}
        """).Get("llm");

    private const long Gib = 1024L * 1024 * 1024;

    [Fact]
    public void TheRuleIsAnchoredToWhatThisProjectHasSeenRunAndNotRun()
    {
        // The two measured points on the second machine, 15.6 GiB of system memory (2026-08-27):
        // the 12.66 GiB UD-IQ4_XS ran, leaving 0.9-1.8 GiB free, and the 15.85 GiB UD-Q4_K_XL is
        // what this warning exists to talk about. The rule has to separate exactly these.
        var laptop = (long)(15.6 * Gib);

        Assert.Null(ModelFit.WhyItMightNotRun(Answering((long)(12.66 * Gib)), laptop));
        Assert.NotNull(ModelFit.WhyItMightNotRun(Answering((long)(15.85 * Gib)), laptop));

        // A desktop with room says nothing at all about the same file.
        Assert.Null(ModelFit.WhyItMightNotRun(Answering((long)(15.85 * Gib)), 64 * Gib));
    }

    [Fact]
    public void FitWarningsApplyToLanguageModelsAndSpareSpeechRecognition()
    {
        // Lightweight speech models such as a 2 MiB detector need no memory-fit warning.
        var asr = ModelCatalog.Parse("""
            {"models":[{"id":"asr","family":"p","displayName":"A","quantisation":"f16","fileName":"a.gguf",
            "url":"https://e.com/a","sizeBytes":1441046400,"license":"L","attributionId":"x","recommended":true}]}
            """).Get("asr");

        Assert.Null(ModelFit.WhyItMightNotRun(asr, 1 * Gib));

        // The tidying entry is the other language model, and the decision that added it says the
        // warning applies to it as it does to the answering ones: 3.9 GiB plus the headroom is
        // past a 4 GiB machine and inside an 8 GiB one.
        var tidy = ModelCatalog.Parse("""
            {"models":[{"id":"tidy","task":"tidying","family":"g","displayName":"T","quantisation":"q","fileName":"t.gguf",
            "url":"https://e.com/t","sizeBytes":4215695776,"license":"Apache-2.0","attributionId":"x"}]}
            """).Get("tidy");

        var warning = ModelFit.WhyItMightNotRun(tidy, 4 * Gib);
        Assert.NotNull(warning);
        Assert.DoesNotContain("answer", warning, StringComparison.OrdinalIgnoreCase);
        Assert.Null(ModelFit.WhyItMightNotRun(tidy, 8 * Gib));
    }

    [Fact]
    public void AMachineThatCouldNotBeMeasuredIsNotRefused()
    {
        // Unknown answers yes. A reading of zero is the runtime declining to say, and a warning
        // built on that would appear on machines that run the model perfectly well.
        Assert.True(ModelFit.Fits(100 * Gib, 0));
        Assert.Null(ModelFit.WhyItMightNotRun(Answering(100 * Gib), 0));
    }

    [Fact]
    public void AnUnpinnedSizeIsNotGuessedAt()
    {
        // sizeBytes is optional in the schema, and a warning computed from a missing number would
        // be a warning about zero bytes.
        var unpinned = ModelCatalog.Parse("""
            {"models":[{"id":"llm","task":"answering","family":"g","displayName":"Q","quantisation":"q",
            "fileName":"q.gguf","url":"https://e.com/q","license":"Apache-2.0","attributionId":"x","recommended":true}]}
            """).Get("llm");

        Assert.Null(ModelFit.WhyItMightNotRun(unpinned, 1 * Gib));
    }
}

[CollectionDefinition(DisableParallelization = true)]
public sealed class ModelStoreEnvironmentCollection
{
}

[Collection<ModelStoreEnvironmentCollection>]
public class LocalModelStoreTests
{
    [Fact]
    public void SideloadedDirectoryRemovalOnlyDeletesDirectChildren()
    {
        using var temp = new TempDirectory();
        var root = Directory.CreateDirectory(Path.Combine(temp.Path, "models")).FullName;
        var child = Directory.CreateDirectory(Path.Combine(root, "old")).FullName;
        var store = new LocalModelStore(root + Path.DirectorySeparatorChar);
        File.WriteAllText(Path.Combine(child, "payload"), "retired model");

        foreach (var name in new[] { ".", "..", "old/..", "old/.", Path.Combine(root, "old") })
        {
            Assert.False(store.RemoveSideloadedDirectory(name, ModelCatalog.Default));
            Assert.True(File.Exists(Path.Combine(child, "payload")));
        }

        Assert.True(store.RemoveSideloadedDirectory("old", ModelCatalog.Default));
        Assert.False(Directory.Exists(child));
        Assert.True(Directory.Exists(root));
    }

    [Fact]
    public void ModelsAreNotStoredInTheInstallDirectory()
    {
        var modelOverride = Environment.GetEnvironmentVariable(LocalModelStore.DirectoryEnvironmentVariable);
        var userDataOverride = Environment.GetEnvironmentVariable(UserDataPaths.DirectoryEnvironmentVariable);
        try
        {
            // Resolve the shipped paths without opening any model files.
            Environment.SetEnvironmentVariable(LocalModelStore.DirectoryEnvironmentVariable, null);
            Environment.SetEnvironmentVariable(UserDataPaths.DirectoryEnvironmentVariable, null);
            var localData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var expected = Path.Combine(localData.Length == 0 ? Path.GetTempPath() : localData, "Uindosill", "models");

            Assert.Equal(expected, LocalModelStore.DefaultRootDirectory());
            Assert.Equal(expected, new LocalModelStore().RootDirectory);
        }
        finally
        {
            Environment.SetEnvironmentVariable(UserDataPaths.DirectoryEnvironmentVariable, userDataOverride);
            Environment.SetEnvironmentVariable(LocalModelStore.DirectoryEnvironmentVariable, modelOverride);
        }
    }

    [Fact]
    public void EnvironmentVariableOverridesTheLocation()
    {
        var previous = Environment.GetEnvironmentVariable(LocalModelStore.DirectoryEnvironmentVariable);
        try
        {
            Environment.SetEnvironmentVariable(LocalModelStore.DirectoryEnvironmentVariable, "/tmp/uindosill-test-models");
            Assert.Equal("/tmp/uindosill-test-models", new LocalModelStore().RootDirectory);
        }
        finally
        {
            Environment.SetEnvironmentVariable(LocalModelStore.DirectoryEnvironmentVariable, previous);
        }
    }

    [Fact]
    public void ExplicitDirectoryWinsOverEverything()
    {
        using var temp = new TempDirectory();
        var store = new LocalModelStore(temp.Path);

        Assert.Equal(temp.Path, store.RootDirectory);
        Assert.Empty(store.ListInstalled());
    }

    [Fact]
    public void SideloadedFilesAreListedAndFlagged()
    {
        using var temp = new TempDirectory();
        File.WriteAllText(Path.Combine(temp.Path, "something-else.gguf"), "not really a model");

        var store = new LocalModelStore(temp.Path);
        var installed = Assert.Single(store.ListInstalled(ModelCatalog.Default));

        Assert.True(installed.IsSideloaded);
    }

    [Fact]
    public void SideloadedFilesCanBeRemoved()
    {
        // Listing them without being able to delete them is where this stood until 2026-08-23:
        // `uindosill models` reported several gigabytes under a heading of their own and neither
        // surface could do anything about them, because there is no descriptor to pass Remove.
        using var temp = new TempDirectory();
        var path = Path.Combine(temp.Path, "withdrawn-quantisation.gguf");
        File.WriteAllText(path, "not really a model");

        var store = new LocalModelStore(temp.Path);

        Assert.True(store.RemoveSideloaded("withdrawn-quantisation.gguf", ModelCatalog.Default));
        Assert.False(File.Exists(path));

        // Gone already is not an error, it is the same answer Remove gives.
        Assert.False(store.RemoveSideloaded("withdrawn-quantisation.gguf", ModelCatalog.Default));
    }

    [Theory]
    // A catalogue entry is that entry's to remove, through its descriptor — otherwise the two
    // removal paths could come to disagree about what an entry consists of.
    [InlineData("cohere-transcribe-2.0-Q8_0.gguf")]
    // Not weights at all. A stray file beside the models is not this method's to delete.
    [InlineData("notes.txt")]
    // Anything carrying a separator is refused rather than normalised, because this deletes.
    [InlineData("../outside.gguf")]
    [InlineData("nested/inside.gguf")]
    public void RemoveSideloadedRefusesWhatIsNotItsToDelete(string name)
    {
        using var temp = new TempDirectory();
        var root = Directory.CreateDirectory(Path.Combine(temp.Path, "models")).FullName;
        var store = new LocalModelStore(root);
        var candidate = Path.GetFullPath(Path.Combine(root, name));
        Directory.CreateDirectory(Path.GetDirectoryName(candidate)!);
        File.WriteAllText(candidate, "kept");

        Assert.False(store.RemoveSideloaded(name, ModelCatalog.Default));
        Assert.Equal("kept", File.ReadAllText(candidate));
    }
}

public class ByteSizeTests
{
    [Theory]
    [InlineData(0, "0 B")]
    [InlineData(1023, "1023 B")]
    [InlineData(1024, "1 KiB")]
    [InlineData(1441046400, "1.34 GiB")]
    public void SizesReadTheWayTheCommandLinePrintsThem(long value, string expected) =>
        // One implementation for both surfaces: the same file reported as 1.34 GiB by
        // `uindosill models` and as something else by the Models tab is a disagreement a user has
        // to resolve by guessing which one is lying.
        Assert.Equal(expected, ByteSize.Describe(value));
}

public class ModelInstallerTests
{
    private static ModelDescriptor Descriptor(string? sha256, long? size = null) => Descriptor(
    [
        new ModelFile
        {
            FileName = "test.gguf",
            Url = new Uri("https://example.invalid/test.gguf"),
            Sha256 = sha256,
            SizeBytes = size,
        },
    ]);

    private static ModelDescriptor Descriptor(IReadOnlyList<ModelFile> files, string? directory = null) => new()
    {
        Id = "test-model",
        Family = "test",
        DisplayName = "Test",
        Quantisation = "q8_0",
        Files = files,
        DirectoryName = directory,
        License = "Apache-2.0",
        AttributionIds = [Attributions.CohereTranscribe2],
    };

    private static string Sha256Of(byte[] data) => Convert.ToHexStringLower(SHA256.HashData(data));

    [Fact]
    public async Task ForceFetchesEvenAMatchingPinAndKeepsTheInstalledFileUntilVerification()
    {
        byte[] payload = [1, 2, 3, 4];
        using var temp = new TempDirectory();
        var store = new LocalModelStore(temp.Path);
        var descriptor = Descriptor(Sha256Of(payload), payload.Length);
        var path = store.PathFor(descriptor);
        File.WriteAllBytes(path, payload);
        var handler = new StubHandler(payload);
        using var client = new HttpClient(handler);
        using var installer = new ModelInstaller(store, client);
        Assert.True((await installer.InstallAsync(descriptor)).AlreadyPresent);
        Assert.Equal(0, handler.RequestCount);
        var observed = false;
        var progress = new InlineModelProgress(p =>
        {
            if (p.Phase == ModelInstallPhase.Verifying)
            {
                observed = true;
                Assert.Equal(payload, File.ReadAllBytes(path));
                Assert.True(File.Exists(path + ".part"));
            }
        });

        var result = await installer.InstallAsync(descriptor, new ModelInstallOptions { Force = true }, progress);

        Assert.True(observed);
        Assert.Equal(1, handler.RequestCount);
        Assert.False(result.AlreadyPresent);
        Assert.False(result.Resumed);
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("123")]
    [InlineData("{\"url\":true}")]
    [InlineData("{\"url\":\"https://example.invalid/test.gguf\"")]
    public async Task WrongShapedResumeDataRestartsFromZero(string metadata)
    {
        byte[] payload = [1, 2, 3, 4];
        using var temp = new TempDirectory();
        var store = new LocalModelStore(temp.Path);
        var descriptor = Descriptor(Sha256Of(payload));
        var path = store.PathFor(descriptor);
        File.WriteAllBytes(path + ".part", [9, 9]);
        File.WriteAllText(path + ".part.json", metadata);
        var handler = new StubHandler(payload);
        using var client = new HttpClient(handler);
        using var installer = new ModelInstaller(store, client);

        Assert.False((await installer.InstallAsync(descriptor)).Resumed);
        Assert.Equal(0, handler.LastRangeFrom);
        Assert.Equal(payload, File.ReadAllBytes(path));
    }

    [Fact]
    public async Task UnpinnedDigestIsRefusedByDefault()
    {
        using var temp = new TempDirectory();
        using var installer = new ModelInstaller(new LocalModelStore(temp.Path), new HttpClient(new StubHandler([])));

        var exception = await Assert.ThrowsAsync<ModelInstallException>(
            () => installer.InstallAsync(Descriptor(sha256: null)));

        Assert.Contains("no pinned SHA-256", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task VerifiedDownloadIsInstalledAtomically()
    {
        var payload = Encoding.UTF8.GetBytes(new string('x', 4096));
        using var temp = new TempDirectory();
        var store = new LocalModelStore(temp.Path);
        var handler = new StubHandler(payload);

        using var installer = new ModelInstaller(store, new HttpClient(handler));
        var descriptor = Descriptor(Sha256Of(payload));
        var finalPath = store.PathFor(descriptor);
        var sawVerification = false;
        var progress = new InlineModelProgress(update =>
        {
            if (update.Phase == ModelInstallPhase.Verifying)
            {
                sawVerification = true;
                Assert.False(File.Exists(finalPath));
                Assert.True(File.Exists(finalPath + ".part"));
            }
        });

        var result = await installer.InstallAsync(descriptor, progress: progress);

        Assert.True(sawVerification);
        Assert.Equal(Sha256Of(payload), Assert.Single(result.Files).Sha256);
        Assert.True(File.Exists(result.Model.Path));
        Assert.False(File.Exists(result.Model.Path + ".part"));
        Assert.False(File.Exists(result.Model.Path + ".part.json"));
    }

    [Fact]
    public async Task DigestMismatchDiscardsTheDownload()
    {
        var payload = Encoding.UTF8.GetBytes("actual content");
        using var temp = new TempDirectory();
        var store = new LocalModelStore(temp.Path);

        using var installer = new ModelInstaller(store, new HttpClient(new StubHandler(payload)));
        var descriptor = Descriptor(Sha256Of(Encoding.UTF8.GetBytes("different content")));

        var exception = await Assert.ThrowsAsync<ModelInstallException>(() => installer.InstallAsync(descriptor));

        Assert.Contains("failed verification", exception.Message, StringComparison.Ordinal);
        Assert.False(File.Exists(store.PathFor(descriptor)));
        Assert.False(File.Exists(store.PathFor(descriptor) + ".part"));
    }

    [Fact]
    public async Task SizeMismatchIsRefusedEvenWhenNoDigestIsPinned()
    {
        var payload = Encoding.UTF8.GetBytes("short");
        using var temp = new TempDirectory();
        var store = new LocalModelStore(temp.Path);
        var descriptor = Descriptor(sha256: null, size: 999_999);

        using var installer = new ModelInstaller(store, new HttpClient(new StubHandler(payload)));

        var exception = await Assert.ThrowsAsync<ModelInstallException>(
            () => installer.InstallAsync(descriptor, new ModelInstallOptions { AllowUnverified = true }));

        Assert.Contains("bytes but the catalogue pins", exception.Message, StringComparison.Ordinal);

        // Discarded, like a digest mismatch is. A complete .part whose length disagrees with the pin
        // is a file the resume path treats as finished: the next attempt asks for a range starting
        // at its end, the server answers 416, and the user is stuck on "416
        // RequestedRangeNotSatisfiable" — which names nothing about the real cause — for ever, with
        // no way out but deleting a file in a directory nobody told them about.
        Assert.False(File.Exists(store.PathFor(descriptor) + ".part"));
        Assert.False(File.Exists(store.PathFor(descriptor) + ".part.json"));
    }

    [Fact]
    public async Task ARefusedSizeDoesNotPoisonTheNextAttempt()
    {
        // The failure this guards is only visible on the SECOND call: the first reports the size
        // clearly, and it was the leftover .part that turned every later attempt into a 416. So the
        // assertion is that a corrected catalogue installs, not that the first attempt fails well.
        var payload = Encoding.UTF8.GetBytes(new string('z', 4096));
        using var temp = new TempDirectory();
        var store = new LocalModelStore(temp.Path);

        using var installer = new ModelInstaller(store, new HttpClient(new StubHandler(payload)));

        await Assert.ThrowsAsync<ModelInstallException>(
            () => installer.InstallAsync(
                Descriptor(sha256: null, size: 999_999),
                new ModelInstallOptions { AllowUnverified = true }));

        var corrected = Descriptor(Sha256Of(payload), size: payload.Length);
        var result = await installer.InstallAsync(corrected, ModelInstallOptions.Default);

        Assert.Equal(payload.Length, result.Model.SizeBytes);
        Assert.True(File.Exists(store.PathFor(corrected)));
    }

    [Fact]
    public async Task InterruptedDownloadResumesFromWhereItStopped()
    {
        var payload = Encoding.UTF8.GetBytes(new string('y', 8192));
        using var temp = new TempDirectory();
        var store = new LocalModelStore(temp.Path);
        var descriptor = Descriptor(Sha256Of(payload));
        var file = Assert.Single(descriptor.Files) with { Url = new Uri("https://example.invalid/test%20weights.gguf") };
        descriptor = descriptor with { Files = [file] };

        // First attempt dies partway through, exactly as a dropped connection would.
        const int Cutoff = 3000;
        var failing = new StubHandler(payload) { FailAfterBytes = Cutoff };
        using (var installer = new ModelInstaller(store, new HttpClient(failing)))
        {
            var error = await Assert.ThrowsAsync<ModelInstallException>(() => installer.InstallAsync(descriptor));
            Assert.Contains("kept being cut off", error.Message, StringComparison.Ordinal);
        }

        var partPath = store.PathFor(descriptor) + ".part";
        Assert.True(File.Exists(partPath), "no partial file was kept, so the retry would restart from zero");
        var partial = new FileInfo(partPath).Length;
        Assert.Equal(Cutoff, partial);
        using var metadata = JsonDocument.Parse(File.ReadAllText(partPath + ".json"));
        var property = Assert.Single(metadata.RootElement.EnumerateObject());
        Assert.Equal("url", property.Name);
        Assert.Equal(file.Url.ToString(), property.Value.GetString());

        var resuming = new StubHandler(payload);
        using (var installer = new ModelInstaller(store, new HttpClient(resuming)))
        {
            var result = await installer.InstallAsync(descriptor);
            Assert.True(result.Resumed, "the second attempt did not resume");
            Assert.Equal(Sha256Of(payload), Assert.Single(result.Files).Sha256);
        }

        Assert.Equal(partial, resuming.LastRangeFrom);
        Assert.Equal(payload.Length, new FileInfo(store.PathFor(descriptor)).Length);
    }

    [Fact]
    public async Task CancellationDuringVerificationLeavesACompletePartialThatTheNextInstallPromotes()
    {
        var payload = Encoding.UTF8.GetBytes(new string('v', 8192));
        using var temp = new TempDirectory();
        var store = new LocalModelStore(temp.Path);
        var descriptor = Descriptor(Sha256Of(payload), payload.Length);
        using var cancellation = new CancellationTokenSource();
        var progress = new InlineModelProgress(value =>
        {
            if (value.Phase == ModelInstallPhase.Verifying)
            {
                cancellation.Cancel();
            }
        });

        using (var installer = new ModelInstaller(store, new HttpClient(new StubHandler(payload))))
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => installer.InstallAsync(descriptor, progress: progress, ct: cancellation.Token));
        }

        var partPath = store.PathFor(descriptor) + ".part";
        Assert.Equal(payload.Length, new FileInfo(partPath).Length);

        // A server correctly rejects Range: bytes=<length>- with 416. The retry must hash and
        // promote the already complete partial without making that doomed request at all.
        var handler = new EndOfFileRangeHandler(payload);
        using var retry = new ModelInstaller(store, new HttpClient(handler));
        var result = await retry.InstallAsync(descriptor);

        Assert.True(result.Resumed);
        Assert.Equal(Sha256Of(payload), Assert.Single(result.Files).Sha256);
        Assert.Equal(0, handler.RequestCount);
        Assert.Equal(payload, await File.ReadAllBytesAsync(store.PathFor(descriptor)));
    }

    [Fact]
    public async Task RangeAtEndWithoutASizePinUses416LengthToPromoteThePartial()
    {
        var payload = Encoding.UTF8.GetBytes(new string('e', 4096));
        using var temp = new TempDirectory();
        var store = new LocalModelStore(temp.Path);
        var descriptor = Descriptor(Sha256Of(payload));
        StagePartial(store, descriptor, payload);
        var handler = new EndOfFileRangeHandler(payload);

        using var installer = new ModelInstaller(store, new HttpClient(handler));
        var result = await installer.InstallAsync(descriptor);

        Assert.True(result.Resumed);
        Assert.Equal([(long)payload.Length], handler.RangeStarts);
        Assert.Equal(payload, await File.ReadAllBytesAsync(store.PathFor(descriptor)));
    }

    [Fact]
    public async Task CorruptCompletePartialRejectedWith416IsDiscardedAndDownloadedOnceFromZero()
    {
        var payload = Encoding.UTF8.GetBytes(new string('c', 4096));
        var corrupt = Enumerable.Repeat((byte)'x', payload.Length).ToArray();
        using var temp = new TempDirectory();
        var store = new LocalModelStore(temp.Path);
        var descriptor = Descriptor(Sha256Of(payload));
        StagePartial(store, descriptor, corrupt);
        var handler = new EndOfFileRangeHandler(payload);

        using var installer = new ModelInstaller(store, new HttpClient(handler));
        var result = await installer.InstallAsync(descriptor);

        Assert.Equal([(long)payload.Length, 0], handler.RangeStarts);
        Assert.Equal(2, handler.RequestCount);
        Assert.Equal(Sha256Of(payload), Assert.Single(result.Files).Sha256);
        Assert.Equal(payload, await File.ReadAllBytesAsync(store.PathFor(descriptor)));
    }

    [Fact]
    public async Task OversizedPartialRejectedWith416RestartsOnceFromZero()
    {
        var payload = Encoding.UTF8.GetBytes(new string('o', 4096));
        using var temp = new TempDirectory();
        var store = new LocalModelStore(temp.Path);
        var descriptor = Descriptor(Sha256Of(payload));
        StagePartial(store, descriptor, [.. payload, 0xff]);
        var handler = new EndOfFileRangeHandler(payload);

        using var installer = new ModelInstaller(store, new HttpClient(handler));
        var result = await installer.InstallAsync(descriptor);

        Assert.Equal([(long)payload.Length + 1, 0], handler.RangeStarts);
        Assert.Equal(2, handler.RequestCount);
        Assert.Equal(Sha256Of(payload), Assert.Single(result.Files).Sha256);
    }

    private static void StagePartial(LocalModelStore store, ModelDescriptor descriptor, byte[] bytes)
    {
        var partPath = store.PathFor(descriptor) + ".part";
        Directory.CreateDirectory(Path.GetDirectoryName(partPath)!);
        File.WriteAllBytes(partPath, bytes);
        File.WriteAllText(
            partPath + ".json",
            $$"""{"url":"{{descriptor.Files[0].Url}}"}""");
    }

    [Theory]
    [InlineData("https://example.invalid/test.gguf", 4L)]
    [InlineData("https://example.invalid/TEST.gguf", 0L)]
    [InlineData("https://elsewhere.invalid/other", 0L)]
    public async Task LegacyResumeMetadataRequiresAnExactUrl(string url, long expectedOffset)
    {
        var payload = Encoding.UTF8.GetBytes(new string('z', 2048));
        using var temp = new TempDirectory();
        var store = new LocalModelStore(temp.Path);
        var descriptor = Descriptor(Sha256Of(payload));
        var path = store.PathFor(descriptor);

        File.WriteAllBytes(path + ".part", payload[..4]);
        // Earlier releases write these two fields as strings. The resume contract depends on URL alone.
        File.WriteAllText(path + ".part.json", JsonSerializer.Serialize(new { url, etag = "\"old\"", totalBytes = "1234" }));

        var handler = new StubHandler(payload);
        using var client = new HttpClient(handler);
        using var installer = new ModelInstaller(store, client);
        var result = await installer.InstallAsync(descriptor);

        Assert.Equal(1, handler.RequestCount);
        Assert.Equal(expectedOffset, handler.LastRangeFrom);
        Assert.Equal(expectedOffset > 0, result.Resumed);
        Assert.Equal(payload, File.ReadAllBytes(path));
        Assert.Equal(Sha256Of(payload), Assert.Single(result.Files).Sha256);
    }

    [Fact]
    public async Task AlreadyInstalledFileIsNotDownloadedAgain()
    {
        var payload = Encoding.UTF8.GetBytes("already here");
        using var temp = new TempDirectory();
        var store = new LocalModelStore(temp.Path);
        var descriptor = Descriptor(Sha256Of(payload));

        Directory.CreateDirectory(store.RootDirectory);
        await File.WriteAllBytesAsync(store.PathFor(descriptor), payload);

        var handler = new StubHandler(payload);
        using var installer = new ModelInstaller(store, new HttpClient(handler));
        var result = await installer.InstallAsync(descriptor);

        Assert.True(result.AlreadyPresent);
        Assert.Equal(0, handler.RequestCount);
    }

    [Fact]
    public async Task CorruptExistingFileIsReplaced()
    {
        var payload = Encoding.UTF8.GetBytes("the good bytes");
        using var temp = new TempDirectory();
        var store = new LocalModelStore(temp.Path);
        var descriptor = Descriptor(Sha256Of(payload));

        Directory.CreateDirectory(store.RootDirectory);
        await File.WriteAllTextAsync(store.PathFor(descriptor), "corrupted");

        using var installer = new ModelInstaller(store, new HttpClient(new StubHandler(payload)));
        var result = await installer.InstallAsync(descriptor);

        Assert.False(result.AlreadyPresent);
        Assert.Equal(payload, await File.ReadAllBytesAsync(store.PathFor(descriptor)));
    }

    [Fact]
    public async Task NotFoundOnAnUnverifiedEntryExplainsWhy()
    {
        using var temp = new TempDirectory();
        using var installer = new ModelInstaller(
            new LocalModelStore(temp.Path),
            new HttpClient(new StubHandler([]) { Status = HttpStatusCode.NotFound }));

        var exception = await Assert.ThrowsAsync<ModelInstallException>(
            () => installer.InstallAsync(Descriptor(sha256: null), new ModelInstallOptions { AllowUnverified = true }));

        Assert.Contains("marked unverified", exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    // Bare names and honest subpaths, which is what the pyannote entry needs.
    [InlineData("pytorch_model.bin", true)]
    [InlineData("segmentation/pytorch_model.bin", true)]
    [InlineData("plda/xvec_transform.npz", true)]
    // Traversal, in every spelling that reaches a JSON manifest.
    [InlineData("../escape.bin", false)]
    [InlineData("segmentation/../../escape.bin", false)]
    [InlineData("./here.bin", false)]
    [InlineData("a/./b.bin", false)]
    // Separators that are not '/', so one manifest reads the same on every platform and `..\`
    // cannot arrive spelled differently from `../`.
    [InlineData(@"segmentation\pytorch_model.bin", false)]
    [InlineData(@"..\escape.bin", false)]
    // Rooted, absolute and drive-relative.
    [InlineData("/etc/passwd", false)]
    [InlineData("C:/Windows/System32/x.dll", false)]
    [InlineData("C:x.bin", false)]
    // The volume separator on its own: `a:b` names an alternate data stream of `a` on Windows, not
    // a file called `a:b`, and `Path.GetFileName` does not split on ':' so it passes the shape test
    // that catches the others. This is the case the guard grew an explicit check for.
    [InlineData("a:b", false)]
    [InlineData("segmentation/model.bin:stream", false)]
    // Empty segments, which also covers a trailing or doubled separator.
    [InlineData("", false)]
    [InlineData("/", false)]
    [InlineData("segmentation//model.bin", false)]
    [InlineData("segmentation/", false)]
    public void AFileNameIsABareNameOrASafeRelativePath(string candidate, bool expected)
    {
        // **This validation is the only thing between a JSON manifest and an arbitrary file
        // write**, and it was widened from "bare name only" to "relative subpath" on 2026-08-27 so
        // that the pyannote entry could keep its upstream directory layout. It shipped that day
        // with no test of its own — the traversal cases were covered only through the parser, which
        // exercises a fraction of them — which an adversarial review caught.
        Assert.Equal(expected, ModelCatalog.IsSafeRelativeFileName(candidate));
    }

    [Fact]
    public void ASingleFileEntryStillHasToCarryABareName()
    {
        // The widening applies to entries with a `directory` to be beneath. A single-file entry
        // lands in the store root and its name becomes its `StorageName`, so a subpath there would
        // have the store looking for the entry under a name that is not the one it wrote.
        var json = """
        {
          "models": [
            {
              "id": "single-file", "family": "f", "displayName": "d", "quantisation": "q",
              "fileName": "nested/model.gguf", "url": "https://example.invalid/model.gguf",
              "license": "Apache-2.0", "attributionIds": ["cohere-transcribe-2.0"]
            }
          ]
        }
        """;

        var exception = Assert.Throws<InvalidDataException>(() => ModelCatalog.Parse(json));
        Assert.Contains("single-file entry", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheHuggingFaceTokenIsScopedToTheInitialRequestHost()
    {
        // Record the header on each direct request. Both hosts serve the fixture immediately.
        using var temp = new TempDirectory();
        var payload = Encoding.UTF8.GetBytes("weights");
        var handler = new AuthRecordingHandler(payload);

        using var installer = new ModelInstaller(
            new LocalModelStore(temp.Path),
            new HttpClient(handler),
            huggingFaceToken: () => "hf_secret");

        await installer.InstallAsync(Descriptor(
        [
            new ModelFile
            {
                FileName = "elsewhere.bin",
                Url = new Uri("https://example.invalid/elsewhere.bin"),
                Sha256 = Sha256Of(payload),
            },
            new ModelFile
            {
                FileName = "gated.bin",
                Url = new Uri("https://huggingface.co/owner/repo/resolve/main/gated.bin"),
                Sha256 = Sha256Of(payload),
            },
        ], directory: "two-hosts"));

        Assert.Null(handler.AuthorizationFor("https://example.invalid/elsewhere.bin"));
        Assert.Equal("Bearer hf_secret", handler.AuthorizationFor("https://huggingface.co/owner/repo/resolve/main/gated.bin"));

        // A host that merely *starts with* the right characters is somebody else's server, and a
        // prefix check would hand them the token. Asserted separately because it is the mistake
        // this is written to be immune to rather than a variant of the case above.
        Assert.False(ModelInstaller.IsHuggingFace(new Uri("https://huggingface.co.example.invalid/x")));
        Assert.True(ModelInstaller.IsHuggingFace(new Uri("https://cdn-lfs.huggingface.co/x")));
    }

    [Fact]
    public void AnAbsentOrBlankHuggingFaceTokenIsNullRatherThanEmpty()
    {
        // An empty bearer credential is answered with a 401 that reads as "your token is wrong"
        // rather than as "you have not set one", which sends the reader looking in the wrong place.
        var saved = (
            Primary: Environment.GetEnvironmentVariable(HuggingFaceToken.PrimaryVariable),
            Legacy: Environment.GetEnvironmentVariable(HuggingFaceToken.LegacyVariable));
        try
        {
            Environment.SetEnvironmentVariable(HuggingFaceToken.PrimaryVariable, null);
            Environment.SetEnvironmentVariable(HuggingFaceToken.LegacyVariable, null);

            Assert.Null(HuggingFaceToken.Resolve(null));
            Assert.Null(HuggingFaceToken.Resolve("   "));
            Assert.Equal("hf_stored", HuggingFaceToken.Resolve("  hf_stored  "));

            // The environment wins, so a machine already set up for the hub needs nothing pasted —
            // and the legacy name is honoured only when the current one is unset.
            Environment.SetEnvironmentVariable(HuggingFaceToken.LegacyVariable, "hf_legacy");
            Assert.Equal("hf_legacy", HuggingFaceToken.Resolve("hf_stored"));

            Environment.SetEnvironmentVariable(HuggingFaceToken.PrimaryVariable, "hf_current");
            Assert.Equal("hf_current", HuggingFaceToken.Resolve("hf_stored"));
        }
        finally
        {
            Environment.SetEnvironmentVariable(HuggingFaceToken.PrimaryVariable, saved.Primary);
            Environment.SetEnvironmentVariable(HuggingFaceToken.LegacyVariable, saved.Legacy);
        }
    }

    /// <summary>Serves one payload for every URL and remembers what each request authorised with.</summary>
    private sealed class AuthRecordingHandler : HttpMessageHandler
    {
        private readonly byte[] _payload;
        private readonly Dictionary<string, string?> _authorization = new(StringComparer.Ordinal);

        public AuthRecordingHandler(byte[] payload) => _payload = payload;

        public string? AuthorizationFor(string url) => _authorization[url];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            _authorization[request.RequestUri!.ToString()] = request.Headers.Authorization?.ToString();

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(_payload),
            });
        }
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly byte[] _payload;

        public StubHandler(byte[] payload) => _payload = payload;

        public HttpStatusCode Status { get; init; } = HttpStatusCode.OK;

        public int? FailAfterBytes { get; init; }

        public int RequestCount { get; private set; }

        public long LastRangeFrom { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestCount++;

            if (Status != HttpStatusCode.OK)
            {
                return Task.FromResult(new HttpResponseMessage(Status));
            }

            var from = request.Headers.Range?.Ranges.FirstOrDefault()?.From ?? 0;
            LastRangeFrom = from;

            var body = _payload[(int)from..];
            var response = new HttpResponseMessage(from > 0 ? HttpStatusCode.PartialContent : HttpStatusCode.OK)
            {
                Content = FailAfterBytes is { } limit
                    ? new StreamContent(new FailingStream(body, Math.Max(0, limit - (int)from)))
                    : new ByteArrayContent(body),
            };

            if (from > 0)
            {
                response.Content.Headers.ContentRange = new ContentRangeHeaderValue(from, _payload.Length - 1, _payload.Length);
            }

            return Task.FromResult(response);
        }
    }

    /// <summary>Honours ranges and answers a request at or beyond EOF with RFC 9110's 416 shape.</summary>
    private sealed class EndOfFileRangeHandler(byte[] payload) : HttpMessageHandler
    {
        public int RequestCount { get; private set; }

        public List<long> RangeStarts { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestCount++;
            var from = request.Headers.Range?.Ranges.FirstOrDefault()?.From ?? 0;
            RangeStarts.Add(from);

            if (from >= payload.Length)
            {
                var rejected = new HttpResponseMessage(HttpStatusCode.RequestedRangeNotSatisfiable)
                {
                    Content = new ByteArrayContent([]),
                };
                rejected.Content.Headers.ContentRange = new ContentRangeHeaderValue(payload.Length);
                return Task.FromResult(rejected);
            }

            var body = payload[(int)from..];
            var response = new HttpResponseMessage(from > 0 ? HttpStatusCode.PartialContent : HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(body),
            };
            response.Content.Headers.ContentLength = body.Length;
            if (from > 0)
            {
                response.Content.Headers.ContentRange = new ContentRangeHeaderValue(from, payload.Length - 1, payload.Length);
            }

            return Task.FromResult(response);
        }
    }

    private sealed class InlineModelProgress(Action<ModelInstallProgress> report) : IProgress<ModelInstallProgress>
    {
        public void Report(ModelInstallProgress value) => report(value);
    }

    /// <summary>A body that dies partway, the way a dropped connection does.</summary>
    private sealed class FailingStream : Stream
    {
        private readonly byte[] _data;
        private readonly int _limit;
        private int _position;

        public FailingStream(byte[] data, int limit)
        {
            _data = data;
            _limit = limit;
        }

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => _data.Length;

        public override long Position { get => _position; set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_position >= _limit)
            {
                throw new IOException("connection reset");
            }

            var take = Math.Min(Math.Min(count, 512), _limit - _position);
            Array.Copy(_data, _position, buffer, offset, take);
            _position += take;
            return take;
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
