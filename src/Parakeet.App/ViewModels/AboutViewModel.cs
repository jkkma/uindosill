using System.Runtime.InteropServices;
using CommunityToolkit.Mvvm.ComponentModel;
using Parakeet.Core.Licensing;

namespace Parakeet.App.ViewModels;

/// <summary>
/// What the About window says: which build this is, what it is, the machine it is running on, and
/// the full notice package.
/// </summary>
/// <remarks>The modal About dialog has its own display data and selected pane.</remarks>
public sealed partial class AboutViewModel : ObservableObject
{
    /// <summary>Which pane is showing: 0 About, 1 Licences, 2 System.</summary>
    [ObservableProperty]
    private int _selectedTab;

    public AboutViewModel(string version, string modelDirectory, string settingsPath)
    {
        Version = version;
        ModelDirectory = modelDirectory;
        SettingsPath = settingsPath;
    }

    /// <summary>The build's own version, as the updater reports it.</summary>
    public string Version { get; }

    /// <summary>Formatted version label for the About header without saying "Version not installed".</summary>
    public string VersionDisplay =>
        string.Equals(Version, "not installed", StringComparison.OrdinalIgnoreCase)
            ? "Not installed"
            : $"Version {Version}";

    /// <summary>Where weights are downloaded to, named because a bug report needs it.</summary>
    public string ModelDirectory { get; }

    /// <summary>The settings file, named for the same reason.</summary>
    public string SettingsPath { get; }

    public string Tagline => "local transcription";

    /// <summary>
    /// What this application is, in the two sentences somebody opening an About box will read.
    /// </summary>
    /// <remarks>
    /// Pyannote speaker labelling requires gated weights. Installed NVIDIA builds can download acceleration at launch.
    /// </remarks>
    public string Summary =>
        "Transcribe recordings on your computer. Audio is processed locally, and no account is needed for transcription.";

    /// <inheritdoc cref="Summary" />
    public string NetworkNote =>
        "Startup update checks can be turned off in Updates. The NVIDIA build can also download speaker acceleration during setup.";

    /// <summary>
    /// The full notice package, shown in the application because the licences require it to be
    /// present where the material is used, not only in a file in the source repository.
    /// </summary>
    public string LicenceText
    {
        get
        {
            var lines = new List<string>();

            foreach (var attribution in Attributions.ById.Values)
            {
                lines.Add(attribution.ToPlainText(Environment.NewLine));
            }

            lines.Add("Restrictions that come with these weights:");
            lines.AddRange(Attributions.WeightUsageRestrictions.Select(r => "  - " + r));
            lines.Add(string.Empty);
            lines.Add("Third-party components:");

            foreach (var component in Attributions.Components)
            {
                lines.Add($"  {component.Component}: {component.License}: {component.Uri}");

                // The notes carry the qualifying text — which builds ship a component, and on what
                // terms. This panel used to drop them while `uindosill notice` printed them, so the
                // two surfaces disagreed about a licence notice. They are rendered in both now.
                if (component.Notes is { Length: > 0 } notes)
                {
                    lines.Add($"    {notes}");
                }
            }

            return string.Join(Environment.NewLine, lines);
        }
    }

    public string LicenceNotice =>
        "Licence terms and attribution notices for the application, models and third-party components.";

    public string EnvironmentSummary =>
        $"{RuntimeInformation.FrameworkDescription} on {RuntimeInformation.OSDescription} " +
        $"({RuntimeInformation.ProcessArchitecture}), {Environment.ProcessorCount} logical processors";

    public string ThreadingNote =>
        $"Cohere Transcribe 2 uses {Core.Transcription.DecodeThreadPlanner.Recommended()} CPU threads by default.";

    /// <summary>
    /// Everything on the System pane as one block, which is what the Copy button puts on the
    /// clipboard.
    /// </summary>
    /// <remarks>
    /// It exists because the System pane's whole purpose is being pasted into a bug report, and
    /// asking somebody to select five lines out of a scrolling window is asking them to send four.
    /// Built here rather than in the code-behind so what is copied is what is drawn: both read
    /// these same properties, in this order.
    /// </remarks>
    public string SystemReport => string.Join(
        Environment.NewLine,
        $"Uindosill {Version}",
        EnvironmentSummary,
        ThreadingNote,
        $"Models: {ModelDirectory}",
        $"Settings: {SettingsPath}");
}
