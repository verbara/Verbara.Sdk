using Verbara.Sdk.Agi.Server;
using FluentAssertions;

namespace Verbara.Sdk.Agi.Tests.Server;

public class AgiReplyTests
{
    [Fact]
    public void Parse_SuccessResult()
    {
        var reply = AgiReply.Parse("200 result=0");
        reply.StatusCode.Should().Be(200);
        reply.IsSuccess.Should().BeTrue();
        reply.Result.Should().Be("0");
    }

    [Fact]
    public void Parse_SuccessWithExtra()
    {
        var reply = AgiReply.Parse("200 result=1 (speech)");
        reply.StatusCode.Should().Be(200);
        reply.Result.Should().Be("1");
        reply.Extra.Should().Be("speech");
    }

    [Fact]
    public void Parse_InvalidCommand()
    {
        var reply = AgiReply.Parse("510 Invalid or unknown command");
        reply.StatusCode.Should().Be(510);
        reply.IsSuccess.Should().BeFalse();
    }

    [Fact]
    public void Parse_DigitResult()
    {
        var reply = AgiReply.Parse("200 result=42");
        reply.ResultAsInt.Should().Be(42);
    }

    [Fact]
    public void Parse_VariableWithParentheses()
    {
        var reply = AgiReply.Parse("200 result=1 (hello world)");
        reply.Extra.Should().Be("hello world");
    }

    [Theory]
    [InlineData("200 result=1 (timeout) endpos=5", "timeout")]
    [InlineData("200 result=1 (a)b)", "a")]
    public void Parse_ShouldKeepItsFirstParenthesisCut_WhenTextFollowsIt(string line, string extra)
    {
        // Other commands' replies carry fields after the parenthesis, so the generic parse stops at the first ')';
        // only GetVariableAsync reads a value up to the last one, from the raw line.
        var reply = AgiReply.Parse(line);

        reply.Extra.Should().Be(extra);
    }

    [Theory]
    [InlineData("200 result=0", '\0')]
    [InlineData("200 result=0 endpos=800", '\0')]
    [InlineData("200 result=-1 endpos=0", '\0')]
    [InlineData("200 result=48 endpos=800", '0')]
    [InlineData("200 result=49", '1')]
    [InlineData("200 result=35", '#')]
    [InlineData("200 result=42", '*')]
    [InlineData("200 result=65", 'A')]
    [InlineData("200 result=", '\0')]
    [InlineData("200 result=x", '\0')]
    public void ResultAsChar_ShouldReadTheResultAsACharacterCode_WhenTheResultIsAnInteger(string line, char expected)
    {
        // A key reply carries the key's character code (49 for 1), and 0 for no key: result=0 is not the digit 0.
        var reply = AgiReply.Parse(line);

        reply.ResultAsChar.Should().Be(expected);
    }

    [Theory]
    [InlineData("200 result=5")]
    [InlineData("200 result=9")]
    public void ResultAsChar_ShouldNotReadAOneCharacterResultAsThatCharacter_WhenItIsANumber(string line)
    {
        // Up to 2.11.x a one-character result was taken literally, so result=5 read as the digit 5.
        var reply = AgiReply.Parse(line);

        reply.ResultAsChar.Should().Be((char)reply.ResultAsInt);
    }

    [Fact]
    public void ResultAsChar_ShouldBeNullChar_WhenTheCodeIsBeyondACharacter()
    {
        var reply = AgiReply.Parse("200 result=70000");

        reply.ResultAsChar.Should().Be('\0');
    }
}
