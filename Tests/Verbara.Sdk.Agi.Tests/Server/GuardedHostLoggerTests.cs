using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.Extensions.Logging;
using Verbara.Sdk.Shared.Logging;
using Verbara.Sdk.Tests.Shared.Allocation;

namespace Verbara.Sdk.Agi.Tests.Server;

/// <summary>
/// The guard a server puts in the place of its host's logger. The Agi, Ari and VoiceAi.AudioSocket packages compile the
/// same source file; it is tested here, once.
/// </summary>
public sealed class GuardedHostLoggerTests
{
    private const int CallsPerRound = 100;

    [Fact]
    public void Constructor_ShouldThrow_WhenTheHostsLoggerIsMissing()
    {
        var create = () => new GuardedHostLogger(null!);

        create.Should().Throw<ArgumentNullException>();
    }

    [Fact]
    public void Log_ShouldLoseTheLineOnly_WhenTheHostsLoggerThrows()
    {
        // Arrange
        var host = new HostLogger { Failure = new InvalidOperationException("the sink failed") };
        var sut = new GuardedHostLogger(host);

        // Act
        var write = () => sut.Log(LogLevel.Error, new EventId(7, "Line"), "state", null, static (state, _) => state);

        // Assert
        write.Should().NotThrow();
        host.Calls.Should().Be(1, "the host's logger was asked for the line");
    }

    [Fact]
    public void IsEnabled_ShouldReadAsNotEnabled_WhenTheHostsLoggerThrows()
    {
        var sut = new GuardedHostLogger(new HostLogger { Failure = new InvalidOperationException("the sink failed") });

        sut.IsEnabled(LogLevel.Critical).Should().BeFalse();
    }

    [Fact]
    public void BeginScope_ShouldGiveNoScope_WhenTheHostsLoggerThrows()
    {
        var sut = new GuardedHostLogger(new HostLogger { Failure = new InvalidOperationException("the sink failed") });

        sut.BeginScope("scope").Should().BeNull();
    }

    [Fact]
    public void EveryCall_ShouldLetItThrough_WhenTheHostsLoggerRunsOutOfMemory()
    {
        // Arrange
#pragma warning disable CA2201, MA0012 // The one failure the guard does not take is raised here on purpose.
        var sut = new GuardedHostLogger(new HostLogger { Failure = new OutOfMemoryException() });
#pragma warning restore CA2201, MA0012

        // Act
        var write = () => sut.Log(LogLevel.Error, default, "state", null, static (state, _) => state);
        var ask = () => sut.IsEnabled(LogLevel.Error);
        var begin = () => sut.BeginScope("scope");

        // Assert
        using (new AssertionScope())
        {
            write.Should().Throw<OutOfMemoryException>();
            ask.Should().Throw<OutOfMemoryException>();
            begin.Should().Throw<OutOfMemoryException>();
        }
    }

    [Fact]
    public void Log_ShouldLoseTheLineOnly_WhenAProviderRunsOutOfMemoryAndTheLoggingLibraryWrapsIt()
    {
        // Arrange
#pragma warning disable CA2201, MA0012 // What a provider that runs out of memory leaves of itself by the time it gets here.
        var failure = new AggregateException(new OutOfMemoryException());
#pragma warning restore CA2201, MA0012
        var host = new HostLogger { Failure = failure };
        var sut = new GuardedHostLogger(host);

        // Act
        var write = () => sut.Log(LogLevel.Error, default, "state", null, static (state, _) => state);

        // Assert
        write.Should().NotThrow();
        host.Calls.Should().Be(1, "the host's logger was asked for the line");
    }

    [Fact]
    public void EveryCall_ShouldReachTheHostsLoggerUnchanged_WhenItDoesNotThrow()
    {
        // Arrange
        var host = new HostLogger();
        var sut = new GuardedHostLogger(host);
        var eventId = new EventId(7, "Line");
        var failure = new IOException("the connection broke");
        Func<string, Exception?, string> formatter = static (state, _) => state;

        // Act
        sut.Log(LogLevel.Warning, eventId, "state", failure, formatter);
        var enabled = sut.IsEnabled(LogLevel.Information);
        var disabled = sut.IsEnabled(LogLevel.Debug);
        var scope = sut.BeginScope("scope");

        // Assert
        using (new AssertionScope())
        {
            host.Level.Should().Be(LogLevel.Warning);
            host.EventId.Should().Be(eventId);
            host.EventId.Name.Should().Be("Line");
            host.State.Should().Be("state");
            host.Exception.Should().BeSameAs(failure);
            host.Formatter.Should().BeSameAs(formatter);
            enabled.Should().BeTrue();
            disabled.Should().BeFalse();
            scope.Should().BeSameAs(host.Scope);
        }
    }

    [Fact]
    public void WrittenLineAndLevelCheck_ShouldAllocateNothing_WhenTheHostsLoggerAllocatesNothing()
    {
        // Arrange
        var sut = new GuardedHostLogger(new HostLogger());

        // Act
        var allocated = AllocationReadings.MeasureTogether(
            () =>
            {
                for (var i = 0; i < CallsPerRound; i++)
                    sut.Log(LogLevel.Information, default, 7, null, static (_, _) => "line");
            },
            () =>
            {
                for (var i = 0; i < CallsPerRound; i++)
                    sut.IsEnabled(LogLevel.Debug);
            });

        // Assert
        allocated.Should().Equal(0L, 0L);
    }

    /// <summary>A host's logger, written to from Information up, that keeps the last line it was given or throws.</summary>
    private sealed class HostLogger : ILogger
    {
        public Exception? Failure { get; init; }

        public int Calls { get; private set; }

        public LogLevel Level { get; private set; }

        public EventId EventId { get; private set; }

        public object? State { get; private set; }

        public Exception? Exception { get; private set; }

        public object? Formatter { get; private set; }

        public IDisposable Scope { get; } = new NoScope();

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => Failure is null ? Scope : throw Failure;

        public bool IsEnabled(LogLevel logLevel) => Failure is null ? logLevel >= LogLevel.Information : throw Failure;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            Calls++;
            if (Failure is not null)
                throw Failure;

            Level = logLevel;
            EventId = eventId;
            if (!typeof(TState).IsValueType)
                State = state;
            Exception = exception;
            Formatter = formatter;
        }

        private sealed class NoScope : IDisposable
        {
            public void Dispose()
            {
            }
        }
    }
}
