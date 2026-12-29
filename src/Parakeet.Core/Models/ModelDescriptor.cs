namespace Parakeet.Core.Models;

/// <summary>
/// What a catalogue entry is for. The discriminator exists so that a model which is not the ASR
/// weights can be installed through the same catalogue, installer and digest checks without ever
/// surfacing as a selectable ASR model: <see cref="ModelCatalog.Recommended"/> and every
/// engine-selecting code path look only at <see cref="Transcription"/> entries.
/// </summary>
/// <remarks>
/// For a new task, update manifest parsing, catalogue lists, model selection and engine routing,
/// then check CLI refusals, UI badges and installation state for entries of the wrong task.
/// </remarks>
public enum ModelTask
{
    /// <summary>Speech to text: what <c>transcribe</c> loads.</summary>
    Transcription = 0,

    /// <summary>Who spoke when: what the speaker-labelling opt-in loads. Never an ASR model.</summary>
    Diarisation = 1,

    /// <summary>Translates transcript text into English.</summary>
    Translation = 2,

    /// <summary>Identifies speech regions with a neural detector.</summary>
    VoiceActivity = 3,

    /// <summary>Answers questions about a finished transcript. <see cref="ModelFit"/> estimates memory needs.</summary>
    Answering = 4,

    /// <summary>Edits transcript text during the optional cleanup pass.</summary>
    Tidying = 5,
}

/// <summary>
/// One file of a catalogue entry: what to fetch, and what it must weigh and hash when it arrives.
/// </summary>
/// <remarks>Each member of a model has its own URL, size and digest.</remarks>
public sealed record ModelFile
{
    /// <summary>
    /// Where this file goes, relative to the entry's directory: a bare name, or a <c>/</c>-separated
    /// path beneath it. Never absolute and never able to climb out — see
    /// <c>ModelCatalog.IsSafeRelativeFileName</c>, which is what the manifest is held to.
    /// </summary>
    /// <remarks>
    /// A bare name was the only shape until 2026-08-27. The pyannote entry is what widened it: its
    /// pipeline finds its segmentation model, its embedder and its PLDA matrices through paths
    /// written in its own <c>config.yaml</c>, and that config is pinned by digest — so the layout
    /// has to survive installation rather than be flattened and patched back up.
    /// </remarks>
    public required string FileName { get; init; }

    public required Uri Url { get; init; }

    /// <summary>Expected size in bytes, or null when it has not been pinned.</summary>
    public long? SizeBytes { get; init; }

    /// <summary>
    /// Lowercase hex SHA-256 of this file, or null when nobody has pinned one. Pins are per file
    /// rather than per entry: a digest over a concatenation would tell a user their download is
    /// broken without telling them which of nine files to look at.
    /// </summary>
    public string? Sha256 { get; init; }

    public override string ToString() => FileName;
}

/// <summary>One downloadable set of weights.</summary>
public sealed record ModelDescriptor
{
    private readonly IReadOnlyList<ModelFile> _files = [];

    /// <summary>Stable identifier used on the command line and in settings.</summary>
    public required string Id { get; init; }

    /// <summary>Model responsibility from <c>task</c>. Defaults to <see cref="ModelTask.Transcription"/>.</summary>
    public ModelTask Task { get; init; } = ModelTask.Transcription;

    /// <summary>Upstream checkpoint this was converted from, shared across quantisations.</summary>
    public required string Family { get; init; }

    public required string DisplayName { get; init; }

    /// <summary>GGUF quantisation, e.g. <c>f16</c>, <c>q8_0</c>, <c>q4_k</c>.</summary>
    public required string Quantisation { get; init; }

    /// <summary>
    /// Every file this entry installs, in manifest order and never empty.
    /// </summary>
    public required IReadOnlyList<ModelFile> Files
    {
        get => _files;
        init => _files = value is { Count: > 0 }
            ? value
            : throw new ArgumentException($"Model '{Id}' must have at least one file.", nameof(value));
    }

    /// <summary>
    /// Subdirectory of the model store this entry installs into, or null to install into the store
    /// root as a bare file.
    /// </summary>
    /// <remarks>Multi-file entries require a directory so shared filenames cannot collide across models.</remarks>
    public string? DirectoryName { get; init; }

    /// <summary>True when this entry installs into a directory of its own.</summary>
    public bool IsMultiFile => DirectoryName is not null;

    /// <summary>
    /// What this entry is called on disk: the directory for a multi-file entry, the file name for a
    /// single-file one. The thing <see cref="IModelStore.PathFor"/> resolves against the store root.
    /// </summary>
    public string StorageName => DirectoryName ?? Files[0].FileName;

