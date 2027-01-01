namespace Verbara.Sdk;

/// <summary>
/// What a <c>SPEECH RECOGNIZE</c> read returns (<see cref="IAgiChannel.SpeechRecognizeAsync"/>): how the read ended, and
/// the text Asterisk sent about it.
/// </summary>
/// <remarks>
/// <see cref="ToString"/> prints <see cref="Fields"/>, and so what the caller said or the key pressed: do not log the
/// result where that must not appear.
/// </remarks>
public sealed record AgiSpeechResult
{
    /// <summary>How the read ended.</summary>
    public required AgiSpeechOutcome Outcome { get; init; }

    /// <summary>
    /// The text of the reply after the word in parentheses (after <c>result=0</c> for
    /// <see cref="AgiSpeechOutcome.NotAttempted"/>), whole, its lines joined by line feeds; empty when there is none, never
    /// <see langword="null"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// For <see cref="AgiSpeechOutcome.Speech"/> it holds the results Asterisk sent, for example
    /// <c>endpos=0 results=1 score0=900 text0="a b" grammar0=g1</c>; for <see cref="AgiSpeechOutcome.Digit"/>,
    /// <c>digit=5 endpos=0</c>; for <see cref="AgiSpeechOutcome.Timeout"/> and <see cref="AgiSpeechOutcome.Hangup"/>,
    /// <c>endpos=0</c>.
    /// </para>
    /// <para>
    /// Asterisk sends at most 4095 bytes of results, counted from <c>score0=</c>, and cuts the rest, in the middle of a text
    /// if the limit falls there. The reply does not say so, and <c>results=</c> still counts every result, so long results
    /// arrive cut here with no error. Measured on Asterisk 22.12.0, 23.6.0 and 24.0.0 with an AEAP speech engine.
    /// </para>
    /// <para>
    /// It is not split into fields: Asterisk does not escape a <c>"</c> or a line feed in the text and the grammar the
    /// engine returned, so a result text can hold <c>" grammar0=</c> and a split by field names is ambiguous.
    /// </para>
    /// </remarks>
    public string Fields { get; init; } = string.Empty;
}
