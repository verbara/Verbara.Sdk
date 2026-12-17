using System.Diagnostics.Tracing;

namespace Verbara.Sdk.Ari.Tests.TestSupport;

/// <summary>
/// Runs an action at the one point of a WebSocket dial nothing else reaches: the upgrade has been answered and accepted, and
/// the <see cref="System.Net.WebSockets.ClientWebSocket"/> does not hold the open connection yet. The runtime traces the
/// construction of the socket there, on the dialling thread. A test asserts that the action ran: a runtime that no longer
/// traces it makes the test fail, not pass.
/// </summary>
internal sealed class DialCompletionHook : EventListener
{
    private const string WebSocketTrace = "Private.InternalDiagnostics.System.Net.WebSockets";

    // Flows with the dial, so another test's dial and the far end's own socket never run it. Static: the base constructor
    // reports the existing sources before an instance field would be set.
    private static readonly AsyncLocal<Action?> Next = new();

    /// <summary>Runs once, when the next dial started from this flow completes.</summary>
    public static void OnNextCompletion(Action action) => Next.Value = action;

    protected override void OnEventSourceCreated(EventSource eventSource)
    {
        if (eventSource.Name == WebSocketTrace)
            EnableEvents(eventSource, EventLevel.Informational, EventKeywords.All);
    }

    protected override void OnEventWritten(EventWrittenEventArgs eventData)
    {
        if (eventData.EventName != "Associate" || Next?.Value is not { } action)
            return;

        Next.Value = null;
        action();
    }
}
