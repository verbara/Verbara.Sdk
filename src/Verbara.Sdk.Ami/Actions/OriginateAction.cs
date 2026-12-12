using Verbara.Sdk;
using Verbara.Sdk.Attributes;

namespace Verbara.Sdk.Ami.Actions;

[VerbaraMapping("Originate")]
public sealed class OriginateAction : ManagerAction, IEventGeneratingAction, IHasExtraFields
{
    public string? Account { get; set; }
    public string? CallerId { get; set; }
    public int? CallingPres { get; set; }
    public string? Channel { get; set; }
    public string? Context { get; set; }
    public string? Exten { get; set; }
    public int? Priority { get; set; }
    public string? Application { get; set; }
    public string? Data { get; set; }
    public long? Timeout { get; set; }
    [VerbaraMapping("Async")]
    public bool? IsAsync { get; set; }
    public bool? EarlyMedia { get; set; }
    public string? Codecs { get; set; }
    public string? ChannelId { get; set; }
    public string? OtherChannelId { get; set; }

    private List<KeyValuePair<string, string>>? _variables;

    /// <summary>
    /// Sets a channel variable on the originated call.
    /// Sent as "Variable: key=value" AMI headers, one line per variable.
    /// </summary>
    /// <remarks>
    /// Asterisk reads at most 128 header lines in one action, the Action and ActionID lines and every other property
    /// set here counted. The count is not checked here, because it depends on which properties are set when the action
    /// is sent: an action past it is refused when it is sent, with <see cref="System.ArgumentException"/>, and nothing
    /// of it is written. Split the variables over several actions, or set fewer, to stay under it.
    /// </remarks>
    public void SetVariable(string key, string value)
    {
        _variables ??= [];
        _variables.Add(new("Variable", $"{key}={value}"));
    }

    IEnumerable<KeyValuePair<string, string>> IHasExtraFields.GetExtraFields() =>
        _variables ?? Enumerable.Empty<KeyValuePair<string, string>>();
}

