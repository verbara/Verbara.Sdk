using System.Buffers;
using System.IO.Pipelines;
using System.Text;
using Verbara.Sdk;
using Verbara.Sdk.Attributes;
using Verbara.Sdk.Ami.Actions;
using Verbara.Sdk.Ami.Events;
using Verbara.Sdk.Ami.Generated;
using Verbara.Sdk.Ami.Internal;
using FluentAssertions;

namespace Verbara.Sdk.Ami.Tests.Actions;

public class SprintCActionTests
{
    // ── C1: Voicemail ────────────────────────────────────────────────────────

    [Fact]
    public void VoicemailRefreshAction_ShouldHaveVerbaraMapping()
    {
        var attr = typeof(VoicemailRefreshAction)
            .GetCustomAttributes(typeof(VerbaraMappingAttribute), false);
        attr.Should().ContainSingle()
            .Which.Should().BeOfType<VerbaraMappingAttribute>()
            .Which.Name.Should().Be("VoicemailRefresh");
    }

    [Fact]
    public void VoicemailRefreshAction_ShouldInheritFromManagerAction()
    {
        new VoicemailRefreshAction().Should().BeAssignableTo<ManagerAction>();
    }

    [Fact]
    public void VoicemailRefreshAction_ShouldNotImplementEventGeneratingAction()
    {
        new VoicemailRefreshAction().Should().NotBeAssignableTo<IEventGeneratingAction>();
    }

    [Fact]
    public void VoicemailRefreshAction_ShouldHaveExpectedProperties()
    {
        var action = new VoicemailRefreshAction { Mailbox = "1001", Context = "default" };
        action.Mailbox.Should().Be("1001");
        action.Context.Should().Be("default");
    }

    [Fact]
    public void VoicemailUserStatusAction_ShouldHaveVerbaraMapping()
    {
        var attr = typeof(VoicemailUserStatusAction)
            .GetCustomAttributes(typeof(VerbaraMappingAttribute), false);
        attr.Should().ContainSingle()
            .Which.Should().BeOfType<VerbaraMappingAttribute>()
            .Which.Name.Should().Be("VoicemailUserStatus");
    }

    [Fact]
    public void VoicemailUserStatusAction_ShouldImplementEventGeneratingAction()
    {
        new VoicemailUserStatusAction().Should().BeAssignableTo<IEventGeneratingAction>();
    }

    [Fact]
    public void VoicemailUserStatusAction_ShouldHaveExpectedProperties()
    {
        var action = new VoicemailUserStatusAction { Mailbox = "2001", Context = "voicemail" };
        action.Mailbox.Should().Be("2001");
        action.Context.Should().Be("voicemail");
    }

    // ── C2: Presence ─────────────────────────────────────────────────────────

    [Fact]
    public void PresenceStateAction_ShouldHaveVerbaraMapping()
    {
        var attr = typeof(PresenceStateAction)
            .GetCustomAttributes(typeof(VerbaraMappingAttribute), false);
        attr.Should().ContainSingle()
            .Which.Should().BeOfType<VerbaraMappingAttribute>()
            .Which.Name.Should().Be("PresenceState");
    }

    [Fact]
    public void PresenceStateAction_ShouldInheritFromManagerAction()
    {
        new PresenceStateAction().Should().BeAssignableTo<ManagerAction>();
    }

    [Fact]
    public void PresenceStateAction_ShouldNotImplementEventGeneratingAction()
    {
        new PresenceStateAction().Should().NotBeAssignableTo<IEventGeneratingAction>();
    }

    [Fact]
    public void PresenceStateAction_ShouldHaveProviderProperty()
    {
        var action = new PresenceStateAction { Provider = "CustomPresence:1234" };
        action.Provider.Should().Be("CustomPresence:1234");
    }

    [Fact]
    public void PresenceStateListAction_ShouldHaveVerbaraMapping()
    {
        var attr = typeof(PresenceStateListAction)
            .GetCustomAttributes(typeof(VerbaraMappingAttribute), false);
        attr.Should().ContainSingle()
            .Which.Should().BeOfType<VerbaraMappingAttribute>()
            .Which.Name.Should().Be("PresenceStateList");
    }

