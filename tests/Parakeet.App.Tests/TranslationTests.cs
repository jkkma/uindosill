using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Parakeet.App.Services;
using Parakeet.App.ViewModels;
using Parakeet.App.Views;
using Parakeet.Core.Jobs;
using Parakeet.Core.Models;
using Parakeet.Core.Transcription;
using Parakeet.Core.Translation;
using static Parakeet.App.Tests.AppAudioFixtures;

namespace Parakeet.App.Tests;

/// <summary>
/// The window's half of translating into English: the opt-in, and the pane switcher that shows the
/// result beside the transcript rather than instead of it.
/// </summary>
public class TranslationTests
{
    private static (TranscribeViewModel ViewModel, string Directory) Create()
    {
        var (_, viewModel, directory) = TranscribeTestFixture.Create("uindosill-tr", static () => new FakeEngineProvider());
        return (viewModel, directory);
    }

    /// <summary>
    /// Only <c>txt</c>, so a test that is about the opt-in is not also about six formatters.
    /// </summary>
    private static void SelectPlainTextOnly(TranscribeViewModel viewModel)
    {
        foreach (var format in viewModel.Formats)
        {
            format.IsSelected = format.Id == "txt";
        }
    }

    [Fact]
    public void TheChipMapIsBuiltOnceFromTheSpokenDocumentSoBothPanesAgree()
    {
        // A speaker whose first segment came back empty from the translator took a later chip in
        // the English pane until 2026-08-22, because each pane walked its own non-empty segments
        // and built its own map. One map, from the spoken document, over every segment.
        var spoken = new TranscriptDocument
        {
            Segments =
            [
                new TranscriptSegment { Start = TimeSpan.Zero, End = TimeSpan.FromSeconds(1), Text = "hola", Speaker = "A" },
                new TranscriptSegment { Start = TimeSpan.FromSeconds(1), End = TimeSpan.FromSeconds(2), Text = "buenas", Speaker = "B" },
                new TranscriptSegment { Start = TimeSpan.FromSeconds(2), End = TimeSpan.FromSeconds(3), Text = "gracias", Speaker = "A" },
            ],
        };
        var translated = spoken with
        {
            TranslatedTo = "en",
            Segments =
            [
                spoken.Segments[0] with { Text = string.Empty },
                spoken.Segments[1] with { Text = "good day" },
                spoken.Segments[2] with { Text = "thanks" },
            ],
        };

        var job = new JobViewModel("/tmp/a.wav");
        job.Complete(
            new JobResult { Job = new TranscriptionJob { InputPath = "/tmp/a.wav" }, State = JobState.Completed, Document = translated },
            source: spoken);

        var spokenChips = job.Lines.DistinctBy(l => l.Speaker).ToDictionary(l => l.Speaker!, l => l.Chip);
        var englishChips = job.TranslatedLines.DistinctBy(l => l.Speaker).ToDictionary(l => l.Speaker!, l => l.Chip);

        Assert.Equal(0, spokenChips["A"]);
        Assert.Equal(1, spokenChips["B"]);
        Assert.Equal(spokenChips["A"], englishChips["A"]);
        Assert.Equal(spokenChips["B"], englishChips["B"]);
    }

    [Fact]
    public void TheRowNamesTheBackendBehindEachPassSeparately()
    {
        // Neither pass said which backend produced it. DescribeBackend speaks only for CUDA and
        // DirectML, and DescribeTranslator only when parity has a finding or auto fell back — so a
        // run on the provider that agrees, which is the ordinary case, reported nothing. The two
        // lines are separate because the two passes are: either runs without the other.
        var spoken = new TranscriptDocument
        {
            Segments = [new TranscriptSegment { Start = TimeSpan.Zero, End = TimeSpan.FromSeconds(1), Text = "hola", Speaker = "A" }],
            SpeakerModelId = "pyannote-speaker-diarization-community-1",
            SpeakerBackend = ComputeBackend.WebGpu,
        };

        var translated = spoken with
        {
            TranslatedTo = "en",
            Segments = [spoken.Segments[0] with { Text = "hello" }],
            TranslationModelId = "opus-mt-tc-bible-big-mul-en-fp32",
            TranslationBackend = ComputeBackend.Cpu,
        };

        var job = new JobViewModel("/tmp/a.wav");
        job.Complete(
            new JobResult { Job = new TranscriptionJob { InputPath = "/tmp/a.wav" }, State = JobState.Completed, Document = translated },
            source: spoken);

        Assert.Equal("Speakers: pyannote-speaker-diarization-community-1 on webgpu", job.SpeakerProvenance);
        Assert.Equal("English: opus-mt-tc-bible-big-mul-en-fp32 on cpu", job.TranslationProvenance);

        // Running the file again clears both, so a row cannot describe a run that is no longer
        // happening — the rule Reset already held for the transcript and the outputs.
        job.Reset();

        Assert.Null(job.SpeakerProvenance);
        Assert.Null(job.TranslationProvenance);
    }

