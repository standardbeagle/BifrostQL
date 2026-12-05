using BifrostQL.Core.Model;
using FluentAssertions;

namespace BifrostQL.Integration.Test.Scenarios.HostileHospital;

/// <summary>
/// Where the scenario's feature set does not exist on an engine, the engine must say so instead of
/// silently running without it. <c>user-context-function</c> is PostgreSQL and SQL Server only: on
/// SQLite and MySQL the paranoid admins' metadata, with the function declared, must fail at host
/// build (production registration) rather than serve callers whose roles were never loaded.
/// </summary>
[Trait("Category", "Scenario")]
public sealed class HostileHospitalEngineRefusalTests
{
    [SkippableTheory]
    [InlineData(HospitalEngine.Sqlite)]
    [InlineData(HospitalEngine.MySql)]
    public async Task UserContextFunction_IsRefusedAtModelLoad_OnEnginesWithoutTableFunctions(HospitalEngine engine)
    {
        Skip.IfNot(HospitalHost.Available(engine), HospitalHost.SkipReason(engine));

        var start = async () =>
        {
            await using var host = await HospitalHost.StartAsync(engine, "ucf_refusal", schema =>
            {
                var metadata = schema.Metadata();
                metadata[0] = metadata[0].Replace(" }", $"; user-context-function: {schema.Main}.hospital_ctx }}", StringComparison.Ordinal);
                return metadata;
            });
        };

        (await start.Should().ThrowAsync<ModelConfigValidationException>()).Which.Message.Should()
            .Contain(":root [user-context-function]: this database has no table-valued functions; user-context-function needs PostgreSQL or SQL Server");
    }

    [SkippableTheory]
    [InlineData(HospitalEngine.Sqlite)]
    [InlineData(HospitalEngine.MySql)]
    public async Task Control_TheSameMetadataWithoutTheFunction_Starts(HospitalEngine engine)
    {
        Skip.IfNot(HospitalHost.Available(engine), HospitalHost.SkipReason(engine));
        await using var host = await HospitalHost.StartAsync(engine, "ucf_control");
        host.Schema.Metadata()[0].Should().NotContain("user-context-function");
    }
}
