using Verbara.Sdk.Agi.Commands;
using FluentAssertions;

namespace Verbara.Sdk.Agi.Tests.Commands;

#pragma warning disable CA1707 // Identifiers should not contain underscores

/// <summary>
/// Every AGI command that carries text a caller gives sends each such argument in double quotes, with every <c>\</c>
/// written as <c>\\</c> and every <c>"</c> as <c>\"</c>, so Asterisk's argument parser reads the text as given. Numbers
/// and fixed keywords are sent as they are. The <c>EXEC</c> commands send the application and
/// their whole argument string, each as one quoted argument; <see cref="AgiCommand"/> still sends its argument string
/// as given.
/// </summary>
public sealed class AgiCommandQuotingTests
{
    /// <summary>A text holding a space, a double quote and a backslash, and the form it is sent in.</summary>
    private const string Text = "a \"b\\c";
    private const string Sent = "\"a \\\"b\\\\c\"";

    /// <summary>
    /// The command, and the line sent for it, for the forms Asterisk 22.12.0, 23.6.0 and 24.0.0 were sent and acted on
    /// as given: each stored, read, played, recorded or logged the text itself. Unquoted, each of these texts got a
    /// usage-error block, a different value, or a file that does not exist.
    /// </summary>
    public static TheoryData<AgiCommandBase, string> MeasuredForms() => new()
    {
        // Stored v a"l\x in family F, key d1b; a family with a space; a key with a quote and a backslash.
        { new DatabasePutCommand { Family = "F", Key = "d1b", Value = "v a\"l\\x" }, "DATABASE PUT \"F\" \"d1b\" \"v a\\\"l\\\\x\"" },
        { new DatabasePutCommand { Family = "F sp", Key = "d2b", Value = "val" }, "DATABASE PUT \"F sp\" \"d2b\" \"val\"" },
        { new DatabasePutCommand { Family = "F", Key = "d3\"b\\k", Value = "val" }, "DATABASE PUT \"F\" \"d3\\\"b\\\\k\" \"val\"" },
        // Read val back from those keys.
        { new DatabaseGetCommand { Family = "F sp", Key = "d2b" }, "DATABASE GET \"F sp\" \"d2b\"" },
        { new DatabaseGetCommand { Family = "F", Key = "d3\"b\\k" }, "DATABASE GET \"F\" \"d3\\\"b\\\\k\"" },
        // Said k, space, m; and q, z.
        { new SayAlphaCommand { Text = "k m", EscapeDigits = "#" }, "SAY ALPHA \"k m\" \"#\"" },
        { new SayAlphaCommand { Text = "q\"z", EscapeDigits = "#" }, "SAY ALPHA \"q\\\"z\" \"#\"" },
        // The message body and the logged text were t a"b\ and vb a"b\ (escaping only " sent t a"b" and vb a"b" 1).
        { new SendTextCommand { Text = "t a\"b\\" }, "SEND TEXT \"t a\\\"b\\\\\"" },
        { new VerboseCommand { Message = "vb a\"b\\", Level = 1 }, "VERBOSE \"vb a\\\"b\\\\\" 1" },
        // The subroutine read ARG1 a b and ARG2 c"d; and x\y, z.
        { new GosubCommand { Context = "vsdk-sub", Extension = "s", Priority = "1", OptionalArg = "a b,c\"d" },
            "GOSUB \"vsdk-sub\" \"s\" \"1\" \"a b,c\\\"d\"" },
        { new GosubCommand { Context = "vsdk-sub", Extension = "s", Priority = "1", OptionalArg = "x\\y,z" },
            "GOSUB \"vsdk-sub\" \"s\" \"1\" \"x\\\\y,z\"" },
        // Read the variable named G V"x\y.
        { new GetVariableCommand { Variable = "G V\"x\\y" }, "GET VARIABLE \"G V\\\"x\\\\y\"" },
        { new GetFullVariableCommand { Variable = "${G V\"x\\y}" }, "GET FULL VARIABLE \"${G V\\\"x\\\\y}\"" },
        // Caller-ID name Ana Q and number 123 (the name's own quotes are part of the text).
        { new SetCallerIdCommand { CallerId = "\"Ana Q\" <123>" }, "SET CALLERID \"\\\"Ana Q\\\" <123>\"" },
        // Played, recorded or opened the file whose name holds a space or a quote.
        { new StreamFileCommand { File = "/var/lib/asterisk/sounds/vsdk tone", EscapeDigits = "" },
            "STREAM FILE \"/var/lib/asterisk/sounds/vsdk tone\" \"\"" },
        { new StreamFileCommand { File = "/var/lib/asterisk/sounds/vsdk\"q", EscapeDigits = "" },
            "STREAM FILE \"/var/lib/asterisk/sounds/vsdk\\\"q\" \"\"" },
        { new ControlStreamFileCommand { File = "/var/lib/asterisk/sounds/vsdk tone", EscapeDigits = "" },
            "CONTROL STREAM FILE \"/var/lib/asterisk/sounds/vsdk tone\" \"\"" },
        { new GetDataCommand { File = "/var/lib/asterisk/sounds/vsdk tone", Timeout = 300, MaxDigits = 1 },
            "GET DATA \"/var/lib/asterisk/sounds/vsdk tone\" 300 1" },
        { new GetOptionCommand { File = "/var/lib/asterisk/sounds/vsdk\"q", EscapeDigits = "", Timeout = 300 },
            "GET OPTION \"/var/lib/asterisk/sounds/vsdk\\\"q\" \"\" 300" },
        { new RecordFileCommand { File = "/tmp/vsdkrec/rec tone", Format = "ulaw", EscapeDigits = "#", Timeout = 300 },
            "RECORD FILE \"/tmp/vsdkrec/rec tone\" \"ulaw\" \"#\" 300" },
        { new SendImageCommand { Image = "/var/lib/asterisk/sounds/vsdk tone" }, "SEND IMAGE \"/var/lib/asterisk/sounds/vsdk tone\"" },
        // The speech engine received {"k1":"a b"} and {"k4":"x y\"z\\w"}.
        { new SpeechSetCommand { Name = "k1", Value = "a b" }, "SPEECH SET \"k1\" \"a b\"" },
        { new SpeechSetCommand { Name = "k4", Value = "x y\"z\\w" }, "SPEECH SET \"k4\" \"x y\\\"z\\\\w\"" },
    };

