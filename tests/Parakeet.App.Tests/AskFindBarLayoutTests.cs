using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Parakeet.App.Services;
using Parakeet.App.ViewModels;
using Parakeet.App.Views;
using Parakeet.Core.Jobs;
using Parakeet.Core.Models;
using Parakeet.Core.Transcription;
using ShapePath = Avalonia.Controls.Shapes.Path;

namespace Parakeet.App.Tests;

/// <summary>
/// The Ask tab's Find bar at the window's default and smallest supported sizes: every control is
/// drawn inside the window, the match count and navigation stay readable without clipping, and the
/// clear button and shortcut hints reach pointer, keyboard and assistive technology.
/// </summary>
public class AskFindBarLayoutTests
{
    [AvaloniaTheory]
    [InlineData("default")]
    [InlineData("minimum")]
    public void TheFindBarFitsInsideTheWindowAtTheDefaultAndSmallestSizes(string size)
    {
        var (window, viewModel, _) = AskFindBarWindow.Open(minimum: size == "minimum");
        viewModel.Ask.SearchTerm = "tokon";
        AskFindBarWindow.Settle(window);

        var expectedWidth = size == "minimum" ? window.MinWidth : window.Width;
        var expectedHeight = size == "minimum" ? window.MinHeight : window.Height;

        Assert.True(window.MinWidth > 0 && window.MinHeight > 0, "the window declares no minimum size");
        Assert.InRange(window.Bounds.Width, expectedWidth - 1, expectedWidth + 1);
        Assert.InRange(window.Bounds.Height, expectedHeight - 1, expectedHeight + 1);

        var box = AskFindBarWindow.Drawn<TextBox>(window, "SearchBox");
        var clear = AskFindBarWindow.Drawn<Button>(window, "ClearSearch");
        var summary = AskFindBarWindow.Drawn<TextBlock>(window, "SearchSummary");
        var previous = AskFindBarWindow.Drawn<Button>(window, "PreviousMatch");
        var next = AskFindBarWindow.Drawn<Button>(window, "NextMatch");

        var boxRect = AskFindBarWindow.AssertInside(window, box, "the search box");
        var clearRect = AskFindBarWindow.AssertInside(window, clear, "the clear button");
        var summaryRect = AskFindBarWindow.AssertInside(window, summary, "the match count");
        var previousRect = AskFindBarWindow.AssertInside(window, previous, "the previous button");
        var nextRect = AskFindBarWindow.AssertInside(window, next, "the next button");

        // One row, left to right, with no control running over the next: field, clear, count,
        // previous, next. The field keeps a usable typing width even at the minimum window size.
        Assert.True(
            boxRect.Right <= clearRect.Left + 0.5,
            $"the clear button overlaps the search box: {boxRect} then {clearRect}");
        Assert.True(
            clearRect.Right <= summaryRect.Left + 0.5,
            $"the match count overlaps the clear button: {clearRect} then {summaryRect}");
        Assert.True(
            summaryRect.Right <= previousRect.Left + 0.5,
            $"the previous button overlaps the count: {summaryRect} then {previousRect}");
        Assert.True(
            previousRect.Right <= nextRect.Left + 0.5,
            $"the next button overlaps the previous button: {previousRect} then {nextRect}");

        Assert.True(
            boxRect.Width >= 180,
            $"the search box is only {boxRect.Width:F0}px wide at {expectedWidth}x{expectedHeight}");
        Assert.True(
            clearRect.Width >= 24 && clearRect.Width <= 36
            && clearRect.Height >= 24 && clearRect.Height <= 36,
            $"the clear button should be a compact square, not {clearRect.Width:F0}x{clearRect.Height:F0}");
        Assert.InRange(Math.Abs(clearRect.Width - clearRect.Height), 0, 2);
        Assert.True(
            previousRect.Height >= 28 && nextRect.Height >= 28,
            "the navigation buttons were squeezed vertically");

        // The count and both navigation labels are whole rather than clipped: their text layout
        // fits the boxes the layout gave them, and neither label wraps onto a second line.
        Assert.Equal("1 of 2", summary.Text);
        Assert.True(
            summary.TextLayout.Width <= summaryRect.Width + 0.5,
            $"the match count needs {summary.TextLayout.Width:F1}px and was given {summaryRect.Width:F1}px");
        Assert.True(
            summary.TextLayout.Height <= summaryRect.Height + 0.5,
            $"the match count needs {summary.TextLayout.Height:F1}px and was given {summaryRect.Height:F1}px");
        Assert.Single(summary.TextLayout.TextLines);

        AskFindBarWindow.AssertLabelInside(window, previous, "Previous", previousRect);
        AskFindBarWindow.AssertLabelInside(window, next, "Next", nextRect);

        // And the clear glyph itself is drawn inside its button rather than clipped away.
        var glyph = Assert.Single(clear.GetVisualDescendants().OfType<ShapePath>());
        var glyphRect = AskFindBarWindow.AssertInside(window, glyph, "the clear glyph");
        Assert.True(
            glyphRect.Left >= clearRect.Left - 0.5 && glyphRect.Right <= clearRect.Right + 0.5
            && glyphRect.Top >= clearRect.Top - 0.5 && glyphRect.Bottom <= clearRect.Bottom + 0.5,
            $"the clear glyph escaped its button: {glyphRect} in {clearRect}");
    }

