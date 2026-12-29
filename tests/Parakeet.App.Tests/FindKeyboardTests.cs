using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Parakeet.App.Services;
using Parakeet.App.ViewModels;
using Parakeet.App.Views;

namespace Parakeet.App.Tests;

/// <summary>
/// The find bar's keyboard: Ctrl+F, F3, Shift+F3 and Escape through the real window, its focus
/// manager and Avalonia's routed input pipeline.
/// </summary>
/// <remarks>
/// The view model's half is pinned in <see cref="AskSearchTests"/>; this file exercises the seam
/// a view-model test cannot see — which control has the keyboard, where the key press is routed,
/// which page and state the shortcuts belong to, and that searching leaves the transport alone.
/// </remarks>
public class FindKeyboardTests
{
    [AvaloniaFact]
    public void CtrlFFocusesTheFindBoxAndSelectsTheQuery()
    {
        var (window, viewModel, player) = Open();
        var box = Box(window);
        var cue = Cue(window, 0);
        player.Seek(TimeSpan.FromSeconds(9));
        player.Play();

        // With nothing in the box yet, the shortcut still lands the keyboard there rather than
        // doing nothing because there is no selection to make.
        Assert.True(cue.Focus());
        window.KeyPress(Key.F, RawInputModifiers.Control, PhysicalKey.F, null);
        Settle(window);

        Assert.True(box.IsFocused);
        Assert.False(cue.IsFocused);
        Assert.True(string.IsNullOrEmpty(box.Text));
        Assert.Equal(0, box.SelectionStart);
        Assert.Equal(0, box.SelectionEnd);
        Assert.Equal(TimeSpan.FromSeconds(9), player.Position);
        Assert.True(player.IsPlaying);

        // With a query in it, the shortcut moves the keyboard from wherever the reader was and
        // selects the whole query, so typing replaces it rather than appending to it.
        viewModel.Ask.SearchTerm = "tokon";
        Settle(window);
        Assert.Equal("tokon", box.Text);
        Assert.Equal("1 of 2", Summary(window).Text);

        Assert.True(cue.Focus());
        Assert.True(cue.IsFocused);

        window.KeyPress(Key.F, RawInputModifiers.Control, PhysicalKey.F, null);
        Settle(window);

        Assert.True(box.IsFocused);
        Assert.False(cue.IsFocused);
        Assert.Equal(0, box.SelectionStart);
        Assert.Equal("tokon".Length, box.SelectionEnd);
        Assert.Equal("tokon", box.SelectedText);

        // Landing in the box neither re-runs the search nor steps it: the hit the reader was
        // standing on is still the hit they are on.
        Assert.Equal("1 of 2", Summary(window).Text);

        // And from the box itself — with the selection collapsed — the same shortcut selects the
        // query again rather than letting the key disappear into the text box.
        box.SelectionStart = 0;
        box.SelectionEnd = 0;
        Assert.True(string.IsNullOrEmpty(box.SelectedText));

        window.KeyPress(Key.F, RawInputModifiers.Control, PhysicalKey.F, null);
        Settle(window);

        Assert.True(box.IsFocused);
        Assert.Equal("tokon", box.SelectedText);
        Assert.Equal(TimeSpan.FromSeconds(9), player.Position);
        Assert.True(player.IsPlaying);
    }