    [Fact]
    public void APassThatDidNotRunClaimsNoBackend()
    {
        // A transcription-only run: no labels, no English, so neither line is drawn. Absent rather
        // than "none", which would be a row reporting on work nobody asked for.
        var document = new TranscriptDocument
        {
            Segments = [new TranscriptSegment { Start = TimeSpan.Zero, End = TimeSpan.FromSeconds(1), Text = "hello" }],
        };

        var job = new JobViewModel("/tmp/a.wav");
        job.Complete(new JobResult
        {
            Job = new TranscriptionJob { InputPath = "/tmp/a.wav" },
            State = JobState.Completed,
            Document = document,
        });

        Assert.Null(job.SpeakerProvenance);
        Assert.Null(job.TranslationProvenance);
    }

    [Fact]
    public async Task TheSpokenLanguageReachesTheSavedTranscript()
    {
        var (viewModel, directory) = Create();
        Assert.Null(viewModel.SpokenLanguage.Code);
        viewModel.SpokenLanguage = TranscribeViewModel.SpokenLanguages.Single(choice => choice.Code == "ja");
        viewModel.AddFiles([WriteSpeechWav(directory, "speech.wav")]);
        foreach (var format in viewModel.Formats)
        {
            format.IsSelected = format.Id == "json";
        }

        await viewModel.StartCommand.ExecuteAsync(null);

        Assert.Equal(JobState.Completed, viewModel.Jobs[0].State);
        viewModel.SelectedJob = viewModel.Jobs[0];
        await viewModel.ExportFilesCommand.ExecuteAsync(null);
        using var json = System.Text.Json.JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(directory, "speech.json")));
        Assert.Equal("ja", json.RootElement.GetProperty("language").GetString());
    }

    [Fact]
    public async Task TheEnglishOptInIsOffByDefaultAndProducesATranslationBesideTheTranscript()
    {
        var (viewModel, directory) = Create();
        Assert.False(viewModel.TranslateToEnglish);
        Assert.True(viewModel.CanTranslate);      // the fake provider has a translator
        Assert.Null(viewModel.TranslationHint);

        viewModel.AddFiles([WriteSpeechWav(directory, "a.wav")]);
        SelectPlainTextOnly(viewModel);

        // Off: one transcript, nothing to switch to.
        await viewModel.StartCommand.ExecuteAsync(null);
        Assert.Equal(JobState.Completed, viewModel.Jobs[0].State);
        Assert.False(viewModel.Jobs[0].HasTranslation);
        Assert.False(viewModel.CanShowTranslation);

        // On, through 'Run again': the row is finished, and turning an opt-in on and asking for the
        // same file back is exactly what that button is for.
        viewModel.TranslateToEnglish = true;
        await viewModel.RunAgainCommand.ExecuteAsync(null);

        var job = viewModel.Jobs[0];
        Assert.Equal(JobState.Completed, job.State);

        // Beside, not instead of. The canned translator marks its output visibly, so the two panes
        // are told apart by more than their position.
        Assert.True(job.HasTranslation);
        Assert.DoesNotContain("[en]", job.Transcript, StringComparison.Ordinal);
        Assert.Contains("[en]", job.TranslatedTranscript, StringComparison.Ordinal);
        Assert.NotEmpty(job.Lines);
        Assert.Equal(job.Lines.Count, job.TranslatedLines.Count);
    }

    [Fact]
    public async Task ATranslatedExportWritesTheEnglishBesideTheSpokenFilesNeverOverThem()
    {
        // Plain-text exports put the English document beside the spoken one under the .en infix.
        var (viewModel, directory) = Create();
        viewModel.AddFiles([WriteSpeechWav(directory, "a.wav")]);
        SelectPlainTextOnly(viewModel);

        await viewModel.StartCommand.ExecuteAsync(null);
        viewModel.SelectedJob = viewModel.Jobs[0];
        await viewModel.ExportFilesCommand.ExecuteAsync(null);
        var plain = Path.Combine(directory, "a.txt");
        Assert.True(File.Exists(plain));
        var beforeTranslating = await File.ReadAllTextAsync(plain);

        viewModel.TranslateToEnglish = true;
        await viewModel.RunAgainCommand.ExecuteAsync(null);
        await viewModel.ExportFilesCommand.ExecuteAsync(null);

        var english = Path.Combine(directory, "a.en.txt");
        Assert.True(File.Exists(english), "the translated export wrote no .en file");
        Assert.Contains("[en]", await File.ReadAllTextAsync(english), StringComparison.Ordinal);

        // Untouched, rather than overwritten with English under its old name.
        Assert.Equal(beforeTranslating, await File.ReadAllTextAsync(plain));
        Assert.DoesNotContain("[en]", await File.ReadAllTextAsync(plain), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ModelTranslationSkipsWordTimedEnglishButWritesOtherSelectedFormats(bool includeText)
    {
        // Translation carries no word timings: the English words are not the words that were
        // spoken and nothing aligns them. An English file written anyway would highlight the
        // wrong word at every moment and look entirely correct doing it, so the export writes the
        // word-timed file for the spoken transcript only and says so.
        var (viewModel, directory) = Create();
        viewModel.AddFiles([WriteSpeechWav(directory, "a.wav")]);

        foreach (var format in viewModel.Formats)
        {
            format.IsSelected = format.Id == "vtt-words" || (includeText && format.Id == "txt");
        }

        viewModel.SpokenLanguage = new("es");
        viewModel.TranslateToEnglish = true;
        await viewModel.StartCommand.ExecuteAsync(null);
        Assert.Equal(JobState.Completed, viewModel.Jobs[0].State);

        viewModel.SelectedJob = viewModel.Jobs[0];
        await viewModel.ExportFilesCommand.ExecuteAsync(null);

        Assert.True(File.Exists(Path.Combine(directory, "a.words.vtt")));
        Assert.False(File.Exists(Path.Combine(directory, "a.en.words.vtt")));
        Assert.Equal(includeText, File.Exists(Path.Combine(directory, "a.en.txt")));
        Assert.Contains("word timings", viewModel.ExportNotice, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WordTimedEnglishPassThroughRequiresAlignedSourceTimes(bool timed)
    {
        var (_, viewModel, directory) = TranscribeTestFixture.Create("uindosill-tr",
            () => new FakeEngineProvider(new FakeEngineOptions { EmitWordTimestamps = timed }));
        viewModel.AddFiles([WriteSpeechWav(directory, "a.wav")]);
        foreach (var format in viewModel.Formats)
        {
            format.IsSelected = format.Id == "vtt-words";
        }

        viewModel.SpokenLanguage = new("en");
        viewModel.TranslateToEnglish = true;
        await viewModel.StartCommand.ExecuteAsync(null);
        var job = Assert.Single(viewModel.Jobs);
        Assert.Equal(JobState.Completed, job.State);
        Assert.True(job.HasTranslation);

        viewModel.SelectedJob = job;
        await viewModel.ExportFilesCommand.ExecuteAsync(null);

        var spokenPath = Path.Combine(directory, "a.words.vtt");
        var englishPath = Path.Combine(directory, "a.en.words.vtt");
        Assert.True(File.Exists(spokenPath));
        Assert.Equal(timed, File.Exists(englishPath));
        if (timed)
        {
            var spoken = await File.ReadAllLinesAsync(spokenPath);
            var english = await File.ReadAllLinesAsync(englishPath);
            Assert.Contains(english, line => line.Contains("<00:", StringComparison.Ordinal));
            Assert.Equal(spoken.Where(line => line.Length != 0),
                english.Where(line => line.Length != 0 && !line.StartsWith("NOTE ", StringComparison.Ordinal)));
        }
        else
        {
            Assert.Contains("no aligned word timings", viewModel.ExportNotice, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task TheSwitcherAppearsOnlyForARowThatHasEnglishAndNeverStrandsAnybodyOnAnEmptyPane()
    {
        var (viewModel, directory) = Create();
        SelectPlainTextOnly(viewModel);

        // One translated file, then a second that is not: the queue holds both kinds at once.
        viewModel.AddFiles([WriteSpeechWav(directory, "a.wav")]);
        viewModel.TranslateToEnglish = true;
        await viewModel.StartCommand.ExecuteAsync(null);

        viewModel.AddFiles([WriteSpeechWav(directory, "b.wav")]);
        viewModel.TranslateToEnglish = false;
        await viewModel.StartCommand.ExecuteAsync(null);

        var translated = viewModel.Jobs.First(j => j.FileName == "a.wav");
        var plain = viewModel.Jobs.First(j => j.FileName == "b.wav");

        viewModel.SelectedJob = translated;
        Assert.True(viewModel.CanShowTranslation);

        viewModel.TranscriptPane = 1;
        Assert.Same(translated.TranslatedLines, viewModel.VisibleLines);

        // The pane a person chose is theirs to keep, so the index is not reset on the way past a
        // row that cannot honour it — what changes is that the switcher is not drawn and the lines
        // fall back to what was spoken. Without the fallback this reads as a transcript that came
        // back blank.
        viewModel.SelectedJob = plain;
        Assert.False(viewModel.CanShowTranslation);
        Assert.Equal(1, viewModel.TranscriptPane);
        Assert.Same(plain.Lines, viewModel.VisibleLines);

        viewModel.SelectedJob = translated;
        Assert.True(viewModel.CanShowTranslation);
        Assert.Same(translated.TranslatedLines, viewModel.VisibleLines);
    }

    [Fact]
    public async Task ARowThatFinishesWhileItIsSelectedGetsItsSwitcherWithoutBeingClickedAway()
    {
        // Selecting a different row notifies through SelectedJob; a row that finishes while it is
        // already selected does not, and the switcher would stay hidden on the transcript that had
        // just been translated until the user clicked another file and back.
        var (viewModel, directory) = Create();
        viewModel.AddFiles([WriteSpeechWav(directory, "a.wav")]);
        SelectPlainTextOnly(viewModel);
        viewModel.TranslateToEnglish = true;

        var notified = new List<string?>();
        viewModel.PropertyChanged += (_, e) => notified.Add(e.PropertyName);

        await viewModel.StartCommand.ExecuteAsync(null);

        Assert.True(viewModel.CanShowTranslation);
        Assert.Contains(nameof(TranscribeViewModel.CanShowTranslation), notified);
        Assert.Contains(nameof(TranscribeViewModel.VisibleLines), notified);
    }

    [Fact]
    public async Task KnownEnglishIsAvailableWithoutPythonAndKeepsBothPanesIdentical()
    {
        var provider = new EngineProvider(new LocalModelStore(TestTemp.NewDirectory("uindosill-tr")), () => false);
        var viewModel = new TranscribeViewModel(provider, () => new EngineSelection());
        viewModel.SpokenLanguage = new("en");
        Assert.True(viewModel.CanTranslate);
        Assert.Null(viewModel.TranslationHint);

        var model = ModelCatalog.Default.Recommended! with { Languages = ["en"] };
        await using var translator = Assert.IsType<EnglishPassThroughTranslator>(provider.CreateTranslator(model));

        var (testViewModel, directory) = Create();
        testViewModel.SpokenLanguage = new("en");
        testViewModel.TranslateToEnglish = true;
        testViewModel.AddFiles([WriteSpeechWav(directory, "speech.wav")]);
        SelectPlainTextOnly(testViewModel);

        await testViewModel.StartCommand.ExecuteAsync(null);

        var job = Assert.Single(testViewModel.Jobs);
        Assert.Equal(JobState.Completed, job.State);
        Assert.True(job.HasTranslation);
        Assert.Equal(job.Lines.Select(line => line.Text), job.TranslatedLines.Select(line => line.Text));
        Assert.Null(job.TranslationProvenance);
    }

    [Fact]
    public void WithoutTheTranslationModelTheOptInIsDisabledWithAReasonAUserCanActOn()
    {
        var viewModel = new TranscribeViewModel(
            new EngineProvider(new LocalModelStore(TestTemp.NewDirectory("uindosill-tr")), () => true),
            () => new EngineSelection());

        Assert.False(viewModel.CanTranslate);
        Assert.Contains("spoken language", viewModel.TranslationHint, StringComparison.Ordinal);
        viewModel.SpokenLanguage = new("es");
        Assert.Contains("Download", viewModel.TranslationHint, StringComparison.Ordinal);
        Assert.Contains("Models", viewModel.TranslationHint, StringComparison.Ordinal);
    }

    [Fact]
    public void APartialCheckpointIsNotAnInstalledOneAndTheOptInStaysOff()
    {
        // Nine files, all or nothing. A set missing its tokenizer loads until it does not, so the
        // question is asked of the whole entry rather than of whichever file arrived first.
        var directory = TestTemp.NewDirectory("uindosill-tr");
        var store = new LocalModelStore(directory);
        var model = ModelCatalog.Default.TranslationModels.Single(m => m.Id == "opus-mt-tc-bible-big-mul-en-fp32");

        var target = Path.GetDirectoryName(store.PathFor(model, model.Files[0]))!;
        Directory.CreateDirectory(target);

        foreach (var file in model.Files.Take(model.Files.Count - 1))
        {
            File.WriteAllText(store.PathFor(model, file), "not really a checkpoint");
        }

        var partial = new TranscribeViewModel(new EngineProvider(store, () => true), () => new EngineSelection());
        partial.SpokenLanguage = new("de");
        Assert.False(partial.CanTranslate);

        File.WriteAllText(store.PathFor(model, model.Files[^1]), "not really a checkpoint");

        var complete = new TranscribeViewModel(new EngineProvider(store, () => true), () => new EngineSelection());
        complete.SpokenLanguage = new("de");
        Assert.True(complete.CanTranslate);
        Assert.Null(complete.TranslationHint);
        complete.TranslateToEnglish = true;
        complete.SpokenLanguage = new("ja");
        Assert.False(complete.TranslateToEnglish);
        Assert.Contains("Japanese", complete.TranslationHint, StringComparison.Ordinal);
        complete.SpokenLanguage = new("ko");
        Assert.Contains("unavailable", complete.TranslationHint, StringComparison.Ordinal);
    }

    [Fact]
    public void RemovingTheTranslatorTurnsTheOptInOffRatherThanLeavingItTicked()
    {
        // A ticked box with nothing behind it would write the source transcript into files named
        // .en and report it as "Finished" — the silent failure the command line refuses.
        var directory = TestTemp.NewDirectory("uindosill-tr");
        var store = new LocalModelStore(directory);
        var model = ModelCatalog.Default.TranslationModels.Single(m => m.Id == "opus-mt-tc-bible-big-mul-en-fp32");

        Directory.CreateDirectory(Path.GetDirectoryName(store.PathFor(model, model.Files[0]))!);
        foreach (var file in model.Files)
        {
            File.WriteAllText(store.PathFor(model, file), "not really a checkpoint");
        }

        var viewModel = new TranscribeViewModel(new EngineProvider(store, () => true), () => new EngineSelection());
        viewModel.SpokenLanguage = new("de");
        viewModel.TranslateToEnglish = true;
        Assert.True(viewModel.CanTranslate);

        File.Delete(store.PathFor(model, model.Files[0]));
        viewModel.RefreshTranslationAvailability();

        Assert.False(viewModel.CanTranslate);
        Assert.False(viewModel.TranslateToEnglish);
        Assert.NotNull(viewModel.TranslationHint);
    }

    [AvaloniaFact]
    public void TheModelsTabTellsTheTranscribeTabWhenTheTranslatorArrives()
    {
        // The two tabs are siblings that do not know about each other, and each opt-in is wired to
        // its own model: one call for both would light a checkbox whose model is still missing.
        var directory = TestTemp.NewDirectory("uindosill-tr");
        var store = new LocalModelStore(directory);
        var main = new MainWindowViewModel(new FakeEngineProvider(), store, ModelCatalog.Default, player: new FakeMediaPlayer());
        var translator = Assert.Single(
            main.Models.Models, m => m.Descriptor.Id == "opus-mt-tc-bible-big-mul-en-fp32");

        var translation = 0;
        var speakers = 0;
        main.Transcribe.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(TranscribeViewModel.CanTranslate))
            {
                translation++;
            }

            if (e.PropertyName == nameof(TranscribeViewModel.CanLabelSpeakers))
            {
                speakers++;
            }
        };

        translator.IsInstalled = true;

        Assert.True(translation > 0, "the Transcribe tab was never told the translator arrived");
        Assert.Equal(0, speakers);
    }


    /// <summary>
    /// The opt-in, back on the Transcribe tab since later on 2026-08-23.
    /// </summary>
    /// <remarks>
    /// Two tests rather than one, and still split even though the checkbox and the pane switcher
    /// are on the same page again: this one is about the box writing through, the next about the
    /// switcher earning its visibility, and a combined test that failed would leave the reader
    /// working out which of the two claims fell over.
    /// </remarks>
    [AvaloniaFact]
    public void TheTranscribeTabCarriesTheEnglishOptIn()
    {
        var directory = TestTemp.NewDirectory("uindosill-tr");
        var main = new MainWindowViewModel(new FakeEngineProvider(), new LocalModelStore(directory), ModelCatalog.Default, player: new FakeMediaPlayer());
        main.SelectedTab = 0;

        var window = new MainWindow { DataContext = main };
        window.Show();
        window.UpdateLayout();

        // Bound to something, rather than a control the view never reads: this window has shipped
        // one of those before.
        var optIn = Assert.Single(window.GetVisualDescendants().OfType<CheckBox>(),
            control => control.Name == "TranslateToEnglish");
        Assert.True(optIn.IsEffectivelyVisible);
        Assert.False(optIn.IsChecked);
        Assert.True(optIn.IsEnabled);   // the fake provider has a translator

        main.Transcribe.TranslateToEnglish = true;
        window.UpdateLayout();
        Assert.True(optIn.IsChecked);
        optIn.IsChecked = false;
        Assert.False(main.Transcribe.TranslateToEnglish);
        window.Close();
    }

    /// <inheritdoc cref="TheTranscribeTabCarriesTheEnglishOptIn" />
    [AvaloniaFact]
    public void TheSwitcherIsHiddenUntilThereIsEnglish()
    {
        var directory = TestTemp.NewDirectory("uindosill-tr");
        var main = new MainWindowViewModel(new FakeEngineProvider(), new LocalModelStore(directory), ModelCatalog.Default, player: new FakeMediaPlayer());
        var window = new MainWindow { DataContext = main };
        window.Show();
        window.UpdateLayout();

        main.Transcribe.TranslateToEnglish = true;
        window.UpdateLayout();

        // No row has English yet, so there is nothing to switch between.
        var switcher = window.FindControl<Border>("TranscriptPaneSwitcher");
        Assert.NotNull(switcher);
        Assert.False(switcher!.IsVisible);
    }

    [AvaloniaFact]
    public async Task TheSwitcherIsDrawnOnceARowHasEnglishAndItsPillsChangeThePane()
    {
        var directory = TestTemp.NewDirectory("uindosill-tr");
        var main = new MainWindowViewModel(new FakeEngineProvider(), new LocalModelStore(directory), ModelCatalog.Default, player: new FakeMediaPlayer());
        main.Transcribe.OutputDirectory = directory;
        await main.Session.LoadAsync(new EngineSelection { Model = main.Models.SelectedDescriptor });

        var window = new MainWindow { DataContext = main };
        window.Show();

        main.Transcribe.AddFiles([WriteSpeechWav(directory, "a.wav")]);
        SelectPlainTextOnly(main.Transcribe);
        main.Transcribe.TranslateToEnglish = true;
        await main.Transcribe.StartCommand.ExecuteAsync(null);
        window.UpdateLayout();

        var switcher = window.FindControl<Border>("TranscriptPaneSwitcher");
        Assert.NotNull(switcher);
        Assert.True(switcher!.IsVisible, "a translated row was not given a switcher");

        var english = window.FindControl<RadioButton>("PaneEnglish");
        Assert.NotNull(english);
        Assert.False(english!.IsChecked);

        // Through the control rather than the property, because what is under test is the binding.
        english.IsChecked = true;
        window.UpdateLayout();

        Assert.Equal(1, main.Transcribe.TranscriptPane);
        Assert.Same(main.Transcribe.SelectedJob!.TranslatedLines, main.Transcribe.VisibleLines);
    }
}