    [AvaloniaTheory]
    [InlineData("1 of 12")]
    [InlineData("No matches")]
    public void TheMatchCountAndNavigationStayReadableAtTheMinimumWindowSize(string expectedSummary)
    {
        var recording = expectedSummary == "No matches"
            ? AskTabTests.Searchable()
            : AskFindBarFixtures.TwelveMatches();
        var (window, viewModel, _) = AskFindBarWindow.Open(recording, minimum: true);

        viewModel.Ask.SearchTerm = expectedSummary == "No matches" ? "zzz" : "tokon";
        AskFindBarWindow.Settle(window);

        var box = AskFindBarWindow.Drawn<TextBox>(window, "SearchBox");
        var summary = AskFindBarWindow.Drawn<TextBlock>(window, "SearchSummary");
        var previous = AskFindBarWindow.Drawn<Button>(window, "PreviousMatch");
        var next = AskFindBarWindow.Drawn<Button>(window, "NextMatch");

        var boxRect = AskFindBarWindow.AssertInside(window, box, "the search box");
        var summaryRect = AskFindBarWindow.AssertInside(window, summary, "the match count");
        var previousRect = AskFindBarWindow.AssertInside(window, previous, "the previous button");
        var nextRect = AskFindBarWindow.AssertInside(window, next, "the next button");

        Assert.Equal(expectedSummary, summary.Text);
        Assert.True(
            summary.TextLayout.Width <= summaryRect.Width + 0.5,
            $"'{summary.Text}' needs {summary.TextLayout.Width:F1}px and was given {summaryRect.Width:F1}px");
        Assert.True(
            summary.TextLayout.Height <= summaryRect.Height + 0.5,
            $"'{summary.Text}' needs {summary.TextLayout.Height:F1}px and was given {summaryRect.Height:F1}px");
        Assert.Single(summary.TextLayout.TextLines);

        AskFindBarWindow.AssertLabelInside(window, previous, "Previous", previousRect);
        AskFindBarWindow.AssertLabelInside(window, next, "Next", nextRect);

        Assert.True(
            boxRect.Width >= 180,
            $"the search box shrank to {boxRect.Width:F0}px beside '{summary.Text}'");
        Assert.True(summaryRect.Right <= previousRect.Left + 0.5, "the count overlaps the previous button");
        Assert.True(previousRect.Right <= nextRect.Left + 0.5, "the navigation buttons overlap");
        Assert.True(nextRect.Right <= window.Bounds.Width + 0.5, "the navigation runs off the window");
    }

