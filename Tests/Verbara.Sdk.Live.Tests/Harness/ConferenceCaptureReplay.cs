using System.Text;
using System.Threading.Channels;
using Verbara.Sdk.Ami.Events;
using Verbara.Sdk.Live.Server;

namespace Verbara.Sdk.Live.Tests.Harness;

/// <summary>One frame of a capture, as Asterisk wrote it: its bytes, its step and its headers.</summary>
/// <param name="Step">The <c>Step</c> of the last <c>CaptureMarker</c> before it, or <see langword="null"/>.</param>
/// <param name="Text">The frame's bytes, its blank-line terminator included, never rewritten.</param>
/// <param name="Headers">The frame's headers; the first occurrence of a name wins.</param>
internal sealed record CapturedFrame(string? Step, string Text, IReadOnlyDictionary<string, string> Headers)
{
    public string? EventType => Headers.GetValueOrDefault("Event");

    public bool IsResponse => Headers.ContainsKey("Response");

    public string? ActionId => Headers.GetValueOrDefault("ActionID");

    public string? Header(string name) => Headers.GetValueOrDefault(name);

    public bool Is(string eventType) => string.Equals(EventType, eventType, StringComparison.Ordinal);
}

/// <summary>
/// The <c>conference-relief-cause</c> captures (<c>Recordings/asterisk-ami/</c> of the sessions functional suite): an
/// anchor participant joins <c>capture-room</c>, then one iteration each of an inbound and an outbound relief by an
/// <c>INVITE</c> with <c>Replaces</c> (<c>R1</c>, <c>R2</c>), two attended transfers by <c>REFER</c> (<c>R3</c>,
/// <c>R4</c>) and four normal exits (<c>N1</c> BYE, <c>N4</c> AMI <c>Hangup</c> requested with <c>Cause: 0</c>,
/// <c>N5</c> with <c>Cause: 17</c>, <c>N9</c> RTP timeout). After every step the capture tap listed the room
/// (<c>ConfbridgeList</c>, 1.0 s after the step's exit); those answers stay in the file.
/// </summary>
internal static class ConferenceReliefCapture
{
    public const string Room = "capture-room";
    public const string AnchorStep = "anchor-join";
    public const string InboundRelief = "R1-replaces-invite-inbound-1";
    public const string OutboundRelief = "R2-replaces-invite-outbound-1";
    public const string ReferNamingParticipant = "R3-refer-replaces-names-participant-1";
    public const string ReferFromParticipant = "R4-refer-replaces-from-participant-1";
    public const string ByeInbound = "N1-bye-inbound-1";
    public const string AmiHangupCause0 = "N4-ami-hangup-cause0-1";
    public const string AmiHangupCause17 = "N5-ami-hangup-cause17-1";
    public const string RtpTimeout = "N9-rtp-timeout-1";

    /// <summary>One capture per image of the CI matrix, by digest (the folder's README).</summary>
    public static readonly IReadOnlyList<string> Fixtures =
    [
        "conference-relief-cause-asterisk-22.12.0.raw",
        "conference-relief-cause-asterisk-23.6.0.raw",
        "conference-relief-cause-asterisk-24.0.0.raw",
    ];

    public static byte[] Bytes(string fixture)
    {
        var path = Path.Join(AppContext.BaseDirectory, "Recordings", "asterisk-ami", fixture);
        return File.Exists(path)
            ? File.ReadAllBytes(path)
            : throw new FileNotFoundException($"Capture '{fixture}' is not in the test output.", path);
    }

    public static IReadOnlyList<CapturedFrame> Read(string fixture) => Parse(Bytes(fixture));