    [AvaloniaFact]
    public void F3AndShiftF3StepThroughMatchesWithoutMovingFocusOrSeeking()
    {
        var (window, viewModel, player) = Open();
        var box = Box(window);
        var summary = Summary(window);
        var cue = Cue(window, 0);

        viewModel.Ask.SearchTerm = "tokon";
        Settle(window);
        Assert.Equal("1 of 2", summary.Text);

        // Park the clock somewhere an accidental seek or play would show up immediately.
        player.Seek(TimeSpan.FromSeconds(14));
        var parked = player.Position;
        Assert.Equal(TimeSpan.FromSeconds(14), parked);

        // From the transcript, where the reader is looking, with the keyboard on a cue.
        Assert.True(cue.Focus());
        Assert.True(cue.IsFocused);

        window.KeyPress(Key.F3, RawInputModifiers.None, PhysicalKey.F3, null);
        Settle(window);

        Assert.Same(viewModel.Ask.Lines![2], viewModel.Ask.CurrentMatch);
        Assert.Equal("2 of 2", summary.Text);
        Assert.Equal(2, viewModel.Ask.CurrentMatchLineIndex);
        Assert.True(cue.IsFocused);
        Assert.False(box.IsFocused);
        Assert.Equal(parked, player.Position);
        Assert.False(player.IsPlaying);

        // F3 wraps from the last hit back to the first.
        window.KeyPress(Key.F3, RawInputModifiers.None, PhysicalKey.F3, null);
        Settle(window);

        Assert.Same(viewModel.Ask.Lines[0], viewModel.Ask.CurrentMatch);
        Assert.Equal("1 of 2", summary.Text);
        Assert.Equal(0, viewModel.Ask.CurrentMatchLineIndex);
        Assert.Equal(parked, player.Position);
        Assert.False(player.IsPlaying);

        // Shift+F3 goes back and wraps the other way, from the first hit to the last.
        window.KeyPress(Key.F3, RawInputModifiers.Shift, PhysicalKey.F3, null);
        Settle(window);

        Assert.Same(viewModel.Ask.Lines[2], viewModel.Ask.CurrentMatch);
        Assert.Equal("2 of 2", summary.Text);
        Assert.True(cue.IsFocused);
        Assert.Equal(parked, player.Position);
        Assert.False(player.IsPlaying);

        // From the find box too, and it leaves the keyboard where it found it.
        Assert.True(box.Focus());
        window.KeyPress(Key.F3, RawInputModifiers.None, PhysicalKey.F3, null);
        Settle(window);

        Assert.Same(viewModel.Ask.Lines[0], viewModel.Ask.CurrentMatch);
        Assert.Equal("1 of 2", summary.Text);
        Assert.True(box.IsFocused);
        Assert.Equal(parked, player.Position);
        Assert.False(player.IsPlaying);
    }

    [AvaloniaFact]
    public void EscapeClearsANonEmptyQueryWhileTheFindBoxHasFocus()
    {
        var (window, viewModel, player) = Open();
        var box = Box(window);
        var summary = Summary(window);

        viewModel.Ask.SearchTerm = "tokon";
        Settle(window);
        player.Seek(TimeSpan.FromSeconds(14));
        player.Play();

        Assert.True(box.Focus());
        Assert.Equal("1 of 2", summary.Text);

        window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
        Settle(window);

        Assert.Equal(string.Empty, viewModel.Ask.SearchTerm);
        Assert.Equal(string.Empty, box.Text);
        Assert.False(viewModel.Ask.HasSearchTerm);
        Assert.True(string.IsNullOrEmpty(summary.Text));
        Assert.Null(viewModel.Ask.CurrentMatch);
        Assert.Equal(-1, viewModel.Ask.CurrentMatchLineIndex);
        Assert.All(viewModel.Ask.Lines!, line =>
        {
            Assert.Null(line.SearchTerm);
            Assert.False(line.IsCurrentMatch);
        });
        Assert.True(box.IsFocused);
        Assert.Equal(TimeSpan.FromSeconds(14), player.Position);
        Assert.True(player.IsPlaying);

        // A query made only of whitespace is raw-nonempty: no line carries it, so there is no
        // match to step to, but Escape still clears what was typed.
        viewModel.Ask.SearchTerm = "  \t ";
        Settle(window);
        Assert.True(viewModel.Ask.HasSearchTerm);
        Assert.Equal("  \t ", box.Text);
        Assert.True(string.IsNullOrEmpty(summary.Text));

        window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
        Settle(window);

        Assert.False(viewModel.Ask.HasSearchTerm);
        Assert.Equal(string.Empty, viewModel.Ask.SearchTerm);
        Assert.Equal(string.Empty, box.Text);
        Assert.True(box.IsFocused);

        // With nothing to clear, Escape is nothing: it does not move the keyboard or steal the
        // key from anything else.
        var bubbledEscapes = ObserveUnhandledEscapes(window);
        window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
        Settle(window);
        Assert.Equal(1, bubbledEscapes());
        Assert.True(box.IsFocused);
        Assert.Equal(string.Empty, box.Text);

        // A query arriving the way typing delivers it — through the control's own Text — is
        // cleared the same way.
        box.Text = "report";
        Assert.True(viewModel.Ask.HasSearchTerm);
        Assert.Equal(1, viewModel.Ask.MatchCount);

        window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
        Settle(window);

        Assert.False(viewModel.Ask.HasSearchTerm);
        Assert.Equal(string.Empty, box.Text);
        Assert.True(box.IsFocused);
    }

