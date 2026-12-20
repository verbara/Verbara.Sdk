using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Verbara.Sdk.TestInfrastructure.WebSocket;
using Verbara.Sdk.VoiceAi.Stt.AssemblyAi;
using Verbara.Sdk.VoiceAi.Stt.Cartesia;
using Verbara.Sdk.VoiceAi.Stt.Deepgram;
using Verbara.Sdk.VoiceAi.Stt.Speechmatics;
using Verbara.Sdk.VoiceAi.Stt.Tests.AssemblyAi;
using Verbara.Sdk.VoiceAi.Stt.Tests.Deepgram;
using Verbara.Sdk.VoiceAi.Stt.Tests.Speechmatics;
using Microsoft.Extensions.Options;
using Xunit;
using CartesiaSttFake = Verbara.Sdk.VoiceAi.Stt.Tests.Cartesia.CartesiaFakeServer;

namespace Verbara.Sdk.VoiceAi.Stt.Tests.Helpers;

/// <summary>
/// An <see cref="EndOfInputPeer"/> per WebSocket recognizer: the frame each client ends its input with,
/// what the vendor says first, and what it answers with, all from the recorded frames the per-vendor
/// fakes already serve.
/// </summary>
/// <remarks>
/// Each profile carries an interim transcript before the end of input (one item), the same interim
/// transcript as its <see cref="EndOfInputPeer.Progress"/> round (one item per round), and a final
/// transcript plus the vendor's own session ending as its <see cref="EndOfInputPeer.Answer"/> (one
/// item). The matchers are the ones the probes that first measured these waits used.
/// </remarks>
internal static class RecognizerEndOfInputPeers
{
    /// <summary>The four recognizers that end their input in band and then wait for the vendor.</summary>
    public static TheoryData<string> Clients => ["Deepgram", "AssemblyAI", "Cartesia", "Speechmatics"];

    /// <summary>The peer that speaks <paramref name="client"/>'s protocol up to its end of input.</summary>
    /// <param name="client">The recognizer.</param>
    /// <param name="mode">What the peer does once the end of input has arrived.</param>
    /// <param name="progress">Replaces the profile's <see cref="EndOfInputPeer.Progress"/> round when given.</param>
    /// <param name="silent">
    /// When true, the vendor says nothing before the end of input either: no <see cref="EndOfInputPeer.Preamble"/>
    /// and no <see cref="EndOfInputPeer.Replies"/>, so the session produces no result and no vendor message.
    /// </param>
    public static EndOfInputPeer Create(
        string client, EndOfInputPeerMode mode, IReadOnlyList<PeerFrame>? progress = null, bool silent = false) => client switch
    {
        "Deepgram" => new EndOfInputPeer(mode)
        {
            Preamble = silent ? [] : [PeerFrame.Text(DeepgramFakeServer.BuildResultJson("hello", 0.9f, isFinal: false))],
            IsEndOfInput = static t => t.Contains("CloseStream", StringComparison.Ordinal),
            Progress = progress ?? [PeerFrame.Text(DeepgramFakeServer.BuildResultJson("hello", 0.9f, isFinal: false))],
            Answer =
            [
                PeerFrame.Text(DeepgramFakeServer.BuildResultJson("hello world", 0.95f, isFinal: true)),
                PeerFrame.Text(DeepgramFakeServer.ReadFrame(DeepgramFakeServer.MetadataFrame)),
            ],
        },
        "AssemblyAI" => new EndOfInputPeer(mode)
        {
            Preamble = silent
                ? []
                : [
                    PeerFrame.Text(AssemblyAiFakeServer.BuildBeginJson()),
                    PeerFrame.Text(AssemblyAiFakeServer.BuildTurnJson("hello", endOfTurn: false)),
                  ],
            IsEndOfInput = static t => t.Contains("Terminate", StringComparison.Ordinal),
            Progress = progress ?? [PeerFrame.Text(AssemblyAiFakeServer.BuildTurnJson("hello", endOfTurn: false))],
            Answer =
            [
                PeerFrame.Text(AssemblyAiFakeServer.BuildTurnJson("hello world", endOfTurn: true)),
                PeerFrame.Text(AssemblyAiFakeServer.BuildTerminationJson()),
            ],
        },
        "Cartesia" => new EndOfInputPeer(mode)
        {
            Preamble = silent ? [] : [PeerFrame.Text(CartesiaSttFake.BuildTranscriptJson("hello", 0.9f, isFinal: false))],
            IsEndOfInput = static t => t == "done",
            Progress = progress ?? [PeerFrame.Text(CartesiaSttFake.BuildTranscriptJson("hello", 0.9f, isFinal: false))],
            Answer =
            [
                PeerFrame.Text(CartesiaSttFake.BuildTranscriptJson("hello world", 0.95f, isFinal: true)),
                PeerFrame.Text(CartesiaSttFake.ReadFrame(CartesiaSttFake.DoneFrame)),
            ],
        },
        "Speechmatics" => new EndOfInputPeer(mode)
        {
            // Speechmatics speaks only after the client's StartRecognition.
            Replies = t => !silent && t.Contains("StartRecognition", StringComparison.Ordinal)
                ? [
                    PeerFrame.Text(SpeechmaticsFakeServer.BuildRecognitionStartedJson()),
                    PeerFrame.Text(SpeechmaticsFakeServer.BuildPartialTranscriptJson("hello", 0.9f)),
                  ]
                : [],
            IsEndOfInput = static t => t.Contains("EndOfStream", StringComparison.Ordinal),
            Progress = progress ?? [PeerFrame.Text(SpeechmaticsFakeServer.BuildPartialTranscriptJson("hello", 0.9f))],
            Answer =
            [
                PeerFrame.Text(SpeechmaticsFakeServer.BuildFinalTranscriptJson("hello world", 0.95f)),
                PeerFrame.Text(SpeechmaticsFakeServer.BuildEndOfTranscriptJson()),
            ],
        },
        _ => throw new ArgumentOutOfRangeException(nameof(client), client, null),
    };

