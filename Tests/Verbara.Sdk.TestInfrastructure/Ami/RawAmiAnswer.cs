namespace Verbara.Sdk.TestInfrastructure.Ami;

/// <summary>An action's response, and the events of its list when it has one.</summary>
public sealed record RawAmiAnswer(RawAmiMessage Response, IReadOnlyList<RawAmiMessage> Events);