    [Fact]
    public void PresenceStateListAction_ShouldImplementEventGeneratingAction()
    {
        new PresenceStateListAction().Should().BeAssignableTo<IEventGeneratingAction>();
    }

    // ── C3: Queue ────────────────────────────────────────────────────────────

    [Fact]
    public void QueueReloadAction_ShouldHaveVerbaraMapping()
    {
        var attr = typeof(QueueReloadAction)
            .GetCustomAttributes(typeof(VerbaraMappingAttribute), false);
        attr.Should().ContainSingle()
            .Which.Should().BeOfType<VerbaraMappingAttribute>()
            .Which.Name.Should().Be("QueueReload");
    }

    [Fact]
    public void QueueReloadAction_ShouldInheritFromManagerAction()
    {
        new QueueReloadAction().Should().BeAssignableTo<ManagerAction>();
    }

    [Fact]
    public void QueueReloadAction_ShouldNotImplementEventGeneratingAction()
    {
        new QueueReloadAction().Should().NotBeAssignableTo<IEventGeneratingAction>();
    }

    [Fact]
    public void QueueReloadAction_ShouldHaveExpectedProperties()
    {
        var action = new QueueReloadAction
        {
            Queue = "sales",
            Members = "yes",
            Rules = "yes",
            Parameters = "yes"
        };
        action.Queue.Should().Be("sales");
        action.Members.Should().Be("yes");
        action.Rules.Should().Be("yes");
        action.Parameters.Should().Be("yes");
    }

    [Fact]
    public void QueueRuleAction_ShouldHaveVerbaraMapping()
    {
        var attr = typeof(QueueRuleAction)
            .GetCustomAttributes(typeof(VerbaraMappingAttribute), false);
        attr.Should().ContainSingle()
            .Which.Should().BeOfType<VerbaraMappingAttribute>()
            .Which.Name.Should().Be("QueueRule");
    }

    [Fact]
    public void QueueRuleAction_ShouldImplementEventGeneratingAction()
    {
        new QueueRuleAction().Should().BeAssignableTo<IEventGeneratingAction>();
    }

    [Fact]
    public void QueueRuleAction_ShouldHaveRuleProperty()
    {
        var action = new QueueRuleAction { Rule = "myrule" };
        action.Rule.Should().Be("myrule");
    }

    // ── C4: Database ─────────────────────────────────────────────────────────

    [Fact]
    public void DbGetTreeAction_ShouldHaveVerbaraMapping()
    {
        var attr = typeof(DbGetTreeAction)
            .GetCustomAttributes(typeof(VerbaraMappingAttribute), false);
        attr.Should().ContainSingle()
            .Which.Should().BeOfType<VerbaraMappingAttribute>()
            .Which.Name.Should().Be("DBGetTree");
    }

    [Fact]
    public void DbGetTreeAction_ShouldImplementEventGeneratingAction()
    {
        new DbGetTreeAction().Should().BeAssignableTo<IEventGeneratingAction>();
    }

    [Fact]
    public void DbGetTreeAction_ShouldHaveExpectedProperties()
    {
        var action = new DbGetTreeAction { Family = "myfamily", Key = "mykey" };
        action.Family.Should().Be("myfamily");
        action.Key.Should().Be("mykey");
    }

    // ── C5: Miscellaneous ────────────────────────────────────────────────────

    [Fact]
    public void CoreShowChannelMapAction_ShouldHaveVerbaraMapping()
    {
        var attr = typeof(CoreShowChannelMapAction)
            .GetCustomAttributes(typeof(VerbaraMappingAttribute), false);
        attr.Should().ContainSingle()
            .Which.Should().BeOfType<VerbaraMappingAttribute>()
            .Which.Name.Should().Be("CoreShowChannelMap");
    }

    [Fact]
    public void CoreShowChannelMapAction_ShouldImplementEventGeneratingAction()
    {
        new CoreShowChannelMapAction().Should().BeAssignableTo<IEventGeneratingAction>();
    }

    [Fact]
    public void CoreShowChannelMapAction_ShouldHaveChannelProperty()
    {
        var action = new CoreShowChannelMapAction { Channel = "PJSIP/1001-00000001" };
        action.Channel.Should().Be("PJSIP/1001-00000001");
    }