    [AvaloniaFact]
    public void EscapeOutsideTheFindBoxLeavesTheQueryAlone()
    {
        // The chat panel is enabled here so its entry is focusable: Escape already means "stop
        // the ask under way" there, and the find shortcut must not take that key away from it.
        var (window, viewModel, _) = Open(withChat: true);
        var box = Box(window);
        var cue = Cue(window, 0);

        viewModel.Ask.SearchTerm = "tokon";
        Settle(window);
        Assert.Equal("1 of 2", Summary(window).Text);

        // From the transcript.
        Assert.True(cue.Focus());
        window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
        Settle(window);

        Assert.Equal("tokon", viewModel.Ask.SearchTerm);
        Assert.Equal("tokon", box.Text);
        Assert.Equal("1 of 2", Summary(window).Text);
        Assert.True(cue.IsFocused);
        Assert.False(box.IsFocused);

        // From the transport.
        var strip = window.FindControl<Border>("SeekStrip");
        Assert.NotNull(strip);
        Assert.True(strip!.Focus());

        var bubbledEscapes = ObserveUnhandledEscapes(window);
        window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
        Settle(window);
        Assert.Equal(1, bubbledEscapes());

        Assert.Equal("tokon", viewModel.Ask.SearchTerm);
        Assert.Equal("tokon", box.Text);
        Assert.True(strip.IsFocused);
        Assert.False(box.IsFocused);

        // And from the chat entry, which keeps its own Escape handler.
        var input = window.FindControl<TextBox>("AskInput");
        Assert.NotNull(input);
        Assert.True(input!.Focus());

        window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
        Settle(window);
        Assert.Equal(2, bubbledEscapes());

        Assert.Equal("tokon", viewModel.Ask.SearchTerm);
        Assert.Equal("tokon", box.Text);
        Assert.True(input.IsFocused);
        Assert.False(box.IsFocused);
    }

    [AvaloniaFact]
    public void FindShortcutsDoNothingOnAnotherTab()
    {
        var (window, viewModel, player) = Open();
        var box = Box(window);
        var summary = Summary(window);

        viewModel.Ask.SearchTerm = "tokon";
        Settle(window);
        viewModel.Ask.NextMatchCommand.Execute(null);
        Settle(window);
        Assert.Equal("2 of 2", summary.Text);

        var browse = window.FindControl<Button>("BrowseFiles");
        Assert.NotNull(browse);

        // Leave Ask for Transcribe — a different page that shares the window and its focus.
        viewModel.SelectedTab = 0;
        Settle(window);
        Assert.True(browse!.Focus());
        Assert.True(browse.IsFocused);

        window.KeyPress(Key.F, RawInputModifiers.Control, PhysicalKey.F, null);
        window.KeyPress(Key.F3, RawInputModifiers.None, PhysicalKey.F3, null);
        Assert.Equal("2 of 2", viewModel.Ask.SearchSummary);
        window.KeyPress(Key.F3, RawInputModifiers.Shift, PhysicalKey.F3, null);
        Assert.Equal("2 of 2", viewModel.Ask.SearchSummary);
        window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
        Settle(window);

        Assert.True(browse.IsFocused);
        Assert.False(box.IsFocused);
        Assert.Equal("tokon", viewModel.Ask.SearchTerm);
        Assert.Equal("2 of 2", viewModel.Ask.SearchSummary);
        Assert.Same(viewModel.Ask.Lines![2], viewModel.Ask.CurrentMatch);
        Assert.Equal(TimeSpan.Zero, player.Position);
        Assert.False(player.IsPlaying);
    }

