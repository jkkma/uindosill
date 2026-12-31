using CommunityToolkit.Mvvm.ComponentModel;

namespace Parakeet.App.ViewModels;

/// <summary>
/// One voice in a recording: the label the diariser gave it, the colour it was assigned, and the
/// name a reader has put on it.
/// </summary>
/// <remarks>
/// Transcript panes refer to the same speaker object so a rename updates every corresponding cue.
/// New exports use edited names. Files already written and future runs keep their own labels.
/// </remarks>
public sealed class SpeakerViewModel : ObservableObject
{
    private string _name;

    public SpeakerViewModel(string label, int chip)
    {
        Label = label;
        Chip = chip;
        _name = label;
    }

    /// <summary>
    /// What the diariser called this voice — <c>Speaker 1</c>, or a labeller's own string. Kept
    /// whatever the reader types over it, because it is the name the saved transcript files carry
    /// and the only thing that ties what is on screen to what is on disk.
    /// </summary>
    public string Label { get; }

    /// <summary>The palette slot assigned in order of first appearance.</summary>
    public int Chip { get; }

    /// <summary>A pending replacement must not erase edits made after the user agreed to rerun.</summary>
    public bool IsBeingReplaced
    {
        get;
        internal set => SetProperty(ref field, value);
    }

    /// <summary>
    /// What the window calls this voice. The reader's name for it where they have given one, and
    /// <see cref="Label"/> where they have not.
    /// </summary>
    /// <remarks>Names are trimmed. A blank name restores the original label.</remarks>
    public string Name
    {
        get => _name;
        set
        {
            var trimmed = string.IsNullOrWhiteSpace(value) ? Label : value.Trim();

            if (SetProperty(ref _name, trimmed))
            {
                OnPropertyChanged(nameof(IsRenamed));
            }
        }
    }

    /// <summary>Whether a reader has given this voice a name of their own.</summary>
    public bool IsRenamed => !string.Equals(Name, Label, StringComparison.Ordinal);
}
