using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Verbara.Sdk.Ari.Client;
using Verbara.Sdk.Ari.Tests.TestSupport;

namespace Verbara.Sdk.Ari.Tests.Resources;

/// <summary>
/// The census of the ARI REST calls: a thread that runs a single-threaded <see cref="SynchronizationContext"/> blocks on
/// every method of every resource interface, and each call sends its one request and returns, with nothing posted to the
/// context of the thread that is blocked waiting for it.
/// </summary>
/// <remarks>
/// The methods are read from the interfaces, so one added later is blocked on here without a new test: only its resource's
/// count changes. Each call has its own client, far end and context, and a resource's calls run side by side. The far end
/// is an <see cref="AriFarEnd"/> that answers after <see cref="BlockedCaller.AnswerLatency"/>, so both awaits on the path,
/// the HTTP handler's and the resource method's, really suspend.
/// </remarks>
[UnconditionalSuppressMessage("Trimming", "IL2075", Justification = "The test project is never trimmed, and the census is read from the interfaces on purpose.")]
public sealed class AriRestBlockedCallerTests
{
    [Theory]
    [InlineData(nameof(IAriClient.Applications), 5)]
    [InlineData(nameof(IAriClient.Asterisk), 16)]
    [InlineData(nameof(IAriClient.Bridges), 13)]
    [InlineData(nameof(IAriClient.Channels), 31)]
    [InlineData(nameof(IAriClient.DeviceStates), 4)]
    [InlineData(nameof(IAriClient.Endpoints), 5)]
    [InlineData(nameof(IAriClient.Mailboxes), 4)]
    [InlineData(nameof(IAriClient.Playbacks), 3)]
    [InlineData(nameof(IAriClient.Recordings), 12)]
    [InlineData(nameof(IAriClient.Sounds), 2)]
    public async Task RestResource_ShouldCompleteEveryCall_WhenAThreadWithASingleThreadedContextBlocksOnIt(string resource, int methods)
    {
        var property = typeof(IAriClient).GetProperty(resource)!;
        var calls = property.PropertyType.GetMethods();

        var hung = (await Task.WhenAll(calls.Select(method => BlockOnAsync(property, method)))).OfType<string>().ToArray();

        using (new AssertionScope())
        {
            calls.Should().HaveCount(methods, "the census covers every method of the interface; a method added to it changes this count");
            string.Join(Environment.NewLine, hung).Should().BeEmpty("each call completes without the thread that is blocked on it");
        }
    }

    /// <summary>A resource added to the client needs a row above; without one it would be skipped in silence.</summary>
    [Fact]
    public void RestResource_ShouldHaveARowInTheCensus_WhenTheClientExposesIt()
    {
        var rows = typeof(AriRestBlockedCallerTests)
            .GetMethod(nameof(RestResource_ShouldCompleteEveryCall_WhenAThreadWithASingleThreadedContextBlocksOnIt))!
            .GetCustomAttributes<InlineDataAttribute>()
            .Select(row => (string)row.Data[0]!);

        typeof(IAriClient).GetProperties()
            .Where(property => property.PropertyType.Name.EndsWith("Resource", StringComparison.Ordinal))
            .Select(property => property.Name)
            .Should().BeEquivalentTo(rows);
    }

    /// <summary>Blocks on one method. Returns <see langword="null"/> when it sent its request and returned, or what went wrong.</summary>
    private static async Task<string?> BlockOnAsync(PropertyInfo resource, MethodInfo method)
    {
        var answer = method.ReturnType is { IsGenericType: true } returned && returned.GetGenericArguments()[0].IsArray ? "[]" : "{}";
        await using var farEnd = new AriFarEnd
        {
            AnswerLatency = BlockedCaller.AnswerLatency,
            Respond = _ => (200, answer),
        };
        await using var client = new AriClient(
            Options.Create(new AriClientOptions { BaseUrl = farEnd.BaseUrl, Username = "u", Password = "p", Application = "test-app" }),
            NullLogger<AriClient>.Instance);
        var arguments = method.GetParameters().Select(Argument).ToArray();
        using var context = new ValvedSingleThreadContext();

        var blocking = await BlockedCaller.OnAsync(context, () => AsTask(method.Invoke(resource.GetValue(client), arguments)!));

        return blocking is { Done: true, PostedWhileBlocked: false, Outcome: BlockedCaller.Returned } && farEnd.Requests.Count == 1
            ? null
            : $"{resource.Name}.{method.Name}: {blocking.Outcome}, posted to the blocked context: {blocking.PostedWhileBlocked}, requests: {farEnd.Requests.Count}";
    }

    private static Task AsTask(object awaitable) => awaitable is ValueTask plain
        ? plain.AsTask()
        : (Task)awaitable.GetType().GetMethod(nameof(ValueTask.AsTask))!.Invoke(awaitable, null)!;

    private static object? Argument(ParameterInfo parameter)
    {
        if (parameter.HasDefaultValue)
            return Type.Missing;
        if (parameter.ParameterType == typeof(string))
            return "x";
        if (parameter.ParameterType == typeof(int))
            return 0;
        if (parameter.ParameterType == typeof(AriExternalMediaRequest))
            return new AriExternalMediaRequest { App = "a", ExternalHost = "127.0.0.1:1", Format = "slin16" };

        throw new NotSupportedException($"The census has no value for a required {parameter.ParameterType} parameter ({parameter.Name}): give it one.");
    }
}
