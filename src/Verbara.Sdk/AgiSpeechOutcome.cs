namespace Verbara.Sdk;

/// <summary>
/// How a <c>SPEECH RECOGNIZE</c> read ended (<see cref="AgiSpeechResult.Outcome"/>): one member for each form of
/// Asterisk's reply.
/// </summary>
public enum AgiSpeechOutcome
{
    /// <summary>The engine returned results: <c>200 result=1 (speech)</c>.</summary>
    Speech,

    /// <summary>The caller pressed a key: <c>200 result=1 (digit)</c>.</summary>
    Digit,

    /// <summary>The timeout ran out: <c>200 result=1 (timeout)</c>.</summary>
    Timeout,

    /// <summary>The channel hung up during the read: <c>200 result=1 (hangup)</c>.</summary>
    Hangup,

    /// <summary>
    /// Asterisk did not try to recognize: <c>200 result=0</c>. The channel had no speech object, because no
    /// <c>SPEECH CREATE</c> came before the read, or its read format could not be set. It does not mean that the caller
    /// said nothing (<see cref="Timeout"/>), and repeating the read does not help until the script fixes the cause.
    /// </summary>
    NotAttempted,
}
