using System;
using System.Runtime.CompilerServices;

// Compiled into every web host under site/videos (Directory.Build.targets there).
// Some takes and docs checks start a host with a mistake in its settings, to show
// that it refuses and why. Ends such a host with exit code 1 and the error on
// stderr, where .NET would abort the process and count it as a crash. Only for an
// exception out of Main: one on another thread still aborts, so that a running
// host that dies is seen as the fault it is.
static class StartupRefusal
{
    [ModuleInitializer]
    internal static void Register()
    {
        var main = Environment.CurrentManagedThreadId;
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            if (Environment.CurrentManagedThreadId != main)
                return;
            Console.Error.WriteLine(e.ExceptionObject);
            Environment.Exit(1);
        };
    }
}