    [Fact]
    public void SendFlashAction_ShouldHaveVerbaraMapping()
    {
        var attr = typeof(SendFlashAction)
            .GetCustomAttributes(typeof(VerbaraMappingAttribute), false);
        attr.Should().ContainSingle()
            .Which.Should().BeOfType<VerbaraMappingAttribute>()
            .Which.Name.Should().Be("SendFlash");
    }

    [Fact]
    public async Task SendFlashAction_ShouldWriteSendFlashOnTheWire_WhenSerializedAsAConnectionSendsIt()
    {
        // The path AmiConnection takes for every send: the generated serializer names the action and
        // yields its fields, and the protocol writer encodes them. Asterisk registers the manager action
        // as SendFlash and answers any other name with "Invalid/unknown command".
        var action = new SendFlashAction { Channel = "Local/100@default-00000000;2" };
        var pipe = new Pipe();
        var writer = new AmiProtocolWriter(pipe.Writer);

        await writer.WriteActionAsync(
            GeneratedActionSerializer.GetActionName(action), "flash-1", GeneratedActionSerializer.Serialize(action), cancellationToken: TestContext.Current.CancellationToken);

        await pipe.Writer.CompleteAsync();
        var result = await pipe.Reader.ReadAsync(TestContext.Current.CancellationToken);
        var wire = Encoding.UTF8.GetString(result.Buffer.ToArray());
        wire.Should().Be("Action: SendFlash\r\nActionID: flash-1\r\nChannel: Local/100@default-00000000;2\r\n\r\n");
    }

    [Fact]
    public async Task SendFlashAction_ShouldWriteReceiveAfterChannel_WhenReceiveIsSet()
    {
        // Asterisk's SendFlash reads Receive: with true the flash lands on the named channel instead of its peer
        // (measured on 20.20.1, 22.12.0, 23.6.0 and 24.0.0). The field is written only when set, after Channel.
        var action = new SendFlashAction { Channel = "PJSIP/flash-00000000", Receive = true };
        var pipe = new Pipe();
        var writer = new AmiProtocolWriter(pipe.Writer);

        await writer.WriteActionAsync(
            GeneratedActionSerializer.GetActionName(action), "flash-2", GeneratedActionSerializer.Serialize(action), cancellationToken: TestContext.Current.CancellationToken);

        await pipe.Writer.CompleteAsync();
        var result = await pipe.Reader.ReadAsync(TestContext.Current.CancellationToken);
        var wire = Encoding.UTF8.GetString(result.Buffer.ToArray());
        wire.Should().Be("Action: SendFlash\r\nActionID: flash-2\r\nChannel: PJSIP/flash-00000000\r\nReceive: true\r\n\r\n");
    }

    [Fact]
    public void SendFlashAction_ShouldWriteReceiveFalse_WhenReceiveIsFalse()
    {
        var fields = GeneratedActionSerializer.Serialize(new SendFlashAction { Channel = "PJSIP/flash-00000000", Receive = false });

        fields.Should().Equal(
            new KeyValuePair<string, string>("Channel", "PJSIP/flash-00000000"),
            new KeyValuePair<string, string>("Receive", "false"));
    }

    [Fact]
    public void SendFlashAction_ShouldInheritFromManagerAction()
    {
        new SendFlashAction().Should().BeAssignableTo<ManagerAction>();
    }

    [Fact]
    public void SendFlashAction_ShouldNotImplementEventGeneratingAction()
    {
        new SendFlashAction().Should().NotBeAssignableTo<IEventGeneratingAction>();
    }

    [Fact]
    public void SendFlashAction_ShouldHaveChannelProperty()
    {
        var action = new SendFlashAction { Channel = "DAHDI/1-1" };
        action.Channel.Should().Be("DAHDI/1-1");
    }

    [Fact]
    public void DialplanExtensionAddAction_ShouldHaveVerbaraMapping()
    {
        var attr = typeof(DialplanExtensionAddAction)
            .GetCustomAttributes(typeof(VerbaraMappingAttribute), false);
        attr.Should().ContainSingle()
            .Which.Should().BeOfType<VerbaraMappingAttribute>()
            .Which.Name.Should().Be("DialplanExtensionAdd");
    }

