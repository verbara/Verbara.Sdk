using Verbara.Sdk;

namespace Verbara.Sdk.Agi.Mapping;

/// <summary>
/// Strategy for mapping incoming AGI requests to script implementations.
/// </summary>
public interface IMappingStrategy
{
    /// <summary>Determine which AGI script should handle the given request.</summary>
    /// <remarks>
    /// <c>FastAgiServer</c> calls it on the thread pool, whatever thread started the server, and for several connections
    /// at the same moment.
    /// </remarks>
    IAgiScript? Resolve(IAgiRequest request);
}
