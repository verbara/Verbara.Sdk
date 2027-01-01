using System.Diagnostics;

namespace Verbara.Sdk.Agi.Tests.TestSupport
{
    /// <summary>
    /// Runs one scenario of this assembly in a child process that has no test runner in it. The runner takes what would be an
    /// unhandled exception, so only such a process can show that a server ends it, or does not.
    /// </summary>
    /// <remarks>The scenario starts from a .NET startup hook, which runs before the child's own entry point, and the child then exits.</remarks>
    internal static class AloneProcess
    {
        private const string Variable = "VERBARA_TEST_AGI_ALONE";

        /// <summary>A child still running after this is ended, and the test fails.</summary>
        private static readonly TimeSpan Bound = TimeSpan.FromMinutes(2);

        /// <summary>Runs <paramref name="scenario"/> in a child, and returns its exit code and what it wrote.</summary>
        public static async Task<(int ExitCode, string Output)> RunAsync(string scenario, CancellationToken cancellationToken)
        {
            var assembly = Path.Combine(AppContext.BaseDirectory, $"{typeof(AloneProcess).Assembly.GetName().Name}.dll");
            var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            start.ArgumentList.Add(assembly);
            start.Environment["DOTNET_STARTUP_HOOKS"] = assembly;
            start.Environment[Variable] = scenario;

            // A crash is what the child may end in, and no dump of it is wanted.
            start.Environment["DOTNET_DbgEnableMiniDump"] = "0";

            using var child = Process.Start(start)!;
            using var bound = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            bound.CancelAfter(Bound);
            try
            {
                var output = child.StandardOutput.ReadToEndAsync(bound.Token);
                var errors = child.StandardError.ReadToEndAsync(bound.Token);
                await child.WaitForExitAsync(bound.Token);
                return (child.ExitCode, await output + await errors);
            }
            finally
            {
                if (!child.HasExited)
                    child.Kill(entireProcessTree: true);
            }
        }

        /// <summary>The child's side. Returns only when this process is not such a child.</summary>
        public static void RunIfAsked()
        {
            if (Environment.GetEnvironmentVariable(Variable) is not { } scenario)
                return;

            string outcome;
            try
            {
                outcome = Server.FastAgiServerConnectionLimitTests.RunAloneAsync(scenario).GetAwaiter().GetResult();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // Told apart from an exception nobody catches, which ends the process with a signal.
                Console.Out.WriteLine(ex);
                Environment.Exit(1);
                return;
            }

            Console.Out.WriteLine(outcome);
            Environment.Exit(0);
        }
    }
}

#pragma warning disable CA1050, MA0047, S3903 // The runtime looks for a type of this name, in no namespace.
internal static class StartupHook
{
    public static void Initialize() => Verbara.Sdk.Agi.Tests.TestSupport.AloneProcess.RunIfAsked();
}
#pragma warning restore CA1050, MA0047, S3903
