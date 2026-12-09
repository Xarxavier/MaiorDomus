namespace Maiordomus.Application.Common.Abstractions;

/// <summary>
/// Turns recorded speech into text on the server, so Claude (which takes no audio) receives a voice note as a text
/// prompt. Knows nothing about chat channels: a channel adapter downloads the audio and hands it over as a stream.
/// The audio is never stored, and the text it returns is user content: never logged.
/// </summary>
public interface ISpeechTranscriber
{
    /// <summary>False when no transcription service is configured: every call answers <c>msnTranscriptionDisabled</c>.</summary>
    bool Enabled { get; }

    /// <summary>
    /// Transcribes <paramref name="audio"/> (OGG/Opus, MP3, M4A...; <paramref name="mediaType"/> describes it, e.g.
    /// <c>audio/ogg</c>). <paramref name="language"/> is an optional ISO 639-1 hint (null: the service's default).
    /// Never throws for a failed transcription, only when <paramref name="ct"/> is cancelled.
    /// </summary>
    Task<SpeechTranscription> TranscribeAsync(CancellationToken ct, Stream audio, string mediaType, string? language = null);
}

/// <summary>
/// The outcome of a transcription: the text (possibly empty when nothing was understood) and the audio's length, or the
/// <c>msn*</c> code of why it failed (<see cref="Exceptions.ErrorCodes"/>).
/// </summary>
public sealed record SpeechTranscription(string? Text, double? DurationSeconds, string? ErrorCode)
{
    public bool Succeeded => ErrorCode is null;

    public static SpeechTranscription Success(string text, double? durationSeconds) => new(text, durationSeconds, null);

    public static SpeechTranscription Failure(string errorCode) => new(null, null, errorCode);
}
