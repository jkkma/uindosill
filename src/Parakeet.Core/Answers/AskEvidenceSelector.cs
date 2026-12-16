using Parakeet.Core.Retrieval;

namespace Parakeet.Core.Answers;

/// <summary>Selects the transcript windows available to a retrieval-mode Ask prompt.</summary>
public static class AskEvidenceSelector
{
    public const int DefaultWindowCount = 8;

    public static IReadOnlyList<TranscriptWindow> Select(
        IReadOnlyList<TranscriptWindow> cover, string question, int maxWindows = DefaultWindowCount,
        IReadOnlyList<IReadOnlyList<TranscriptWindow>>? referenceGroups = null,
        IReadOnlyList<TranscriptWindow>? additionalSpeakerWindows = null,
        Func<TranscriptWindow, int>? speakerRelevance = null) =>
        TopicWindowSelector.Select(cover, question, TranscriptSummaryBuilder.DefaultBudgetChars, maxWindows,
            referenceGroups, AnswerPromptSize.MeasureText, additionalSpeakerWindows, speakerRelevance);
}
