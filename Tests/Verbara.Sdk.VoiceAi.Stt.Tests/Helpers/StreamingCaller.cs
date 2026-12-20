using System.Threading.Channels;
using Verbara.Sdk.Audio;

namespace Verbara.Sdk.VoiceAi.Stt.Tests.Helpers;

/// <summary>
/// The caller's side of one stream: it enumerates on its own task and hands each transcript to
/// the test as it arrives, so a test can wait for an item instead of for time.
/// </summary>
internal sealed class StreamingCaller
{
    private readonly Channel<string> _arrived = Channel.CreateUnbounded<string>();
    private readonly List<SpeechRecognitionResult> _results = [];
    private readonly Lock _gate = new();

    public StreamingCaller(
        SpeechRecognizer recognizer, IAsyncEnumerable<ReadOnlyMemory<byte>> audio, CancellationToken ct)
    {
        Run = Task.Run(async () =>
        {
            try
            {
                await foreach (var result in recognizer.StreamAsync(audio, AudioFormat.Slin16Mono8kHz, ct))
                {
                    lock (_gate)
                        _results.Add(result);
                    _arrived.Writer.TryWrite(result.Transcript);
                }
            }
            finally
            {
                _arrived.Writer.TryComplete();
            }
        }, CancellationToken.None); // the token ends the enumeration, which reports it; it must not skip the task
    }

    /// <summary>The enumeration: completes when the stream ends, faulted with what it threw.</summary>
    public Task Run { get; }

    /// <summary>Every transcript delivered so far, in order.</summary>
    public IReadOnlyList<string> Transcripts
    {
        get
        {
            lock (_gate)
                return [.. _results.Select(static r => r.Transcript)];
        }
    }

    /// <summary>Every result delivered so far, in order.</summary>
    public IReadOnlyList<SpeechRecognitionResult> Results
    {
        get
        {
            lock (_gate)
                return [.. _results];
        }
    }

    /// <summary>Completes with the next transcript delivered to the caller.</summary>
    public Task<string> NextTranscriptAsync() => _arrived.Reader.ReadAsync().AsTask();
}