    [AvaloniaFact]
    public void TheFindBarStaysInsideTheWindowWithDenseAskContentAtTheMinimumSize()
    {
        // The page at its most crowded: a video recording, two labelled voices, an English pane
        // switcher and the notice explaining that the English has no word marks. The find bar is
        // docked at the foot of the same column and must still be on screen and usable.
        var recording = AskFindBarFixtures.DenseWithPicture();
        var player = new FakeMediaPlayer
        {
            DurationToReport = TimeSpan.FromMinutes(2),
            VideoToReport = (320, 180),
        };

        var (window, viewModel, _) = AskFindBarWindow.Open(recording, player, minimum: true);
        viewModel.Ask.SearchTerm = "tokon";
        viewModel.Ask.TranscriptPane = 1;
        AskFindBarWindow.Settle(window);

        Assert.True(viewModel.Ask.HasVideo, "the fixture did not produce a video pane");
        Assert.True(viewModel.Ask.HasSpeakers, "the fixture did not produce the voice strip");
        Assert.True(viewModel.Ask.CanShowPanes, "the fixture did not produce the pane switcher");
        Assert.False(
            string.IsNullOrEmpty(viewModel.Ask.TranslationPaneNotice),
            "the fixture did not produce the translation notice");

        var box = AskFindBarWindow.Drawn<TextBox>(window, "SearchBox");
        var clear = AskFindBarWindow.Drawn<Button>(window, "ClearSearch");
        var summary = AskFindBarWindow.Drawn<TextBlock>(window, "SearchSummary");
        var previous = AskFindBarWindow.Drawn<Button>(window, "PreviousMatch");
        var next = AskFindBarWindow.Drawn<Button>(window, "NextMatch");

        foreach (var (control, what) in new (Control, string)[]
        {
            (box, "the search box"),
            (clear, "the clear button"),
            (summary, "the match count"),
            (previous, "the previous button"),
            (next, "the next button"),
        })
        {
            AskFindBarWindow.AssertInside(window, control, what);
        }

        Assert.True(box.IsEffectivelyEnabled, "the search box was disabled in the crowded layout");
        Assert.True(next.IsEffectivelyEnabled, "the next button was disabled with matches present");
        Assert.True(clear.IsEffectivelyVisible && clear.IsEffectivelyEnabled, "the clear button is not usable");
    }

