using System.Diagnostics;
using Wea.Fluent;
if (args.Length == 2)
{
    using var other = new ConsoleInstance(Guid.Parse(args[1]));
    if (args[0] == "secondary")
        return !other.TryOwn() && other.Signal() ? 0 : 1;
    if (args[0] == "crash")
    {
        if (!other.TryOwn()) return 1;
        // ExitProcess rather than managed disposal exercises kernel cleanup.
        Environment.Exit(19);
    }
    return 1;
}

static void Check(bool value, string message)
{
    if (!value) throw new Exception(message);
    Console.WriteLine("PASS " + message);
}
static int Launch(string command, Guid scope)
{
    var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, CreateNoWindow = true };
    if (Path.GetFileNameWithoutExtension(start.FileName).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
        start.ArgumentList.Add(typeof(Program).Assembly.Location);
    start.ArgumentList.Add(command);
    start.ArgumentList.Add(scope.ToString("D"));
    using var child = Process.Start(start) ?? throw new Exception("Could not start fixture");
    if (!child.WaitForExit(10000)) throw new Exception("Fixture timed out");
    return child.ExitCode;
}
var fixture = Guid.NewGuid();
using (var primary = new ConsoleInstance(fixture))
{
    Check(primary.TryOwn(), "first process owns the console");
    Check(!primary.Signal(), "before event registration signal fails safely");
    using var independent = new ConsoleInstance(Guid.NewGuid());
    Check(independent.TryOwn(), "independent scope can own a console");
    var wake = primary.CreateWake();
    Check(Launch("secondary", fixture) == 0, "second process signals but cannot own");
    Check(wake.WaitOne(1000) && !wake.WaitOne(0), "wake signal is auto-reset");
}
using (var next = new ConsoleInstance(fixture))
    Check(next.TryOwn(), "normal disposal allows restart");
using (var next = new ConsoleInstance(fixture))
{
    Check(Launch("crash", fixture) == 19, "child exits without releasing the mutex");
    Check(next.TryOwn(), "abandoned mutex is recoverable");
}
return 0;
