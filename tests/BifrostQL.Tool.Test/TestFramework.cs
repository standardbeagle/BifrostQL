// Starts the databases this assembly's tests need and keeps a failed test's (TestDatabases).
[assembly: Xunit.TestFramework(typeof(BifrostQL.TestDb.OutcomeTrackingTestFramework))]