    [AvaloniaFact]
    public void TheMatchNavigationAndClearButtonsWorkAtTheMinimumWindowSize()
    {
        var (window, viewModel, _) = AskFindBarWindow.Open(minimum: true);
        viewModel.Ask.SearchTerm = "tokon";
        AskFindBarWindow.Settle(window);

        var box = AskFindBarWindow.Drawn<TextBox>(window, "SearchBox");
        var clear = AskFindBarWindow.Drawn<Button>(window, "ClearSearch");
        var summary = AskFindBarWindow.Drawn<TextBlock>(window, "SearchSummary");
        var previous = AskFindBarWindow.Drawn<Button>(window, "PreviousMatch");
        var next = AskFindBarWindow.Drawn<Button>(window, "NextMatch");

        Assert.Equal("1 of 2", summary.Text);
        Assert.True(clear.IsEffectivelyVisible && clear.IsEffectivelyEnabled, "the clear button is not usable");
        Assert.True(next.IsEffectivelyEnabled, "the next button is disabled with matches present");
        Assert.True(previous.IsEffectivelyEnabled, "the previous button is disabled with matches present");

        // The field takes the keyboard and accepts text at the minimum size.
        var boxRect = AskFindBarWindow.InWindow(window, box);
        AskFindBarWindow.Click(window, box);
        Assert.True(box.IsFocused, "clicking the search box at the minimum size did not focus it");
        box.Text = "tokon";
        AskFindBarWindow.Settle(window);
        Assert.Equal("tokon", viewModel.Ask.SearchTerm);

        // Next steps to the second hit and does not move the button under the pointer.
        var nextBefore = AskFindBarWindow.InWindow(window, next);
        AskFindBarWindow.Click(window, next);
        Assert.Equal("2 of 2", summary.Text);
        Assert.Same(viewModel.Ask.Lines![2], viewModel.Ask.CurrentMatch);
        var nextAfter = AskFindBarWindow.InWindow(window, next);
        Assert.InRange(nextAfter.Left, nextBefore.Left - 0.5, nextBefore.Left + 0.5);
        Assert.InRange(nextAfter.Top, nextBefore.Top - 0.5, nextBefore.Top + 0.5);
        Assert.InRange(nextAfter.Width, nextBefore.Width - 0.5, nextBefore.Width + 0.5);

        // Previous steps back.
        AskFindBarWindow.Click(window, previous);
        Assert.Equal("1 of 2", summary.Text);
        Assert.Same(viewModel.Ask.Lines[0], viewModel.Ask.CurrentMatch);

        // Clear empties the box, drops the count and the highlights, and hides itself again.
        var clearRect = AskFindBarWindow.AssertInside(window, clear, "the clear button");
        Assert.True(
            boxRect.Right <= clearRect.Left + 0.5,
            $"the clear button overlaps the search box at the minimum size: {boxRect} then {clearRect}");

        AskFindBarWindow.Click(window, clear);

        Assert.Equal(string.Empty, viewModel.Ask.SearchTerm);
        Assert.Equal(string.Empty, box.Text);
        Assert.False(viewModel.Ask.HasSearchTerm);
        Assert.Null(summary.Text);
        Assert.False(clear.IsEffectivelyVisible);
        Assert.True(box.IsEffectivelyEnabled, "clearing the query disabled the search box");
        Assert.All(viewModel.Ask.Lines!, line =>
        {
            Assert.Null(line.SearchTerm);
            Assert.False(line.IsCurrentMatch);
        });
    }

    [AvaloniaFact]
    public void TheClearButtonBindsToRawNonEmptyQueryAndHidesOtherwise()
    {
        var (window, viewModel, _) = AskFindBarWindow.Open(minimum: true);
        var box = AskFindBarWindow.Drawn<TextBox>(window, "SearchBox");
        var clear = AskFindBarWindow.Drawn<Button>(window, "ClearSearch");
        var summary = AskFindBarWindow.Drawn<TextBlock>(window, "SearchSummary");
        var previous = AskFindBarWindow.Drawn<Button>(window, "PreviousMatch");
        var next = AskFindBarWindow.Drawn<Button>(window, "NextMatch");
        var previousBefore = AskFindBarWindow.InWindow(window, previous);
        var nextBefore = AskFindBarWindow.InWindow(window, next);

        Assert.Same(viewModel.Ask.ClearSearchCommand, clear.Command);
        Assert.False(viewModel.Ask.HasSearchTerm);
        Assert.False(clear.IsVisible);
        Assert.False(clear.IsEnabled);
        Assert.False(clear.IsEffectivelyVisible);

        // Whitespace-only text is raw-nonempty: it marks nothing, so the count is absent, but the
        // clear button appears and can clear what was typed. Appearing in the field's own column
        // leaves the count and the navigation where they were rather than moving the target under
        // the pointer.
        box.Text = " \t ";
        AskFindBarWindow.Settle(window);

        Assert.True(viewModel.Ask.HasSearchTerm);
        Assert.Equal(" \t ", viewModel.Ask.SearchTerm);
        Assert.Null(viewModel.Ask.SearchSummary);
        Assert.True(clear.IsVisible);
        Assert.True(clear.IsEnabled);
        Assert.True(clear.IsEffectivelyEnabled);
        Assert.True(string.IsNullOrEmpty(summary.Text));

        var previousAfter = AskFindBarWindow.InWindow(window, previous);
        var nextAfter = AskFindBarWindow.InWindow(window, next);
        Assert.InRange(previousAfter.Left, previousBefore.Left - 0.5, previousBefore.Left + 0.5);
        Assert.InRange(nextAfter.Left, nextBefore.Left - 0.5, nextBefore.Left + 0.5);

        AskFindBarWindow.Click(window, clear);

        Assert.Equal(string.Empty, viewModel.Ask.SearchTerm);
        Assert.Equal(string.Empty, box.Text);
        Assert.False(viewModel.Ask.HasSearchTerm);
        Assert.False(clear.IsVisible);
        Assert.False(clear.IsEnabled);
        Assert.Null(summary.Text);

        // From the view-model side too, so the binding is not one-way by accident.
        viewModel.Ask.SearchTerm = "tokon";
        AskFindBarWindow.Settle(window);

        Assert.True(clear.IsVisible);
        Assert.True(clear.IsEnabled);
        Assert.True(clear.IsEffectivelyEnabled);
        Assert.Equal("1 of 2", summary.Text);

        viewModel.Ask.ClearSearchCommand.Execute(null);
        AskFindBarWindow.Settle(window);

        Assert.False(clear.IsVisible);
        Assert.False(clear.IsEnabled);
        Assert.True(string.IsNullOrEmpty(summary.Text));
    }
}

