using System.Globalization;
using FluentAssertions;
using Verbara.Sdk.Ami.Actions;

namespace Verbara.Sdk.Ami.Tests.Actions;

/// <summary>
/// A raw action is validated where it is built: its name is ASCII letters and digits, a key is ASCII letters, digits,
/// <c>-</c>, <c>_</c>, <c>(</c> or <c>)</c> and never <c>Action</c> or <c>ActionID</c>, and a value holds no line break.
/// A refused <see cref="RawAction.Add"/> leaves the fields as they were and never echoes the value.
/// </summary>
public sealed class RawActionTests
{
    // Rejected values are built from these runs so a fragment of them in a message is detectable.
    private const string Head = "7qz9xw";
    private const string Tail = "3jkvb5";

    [Theory]
    [InlineData("Ping: x")]
    [InlineData("Pi ng")]
    [InlineData("Ping\r\nAction: Logoff")]
    [InlineData("Ping\n")]
    [InlineData("Ping\r")]
    [InlineData("")]
    [InlineData("Ping-x")]
    [InlineData("Ping_x")]
    [InlineData("Pïng")]
    [InlineData("Ping\t")]
    public void Constructor_ShouldThrowArgumentExceptionNamingTheName_WhenNameIsNotAsciiLettersAndDigits(string name)
    {
        var act = () => new RawAction(name);

        act.Should().Throw<ArgumentException>().Which.ParamName.Should().Be("name");
    }

    [Fact]
    public void Constructor_ShouldThrowArgumentException_WhenNameIsNull()
    {
        var act = () => new RawAction(null!);

        act.Should().Throw<ArgumentException>().Which.ParamName.Should().Be("name");
    }

    [Theory]
    [InlineData("Ping")]
    [InlineData("pInG")]
    [InlineData("devicestatelist")]
    [InlineData("DAHDIDNDon")]
    [InlineData("LoggerRotate")]
    public void Constructor_ShouldKeepTheNameExactlyAsGiven_WhenNameIsAsciiLettersAndDigits(string name)
    {
        var action = new RawAction(name);

        action.Name.Should().Be(name);
        action.Fields.Should().BeEmpty();
        action.ActionId.Should().BeNull();
    }

    [Theory]
    [InlineData("Channel: x")]
    [InlineData("")]
    [InlineData("Action")]
    [InlineData("action")]
    [InlineData("ACTION")]
    [InlineData("ActionID")]
    [InlineData("actionid")]
    [InlineData("ACTIONID")]
    [InlineData("Act ion")]
    [InlineData("Channel\r\nAction: Logoff")]
    [InlineData("Channel\n")]
    [InlineData("Var.1")]
    [InlineData("Kéy")]
    public void Add_ShouldThrowArgumentExceptionAndLeaveFieldsUnchanged_WhenKeyIsRefused(string key)
    {
        var action = new RawAction("ListCategories").Add("Filename", "manager.conf");

        var act = () => action.Add(key, Head + Tail);

        var thrown = act.Should().Throw<ArgumentException>().Which;
        thrown.ParamName.Should().Be("key");
        thrown.Message.Should().NotContain(Head).And.NotContain(Tail);
        action.Fields.Should().Equal(new[] { new KeyValuePair<string, string>("Filename", "manager.conf") });
    }

    [Fact]
    public void Add_ShouldThrowArgumentExceptionAndLeaveFieldsUnchanged_WhenKeyIsNull()
    {
        var action = new RawAction("ListCategories").Add("Filename", "manager.conf");

        var act = () => action.Add(null!, "x");

        act.Should().Throw<ArgumentException>().Which.ParamName.Should().Be("key");
        action.Fields.Should().ContainSingle();
    }

    [Theory]
    [InlineData("\r")]
    [InlineData("\n")]
    [InlineData("\r\n")]
    public void Add_ShouldThrowArgumentExceptionNamingTheKeyWithoutTheValue_WhenValueHoldsALineBreak(string lineBreak)
    {
        var action = new RawAction("DAHDIDNDon").Add("DAHDIChannel", "1");

        var act = () => action.Add("Secret", Head + lineBreak + Tail);

        var thrown = act.Should().Throw<ArgumentException>().Which;
        thrown.ParamName.Should().Be("value");
        thrown.Message.Should().Contain("Secret").And.NotContain(Head).And.NotContain(Tail);
        action.Fields.Should().Equal(new[] { new KeyValuePair<string, string>("DAHDIChannel", "1") });
    }