    /// <summary>
    /// Every text argument of every other command, set to <see cref="Text"/>, and the line sent for it. These pin the
    /// bytes sent; Asterisk reads every AGI argument with the same parser measured above.
    /// </summary>
    public static TheoryData<AgiCommandBase, string> EveryTextArgument() => new()
    {
        { new ChannelStatusCommand { Channel = Text }, "CHANNEL STATUS " + Sent },
        { new ControlStreamFileCommand { File = Text, EscapeDigits = Text, Offset = 3000, ForwardDigit = Text, RewindDigit = Text, PauseDigit = Text },
            $"CONTROL STREAM FILE {Sent} {Sent} 3000 {Sent} {Sent} {Sent}" },
        { new DatabaseDelCommand { Family = Text, KeyTree = Text }, $"DATABASE DEL {Sent} {Sent}" },
        { new DatabaseDelTreeCommand { Family = Text }, "DATABASE DELTREE " + Sent },
        { new DatabaseDelTreeCommand { Family = Text, KeyTree = Text }, $"DATABASE DELTREE {Sent} {Sent}" },
        { new DatabaseGetCommand { Family = Text, Key = Text }, $"DATABASE GET {Sent} {Sent}" },
        { new DatabasePutCommand { Family = Text, Key = Text, Value = Text }, $"DATABASE PUT {Sent} {Sent} {Sent}" },
        { new GetDataCommand { File = Text }, "GET DATA " + Sent },
        { new GetDataCommand { File = Text, Timeout = 5000 }, $"GET DATA {Sent} 5000" },
        { new GetFullVariableCommand { Variable = Text }, "GET FULL VARIABLE " + Sent },
        { new GetFullVariableCommand { Variable = Text, Channel = Text }, $"GET FULL VARIABLE {Sent} {Sent}" },
        { new GetOptionCommand { File = Text, EscapeDigits = Text }, $"GET OPTION {Sent} {Sent}" },
        { new GetOptionCommand { File = Text, EscapeDigits = Text, Timeout = 5000 }, $"GET OPTION {Sent} {Sent} 5000" },
        { new GetVariableCommand { Variable = Text }, "GET VARIABLE " + Sent },
        { new GosubCommand { Context = Text, Extension = Text, Priority = Text }, $"GOSUB {Sent} {Sent} {Sent}" },
        { new GosubCommand { Context = Text, Extension = Text, Priority = Text, OptionalArg = Text }, $"GOSUB {Sent} {Sent} {Sent} {Sent}" },
        { new HangupCommand { Channel = Text }, "HANGUP " + Sent },
        { new RecordFileCommand { File = Text, Format = Text, EscapeDigits = Text, Timeout = 5000, Offset = 100, Beep = true, MaxSilence = 3 },
            $"RECORD FILE {Sent} {Sent} {Sent} 5000 100 BEEP s=3" },
        { new SayAlphaCommand { Text = Text, EscapeDigits = Text }, $"SAY ALPHA {Sent} {Sent}" },
        { new SayDateTimeCommand { Time = 1000000, EscapeDigits = Text, Format = Text, Timezone = Text }, $"SAY DATETIME 1000000 {Sent} {Sent} {Sent}" },
        { new SayDigitsCommand { Digits = Text, EscapeDigits = Text }, $"SAY DIGITS {Sent} {Sent}" },
        { new SayNumberCommand { Number = Text, EscapeDigits = Text }, $"SAY NUMBER {Sent} {Sent}" },
        { new SayPhoneticCommand { Text = Text, EscapeDigits = Text }, $"SAY PHONETIC {Sent} {Sent}" },
        { new SayTimeCommand { Time = 1000000, EscapeDigits = Text }, "SAY TIME 1000000 " + Sent },
        { new SendImageCommand { Image = Text }, "SEND IMAGE " + Sent },
        { new SendTextCommand { Text = Text }, "SEND TEXT " + Sent },
        { new SetCallerIdCommand { CallerId = Text }, "SET CALLERID " + Sent },
        { new SetContextCommand { Context = Text }, "SET CONTEXT " + Sent },
        { new SetExtensionCommand { Extension = Text }, "SET EXTENSION " + Sent },
        { new SetMusicOnCommand { MusicOnHoldClass = Text }, "SET MUSIC ON " + Sent },
        { new SetPriorityCommand { Priority = Text }, "SET PRIORITY " + Sent },
        { new SpeechActivateGrammarCommand { Name = Text }, "SPEECH ACTIVATE GRAMMAR " + Sent },
        { new SpeechCreateCommand { Engine = Text }, "SPEECH CREATE " + Sent },
        { new SpeechDeactivateGrammarCommand { Name = Text }, "SPEECH DEACTIVATE GRAMMAR " + Sent },
        { new SpeechLoadGrammarCommand { Name = Text, Path = Text }, $"SPEECH LOAD GRAMMAR {Sent} {Sent}" },
        { new SpeechRecognizeCommand { Prompt = Text, Timeout = 5000, Offset = 100 }, $"SPEECH RECOGNIZE {Sent} 5000 100" },
        { new SpeechSetCommand { Name = Text, Value = Text }, $"SPEECH SET {Sent} {Sent}" },
        { new SpeechUnloadGrammarCommand { Name = Text }, "SPEECH UNLOAD GRAMMAR " + Sent },
        { new StreamFileCommand { File = Text, EscapeDigits = Text }, $"STREAM FILE {Sent} {Sent}" },
        { new StreamFileCommand { File = Text, EscapeDigits = Text, Offset = 5000 }, $"STREAM FILE {Sent} {Sent} 5000" },
        { new TddModeCommand { Mode = Text }, "TDD MODE " + Sent },
        { new VerboseCommand { Message = Text }, "VERBOSE " + Sent },
        { new VerboseCommand { Message = Text, Level = 3 }, $"VERBOSE {Sent} 3" },
    };

