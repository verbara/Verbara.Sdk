using System.Buffers;
using System.Collections.Concurrent;
using System.IO.Pipelines;
using System.Text;
using Verbara.Sdk.Agi.Server;

namespace Verbara.Sdk.Agi.Tests.TestSupport;

/// <summary>
/// The Asterisk side of an AGI connection over in-memory pipes, for a test of where a call resumes: it takes each command
/// off the wire, and then answers it, only after <see cref="Latency"/>, so the caller's wait is pending when the peer acts
/// and every await on the call's path goes asynchronous.
/// </summary>
internal sealed class LateAgiPeer : IAsyncDisposable
{
    /// <summary>How long the peer takes over each step.</summary>
    public static readonly TimeSpan Latency = TimeSpan.FromMilliseconds(100);

    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

    private readonly Func<string, string> _reply;
    private readonly Pipe _commands;
    private readonly Pipe _replies = new();
    private readonly CancellationTokenSource _ended = new();
    private readonly ConcurrentQueue<string> _received = new();
    private readonly TaskCompletionSource _answers = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Task _served;

    /// <summary>A peer that serves at once, on the thread pool.</summary>
    /// <param name="reply">The reply to a command line, without its line feed.</param>
    /// <param name="behind">
    /// Whether a command waits on the wire until the peer takes it, as it does when the peer stops reading. The pipe keeps
    /// its default scheduling: one told to ignore contexts would hide the writer's own await.
    /// </param>
    /// <param name="holdsAnswers">Whether the peer answers nothing until <see cref="AnswerLate"/>.</param>
    /// <param name="time">The channel's clock; the system's when <see langword="null"/>.</param>
    public LateAgiPeer(Func<string, string> reply, bool behind = false, bool holdsAnswers = false, TimeProvider? time = null)
    {
        _reply = reply;
        _commands = behind ? new Pipe(new PipeOptions(pauseWriterThreshold: 2, resumeWriterThreshold: 1)) : new Pipe();
        if (!holdsAnswers)
            _answers.TrySetResult();
        Channel = new AgiChannel(new FastAgiWriter(_commands.Writer), new FastAgiReader(_replies.Reader)) { TimeProvider = time ?? TimeProvider.System };
        _served = Task.Run(ServeAsync);
    }

    /// <summary>The SDK's side of the connection.</summary>
    public AgiChannel Channel { get; }

    /// <summary>The command lines the peer has read.</summary>
    public IReadOnlyCollection<string> Received => _received;

    /// <summary>Lets a peer that holds its answers go on, <see cref="Latency"/> from now.</summary>
    public void AnswerLate() => _ = LateAsync(() =>
    {
        _answers.TrySetResult();
        return Task.CompletedTask;
    });

    /// <summary>Runs <paramref name="act"/> on the thread pool, <see cref="Latency"/> from now.</summary>
    public static Task LateAsync(Func<Task> act) => Task.Run(async () =>
    {
        // fence-allow: SIMULATED-WORK — the far end's latency, so the caller's wait is pending when it acts
        await Task.Delay(Latency);
        await act();
    });

    private async Task ServeAsync()
    {
        try
        {
            while (true)
            {
                var read = await _commands.Reader.ReadAsync(_ended.Token);
                if (read.Buffer.PositionOf((byte)'\n') is not { } end)
                {
                    _commands.Reader.AdvanceTo(read.Buffer.Start, read.Buffer.End);
                    if (read.IsCompleted)
                        return;
                    continue;
                }

                var line = Encoding.UTF8.GetString(read.Buffer.Slice(0, end));
                _received.Enqueue(line);
                await LateAsync(() =>
                {
                    _commands.Reader.AdvanceTo(read.Buffer.GetPosition(1, end));
                    return Task.CompletedTask;
                });
                await _answers.Task.WaitAsync(_ended.Token);
                await LateAsync(async () => await _replies.Writer.WriteAsync(Encoding.UTF8.GetBytes(_reply(line) + "\n")));
            }
        }
        catch (OperationCanceledException) when (_ended.IsCancellationRequested)
        {
            // The test is over.
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _ended.CancelAsync();
        await _served.WaitAsync(Bound);
        _ended.Dispose();
    }
}