    [Theory]
    [InlineData("start")]
    [InlineData("middle")]
    [InlineData("end")]
    public void Add_ShouldThrowArgumentExceptionNamingTheKeyWithoutTheValue_WhenValueHoldsANul(string position)
    {
        var action = new RawAction("DAHDIDNDon").Add("DAHDIChannel", "1");
        var value = position switch
        {
            "start" => "\0" + Head + Tail,
            "middle" => Head + "\0" + Tail,
            _ => Head + Tail + "\0",
        };

        var act = () => action.Add("Secret", value);

        var thrown = act.Should().Throw<ArgumentException>().Which;
        thrown.ParamName.Should().Be("value");
        thrown.Message.Should().Contain("Secret").And.Contain("NUL").And.NotContain(Head).And.NotContain(Tail);
        action.Fields.Should().Equal(new[] { new KeyValuePair<string, string>("DAHDIChannel", "1") });
    }

    // Asterisk 22.12.0, 23.6.0 and 24.0.0 read a header line of up to 1022 UTF-8 bytes (key, ": " and value).
    [Fact]
    public void Add_ShouldAcceptTheField_WhenItsLineIs1022Bytes()
    {
        var action = new RawAction("UserEvent");
        var value = Head + new string('x', 1022 - "Data: ".Length - Head.Length - Tail.Length) + Tail;

        action.Add("Data", value);

        action.Fields.Should().Equal(new[] { new KeyValuePair<string, string>("Data", value) });
    }

    [Theory]
    [InlineData("", 1023)]
    [InlineData("", 4096)]
    [InlineData("é", 1023)]
    [InlineData("€", 1023)]
    public void Add_ShouldThrowArgumentExceptionNamingTheKeyWithoutTheValue_WhenItsLineIsLongerThan1022Bytes(
        string lastCharacter, int lineBytes)
    {
        var action = new RawAction("UserEvent").Add("UserEvent", "Probe");
        var asciiBytes = lineBytes - "Data: ".Length - System.Text.Encoding.UTF8.GetByteCount(lastCharacter);
        var value = Head + new string('x', asciiBytes - Head.Length - Tail.Length) + Tail + lastCharacter;

        var act = () => action.Add("Data", value);

        var thrown = act.Should().Throw<ArgumentException>().Which;
        thrown.ParamName.Should().Be("value");
        thrown.Message.Should().Contain("Data").And.Contain("1022").And.NotContain(Head).And.NotContain(Tail);
        action.Fields.Should().Equal(new[] { new KeyValuePair<string, string>("UserEvent", "Probe") });
    }

    [Theory]
    [InlineData(1022, false)]
    [InlineData(1023, true)]
    public void Constructor_ShouldRefuseOnlyPast1022Bytes_WhenTheActionLineIsLong(int lineBytes, bool refused)
    {
        var name = "U" + new string('n', lineBytes - "Action: ".Length - 1);

        var act = () => new RawAction(name);

        if (refused)
            act.Should().Throw<ArgumentException>().Which.ParamName.Should().Be("name");
        else
            act.Should().NotThrow().Which.Name.Should().Be(name);
    }

    [Theory]
    [InlineData(1024)]
    [InlineData(8192)]
    public void Constructor_ShouldThrowNamingTheBoundButNotTheName_WhenTheActionLineIsFarLongerThan1022Bytes(int lineBytes)
    {
        var name = Head + new string('n', lineBytes - "Action: ".Length - Head.Length - Tail.Length) + Tail;

        var act = () => new RawAction(name);

        var thrown = act.Should().Throw<ArgumentException>().Which;
        thrown.ParamName.Should().Be("name");
        thrown.Message.Should().Contain(lineBytes.ToString(System.Globalization.CultureInfo.InvariantCulture))
            .And.Contain("1022").And.NotContain(Head).And.NotContain(Tail);
    }