    [Fact]
    public void DialplanExtensionAddAction_ShouldInheritFromManagerAction()
    {
        new DialplanExtensionAddAction().Should().BeAssignableTo<ManagerAction>();
    }

    [Fact]
    public void DialplanExtensionAddAction_ShouldNotImplementEventGeneratingAction()
    {
        new DialplanExtensionAddAction().Should().NotBeAssignableTo<IEventGeneratingAction>();
    }

    [Fact]
    public void DialplanExtensionAddAction_ShouldHaveExpectedProperties()
    {
        var action = new DialplanExtensionAddAction
        {
            Context = "default",
            Extension = "1000",
            Priority = 1,
            Application = "Dial",
            ApplicationData = "PJSIP/1000",
            Replace = true
        };
        action.Context.Should().Be("default");
        action.Extension.Should().Be("1000");
        action.Priority.Should().Be(1);
        action.Application.Should().Be("Dial");
        action.ApplicationData.Should().Be("PJSIP/1000");
        action.Replace.Should().BeTrue();
    }

    [Fact]
    public void DialplanExtensionRemoveAction_ShouldHaveVerbaraMapping()
    {
        var attr = typeof(DialplanExtensionRemoveAction)
            .GetCustomAttributes(typeof(VerbaraMappingAttribute), false);
        attr.Should().ContainSingle()
            .Which.Should().BeOfType<VerbaraMappingAttribute>()
            .Which.Name.Should().Be("DialplanExtensionRemove");
    }

    [Fact]
    public void DialplanExtensionRemoveAction_ShouldInheritFromManagerAction()
    {
        new DialplanExtensionRemoveAction().Should().BeAssignableTo<ManagerAction>();
    }

    [Fact]
    public void DialplanExtensionRemoveAction_ShouldNotImplementEventGeneratingAction()
    {
        new DialplanExtensionRemoveAction().Should().NotBeAssignableTo<IEventGeneratingAction>();
    }

    [Fact]
    public void DialplanExtensionRemoveAction_ShouldHaveExpectedProperties()
    {
        var action = new DialplanExtensionRemoveAction
        {
            Context = "default",
            Extension = "1000",
            Priority = 1
        };
        action.Context.Should().Be("default");
        action.Extension.Should().Be("1000");
        action.Priority.Should().Be(1);
    }

    // ── Response Events ──────────────────────────────────────────────────────

    [Fact]
    public void QueueRuleEvent_ShouldHaveVerbaraMapping()
    {
        var attr = typeof(QueueRuleEvent)
            .GetCustomAttributes(typeof(VerbaraMappingAttribute), false);
        attr.Should().ContainSingle()
            .Which.Should().BeOfType<VerbaraMappingAttribute>()
            .Which.Name.Should().Be("QueueRule");
    }

    [Fact]
    public void QueueRuleListCompleteEvent_ShouldHaveVerbaraMapping()
    {
        var attr = typeof(QueueRuleListCompleteEvent)
            .GetCustomAttributes(typeof(VerbaraMappingAttribute), false);
        attr.Should().ContainSingle()
            .Which.Should().BeOfType<VerbaraMappingAttribute>()
            .Which.Name.Should().Be("QueueRuleListComplete");
    }

    [Fact]
    public void DbGetTreeResponseEvent_ShouldHaveVerbaraMapping()
    {
        var attr = typeof(DbGetTreeResponseEvent)
            .GetCustomAttributes(typeof(VerbaraMappingAttribute), false);
        attr.Should().ContainSingle()
            .Which.Should().BeOfType<VerbaraMappingAttribute>()
            .Which.Name.Should().Be("DBGetTreeResponse");
    }

    [Fact]
    public void CoreShowChannelMapCompleteEvent_ShouldHaveVerbaraMapping()
    {
        var attr = typeof(CoreShowChannelMapCompleteEvent)
            .GetCustomAttributes(typeof(VerbaraMappingAttribute), false);
        attr.Should().ContainSingle()
            .Which.Should().BeOfType<VerbaraMappingAttribute>()
            .Which.Name.Should().Be("CoreShowChannelMapComplete");
    }
}
