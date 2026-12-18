# Verbara.Sdk.Activities

High-level call activity abstractions for Asterisk AGI — async state-machine-driven operations for common telephony workflows.

## Installation

```bash
dotnet add package Verbara.Sdk.Activities
```

## Quick Start

```csharp
// Inside a FastAGI script handler
["dial-out.agi"] = async channel =>
{
    await channel.AnswerAsync();

    var dial = new DialActivity(channel)
    {
        Target = new EndPoint("SIP/1001"),
        Timeout = TimeSpan.FromSeconds(30)
    };

    await dial.StartAsync();
    Console.WriteLine($"Dial result: {dial.DialStatus}"); // ANSWER, BUSY, NOANSWER, etc.

    if (dial.Status == ActivityStatus.Completed)
    {
        var hold = new HoldActivity(channel) { MusicOnHoldClass = "default" };
        await hold.StartAsync();
    }

    await channel.HangupAsync();
}
```

## Features

- `DialActivity` — originate outbound call; exposes `DialStatus` (ANSWER, BUSY, NOANSWER, CANCEL, CONGESTION, or `null` when Asterisk left it unset)
- `HoldActivity` — put a channel on music-on-hold with configurable class
- `BridgeActivity` — bridge the current channel to a target channel by name
- `HangupActivity`, `PlayMessageActivity`, `QueueActivity`, `ParkActivity`, `BlindTransferActivity`, `VoicemailActivity`, `ExternalMediaActivity`
- `ConfBridgeActivity` — join a ConfBridge conference, optionally naming its bridge profile, user profile and menu from `confbridge.conf`
- **An activity whose dialplan application does not exist fails** (from 2.12.0): Asterisk replies `-2` to its `EXEC`, and `StartAsync` throws `AgiApplicationNotFoundException` with the status `Failed`. Any other value completes the activity. `DialActivity` and `QueueActivity` read `DIALSTATUS` and `QUEUESTATUS` after a `-1` too, because `-1` is also how an answered call ends when the party who answered hangs up first (`DialStatus` is then `ANSWER`); after a hangup inside the application they still read it, because Asterisk answers the status read with the variable even after the caller hung up (150 of 150 sessions measured). They skip the read, leaving the status `null`, only when `IAgiChannel.HangupNoticeReceived` was already `true` when the application returned. A status Asterisk left unset is `null` too (from 2.12.0; 2.11.x gave `"0"`), as `QueueStatus` is on a queue call a member answered, and `HangupNoticeReceived` does not tell the two apart: the notice can also arrive while the read's reply is awaited.
- `IActivity` — common interface: `StartAsync()`, `CancelAsync()`, `Status`, `StatusChanges` (`IObservable<ActivityStatus>`)
  - **A `StatusChanges` subscriber that throws stops nothing else** (from 2.11.0): every other subscriber still receives the status and the completion, the activity ends as it would and runs its cancellation work, and nothing is thrown from `Subscribe`, `StartAsync`, `CancelAsync` or `DisposeAsync`. The failure is **counted, not logged** (the activity bases hold no logger): `activities.status.subscriber_faults` on the meter `Verbara.Sdk.Activities` (in `VerbaraTelemetry.MeterNames`), tagged `activity.type` with the activity's type name. A subscriber subscribed directly stays subscribed; one composed through an operator (`Where`, `Select`, …) is ended on its first failure.
  - **Disposing a running activity ends it `Cancelled`**, announced once and before the completion, and the pending `StartAsync` returns without throwing, whichever thread disposes it and however late the work behind it stops (from 2.12.0; before, that start could throw `ObjectDisposedException` and the `Cancelled` was lost).
  - **Nothing follows `Cancelled`** (from 2.12.0): in an activity of your own, `SetStatus` does nothing once the activity was cancelled or disposed. When `CancelAsync` stops a starting or running activity, `Status` reads `Cancelled` as it returns, and a status of yours that is being announced on another thread is still announced first. Once your work has written an ending of its own, such as `Completed`, `CancelAsync` leaves it as it is and announces nothing; an ARI activity's `OnCancellingAsync` still runs.
  - **Disposing an activity twice is safe** (from 2.12.0), one disposal after the other or both at the same moment: the first does the work, the other does nothing and can return before the first has ended. `Status`, `StartAsync` and `CancelAsync` still throw `ObjectDisposedException` on a disposed activity; while an observer is still handling a status when the disposal returns, `Status` and `CancelAsync` do so only once `StatusChanges` has completed, and until then `StartAsync` can throw `InvalidOperationException` instead.
- Native AOT compatible

## Blocking on a call

None of an activity's own awaits resumes on the caller's `SynchronizationContext` (from 2.12.0). A thread that blocks on
`StartAsync`, `CancelAsync` or `DisposeAsync` from a single-threaded context, such as a UI thread, is not needed for the
call to finish.
Your own `await` still resumes on your context. An ending the start reaches after its first asynchronous step
(`Completed`, `Failed` or `Cancelled`) is announced to `StatusChanges` off your context, and so is the completion of
`StatusChanges` when you dispose an `ExternalMediaActivity` whose audio stream is connected. The `Cancelled` that
`CancelAsync` itself announces, or a disposal that has nothing to wait for, still reaches the observer on the thread that
called it, unless an observer is handling another status at that moment.

Post to your UI thread from the observer, and do not block on it. The ending is announced before the start returns, and
inside the activity's lock unless a disposal or a `SetStatus` of your own announces it, so an observer that waits for a UI
thread that is itself cancelling the same activity, or blocked on its `StartAsync`, waits for good. An observer that itself
blocks on the activity's `StartAsync` waits for good too: while it handles a `Completed`, `Failed` or `Cancelled` that the
activity announces itself, while it handles a status that your work itself wrote with `SetStatus`, and while it handles a
status of your own written from outside the work, such as from an event handler or another thread, if the activity is
stopped meanwhile. `await` the start there instead. A disposal does not wait
for an observer that is handling a status: it returns, and the `Cancelled` of a running activity and the completion follow
that status, on the thread that is announcing it. The exception is the current status that an observer receives while it
subscribes: a disposal, `CancelAsync` and `Status` wait until the observer has handled it.

## Documentation

See the [main README](../../README.md) for full documentation.
