using BenchmarkDotNet.Running;
using Verbara.Sdk.Benchmarks;

// The untimed positive control of the connected-call rows runs on its own, before any timed run.
if (args is ["--control-connected-call"])
    return SessionConnectedCallControl.Run();

// The untimed positive control of the answered-hangup rows, likewise.
if (args is ["--control-answered-hangup"])
    return SessionAnsweredHangupControl.Run();

// The untimed positive control of the dial-pair rows, likewise.
if (args is ["--control-dial-pair"])
    return SessionDialPairControl.Run();

// Run all benchmarks in this assembly
BenchmarkSwitcher.FromAssembly(typeof(Program).Assembly).Run(args);
return 0;