    /// <summary>
    /// Cuts the capture into its frames, byte for byte: the banner line is skipped, and each frame keeps its own
    /// <c>\r\n\r\n</c>. Nothing is decoded into an event object here, so nothing can be re-encoded.
    /// </summary>
    public static IReadOnlyList<CapturedFrame> Parse(byte[] capture)
    {
        // Latin-1 maps every byte to one char, so the text written back is the bytes read.
        var text = Encoding.Latin1.GetString(capture);
        var start = text.IndexOf("\r\n", StringComparison.Ordinal) + 2;
        var frames = new List<CapturedFrame>();
        string? step = null;
        while (start < text.Length)
        {
            var end = text.IndexOf("\r\n\r\n", start, StringComparison.Ordinal);
            if (end < 0)
                break;

            var frameText = text[start..(end + 4)];
            start = end + 4;
            var headers = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var line in frameText.Split("\r\n"))
            {
                var colon = line.IndexOf(": ", StringComparison.Ordinal);
                if (colon > 0)
                    headers.TryAdd(line[..colon], line[(colon + 2)..]);
            }

            if (headers.GetValueOrDefault("UserEvent") == "CaptureMarker" && headers.ContainsKey("ActionID"))
                step = headers.GetValueOrDefault("Step");
            frames.Add(new CapturedFrame(step, frameText, headers));
        }

        return frames;
    }

    /// <summary>The frames of <paramref name="step"/>, its marker excluded.</summary>
    public static IReadOnlyList<CapturedFrame> Of(IReadOnlyList<CapturedFrame> frames, string step) =>
        [.. frames.Where(f => f.Step == step && f.Header("UserEvent") != "CaptureMarker")];
}

/// <summary>
/// Replays steps of a capture into a live <see cref="VerbaraServer"/> over a real AMI connection: the live frames of
/// each step are written to the session byte for byte, in capture order, and a <c>ConfbridgeList</c> the SDK sends is
/// answered only from the capture, with the answer the tap received for that step, at the place it holds in the
/// stream. The one change to those answer frames is their <c>ActionID</c>, set to the one the SDK's request carried.
/// </summary>
/// <remarks>
/// The tap's own action answers are not delivered, except a <c>ConfbridgeList</c> answer the SDK asked for. A request
/// the capture holds no answer for, after the replay, is reported by <see cref="AssertEveryRequestAnswered"/>.
/// </remarks>
internal sealed class ConferenceCaptureReplay : IAsyncDisposable
{
    private readonly List<string> _written = [];
    private readonly Channel<string> _requests;
    private int _answered;

    private ConferenceCaptureReplay(Run run, BootingAsterisk peer, Channel<string> requests)
    {
        Run = run;
        Peer = peer;
        _requests = requests;
    }

    public Run Run { get; }

    public BootingAsterisk Peer { get; }

    public VerbaraServer Server => Run.Server;

    /// <summary>Every frame written to the session, in order, as written.</summary>
    public IReadOnlyList<string> Written => _written;

    /// <summary>How many of the SDK's <c>ConfbridgeList</c> requests were answered from the capture.</summary>
    public int Answered => _answered;

    public static Task<ConferenceCaptureReplay> StartAsync() => StartAsync([]);

    /// <summary>
    /// Starts the server over a peer that lists <paramref name="atStartup"/> to the server's first load, so the table
    /// starts as a load leaves it (every participant admitted by a listing, none by a join). Every later
    /// <c>ConfbridgeList</c> is answered by the replay from the capture.
    /// </summary>
    public static async Task<ConferenceCaptureReplay> StartAsync(IReadOnlyList<ListedRoom> atStartup)
    {
        var peer = new BootingAsterisk { BootedAtLogin = true, Rooms = atStartup };
        var requests = Channel.CreateUnbounded<string>();
        // With nothing to list at startup, the replay takes every request at once; otherwise once the first load is done.
        if (atStartup.Count == 0)
            peer.ConfbridgeListTaken = (actionId, _) => requests.Writer.WriteAsync(actionId).AsTask();
        var run = await Run.StartAsync(peer);
        if (atStartup.Count > 0)
        {
            try
            {
                await run.ServerLog.Logged("[LIVE] State loaded", 1).WaitAsync(Run.Bound);
            }
            catch
            {
                await run.DisposeAsync();
                throw;
            }

            peer.Rooms = [];
            // The SDK's ConfbridgeList is answered by the replay from the capture, never by the peer: the peer hands
            // over each request's ActionID once it has read it.
            peer.ConfbridgeListTaken = (actionId, _) => requests.Writer.WriteAsync(actionId).AsTask();
        }

        return new ConferenceCaptureReplay(run, peer, requests);
    }

