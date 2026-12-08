using Verbara.Sdk;

namespace Verbara.Sdk.Agi.Server;

public class AgiException(string message, Exception? innerException = null)
    : AsteriskException(message, innerException);

public class AgiHangupException(string message = "Channel hung up")
    : AgiException(message);

public class AgiNetworkException(string message, Exception? innerException = null)
    : AgiException(message, innerException);

/// <summary>
/// Asterisk has no dialplan application by the name an <c>EXEC</c> asked for: it replied <c>200 result=-2</c> and ran
/// nothing. The application module may not be loaded, or the name may be misspelled; the channel is still up.
/// </summary>
/// <param name="application">The application name the <c>EXEC</c> asked for.</param>
public class AgiApplicationNotFoundException(string application)
    : AgiException($"Asterisk has no dialplan application named '{application}' (EXEC replied 200 result=-2); nothing ran.")
{
    /// <summary>The application name the <c>EXEC</c> asked for.</summary>
    public string Application { get; } = application;
}
