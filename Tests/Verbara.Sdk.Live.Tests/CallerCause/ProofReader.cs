using System.Collections;
using System.Reflection;
using Verbara.Sdk.Sessions.Manager;

namespace Verbara.Sdk.Live.Tests.CallerCause;

/// <summary>
/// The engine's own read of the caller-cause proof, called directly for one attachment. An arrival reaches it through
/// Live's delivery, which runs the handlers one at a time and allocates bytes of its own: called directly, reads can
/// overlap, and what one read allocates shows alone.
/// </summary>
/// <remarks>
/// The read and the attachment are private to the manager, so they are found by reflection once, and each call goes
/// through a delegate bound to the attachment, which allocates nothing.
/// </remarks>
internal sealed class ProofReader
{
    private const BindingFlags Members = BindingFlags.Static | BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;

    private readonly Func<CallerCauseProof?> _read;
    private readonly Func<bool> _countHandlerFault;
    private readonly Action _countUnattributedMarker;

    public ProofReader(CallSessionManager manager, string serverId)
    {
        var engine = typeof(CallSessionManager);
        var attachments = (IDictionary)engine.GetField("_serverSubs", Members)!.GetValue(manager)!;
        var attachment = attachments[serverId] ?? throw new InvalidOperationException($"premise: {serverId} is attached");
        var gate = engine.GetNestedType("ServerSubscriptions", Members)!.GetProperty("Gate", Members)!.GetValue(attachment)!;
        var gateType = engine.GetNestedType("AttachmentGate", Members)!;
        _read = engine.GetMethod("ReadCallerCauseProof", Members)!.CreateDelegate<Func<CallerCauseProof?>>(attachment);
        _countHandlerFault = gateType.GetMethod("CountHandlerFault", Members)!.CreateDelegate<Func<bool>>(gate);
        _countUnattributedMarker = gateType.GetMethod("CountUnattributedMarker", Members)!.CreateDelegate<Action>(gate);
    }

    /// <summary>The proof a call that opened now would hold.</summary>
    public CallerCauseProof? Read() => _read();

    /// <summary>Counts a fault of one of the attachment's handlers.</summary>
    public void CountHandlerFault() => _countHandlerFault();

    /// <summary>Counts a marker the attachment could place on no call.</summary>
    public void CountUnattributedMarker() => _countUnattributedMarker();
}
