using System.Globalization;
using System.Runtime.CompilerServices;
using BenchmarkDotNet.Attributes;
using Microsoft.Extensions.Logging.Abstractions;

namespace Verbara.Sdk.Benchmarks;

/// <summary>
/// What a <c>Hangup</c> costs the conference table, per event (<c>OperationsPerInvoke</c>), against a table shaped like
/// one after a load: <see cref="Rooms"/> rooms holding <see cref="Held"/> participants between them. With
/// <c>CONFERENCE_HANGUP_RULE</c> defined (the candidate), a hangup goes through the server's rule: its cause is tested
/// first, and only a <c>Cause: 0</c> reaches the manager's relief signature. Without it (the reference, where a
/// <c>Hangup</c> never reaches the conference table) the same loop makes the same call, which does nothing with the
/// table, so the difference is the rule's cost. The cause is read per event from a field as the server reads it, an
/// <see cref="Nullable{T}"/> <see cref="int"/>, and the call is never inlined, so the JIT can neither fold the cause
/// test nor delete the loop. Every row is steady: no per-iteration setup. A class of its own, not parameters on
/// <see cref="ConferenceManagerBenchmark"/>, whose row names a baseline gates.
/// </summary>
[MemoryDiagnoser]
[ShortRunJob]
public class ConferenceHangupBenchmark
{
    private const int N = 1000;
    private const string JoinRoom = "room-0";
    private string[] _hungUpChannels = null!;
    private string[] _hungUpIds = null!;
    private string[] _joinChannels = null!;
    private string[] _joinIds = null!;
    private ConferenceManager _otherCause = null!;
    private ConferenceManager _causeZeroNobodyHeld = null!;
    private ConferenceManager _reliefAfterJoin = null!;
    private int? _causeOther;
    private int? _causeZero;
#if !CONFERENCE_HANGUP_RULE
    private int _seen;
#endif

    /// <summary>How many rooms the table holds.</summary>
    [Params(1, 50)]
    public int Rooms { get; set; }

    /// <summary>How many participants the rooms hold between them.</summary>
    [Params(10, 1000)]
    public int Held { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        _hungUpChannels = new string[N];
        _hungUpIds = new string[N];
        _joinChannels = new string[N];
        _joinIds = new string[N];
        for (var i = 0; i < N; i++)
        {
            _hungUpChannels[i] = "Local/replace@capture-" + i.ToString("x8", CultureInfo.InvariantCulture) + ";1";
            _hungUpIds[i] = "1796429999." + i.ToString(CultureInfo.InvariantCulture);
            _joinChannels[i] = "PJSIP/loop-" + i.ToString("x8", CultureInfo.InvariantCulture);
            _joinIds[i] = "1796429182." + i.ToString(CultureInfo.InvariantCulture);
        }

        _causeOther = 16;
        _causeZero = 0;
        _otherCause = Populated();
        _causeZeroNobodyHeld = Populated();
        _reliefAfterJoin = Populated();
    }

    /// <summary>A <c>Hangup</c> with <c>Cause: 16</c>: about three quarters of the <c>Hangup</c> frames measured.</summary>
    [Benchmark(OperationsPerInvoke = N)]
    public void Hangup_OtherCause()
    {
        for (var i = 0; i < N; i++)
            HangUp(_otherCause, _hungUpChannels[i], _hungUpIds[i], _causeOther);
    }

    /// <summary>
    /// A <c>Hangup</c> with <c>Cause: 0</c> of a channel no room holds: a <c>Local</c> leg or the far side of a dialog,
    /// most of the <c>Cause: 0</c> frames measured.
    /// </summary>
    [Benchmark(OperationsPerInvoke = N)]
    public void Hangup_CauseZeroNobodyHeld()
    {
        for (var i = 0; i < N; i++)
            HangUp(_causeZeroNobodyHeld, _hungUpChannels[i], _hungUpIds[i], _causeZero);
    }

    /// <summary>
    /// A participant joins <c>room-0</c> and is relieved: its <c>Hangup</c> carries <c>Cause: 0</c>. The candidate
    /// removes it and leaves a relief pending, resolved here as a listing that did not complete (no subscriber), which
    /// the server does off the dispatch. The reference leaves it held, so its later joins find it by channel.
    /// </summary>
    [Benchmark(OperationsPerInvoke = N)]
    public void JoinThenRelief_HeldParticipant()
    {
        for (var i = 0; i < N; i++)
        {
            _reliefAfterJoin.OnUserJoined(JoinRoom, 0, _joinChannels[i], _joinIds[i]);
            HangUp(_reliefAfterJoin, _joinChannels[i], _joinIds[i], _causeZero);
        }
    }

    private ConferenceManager Populated()
    {
        var manager = new ConferenceManager(NullLogger.Instance);
        for (var i = 0; i < Held; i++)
        {
            manager.OnUserJoined("room-" + (i % Rooms).ToString(CultureInfo.InvariantCulture), 0,
                "PJSIP/other-" + i.ToString(CultureInfo.InvariantCulture),
                "1796420000." + i.ToString(CultureInfo.InvariantCulture));
        }

        return manager;
    }

#if CONFERENCE_HANGUP_RULE
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void HangUp(ConferenceManager conferences, string channel, string uniqueId, int? cause)
    {
        if (cause == 0 && conferences.OnReliefSignature(channel, uniqueId) is { } room)
            conferences.FailReliefs(room, window: null);
    }
#else
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void HangUp(ConferenceManager conferences, string channel, string uniqueId, int? cause)
    {
        _ = conferences;
        _seen += (channel.Length + uniqueId.Length + cause.GetValueOrDefault()) & 0;
    }
#endif
}
