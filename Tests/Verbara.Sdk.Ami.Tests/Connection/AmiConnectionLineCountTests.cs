using System.Globalization;
using Verbara.Sdk.Ami.Actions;
using FluentAssertions;

namespace Verbara.Sdk.Ami.Tests.Connection;

// Asterisk 22.12.0, 23.6.0 and 24.0.0 read a message of up to 128 header lines, the Action and ActionID lines counted,
// and refuse one of 129 lines or more as a whole. The protocol writer refuses such an action before any byte reaches the
// transport. These tests pin what that means for a connection: every public send path surfaces the ArgumentException
// for a typed action that grows past the bound (an Originate with many variables, an UpdateConfig with many
// operations), leaves no pending registration or held lock behind, and the next action on the same connection
// completes. A raw action is refused earlier, where it is built. They share the scripted peer and the checks of the
// line-break tests, which pin the same promise for an action holding a line break.
public sealed partial class AmiConnectionLineBreakTests
{
    private const int MaxLines = 128;

    public static TheoryData<string> OverBoundActions() => new("Originate", "UpdateConfig");

    [Theory]
    [MemberData(nameof(OverBoundActions))]
    public async Task SendActionAsync_ShouldThrowArgumentExceptionAndStayUsable_WhenActionHasMoreThan128Lines(string kind)
    {
        using var cts = new CancellationTokenSource(PipedSocketFactory.ConnectLimit);
        await ConnectWithSuccessfulLoginAsync(cts.Token);

        var act = async () => await _sut.SendActionAsync(CreateOverBoundAction(kind), cts.Token);

        var thrown = (await act.Should().ThrowAsync<ArgumentException>()).Which;
        await ShouldNameTheBoundLeaveNothingBehindAndStayUsableAsync(thrown, cts.Token);
    }

    [Theory]
    [MemberData(nameof(OverBoundActions))]
    public async Task SendActionAsyncOfTResponse_ShouldThrowArgumentExceptionAndStayUsable_WhenActionHasMoreThan128Lines(string kind)
    {
        using var cts = new CancellationTokenSource(PipedSocketFactory.ConnectLimit);
        await ConnectWithSuccessfulLoginAsync(cts.Token);

        var act = async () => await _sut.SendActionAsync<ManagerResponse>(CreateOverBoundAction(kind), cts.Token);

        var thrown = (await act.Should().ThrowAsync<ArgumentException>()).Which;
        await ShouldNameTheBoundLeaveNothingBehindAndStayUsableAsync(thrown, cts.Token);
    }

    [Theory]
    [MemberData(nameof(OverBoundActions))]
    public async Task SendEventGeneratingActionAsync_ShouldThrowArgumentExceptionAndStayUsable_WhenActionHasMoreThan128Lines(string kind)
    {
        using var cts = new CancellationTokenSource(PipedSocketFactory.ConnectLimit);
        await ConnectWithSuccessfulLoginAsync(cts.Token);

        var act = async () =>
        {
            await foreach (var evt in _sut.SendEventGeneratingActionAsync(CreateOverBoundAction(kind), cts.Token))
                Assert.Fail($"A refused action is never sent, so no {evt.EventType} event can answer it.");
        };

        var thrown = (await act.Should().ThrowAsync<ArgumentException>()).Which;
        await ShouldNameTheBoundLeaveNothingBehindAndStayUsableAsync(thrown, cts.Token);
    }

    [Fact]
    public async Task SendActionAsync_ShouldSendTheActionWhole_WhenAnOriginateHasExactly128Lines()
    {
        using var cts = new CancellationTokenSource(PipedSocketFactory.ConnectLimit);
        await ConnectWithSuccessfulLoginAsync(cts.Token);
        var server = Task.Run(async () =>
        {
            var text = await ReadActionAsync(_clientToServer.Reader, cts.Token);
            await WriteResponseAsync(_serverToClient.Writer, "Success", ExtractActionId(text));
            return text;
        }, cts.Token);

        var response = await _sut.SendActionAsync(Originate(OriginateVariablesFor(MaxLines)), cts.Token);
        var sent = await server;

        response.Response.Should().Be("Success");
        sent.Split("\r\n").Length.Should().Be(MaxLines + 2, "128 header lines, the blank line and the empty tail");
        sent.Should().StartWith("Action: Originate\r\nActionID: ").And.EndWith("Variable: v" + (OriginateVariablesFor(MaxLines) - 1).ToString(CultureInfo.InvariantCulture) + "=1\r\n\r\n");
    }

    // Action, ActionID, Channel, Context, Exten and Priority are six lines; each variable adds one.
    private const int OriginateFixedLines = 6;

    private static int OriginateVariablesFor(int lines) => lines - OriginateFixedLines;

    private static OriginateAction Originate(int variables)
    {
        var originate = new OriginateAction { Channel = "PJSIP/2000", Context = "default", Exten = "100", Priority = 1 };
        for (var i = 0; i < variables; i++)
            originate.SetVariable("v" + i.ToString(CultureInfo.InvariantCulture), "1");
        return originate;
    }

    private static ManagerAction CreateOverBoundAction(string kind)
    {
        switch (kind)
        {
            case "Originate":
                return Originate(OriginateVariablesFor(MaxLines + 1));
            case "UpdateConfig":
                // Action, ActionID, SrcFilename and DstFilename, then four lines per append: 4 + 4 × 32 = 132 lines.
                var update = new UpdateConfigAction { SrcFilename = "extensions.conf", DstFilename = "extensions.conf" };
                for (var i = 0; i < 32; i++)
                    update.AddAppend("general", "v" + i.ToString(CultureInfo.InvariantCulture), "1");
                return update;
            default:
                throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unknown action.");
        }
    }

    private async Task ShouldNameTheBoundLeaveNothingBehindAndStayUsableAsync(ArgumentException thrown, CancellationToken ct)
    {
        thrown.Message.Should().Contain(MaxLines.ToString(CultureInfo.InvariantCulture));
        await ShouldLeaveNothingBehindAndStayUsableAsync(thrown, ct);
    }
}