    /// <summary>A required text argument left unset is sent as <c>""</c>, so the argument count stays right.</summary>
    public static TheoryData<AgiCommandBase, string> UnsetTextArguments() => new()
    {
        { new StreamFileCommand { File = "hello" }, "STREAM FILE \"hello\" \"\"" },
        { new ControlStreamFileCommand { File = "hello" }, "CONTROL STREAM FILE \"hello\" \"\"" },
        { new GetOptionCommand { File = "hello" }, "GET OPTION \"hello\" \"\"" },
        { new RecordFileCommand { File = "rec", Format = "wav" }, "RECORD FILE \"rec\" \"wav\" \"\" -1" },
        { new SayDigitsCommand { Digits = "123" }, "SAY DIGITS \"123\" \"\"" },
        { new SayTimeCommand(), "SAY TIME 0 \"\"" },
        { new DatabasePutCommand { Family = "f", Key = "k" }, "DATABASE PUT \"f\" \"k\" \"\"" },
        { new SendTextCommand(), "SEND TEXT \"\"" },
        { new VerboseCommand(), "VERBOSE \"\"" },
    };

    /// <summary>Commands whose arguments are numbers or a fixed keyword, or none: sent as before.</summary>
    public static TheoryData<AgiCommandBase, string> NumbersAndKeywords() => new()
    {
        { new AnswerCommand(), "ANSWER" },
        { new AsyncAgiBreakCommand(), "ASYNCAGI BREAK" },
        { new NoopCommand(), "NOOP" },
        { new SetMusicOffCommand(), "SET MUSIC OFF" },
        { new SetMusicOnCommand(), "SET MUSIC ON" },
        { new SpeechDestroyCommand(), "SPEECH DESTROY" },
        { new HangupCommand(), "HANGUP" },
        { new ChannelStatusCommand(), "CHANNEL STATUS" },
        { new SetAutoHangupCommand { Time = 60 }, "SET AUTOHANGUP 60" },
        { new WaitForDigitCommand { Timeout = 5000 }, "WAIT FOR DIGIT 5000" },
        { new ReceiveCharCommand { Timeout = 5000 }, "RECEIVE CHAR 5000" },
        { new ReceiveTextCommand { Timeout = 5000 }, "RECEIVE TEXT 5000" },
    };