/// <summary>
/// The Find bar's accessible labels and shortcut hints, at the default and minimum window sizes.
/// </summary>
public class AskFindBarAccessibilityTests
{
    [AvaloniaTheory]
    [InlineData("default")]
    [InlineData("minimum")]
    public void TheFindBarExposesAccessibleNamesTooltipsAndShortcutHints(string size)
    {
        var (window, viewModel, _) = AskFindBarWindow.Open(minimum: size == "minimum");
        viewModel.Ask.SearchTerm = "tokon";
        AskFindBarWindow.Settle(window);

        var box = AskFindBarWindow.Drawn<TextBox>(window, "SearchBox");
        var clear = AskFindBarWindow.Drawn<Button>(window, "ClearSearch");
        var summary = AskFindBarWindow.Drawn<TextBlock>(window, "SearchSummary");
        var previous = AskFindBarWindow.Drawn<Button>(window, "PreviousMatch");
        var next = AskFindBarWindow.Drawn<Button>(window, "NextMatch");

        Assert.Equal("Search transcript", AutomationProperties.GetName(box));
        Assert.Equal("Clear search", AutomationProperties.GetName(clear));
        Assert.Equal("1 of 2", AutomationProperties.GetName(summary));
        Assert.Equal("Previous match", AutomationProperties.GetName(previous));
        Assert.Equal("Next match", AutomationProperties.GetName(next));

        Assert.Equal("Ctrl+F", AutomationProperties.GetAcceleratorKey(box));
        Assert.Equal("Escape", AutomationProperties.GetAcceleratorKey(clear));
        Assert.Equal("Shift+F3", AutomationProperties.GetAcceleratorKey(previous));
        Assert.Equal("F3", AutomationProperties.GetAcceleratorKey(next));

        // The hints name every shortcut the window implements, both in the tooltip a pointer
        // reader sees and in the help text a screen reader receives.
        var boxTip = Tip(box);
        var boxHelp = AutomationProperties.GetHelpText(box);
        foreach (var hint in new[] { "Ctrl+F", "Enter", "F3", "Shift+Enter", "Shift+F3", "Escape" })
        {
            Assert.Contains(hint, boxTip, StringComparison.OrdinalIgnoreCase);
            Assert.Contains(hint, boxHelp, StringComparison.OrdinalIgnoreCase);
        }

        var previousTip = Tip(previous);
        var previousHelp = AutomationProperties.GetHelpText(previous);
        foreach (var hint in new[] { "Previous", "Shift+F3", "Shift+Enter" })
        {
            Assert.Contains(hint, previousTip, StringComparison.OrdinalIgnoreCase);
            Assert.Contains(hint, previousHelp, StringComparison.OrdinalIgnoreCase);
        }

        var nextTip = Tip(next);
        var nextHelp = AutomationProperties.GetHelpText(next);
        foreach (var hint in new[] { "Next", "F3", "Enter" })
        {
            Assert.Contains(hint, nextTip, StringComparison.OrdinalIgnoreCase);
            Assert.Contains(hint, nextHelp, StringComparison.OrdinalIgnoreCase);
        }

        var clearTip = Tip(clear);
        var clearHelp = AutomationProperties.GetHelpText(clear);
        Assert.Contains("Clear", clearTip, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Clear", clearHelp, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Escape", clearTip, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Escape", clearHelp, StringComparison.OrdinalIgnoreCase);

        // The clear button is an icon button; its accessible name is what makes it usable without
        // seeing the glyph. The count announces changes instead of being silently redrawn.
        Assert.IsAssignableFrom<ShapePath>(clear.Content);
        Assert.Equal(AutomationLiveSetting.Polite, AutomationProperties.GetLiveSetting(summary));
        Assert.Contains("match", AutomationProperties.GetHelpText(summary), StringComparison.OrdinalIgnoreCase);
        Assert.True(box.Focusable, "the search box cannot take keyboard focus");
        Assert.True(clear.Focusable, "the clear button cannot take keyboard focus");
        Assert.True(previous.Focusable, "the previous button cannot take keyboard focus");
        Assert.True(next.Focusable, "the next button cannot take keyboard focus");
    }

    private static string Tip(Control control) =>
        Assert.IsType<string>(ToolTip.GetTip(control));
}

/// <summary>The window, on the Ask tab, at the default or minimum size, plus geometry helpers.</summary>
internal static class AskFindBarWindow
{
    public static (MainWindow Window, MainWindowViewModel ViewModel, FakeMediaPlayer Player) Open(
        JobViewModel? recording = null,
        FakeMediaPlayer? player = null,
        bool minimum = false)
    {
        var mediaPlayer = player ?? new FakeMediaPlayer { DurationToReport = TimeSpan.FromMinutes(2) };
        var directory = TestTemp.NewDirectory("uindosill-findbar");
        var viewModel = new MainWindowViewModel(
            new FakeEngineProvider(),
            new LocalModelStore(directory),
            ModelCatalog.Default,
            player: mediaPlayer);

        viewModel.Transcribe.Jobs.Add(recording ?? AskTabTests.Searchable());
        viewModel.SelectedTab = 4;

        var window = new MainWindow { DataContext = viewModel };
        if (minimum)
        {
            window.Width = window.MinWidth;
            window.Height = window.MinHeight;
        }

        window.Show();
        Settle(window);
        return (window, viewModel, mediaPlayer);
    }

