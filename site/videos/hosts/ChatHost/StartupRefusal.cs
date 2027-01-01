using System.Runtime.CompilerServices;

// Some takes start a host with a mistake in its settings, to show that it
// refuses and why. Ends such a host with exit code 1 and the error on stderr,
// where .NET would abort the process and count it as a crash.
static class StartupRefusal
{
    [ModuleInitializer]
    internal static void Register() => AppDomain.CurrentDomain.UnhandledException += (_, e) =>
    {
        Console.Error.WriteLine(e.ExceptionObject);
        Environment.Exit(1);
    };
}
