using Avalonia.Controls;
using Parakeet.App.ViewModels;

namespace Parakeet.App.Views;

internal enum TranscriptChoice { Cancel, Export, Discard }

public partial class UnexportedTranscriptsWindow : Window
{
    public UnexportedTranscriptsWindow()
    {
        InitializeComponent();
        Opened += (_, _) => Cancel.Focus();
        Cancel.Click += (_, _) => Close(TranscriptChoice.Cancel);
        GoToExport.Click += (_, _) => Close(TranscriptChoice.Export);
        Discard.Click += (_, _) => Close(TranscriptChoice.Discard);
    }

    internal Task<TranscriptChoice> AskAsync(Window owner, TranscriptAction action, int count, string first)
    {
        Summary.Text = count == 1 ? "1 unexported transcript" : $"{count} unexported transcripts";
        Recording.Text = count == 1 ? first : $"First to export: {first}";
        (Warning.Text, Discard.Content) = action switch
        {
            TranscriptAction.Clear => ("Clearing the queue will discard unexported transcripts and name changes.", "Discard and clear"),
            TranscriptAction.RunAgain or TranscriptAction.Retry =>
                ("A successful run will replace the previous transcripts and any speaker names you edited.", "Replace on success"),
            TranscriptAction.Restart => ("Restarting to install the update will discard unexported transcripts and name changes.", "Discard and restart"),
            _ => ("Closing Uindosill will discard unexported transcripts and name changes.", "Discard and close"),
        };

        return ShowDialog<TranscriptChoice>(owner);
    }
}
