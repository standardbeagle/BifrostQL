// Tracks test outcomes so every TestDatabases.CreateAsync database is dropped when the tests that
// used it passed and kept (named in the failing test's output) when one failed.
[assembly: Xunit.TestFramework(BifrostQL.TestDb.OutcomeTrackingTestFramework.TypeName, BifrostQL.TestDb.OutcomeTrackingTestFramework.AssemblyName)]