    /// <summary>
    /// Every file's size added up, or null when any one of them is unpinned — because a total that
    /// silently omits a file is a smaller number than the truth, which is the direction that
    /// matters for a download the user is deciding whether to start.
    /// </summary>
    public long? TotalSizeBytes =>
        Files.All(f => f.SizeBytes is not null) ? Files.Sum(f => f.SizeBytes!.Value) : null;

    /// <summary>
    /// True when every file carries a digest. <see cref="ModelInstaller"/> refuses to install an
    /// entry that does not unless the caller explicitly opts in, and <b>one</b> unpinned file among
    /// nine is enough to make that true: a set is only as checked as its least-checked member.
    /// A 670 MB blob fetched over the network with no integrity check is not something to install
    /// quietly into a user's profile.
    /// </summary>
    public bool IsFullyPinned => Files.All(f => f.Sha256 is not null);

    /// <summary>
    /// False when the URL, size and digest in the manifest have not been checked against the
    /// live repository. Surfaced in the UI and the CLI: guessing is allowed, pretending is not.
    /// </summary>
    public bool Verified { get; init; }

    /// <summary>SPDX-style licence identifier of the weights.</summary>
    public required string License { get; init; }

    /// <summary>
    /// Keys into <see cref="Licensing.Attributions"/> for the notices this entry owes. Never empty.
    /// </summary>
    /// <remarks>One download can carry several notices. Use either <c>attributionId</c> or
    /// <c>attributionIds</c>. The notice views follow the declared order.</remarks>
    public required IReadOnlyList<string> AttributionIds { get; init; }

    /// <summary>Explicit engine for a task with multiple engines. A null value uses the task's default routing.</summary>
    public string? Engine { get; init; }

    /// <summary>BCP-47 language tags the model claims. Empty when unconstrained or unknown.</summary>
    public IReadOnlyList<string> Languages { get; init; } = [];

    /// <summary>
    /// For a translation entry: the token the checkpoint needs in front of every source, such as
    /// <c>&gt;&gt;eng&lt;&lt;</c>, or null when it reads none. Meaningless on every other task.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Declared in the catalogue rather than only read off the checkpoint, because it is a claim a
    /// release engineer can review and the sidecar's reading of the vocabulary is what it is checked
    /// against: a many-to-one Marian checkpoint carries its targets as vocabulary pieces and needs
    /// one on every source, a single-direction one has no such piece and would translate the token
    /// as text, and the two disagreeing about which kind an entry is gets refused at load.
    /// </para>
    /// <para>
    /// Absent means null. That is safe here where it would not be on
    /// <see cref="Translation.TranslationRequest.Build"/>, because the sidecar's answer is the
    /// one that binds and the catalogue's is the one it is held to.
    /// </para>
    /// </remarks>
    public string? TargetToken { get; init; }

    public bool Recommended { get; init; }

    /// <summary>Anything a user should know before choosing this file.</summary>
    public string? Notes { get; init; }

    public override string ToString() => Id;
}

/// <summary>A model as found on disk.</summary>
public sealed record InstalledModel
{
    public required string Id { get; init; }

    /// <summary>
    /// The file for a single-file entry; the directory for a multi-file one. Both are "the thing
    /// you point an engine at", which is why one property carries both rather than the callers
    /// branching.
    /// </summary>
    public required string Path { get; init; }

    /// <summary>Bytes on disk: the file's length, or every file in the directory added up.</summary>
    public required long SizeBytes { get; init; }

    /// <summary>Null when the file is on disk but not in the catalogue (sideloaded).</summary>
    public ModelDescriptor? Descriptor { get; init; }

    public bool IsSideloaded => Descriptor is null;
}

/// <summary>A directory in the store root that no catalogue entry claims.</summary>
/// <remarks>
/// <para>
/// Deliberately not an <see cref="InstalledModel"/> with a null descriptor, which is what a
/// sideloaded <i>file</i> is. A bare file in the root is self-describing — it is weights, and
/// sideloaded if nothing claims it — while a directory is only a model because an entry says which
/// files make it one. There is still no such thing as a sideloaded multi-file model, and this type
/// exists precisely so that reporting the directory does not amount to claiming there is.
/// </para>
/// <para>
/// What it is instead is disk. A diariser retired to <c>attic/</c> leaves 332 MB of weights whose
/// entry is gone, exactly as the four withdrawn quantisations left files behind — and the panel
/// built for those could not see this one, because it only ever listed files. Same leftover, same
/// question from the person paying for the disk, and until now only one of the two shapes could be
/// answered.
/// </para>
/// </remarks>
public sealed record SideloadedDirectory
{
    /// <summary>The directory's own name, with no path in front of it.</summary>
    public required string Name { get; init; }

    /// <summary>Every file inside it, at any depth, added up.</summary>
    public required long SizeBytes { get; init; }
}
