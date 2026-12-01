using System.Runtime.CompilerServices;
using Xunit;

namespace Verbara.Sdk.VoiceAi.Tts.Tests.VoiceCatalog;

/// <summary>
/// A <see cref="FactAttribute"/> that skips when the named vendor credential is absent from the
/// environment, so a developer without keys sees a skip rather than a failure — and a run that
/// <em>has</em> the key gets a real verdict instead of a silent pass.
/// </summary>
/// <remarks>
/// Skipping is the honest outcome of "not measured". The alternative — a test that quietly returns
/// green when unconfigured — is the failure mode this whole test class exists to eliminate, and it
/// would be perverse to reproduce it in the instrument.
/// </remarks>
public sealed class RequiresVendorCredentialFactAttribute : FactAttribute
{
    /// <summary>
    /// Skips the decorated test when <paramref name="environmentVariable"/> is unset or blank.
    /// </summary>
    /// <param name="environmentVariable">Name of the environment variable holding the key.</param>
    /// <param name="sourceFilePath">Supplied by the compiler; xunit v3 reports it as the test's source file.</param>
    /// <param name="sourceLineNumber">Supplied by the compiler; xunit v3 reports it as the test's source line.</param>
    public RequiresVendorCredentialFactAttribute(
        string environmentVariable,
        [CallerFilePath] string? sourceFilePath = null,
        [CallerLineNumber] int sourceLineNumber = -1)
        : base(sourceFilePath, sourceLineNumber)
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(environmentVariable)))
        {
            Skip = $"{environmentVariable} is not set — voice catalog left unverified, not asserted.";
        }
    }
}
