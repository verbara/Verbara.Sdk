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

/// <summary>
/// Asterisk has no channel by the name or uniqueid a <c>GET FULL VARIABLE</c> named: it replied <c>200 result=0</c>,
/// which it sends to that command only then, and read nothing. The channel may have hung up already.
/// </summary>
/// <param name="channel">The channel name or uniqueid the command named.</param>
public class AgiChannelNotFoundException(string channel)
    : AgiException($"Asterisk has no channel named '{channel}' (GET FULL VARIABLE replied 200 result=0); nothing was read.")
{
    /// <summary>The channel name or uniqueid the command named.</summary>
    public string Channel { get; } = channel;
}
