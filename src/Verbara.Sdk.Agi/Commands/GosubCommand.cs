namespace Verbara.Sdk.Agi.Commands;

/// <summary>AGI command: GOSUB context extension priority [optional-arg]</summary>
/// <remarks>
/// Asterisk answers with an interim <c>100 result=0 Trying...</c> line as the subroutine starts, which the reader skips,
/// and then the reply: <c>200 result=0 Gosub complete</c> once the subroutine returns, so sending this command waits for
/// the subroutine to finish. A subroutine that hangs the channel up instead of returning is answered
/// <c>200 result=0 Gosub complete (abnormal exit)</c>, followed by the <c>HANGUP</c> notice, which the next read records
/// in <see cref="Server.AgiChannel.HangupNoticeReceived"/>. A context, priority or label that does not exist is answered
/// <c>200 result=-1 Gosub label not found</c>, with no interim line.
/// </remarks>
public sealed class GosubCommand : AgiCommandBase
{
    public string? Context { get; set; }
    public string? Extension { get; set; }
    public string? Priority { get; set; }
    public string? OptionalArg { get; set; }

    public override string BuildCommand() =>
        OptionalArg is not null
            ? $"GOSUB {AgiArgument.Quote(Context)} {AgiArgument.Quote(Extension)} {AgiArgument.Quote(Priority)} {AgiArgument.Quote(OptionalArg)}"
            : $"GOSUB {AgiArgument.Quote(Context)} {AgiArgument.Quote(Extension)} {AgiArgument.Quote(Priority)}";
}