    public static void Settle(MainWindow window)
    {
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
    }

    public static T Drawn<T>(MainWindow window, string name) where T : Control
    {
        var matches = window.GetVisualDescendants().OfType<T>().Where(control => control.Name == name).ToList();
        Assert.True(matches.Count == 1, $"expected one drawn {typeof(T).Name} named {name}, found {matches.Count}");
        return matches[0];
    }

    public static Rect InWindow(Window window, Control control)
    {
        var origin = control.TranslatePoint(default, window)
            ?? throw new InvalidOperationException(
                $"{control.Name ?? control.GetType().Name} is not in the window's visual tree");
        return new Rect(origin, control.Bounds.Size);
    }

    public static Rect AssertInside(Window window, Control control, string what)
    {
        var rect = InWindow(window, control);
        Assert.True(rect.Width > 0 && rect.Height > 0, $"{what} was arranged with no size: {rect}");
        Assert.True(rect.Left >= -0.5 && rect.Top >= -0.5, $"{what} starts outside the window: {rect}");
        Assert.True(
            rect.Right <= window.Bounds.Width + 0.5 && rect.Bottom <= window.Bounds.Height + 0.5,
            $"{what} extends outside the {window.Bounds.Width:F0}x{window.Bounds.Height:F0} window: {rect}");
        return rect;
    }

