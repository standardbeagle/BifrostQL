using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
using BifrostQL.Core.QueryModel.TestFixtures;
using BifrostQL.Core.Schema;
using BifrostQL.Model;
using FluentAssertions;
using NSubstitute;
using System.Data.Common;

namespace BifrostQL.Core.Test.Schema;

/// <summary>
/// Tests for <see cref="ProfileModelCache"/>: from one shared DB read it builds and
/// memoizes a (model, schema) per profile name. The base/"dev" profile carries no
/// metadata (raw schema); a registered "poly" profile overlays a polymorphic rule that
/// shapes its model. Builds are independent per profile and cached per name.
/// </summary>
public sealed class ProfileModelCacheTests
{
    private static readonly string[] PolyMetadata =
    {
        "*.notes { polymorphic-type-column: entity_type; polymorphic-id-column: entity_id; polymorphic-map: company=companies }"
    };

    /// <summary>
    /// A CRM-like read: companies (single-PK parent) and a shared notes table with
    /// entity_type/entity_id discriminator columns but NO polymorphic metadata baked in.
    /// </summary>
    private static SchemaData BuildCrmRead()
    {
        var companies = MakeTable("companies", t => t
            .WithPrimaryKey("company_id")
            .WithColumn("name", "nvarchar"));
        var notes = MakeTable("notes", t => t
            .WithPrimaryKey("note_id")
            .WithColumn("entity_type", "nvarchar")
            .WithColumn("entity_id", "int")
            .WithColumn("content", "nvarchar"));

        return new SchemaData(
            new Dictionary<ColumnRef, List<ColumnConstraintDto>>(),
            Array.Empty<ColumnDto>(),
            new List<IDbTable> { companies, notes });
    }

    private static DbTable MakeTable(string name, Action<DbModelTestFixture.TableBuilder> configure)
    {
        var builder = new DbModelTestFixture.TableBuilder(name);
        configure(builder);
        return builder.Build();
    }

    private static DbModelLoader MakeLoader()
    {
        var connFactory = Substitute.For<IDbConnFactory>();
        var connection = Substitute.For<DbConnection>();
        var schemaReader = Substitute.For<ISchemaReader>();

        connFactory.GetConnection().Returns(connection);
        connFactory.SchemaReader.Returns(schemaReader);
        connFactory.TypeMapper.Returns(SqlServerTypeMapper.Instance);
        schemaReader.ReadSchemaAsync(connection).Returns(BuildCrmRead());

        return new DbModelLoader(connFactory, new MetadataLoader(Array.Empty<string>()));
    }

    private static BifrostProfileRegistry MakePolyRegistry()
    {
        var registry = new BifrostProfileRegistry();
        registry.Add(new BifrostProfile
        {
            Name = "poly",
            Modules = new[] { "polymorphic" },
            Metadata = PolyMetadata,
        });
        return registry;
    }

    private static async Task<ProfileModelCache> MakeCacheAsync(BifrostProfileRegistry? registry = null)
    {
        var loader = MakeLoader();
        var read = await loader.ReadAsync();
        return new ProfileModelCache(
            loader,
            read,
            Array.Empty<string>(),
            additionalMetadata: null,
            registry: registry ?? MakePolyRegistry());
    }

    private static bool HasPolymorphicLink((IDbModel Model, GraphQL.Types.ISchema Schema) built)
        => built.Model.GetTableFromDbName("companies").MultiLinks.ContainsKey("notes");

    [Fact]
    public async Task GetFor_UnknownOrEmptyProfile_BuildsRawModelWithoutPolymorphicLink()
    {
        // Arrange
        var cache = await MakeCacheAsync();

        // Act — "dev" is not registered → empty default profile, no overlay.
        var dev = cache.GetFor("dev");

        // Assert — no synthetic polymorphic MultiLink on companies.
        dev.Model.GetTableFromDbName("companies").MultiLinks.Should().NotContainKey("notes");
    }

