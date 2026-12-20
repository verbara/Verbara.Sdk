using Verbara.Sdk.TestInfrastructure.WebSocket;
using FluentAssertions;
using FluentAssertions.Execution;
using Xunit;

namespace Verbara.Sdk.VoiceAi.Stt.Tests.Helpers;

/// <summary>
/// A vendor that goes silent after the end of input, with its connection still open, on the system
/// clock: each of the four WebSocket recognizers ends the stream as a
/// <see cref="SpeechProviderFailureSignal.Transport"/> failure within the silence bound plus a stated
/// margin, and never parks the caller.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="SpeechRecognizerEndOfInputBoundTests"/> pins the same ending on a manual clock, which
/// proves the logic and never the wiring: nothing there shows that the bound a recognizer builds runs
/// on the clock the recognizer gets by default, or that the abort it triggers reaches a real socket
/// read. Here nothing is moved by hand. The recognizer is given no clock, so it keeps its own default;
/// the vendor is the in-process peer on a loopback socket, and the test only waits.
/// </para>
/// <para>
/// The deadline counts from the moment the peer has read the end of input, not from the start of the
/// session, so time spent connecting or streaming audio cannot eat into the margin. The bound itself
/// starts once the recognizer's send of the end of input has returned, which can be slightly before
/// or after the peer reads the frame. A later start only makes the wait measured here longer; the
/// lower check allows <see cref="EarlyTolerance"/> for an earlier start and for the delay between the
/// peer reading the frame and this test taking its timestamp.
/// </para>
/// <para>
/// One class per recognizer, so the four ten-second waits overlap instead of adding up: test cases
/// of one class run one after another, classes run in parallel.
/// </para>
/// </remarks>
public abstract class SpeechRecognizerSilentVendorSystemClockTests
{
    /// <summary>The silence bound every recognizer here applies after its end of input.</summary>
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

    /// <summary>How late after the bound the failure may arrive and still count as the bound's.</summary>
    private static readonly TimeSpan Margin = TimeSpan.FromSeconds(5);

    /// <summary>How early the failure may appear to arrive, from this test's late timestamp.</summary>
    private static readonly TimeSpan EarlyTolerance = TimeSpan.FromSeconds(1);

    /// <summary>Upper bound on each wait before the silence starts. Reaching it is a failure, never a pace.</summary>
    private static readonly TimeSpan SignalTimeout = TimeSpan.FromSeconds(10);

    /// <summary>The recognizer under test, as <see cref="RecognizerEndOfInputPeers"/> names it.</summary>
    protected abstract string Client { get; }

    [Fact]
    public async Task StreamAsync_ShouldThrowTransportFailureWithinTheBoundAndItsMargin_WhenTheVendorGoesSilentOnTheSystemClock()
    {
        // Arrange — the vendor transcribes the audio, reads the end of input, and then sends nothing
        // and keeps the connection open. The recognizer is given no clock: it runs on its own default.
        var ct = TestContext.Current.CancellationToken;
        await using var peer = RecognizerEndOfInputPeers.Create(Client, EndOfInputPeerMode.NeverAnswer);
        peer.Start();
        var caller = new StreamingCaller(
            RecognizerEndOfInputPeers.CreateRecognizer(Client, peer.Port),
            RecognizerEndOfInputPeers.Frames(25, ct),
            CancellationToken.None);

        await peer.EndOfInputSeen.WaitAsync(SignalTimeout, ct);
        var silenceStarted = TimeProvider.System.GetTimestamp();
        await caller.NextTranscriptAsync().WaitAsync(SignalTimeout, ct);

        // Act — wait for the stream to end, at most the bound plus the margin after the end of input.
        var remaining = Bound + Margin - TimeProvider.System.GetElapsedTime(silenceStarted);
        if (remaining < TimeSpan.Zero) remaining = TimeSpan.Zero;
        var ending = await Record.ExceptionAsync(() => caller.Run.WaitAsync(remaining, ct));
        var elapsed = TimeProvider.System.GetElapsedTime(silenceStarted);

        // Assert
        var failure = ending.Should().BeOfType<SpeechProviderFailureException>(
            "a vendor silent for the bound after the end of input is a failure, and the caller is not held past it").Subject;
        using (new AssertionScope())
        {
            failure.Signal.Should().Be(SpeechProviderFailureSignal.Transport);
            failure.Provider.Should().Be(Client);
            failure.InnerException.Should().BeOfType<TimeoutException>()
                .Which.Message.Should().Contain(Client, "the timeout names the provider that went silent");
            elapsed.Should().BeGreaterThanOrEqualTo(
                Bound - EarlyTolerance, "the bound, not an earlier failure, ended the session");
            caller.Transcripts.Should().Equal(["hello"], "the item sent before the end of input was delivered");
        }
    }
}

/// <summary>Deepgram's recognizer against a vendor that goes silent after <c>CloseStream</c>.</summary>
public sealed class DeepgramSilentVendorSystemClockTests : SpeechRecognizerSilentVendorSystemClockTests
{
    protected override string Client => "Deepgram";
}

/// <summary>AssemblyAI's recognizer against a vendor that goes silent after <c>Terminate</c>.</summary>
public sealed class AssemblyAiSilentVendorSystemClockTests : SpeechRecognizerSilentVendorSystemClockTests
{
    protected override string Client => "AssemblyAI";
}

/// <summary>Cartesia's recognizer against a vendor that goes silent after <c>done</c>.</summary>
public sealed class CartesiaSilentVendorSystemClockTests : SpeechRecognizerSilentVendorSystemClockTests
{
    protected override string Client => "Cartesia";
}

/// <summary>Speechmatics' recognizer against a vendor that goes silent after <c>EndOfStream</c>.</summary>
public sealed class SpeechmaticsSilentVendorSystemClockTests : SpeechRecognizerSilentVendorSystemClockTests
{
    protected override string Client => "Speechmatics";
}