    /// <summary>
    /// Commands that run a dialplan application: the application and the argument string (the properties joined with
    /// commas, as before) are each sent as one argument, quoted and escaped, so the application receives the string as
    /// given. Hand quotes and a name holding a space are sent as text.
    /// </summary>
    public static TheoryData<AgiCommandBase, string> ExecForms() => new()
    {
        { new ExecCommand { Application = "Set", Options = "X=a b" }, "EXEC \"Set\" \"X=a b\"" },
        { new ExecCommand { Application = "Set", Options = "XD=a\"b" }, "EXEC \"Set\" \"XD=a\\\"b\"" },
        { new ExecCommand { Application = "Set", Options = @"XE=a\b" }, "EXEC \"Set\" \"XE=a\\\\b\"" },
        { new ExecCommand { Application = "Set", Options = @"X=a\" }, "EXEC \"Set\" \"X=a\\\\\"" },
        { new ExecCommand { Application = "Set", Options = "\"XB=a b,c\"" }, "EXEC \"Set\" \"\\\"XB=a b,c\\\"\"" },
        { new ExecCommand { Application = "Set X=1", Options = "Y=2" }, "EXEC \"Set X=1\" \"Y=2\"" },
        { new ExecCommand { Application = "Playback" }, "EXEC \"Playback\"" },
        { new ExecCommand { Application = "Playback", Options = "" }, "EXEC \"Playback\" \"\"" },
        { new ExecCommand(), "EXEC \"\"" },
        { new DialCommand { Target = "PJSIP/100", Timeout = 30, Options = "tT" }, "EXEC \"Dial\" \"PJSIP/100,30,tT\"" },
        { new DialCommand { Target = "PJSIP/100", Timeout = 30, Options = "A(my file)" }, "EXEC \"Dial\" \"PJSIP/100,30,A(my file)\"" },
        { new DialCommand { Target = Text }, "EXEC \"Dial\" \"a \\\"b\\\\c\"" },
        { new DialCommand(), "EXEC \"Dial\" \"\"" },
        { new QueueCommand { QueueName = "support", Options = "tT" }, "EXEC \"Queue\" \"support,tT\"" },
        { new QueueCommand { QueueName = Text }, "EXEC \"Queue\" \"a \\\"b\\\\c\"" },
        { new QueueCommand { QueueName = "support", Options = Text }, "EXEC \"Queue\" \"support,a \\\"b\\\\c\"" },
        { new QueueCommand(), "EXEC \"Queue\" \"\"" },
        { new BridgeCommand { Channel = "PJSIP/100", Options = "p" }, "EXEC \"Bridge\" \"PJSIP/100,p\"" },
        { new BridgeCommand { Channel = Text, Options = "p" }, "EXEC \"Bridge\" \"a \\\"b\\\\c,p\"" },
        { new BridgeCommand(), "EXEC \"Bridge\" \"\"" },
        { new ConfbridgeCommand { Conference = "100", BridgeProfile = "bp" }, "EXEC \"ConfBridge\" \"100,bp\"" },
        { new ConfbridgeCommand { Conference = Text, UserProfile = "up", Menu = "menu" }, "EXEC \"ConfBridge\" \"a \\\"b\\\\c,,up,menu\"" },
        { new ConfbridgeCommand(), "EXEC \"ConfBridge\" \"\"" },
    };

    /// <summary><see cref="AgiCommand"/> still sends its argument string as given.</summary>
    public static TheoryData<AgiCommandBase, string> SentAsGiven() => new()
    {
        { new AgiCommand { Command = "googletts.agi", Args = "\"Hello World\"" }, "AGI googletts.agi \"Hello World\"" },
    };

    [Theory]
    [MemberData(nameof(MeasuredForms))]
    public void BuildCommand_ShouldSendTheFormAsteriskActedOnAsGiven_WhenTheTextHoldsASpaceAQuoteOrABackslash(
        AgiCommandBase command, string expected)
    {
        command.BuildCommand().Should().Be(expected);
    }

    [Theory]
    [MemberData(nameof(EveryTextArgument))]
    public void BuildCommand_ShouldQuoteAndEscapeEveryTextArgument_WhenTheTextHoldsASpaceAQuoteAndABackslash(
        AgiCommandBase command, string expected)
    {
        command.BuildCommand().Should().Be(expected);
    }

    [Theory]
    [MemberData(nameof(UnsetTextArguments))]
    public void BuildCommand_ShouldSendEmptyQuotes_WhenARequiredTextArgumentIsUnset(AgiCommandBase command, string expected)
    {
        command.BuildCommand().Should().Be(expected);
    }

    [Theory]
    [MemberData(nameof(NumbersAndKeywords))]
    public void BuildCommand_ShouldSendNumbersAndKeywordsAsTheyAre_WhenTheCommandCarriesNoText(AgiCommandBase command, string expected)
    {
        command.BuildCommand().Should().Be(expected);
    }

    [Theory]
    [MemberData(nameof(ExecForms))]
    public void BuildCommand_ShouldSendTheApplicationAndArgumentStringQuotedAndEscaped_WhenTheCommandRunsAnApplication(
        AgiCommandBase command, string expected)
    {
        command.BuildCommand().Should().Be(expected);
    }

    [Theory]
    [MemberData(nameof(SentAsGiven))]
    public void BuildCommand_ShouldSendTheArgumentStringAsGiven_WhenTheCommandRunsASubScript(AgiCommandBase command, string expected)
    {
        command.BuildCommand().Should().Be(expected);
    }
}

#pragma warning restore CA1707