    [Fact]
    public async Task GetFor_NullProfile_BehavesAsDefault()
    {
        // Arrange
        var cache = await MakeCacheAsync();

        // Act
        var byNull = cache.GetFor(null);

        // Assert — raw model, no overlay.
        byNull.Model.GetTableFromDbName("companies").MultiLinks.Should().NotContainKey("notes");
    }

    [Fact]
    public async Task GetFor_RegisteredProfile_AppliesItsMetadataToModelAndSchema()
    {
        // Arrange
        var cache = await MakeCacheAsync();

        // Act
        var poly = cache.GetFor("poly");
        poly.Schema.Initialize();

        // Assert — the profile's polymorphic rule yields a notes MultiLink on companies.
        poly.Model.GetTableFromDbName("companies").MultiLinks.Should().ContainKey("notes");

        // Assert — the built schema exposes the companies type.
        poly.Schema.AllTypes.Any(t => t.Name == "companies").Should().BeTrue();
    }

    [Fact]
    public async Task GetFor_SameProfileTwice_ReturnsCachedInstance()
    {
        // Arrange
        var cache = await MakeCacheAsync();

        // Act
        var first = cache.GetFor("dev");
        var second = cache.GetFor("dev");

        // Assert — memoized: same model instance on repeat.
        second.Model.Should().BeSameAs(first.Model);
        second.Schema.Should().BeSameAs(first.Schema);
    }

    [Fact]
    public async Task GetFor_DifferentProfiles_ProduceDistinctModelInstances()
    {
        // Arrange
        var cache = await MakeCacheAsync();

        // Act
        var dev = cache.GetFor("dev");
        var poly = cache.GetFor("poly");

        // Assert — independent builds per profile.
        poly.Model.Should().NotBeSameAs(dev.Model);
    }

    [Fact]
    public async Task Reset_ClearsMemo_SoNextGetForRebuilds()
    {
        // Arrange
        var cache = await MakeCacheAsync();
        var before = cache.GetFor("dev");

        // Act
        cache.Reset();
        var after = cache.GetFor("dev");

        // Assert — a fresh build after reset.
        after.Model.Should().NotBeSameAs(before.Model);
    }

    [Fact]
    public async Task GetFor_ConcurrentRequestsForSameProfile_BuildExactlyOnce()
    {
        // Arrange
        var cache = await MakeCacheAsync();
        var buildCount = 0;
        cache.OnBuilding = _ => Interlocked.Increment(ref buildCount);

        // Act — a burst of concurrent requests for one profile.
        var tasks = Enumerable.Range(0, 8)
            .Select(_ => Task.Run(() => cache.GetFor("poly")))
            .ToArray();
        var built = await Task.WhenAll(tasks);

        // Assert — one build, every caller got the same memoized pair.
        buildCount.Should().Be(1);
        built.Should().OnlyContain(b => ReferenceEquals(b.Model, built[0].Model));
    }

    [Fact]
    public async Task GetFor_MemoizedProfileHit_IsNotBlockedByAnotherProfilesBuild()
    {
        // Arrange — "dev" is memoized; a "poly" build is then parked mid-flight.
        var cache = await MakeCacheAsync();
        var dev = cache.GetFor("dev");

        using var polyBuildStarted = new SemaphoreSlim(0, 1);
        using var releasePolyBuild = new SemaphoreSlim(0, 1);
        cache.OnBuilding = name =>
        {
            if (!string.Equals(name, "poly", StringComparison.OrdinalIgnoreCase))
                return;
            polyBuildStarted.Release();
            releasePolyBuild.Wait(TimeSpan.FromSeconds(30)).Should().BeTrue();
        };

        var polyTask = Task.Run(() => cache.GetFor("poly"));
        (await polyBuildStarted.WaitAsync(TimeSpan.FromSeconds(30))).Should().BeTrue();

        try
        {
            // Act — while the poly build is blocked, a memoized dev hit must complete.
            var devHit = await Task.Run(() => cache.GetFor("dev"))
                .WaitAsync(TimeSpan.FromSeconds(10));

            // Assert — served from the memo, not queued behind the in-flight build.
            devHit.Model.Should().BeSameAs(dev.Model);
            polyTask.IsCompleted.Should().BeFalse("the poly build is still parked");
        }
        finally
        {
            releasePolyBuild.Release();
        }

        (await polyTask).Model.Should().NotBeNull();
    }