    /// <summary>
    /// Replays <paramref name="steps"/> of <paramref name="frames"/>. <paramref name="atListing"/> runs at each place the
    /// tap's room listing holds in the stream, once every frame before it is dispatched and, when the SDK asked for the
    /// room's listing, once that listing was answered from the capture and applied.
    /// </summary>
    public async Task ReplayAsync(IReadOnlyList<CapturedFrame> frames, IReadOnlyList<string> steps,
        Action<string>? atListing = null)
    {
        foreach (var step in steps)
        {
            var stepFrames = ConferenceReliefCapture.Of(frames, step);
            var listingIds = stepFrames
                .Where(f => f.Is("ConfbridgeList") || f.Is("ConfbridgeListComplete"))
                .Select(f => f.ActionId)
                .OfType<string>()
                .ToHashSet(StringComparer.Ordinal);
            var answeredIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var frame in stepFrames)
            {
                if (frame.ActionId is not { } actionId)
                {
                    if (!frame.IsResponse)
                        await WriteAsync(frame.Text);
                    continue;
                }

                // The first frame of a tap's room listing marks its place in the stream; its other frames go with it.
                if (!listingIds.Contains(actionId) || !answeredIds.Add(actionId))
                    continue;

                await DispatchedAsync($"before-listing-{actionId}");
                if (!Server.PendingReliefListing(ConferenceReliefCapture.Room).IsCompleted)
                {
                    var requested = await _requests.Reader.ReadAsync().AsTask().WaitAsync(Run.Bound);
                    foreach (var answer in stepFrames.Where(f => f.ActionId == actionId))
                        await WriteAsync(WithActionId(answer.Text, actionId, requested));
                    _answered++;
                    await Server.PendingReliefListing(ConferenceReliefCapture.Room).WaitAsync(Run.Bound);
                }

                atListing?.Invoke(step);
            }

            await DispatchedAsync($"end-of-{step}");
        }
    }

    /// <summary>Fails when the SDK sent a <c>ConfbridgeList</c> the capture did not answer.</summary>
    public void AssertEveryRequestAnswered()
    {
        // Counted when the peer reads the request, before anything answers it.
        var asked = Peer.Asked("ConfbridgeList");
        if (asked != _answered)
        {
            throw new InvalidOperationException(
                $"The SDK sent {asked} ConfbridgeList request(s) and the capture answered {_answered}: a request was not answered from the capture.");
        }
    }

    private static string WithActionId(string frame, string captured, string sent) =>
        frame.Replace($"ActionID: {captured}\r\n", $"ActionID: {sent}\r\n", StringComparison.Ordinal);

    private async Task WriteAsync(string text)
    {
        _written.Add(text);
        if (!await Peer.WriteRawAsync(text))
            throw new InvalidOperationException("The session ended during the replay.");
    }

    /// <summary>Sends a user event after the frames written so far and waits until the connection has dispatched it.</summary>
    public async Task DispatchedAsync(string marker)
    {
        var tail = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var subscription = Run.Connection.Subscribe(new TailObserver(marker, tail));
        await Peer.SendEventAsync("UserEvent", [new("Privilege", "user,all"), new("UserEvent", marker)]);
        await tail.Task.WaitAsync(Run.Bound);
    }

    public ValueTask DisposeAsync() => Run.DisposeAsync();

    private sealed class TailObserver(string userEvent, TaskCompletionSource reached) : IObserver<ManagerEvent>
    {
        public void OnNext(ManagerEvent value)
        {
            if (value is UserEventEvent { UserEvent: var name } && name == userEvent)
                reached.TrySetResult();
        }

        public void OnError(Exception error) { }

        public void OnCompleted() { }
    }
}
