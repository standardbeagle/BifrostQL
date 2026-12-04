using System.Globalization;
using Xunit.Sdk;

namespace BifrostQL.TestDb;

/// <summary>
/// Where the sweep and the keep-on-failure decisions say what they did: xunit's diagnostic
/// messages (shown with <c>diagnosticMessages</c> on) and one append-only file shared by every
/// test process on the machine, <see cref="FilePath"/>.
/// </summary>
public static class TestDatabaseLog
{
    public const string FileVariable = "BIFROST_TEST_DB_LOG";

    /// <summary>
    /// <c>BIFROST_TEST_DB_LOG</c>, else <c>bifrost/test-databases.log</c> under the platform's
    /// local application data folder (<c>~/.local/share</c> on Linux). Not under the temp folder:
    /// runners such as fleet-run give each run its own TMPDIR and delete it afterwards.
    /// </summary>
    public static string FilePath { get; } = Environment.GetEnvironmentVariable(FileVariable) is { Length: > 0 } path
        ? path
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.Create), "bifrost", "test-databases.log");

    private static readonly object Gate = new();

    public static void Write(string message)
    {
        var line = string.Create(CultureInfo.InvariantCulture,
            $"{DateTime.UtcNow:yyyy-MM-ddTHH:mm:ssZ} pid {Environment.ProcessId}: {message}");
        TestOutcomeTracker.Active?.Diagnostics?.OnMessage(new DiagnosticMessage("[test databases] " + message));
        try
        {
            lock (Gate)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
                using var stream = new FileStream(FilePath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
                using var writer = new StreamWriter(stream);
                writer.WriteLine(line);
            }
        }
        catch (IOException)
        {
            // The log is a convenience; the diagnostic message above already carries the line.
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