    private static Func<int> ObserveUnhandledEscapes(MainWindow window)
    {
        var count = 0;
        window.AddHandler(InputElement.KeyDownEvent, (_, args) =>
        {
            if (args.Key == Key.Escape)
            {
                count++;
            }
        }, RoutingStrategies.Bubble);
        return () => count;
    }

    [AvaloniaFact]
    public void FindShortcutsDoNothingWithoutATranscript()
    {
        var (window, viewModel, _) = Open(new JobViewModel("/tmp/no-transcript.wav"));
        var box = Box(window);
        var toggle = window.FindControl<ToggleButton>("RecordingsToggle");
        Assert.NotNull(toggle);

        Assert.False(viewModel.Ask.HasTranscript);
        Assert.False(box.IsEffectivelyEnabled);

        Assert.True(toggle!.Focus());
        Assert.True(toggle.IsFocused);

        window.KeyPress(Key.F, RawInputModifiers.Control, PhysicalKey.F, null);
        window.KeyPress(Key.F3, RawInputModifiers.None, PhysicalKey.F3, null);
        window.KeyPress(Key.F3, RawInputModifiers.Shift, PhysicalKey.F3, null);
        Settle(window);

        Assert.True(toggle.IsFocused);
        Assert.False(box.IsFocused);
        Assert.Null(viewModel.Ask.SearchSummary);

        // A term left over from a previous recording survives a transcript-less one, and the
        // shortcuts still do not reach into a disabled find bar to clear or step it.
        viewModel.Ask.SearchTerm = "tokon";
        Settle(window);
        Assert.True(viewModel.Ask.HasSearchTerm);
        Assert.Equal("No matches", viewModel.Ask.SearchSummary);

        window.KeyPress(Key.F, RawInputModifiers.Control, PhysicalKey.F, null);
        window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
        Settle(window);

        Assert.Equal("tokon", viewModel.Ask.SearchTerm);
        Assert.Equal("No matches", viewModel.Ask.SearchSummary);
        Assert.True(toggle.IsFocused);
        Assert.False(box.IsFocused);
    }

    [AvaloniaFact]
    public void EnterAndShiftEnterStillStepAndUnrelatedKeysStillReachTheirControls()
    {
        var (window, viewModel, player) = Open();
        var box = Box(window);
        var summary = Summary(window);
        var cue = Cue(window, 0);

        viewModel.Ask.SearchTerm = "tokon";
        Settle(window);

        // Enter and Shift+Enter in the find box keep stepping the hits.
        Assert.True(box.Focus());
        window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
        Settle(window);

        Assert.Equal("2 of 2", summary.Text);
        Assert.Same(viewModel.Ask.Lines![2], viewModel.Ask.CurrentMatch);
        Assert.True(box.IsFocused);

        window.KeyPress(Key.Enter, RawInputModifiers.Shift, PhysicalKey.Enter, null);
        Settle(window);

        Assert.Equal("1 of 2", summary.Text);
        Assert.Same(viewModel.Ask.Lines[0], viewModel.Ask.CurrentMatch);
        Assert.True(box.IsFocused);

        // Ctrl+A in the find box is still the text box's own select-all.
        window.KeyPress(Key.A, RawInputModifiers.Control, PhysicalKey.A, null);
        Settle(window);
        Assert.Equal("tokon", box.SelectedText);

        // The seek bar's arrows still scrub while the Ask page is in front.
        var strip = window.FindControl<Border>("SeekStrip");
        Assert.NotNull(strip);
        var before = player.Position;
        Assert.True(strip!.Focus());

        window.KeyPress(Key.Right, RawInputModifiers.None, PhysicalKey.ArrowRight, null);
        Settle(window);

        Assert.Equal(before + TimeSpan.FromSeconds(5), player.Position);
        Assert.True(strip.IsFocused);

        // And a cue still seeks when the keyboard activates it.
        Assert.True(cue.Focus());
        window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
        Settle(window);

        Assert.Equal(viewModel.Ask.Lines[0].Start, player.Position);
        Assert.True(player.IsPlaying);
    }

