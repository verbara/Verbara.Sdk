using Verbara.Sdk;

namespace Verbara.Sdk.Agi.Server;

public class AgiException(string message, Exception? innerException = null)
    : AsteriskException(message, innerException);

public class AgiHangupException : AgiException
{
    public AgiHangupException(string message = "Channel hung up")
        : base(message)
    {
    }

    // The channel hung up, and innerException is how the connection failed afterwards: a reset or an I/O error read
    // after Asterisk's HANGUP notice. Internal: a public overload would sit beside the optional-parameter one (RS0027).
    internal AgiHangupException(string message, Exception? innerException)
        : base(message, innerException)
    {
    }
}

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
/// Asterisk has, almost certainly, no channel by the name or uniqueid a <c>GET FULL VARIABLE</c> named: it replied
/// <c>200 result=0</c> and read nothing. Asterisk sends that reply to this command when the channel does not exist, and
/// also when it cannot allocate the buffer for the expansion, which this reply cannot tell apart. The channel may have
/// hung up already.
/// </summary>
/// <param name="channel">The channel name or uniqueid the command named.</param>
public class AgiChannelNotFoundException(string channel)
    : AgiException($"Asterisk has no channel named '{channel}' (GET FULL VARIABLE replied 200 result=0); nothing was read.")
{
    /// <summary>The channel name or uniqueid the command named.</summary>
    public string Channel { get; } = channel;
}
