namespace Parakeet.Core.Answers;

/// <summary>A generated summary note can be retried with corrected text or citations.</summary>
public sealed class SummaryNoteValidationException(string message) : InvalidOperationException(message);