    [Theory]
    [InlineData(64, false)]
    [InlineData(65, true)]
    public void Add_ShouldNameALongKeyByItsIndex_WhenItsLineIsLongerThan1022Bytes(int keyChars, bool byIndex)
    {
        var action = new RawAction("UserEvent").Add("UserEvent", "Probe");
        var key = "K" + new string('k', keyChars - 1);
        var value = Head + new string('x', 1023 - keyChars - 2 - Head.Length - Tail.Length) + Tail;

        var act = () => action.Add(key, value);

        var thrown = act.Should().Throw<ArgumentException>().Which;
        thrown.ParamName.Should().Be("value");
        thrown.Message.Should().Contain("1022").And.NotContain(Head).And.NotContain(Tail);
        if (byIndex)
            thrown.Message.Should().Contain("index 1").And.NotContain(key);
        else
            thrown.Message.Should().Contain("'" + key + "'");
        action.Fields.Should().ContainSingle();
    }

    [Fact]
    public void Add_ShouldThrowArgumentExceptionAndLeaveFieldsUnchanged_WhenValueIsNull()
    {
        var action = new RawAction("DAHDIDNDon").Add("DAHDIChannel", "1");

        var act = () => action.Add("Secret", null!);

        act.Should().Throw<ArgumentException>().Which.ParamName.Should().Be("value");
        action.Fields.Should().ContainSingle();
    }

    [Theory]
    [InlineData("Action-000000")]
    [InlineData("Cat-000000")]
    [InlineData("DAHDIChannel")]
    [InlineData("Var_1")]
    [InlineData("UnitAmount(0)")]
    [InlineData("UnitType(0)")]
    [InlineData("ActionIDs")]
    public void Add_ShouldAcceptTheKey_WhenKeyIsInTheAllowedClassAndNotReserved(string key)
    {
        var action = new RawAction("UpdateConfig");

        action.Add(key, "x").Should().BeSameAs(action);

        action.Fields.Should().Equal(new[] { new KeyValuePair<string, string>(key, "x") });
    }

    [Fact]
    public void Add_ShouldKeepFieldsInOrderWithRepeatedKeys_WhenAddedInSequence()
    {
        var action = new RawAction("Originate")
            .Add("Channel", "PJSIP/2000")
            .Add("Variable", "a=1")
            .Add("Variable", "b=2")
            .Add("Empty", "");

        action.Fields.Should().Equal(
            new KeyValuePair<string, string>("Channel", "PJSIP/2000"),
            new KeyValuePair<string, string>("Variable", "a=1"),
            new KeyValuePair<string, string>("Variable", "b=2"),
            new KeyValuePair<string, string>("Empty", ""));
    }

    [Fact]
    public void Fields_ShouldNotBeCastableToAMutableList_WhenReadByACaller()
    {
        var action = new RawAction("LoggerRotate").Add("A", "1");

        (action.Fields is IList<KeyValuePair<string, string>> list && !list.IsReadOnly)
            .Should().BeFalse("the fields change only through Add, which validates");
    }

    // Asterisk 22.12.0, 23.6.0 and 24.0.0 read a message of up to 128 header lines, the Action and ActionID lines
    // counted; the connection always writes both, so a raw action holds at most 126 fields.
    [Fact]
    public void Add_ShouldKeepThe126thFieldAndRefuseThe127thWithoutTheValue_WhenTheActionWouldPass128Lines()
    {
        var action = new RawAction("UserEvent");
        for (var i = 0; i < 125; i++)
            action.Add("H" + i.ToString(CultureInfo.InvariantCulture), "v");

        action.Add("Last", "kept");
        var act = () => action.Add("Extra", Head + Tail);

        action.Fields.Should().HaveCount(126);
        action.Fields[^1].Should().Be(new KeyValuePair<string, string>("Last", "kept"));
        var thrown = act.Should().Throw<ArgumentException>().Which;
        thrown.ParamName.Should().Be("key");
        thrown.Message.Should().Contain("128").And.NotContain(Head).And.NotContain(Tail);
        action.Fields.Should().HaveCount(126);
        action.Fields[^1].Should().Be(new KeyValuePair<string, string>("Last", "kept"));
    }
}