    public static void AssertLabelInside(Window window, Button button, string text, Rect buttonRect)
    {
        var label = Assert.Single(button.GetVisualDescendants().OfType<TextBlock>(), block => block.Text == text);
        var labelRect = InWindow(window, label);
        Assert.True(labelRect.Width > 0 && labelRect.Height > 0, $"the {text} label has no size: {labelRect}");
        Assert.True(
            label.TextLayout.Width <= labelRect.Width + 0.5,
            $"the {text} label needs {label.TextLayout.Width:F1}px and was given {labelRect.Width:F1}px");
        Assert.True(
            label.TextLayout.Height <= labelRect.Height + 0.5,
            $"the {text} label needs {label.TextLayout.Height:F1}px and was given {labelRect.Height:F1}px");
        Assert.Single(label.TextLayout.TextLines);
        Assert.True(
            labelRect.Left >= buttonRect.Left - 0.5 && labelRect.Right <= buttonRect.Right + 0.5
            && labelRect.Top >= buttonRect.Top - 0.5 && labelRect.Bottom <= buttonRect.Bottom + 0.5,
            $"the {text} label escaped its button: {labelRect} in {buttonRect}");
    }

    public static void Click(MainWindow window, Control control)
    {
        Assert.True(control.IsEffectivelyVisible, $"{control.Name ?? control.GetType().Name} is not visible to click");
        Assert.True(control.IsEffectivelyEnabled, $"{control.Name ?? control.GetType().Name} is not enabled to click");
        var point = control.TranslatePoint(
            new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), window)
            ?? throw new InvalidOperationException(
                $"{control.Name ?? control.GetType().Name} is not in the window's visual tree");

        window.MouseDown(point, MouseButton.Left);
        window.MouseUp(point, MouseButton.Left);
        Settle(window);
    }
}

/// <summary>Fixtures for the Find bar's layout tests, over and above AskTabTests' own.</summary>
internal static class AskFindBarFixtures
{
    /// <summary>Twelve matching segments, so the match count has two digits to draw.</summary>
    internal static JobViewModel TwelveMatches()
    {
        var segments = Enumerable.Range(0, 12)
            .Select(index => new TranscriptSegment
            {
                Start = TimeSpan.FromSeconds(index * 10),
                End = TimeSpan.FromSeconds((index + 1) * 10),
                Text = $"tokon line {index}",
            })
            .ToArray();

        var job = new JobViewModel("/tmp/twelve.wav");
        job.Complete(new JobResult
        {
            Job = new TranscriptionJob { InputPath = job.Path },
            State = JobState.Completed,
            Document = new TranscriptDocument { Segments = segments },
        });
        return job;
    }

    /// <summary>
    /// A video recording with two labelled voices and an English translation, so the Ask tab has
    /// its picture, its voice strip, its pane switcher and its translation notice all showing.
    /// </summary>
    internal static JobViewModel DenseWithPicture()
    {
        var spoken = new TranscriptDocument
        {
            Segments =
            [
                new TranscriptSegment
                {
                    Start = TimeSpan.Zero,
                    End = TimeSpan.FromSeconds(10),
                    Speaker = "Speaker 1",
                    Text = "tokon one",
                },
                new TranscriptSegment
                {
                    Start = TimeSpan.FromSeconds(10),
                    End = TimeSpan.FromSeconds(20),
                    Speaker = "Speaker 2",
                    Text = "tokon two",
                },
            ],
        };
        var english = spoken with { TranslatedTo = "en" };

        var job = new JobViewModel("/tmp/dense.mp4");
        job.Complete(
            new JobResult
            {
                Job = new TranscriptionJob { InputPath = job.Path },
                State = JobState.Completed,
                Document = english,
            },
            source: spoken);
        return job;
    }
}