    /// <summary>
    /// The recognizer <paramref name="client"/> names, pointed at a peer on <paramref name="port"/>,
    /// with its bounds on <paramref name="clock"/> (the recognizer's own default clock when none is given)
    /// and its <c>ConnectTimeoutSeconds</c> at <paramref name="connectTimeoutSeconds"/> (the option's own
    /// default when none is given). <paramref name="resultReader"/> wraps the reader its iterator reads
    /// results through, and <paramref name="receiveLoopStarted"/> runs first in its receive loop's task;
    /// neither is set when none is given.
    /// </summary>
    public static SpeechRecognizer CreateRecognizer(
        string client,
        int port,
        TimeProvider? clock = null,
        int? connectTimeoutSeconds = null,
        Func<ChannelReader<SpeechRecognitionResult>, ChannelReader<SpeechRecognitionResult>>? resultReader = null,
        Action? receiveLoopStarted = null)
    {
        var recognizer = Build(client, port, connectTimeoutSeconds, resultReader, receiveLoopStarted);
        if (clock is not null) UseClock(recognizer, clock);
        return recognizer;
    }

    private static SpeechRecognizer Build(
        string client,
        int port,
        int? connectTimeoutSeconds,
        Func<ChannelReader<SpeechRecognitionResult>, ChannelReader<SpeechRecognitionResult>>? resultReader,
        Action? receiveLoopStarted) => client switch
    {
        "Deepgram" => new DeepgramSpeechRecognizer(Options.Create(new DeepgramOptions
        {
            ApiKey = "test-key",
            BaseUri = $"ws://127.0.0.1:{port}/v1/listen",
            ConnectTimeoutSeconds = connectTimeoutSeconds ?? new DeepgramOptions().ConnectTimeoutSeconds,
        }))
        {
            ResultReader = resultReader ?? (static reader => reader),
            ReceiveLoopStarted = receiveLoopStarted ?? (static () => { }),
        },
        "AssemblyAI" => new AssemblyAiSpeechRecognizer(Options.Create(new AssemblyAiOptions
        {
            ApiKey = "test-key",
            BaseUri = $"ws://127.0.0.1:{port}/v3/ws",
            ConnectTimeoutSeconds = connectTimeoutSeconds ?? new AssemblyAiOptions().ConnectTimeoutSeconds,
        }))
        {
            ResultReader = resultReader ?? (static reader => reader),
            ReceiveLoopStarted = receiveLoopStarted ?? (static () => { }),
        },
        "Cartesia" => new CartesiaSpeechRecognizer(Options.Create(new CartesiaOptions
        {
            ApiKey = "test-key",
            BaseUri = $"ws://127.0.0.1:{port}/stt/websocket",
            ConnectTimeoutSeconds = connectTimeoutSeconds ?? new CartesiaOptions().ConnectTimeoutSeconds,
        }))
        {
            ResultReader = resultReader ?? (static reader => reader),
            ReceiveLoopStarted = receiveLoopStarted ?? (static () => { }),
        },
        "Speechmatics" => new SpeechmaticsSpeechRecognizer(Options.Create(new SpeechmaticsOptions
        {
            ApiKey = "test-key",
            BaseUri = $"ws://127.0.0.1:{port}/v2",
            ConnectTimeoutSeconds = connectTimeoutSeconds ?? new SpeechmaticsOptions().ConnectTimeoutSeconds,
        }))
        {
            ResultReader = resultReader ?? (static reader => reader),
            ReceiveLoopStarted = receiveLoopStarted ?? (static () => { }),
        },
        _ => throw new ArgumentOutOfRangeException(nameof(client), client, null),
    };

    /// <summary>Puts the bounds of <paramref name="recognizer"/> on <paramref name="clock"/>.</summary>
    private static void UseClock(SpeechRecognizer recognizer, TimeProvider clock)
    {
        switch (recognizer)
        {
            case DeepgramSpeechRecognizer deepgram: deepgram.TimeProvider = clock; break;
            case AssemblyAiSpeechRecognizer assemblyAi: assemblyAi.TimeProvider = clock; break;
            case CartesiaSpeechRecognizer cartesia: cartesia.TimeProvider = clock; break;
            case SpeechmaticsSpeechRecognizer speechmatics: speechmatics.TimeProvider = clock; break;
            default: throw new ArgumentOutOfRangeException(nameof(recognizer), recognizer.GetType().Name, null);
        }
    }

    /// <summary>The caller's audio: <paramref name="count"/> 20 ms frames of 8 kHz slin16, then the end of input.</summary>
    public static async IAsyncEnumerable<ReadOnlyMemory<byte>> Frames(
        int count, [EnumeratorCancellation] CancellationToken ct = default)
    {
        for (var i = 0; i < count; i++)
        {
            ct.ThrowIfCancellationRequested();
            yield return new byte[320];
            await Task.Yield();
        }
    }
}
