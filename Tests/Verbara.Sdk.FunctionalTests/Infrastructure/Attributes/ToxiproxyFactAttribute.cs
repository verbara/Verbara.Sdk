namespace Verbara.Sdk.FunctionalTests.Infrastructure.Attributes;

using System.Runtime.CompilerServices;
using Verbara.Sdk.FunctionalTests.Infrastructure.Helpers;

public sealed class ToxiproxyFactAttribute : FactAttribute
{
    public ToxiproxyFactAttribute([CallerFilePath] string? sourceFilePath = null, [CallerLineNumber] int sourceLineNumber = -1)
        : base(sourceFilePath, sourceLineNumber)
    {
        if (!ToxiproxyControl.IsAvailable())
            Skip = "Toxiproxy is not available";
    }
}