    [AvaloniaFact]
    public void EnterInTheAskBoxStillAsksWithAQueryInTheFindBar()
    {
        var (window, viewModel, _) = Open(withChat: true);
        var box = Box(window);
        var summary = Summary(window);
        var input = window.FindControl<TextBox>("AskInput");
        Assert.NotNull(input);

        viewModel.Ask.SearchTerm = "tokon";
        Settle(window);
        Assert.Equal("1 of 2", summary.Text);

        Assert.True(input!.IsEffectivelyEnabled);
        Assert.True(input.Focus());
        input.Text = "tell me about Tokon";

        window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
        Settle(window);

        Assert.Single(viewModel.Ask.Chat.Entries);
        Assert.Equal("tokon", viewModel.Ask.SearchTerm);
        Assert.Equal("1 of 2", summary.Text);
        Assert.True(input.IsFocused);
        Assert.False(box.IsFocused);

        // Ctrl+F from the chat entry — a text box of its own — still reaches the find box and
        // selects the query.
        window.KeyPress(Key.F, RawInputModifiers.Control, PhysicalKey.F, null);
        Settle(window);

        Assert.True(box.IsFocused);
        Assert.Equal("tokon", box.SelectedText);
        Assert.Equal("tokon", viewModel.Ask.SearchTerm);
    }

    [AvaloniaFact]
    public void RelatedModifierCombinationsAreNotMistakenForFindShortcuts()
    {
        var (window, viewModel, _) = Open();
        var box = Box(window);
        var cue = Cue(window, 0);

        viewModel.Ask.SearchTerm = "tokon";
        Settle(window);
        Assert.Equal("1 of 2", viewModel.Ask.SearchSummary);

        // Ctrl+Shift+F is not Ctrl+F, and the key press is left for whatever else claims it.
        Assert.True(cue.Focus());
        window.KeyPress(Key.F, RawInputModifiers.Control | RawInputModifiers.Shift, PhysicalKey.F, null);
        Settle(window);

        Assert.True(cue.IsFocused);
        Assert.False(box.IsFocused);

        // Alt+F3 is not F3 and does not step the matches.
        window.KeyPress(Key.F3, RawInputModifiers.Alt, PhysicalKey.F3, null);
        Settle(window);

        Assert.Equal("1 of 2", viewModel.Ask.SearchSummary);
        Assert.Same(viewModel.Ask.Lines![0], viewModel.Ask.CurrentMatch);
        Assert.True(cue.IsFocused);

        // Shift+Escape is not Escape and does not clear the query.
        Assert.True(box.Focus());
        window.KeyPress(Key.Escape, RawInputModifiers.Shift, PhysicalKey.Escape, null);
        Settle(window);

        Assert.Equal("tokon", viewModel.Ask.SearchTerm);
        Assert.Equal("tokon", box.Text);
        Assert.True(box.IsFocused);
    }

    private static TextBox Box(MainWindow window)
    {
        var box = window.FindControl<TextBox>("SearchBox");
        Assert.NotNull(box);
        return box!;
    }

    private static TextBlock Summary(MainWindow window)
    {
        var summary = window.FindControl<TextBlock>("SearchSummary");
        Assert.NotNull(summary);
        return summary!;
    }

    private static Button Cue(MainWindow window, int index) =>
        window.GetVisualDescendants().OfType<Button>()
            .Where(button => button.Classes.Contains("cue"))
            .ElementAt(index);

    /// <summary>Runs the dispatcher's queued work and brings layout up to date.</summary>
    private static void Settle(MainWindow window)
    {
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
    }

    /// <summary>The window, on the Ask tab, with one recording in the queue.</summary>
    private static (MainWindow Window, MainWindowViewModel ViewModel, FakeMediaPlayer Player) Open(
        JobViewModel? recording = null,
        bool withChat = false)
    {
        var player = new FakeMediaPlayer { DurationToReport = TimeSpan.FromMinutes(2) };
        var viewModel = AskWindowFixture.CreateViewModel("uindosill-find-keys", player,
            () => withChat ? new FakeAnswerEngineProvider() : null);

        viewModel.Transcribe.Jobs.Add(recording ?? AskTabTests.Searchable());
        viewModel.SelectedTab = 4;

        var window = new MainWindow { DataContext = viewModel };
        window.Show();
        window.UpdateLayout();

        return (window, viewModel, player);
    }
}