    [Fact]
    public async Task GetFor_FailedBuild_IsRetriedOnNextRequest()
    {
        // Arrange — first build attempt fails; the failure must not be memoized.
        var cache = await MakeCacheAsync();
        var attempts = 0;
        cache.OnBuilding = _ =>
        {
            if (Interlocked.Increment(ref attempts) == 1)
                throw new InvalidOperationException("transient build failure");
        };

        // Act + Assert — first call surfaces the failure.
        var act = () => cache.GetFor("poly");
        act.Should().Throw<InvalidOperationException>();

        // Act + Assert — next call retries and succeeds.
        var recovered = cache.GetFor("poly");
        recovered.Model.Should().NotBeNull();
        attempts.Should().Be(2);
    }

    // ---- A-25: a rebound profile is never served from the model of the profile it replaced -------

    [Fact]
    public async Task GetFor_AfterTheRegistryRebindsAProfile_BuildsTheNewRules_WithoutAReset()
    {
        // Arrange — "poly" is built and memoized with its polymorphic rule.
        var registry = MakePolyRegistry();
        var cache = await MakeCacheAsync(registry);
        HasPolymorphicLink(cache.GetFor("poly")).Should().BeTrue("the control: the first rules shape the model");

        // Act — the profile is replaced under the same name, without the rule; nothing resets the cache.
        registry.ReplaceAll(new[] { new BifrostProfile { Name = "poly", Modules = new[] { "polymorphic" } } });

        // Assert — the replaced profile's model is not served.
        HasPolymorphicLink(cache.GetFor("poly")).Should().BeFalse();
    }

    [Fact]
    public async Task GetFor_ResolvedBeforeAnApply_CannotLeaveTheOldModelBehindAfterIt()
    {
        // Arrange — the cache has never built "poly". A request resolves the profile (with its
        // polymorphic rule) and is parked before it reads or installs the memo entry.
        var registry = MakePolyRegistry();
        var cache = await MakeCacheAsync(registry);
        using var resolved = new SemaphoreSlim(0, 1);
        using var release = new SemaphoreSlim(0, 1);
        var parked = 0;
        cache.OnResolved = name =>
        {
            if (!string.Equals(name, "poly", StringComparison.OrdinalIgnoreCase) || Interlocked.Exchange(ref parked, 1) == 1)
                return;
            resolved.Release();
            release.Wait(TimeSpan.FromSeconds(30)).Should().BeTrue();
        };
        var inFlight = Task.Run(() => cache.GetFor("poly"));
        (await resolved.WaitAsync(TimeSpan.FromSeconds(30))).Should().BeTrue();

        // Act — an apply lands in that window, exactly as the desktop's does: the registry is
        // rebound (the rule removed), then the per-profile models are reset.
        registry.ReplaceAll(new[] { new BifrostProfile { Name = "poly", Modules = new[] { "polymorphic" } } });
        cache.Reset();
        release.Release();
        var raced = await inFlight.WaitAsync(TimeSpan.FromSeconds(30));

        // Assert — the parked request did not install the old profile's model for everyone after it.
        HasPolymorphicLink(cache.GetFor("poly")).Should().BeFalse("the request after the apply reads the applied rules");
        HasPolymorphicLink(raced).Should().BeFalse("the parked request is served the profile the registry now holds");
    }
}
