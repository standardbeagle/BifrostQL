using BifrostQL.Core.Model;
using BifrostQL.Core.QueryModel;
using FluentAssertions;

namespace BifrostQL.Core.Test.Model;

public class DbConnFactoryResolverTests
{
    // Registration facts run against their own registry. The process-wide one behind
    // DbConnFactoryResolver is read by every test in the assembly; clearing it or registering a
    // fake there raced DbModelLoaderTests, which registers SQL Server and resolves through it.
    private readonly DbConnFactoryRegistry _registry = new();

    #region DetectProvider - SQL Server

    [Theory]
    [InlineData("Server=localhost;Database=mydb;User Id=sa;Password=xxx;")]
    [InlineData("Server=localhost;Database=mydb;Trusted_Connection=True;")]
    [InlineData("Data Source=myserver;Initial Catalog=mydb;Integrated Security=True;")]
    [InlineData("Server=localhost,1433;Database=mydb;User Id=sa;Password=xxx;TrustServerCertificate=True;")]
    [InlineData("Server=tcp:myserver.database.windows.net,1433;Database=mydb;User Id=admin;Password=xxx;")]
    [InlineData("Data Source=myserver,1433;Initial Catalog=mydb;User Id=sa;Password=xxx;")]
    [InlineData("Data Source=tcp:host,1433")]
    [InlineData("Data Source=.")]
    [InlineData("Server=myserver;Database=mydb;Trusted_Connection=True;TrustServerCertificate=True;")]
    public void DetectProvider_SqlServer_ConnectionStrings_ReturnsSqlServer(string connectionString)
    {
        DbConnFactoryResolver.DetectProvider(connectionString).Should().Be(BifrostDbProvider.SqlServer);
    }

    #endregion

    #region DetectProvider - PostgreSQL

    [Theory]
    [InlineData("Host=localhost;Database=mydb;Username=postgres;Password=xxx;")]
    [InlineData("Host=localhost;Port=5432;Database=mydb;Username=postgres;Password=xxx;")]
    [InlineData("Host=localhost;Database=mydb;Username=postgres;Password=xxx;SSL Mode=Prefer;")]
    public void DetectProvider_PostgreSql_ConnectionStrings_ReturnsPostgreSql(string connectionString)
    {
        DbConnFactoryResolver.DetectProvider(connectionString).Should().Be(BifrostDbProvider.PostgreSql);
    }

    #endregion

    #region DetectProvider - MySQL

    [Theory]
    [InlineData("Server=localhost;Database=mydb;Uid=root;Pwd=xxx;")]
    [InlineData("Server=localhost;Port=3306;Database=mydb;Uid=root;Pwd=xxx;")]
    [InlineData("Server=localhost;Database=mydb;Uid=root;Pwd=xxx;SslMode=None;")]
    // The shape the connect-a-database and configuration pages document: no Uid/Pwd/SslMode,
    // so only the separate Port key marks it as MySQL (SqlClient has no Port keyword).
    [InlineData("Server=localhost;Port=3306;Database=mydb;User=root;Password=xxx")]
    [InlineData("Server=db;Port=3306;Database=x;User Id=u;Password=p")]
    [InlineData("Server=db;Port=3307;Database=x;User=u;Password=p")]
    public void DetectProvider_MySql_ConnectionStrings_ReturnsMySql(string connectionString)
    {
        DbConnFactoryResolver.DetectProvider(connectionString).Should().Be(BifrostDbProvider.MySql);
    }

    #endregion

    #region DetectProvider - SQLite

    [Theory]
    [InlineData("Data Source=mydb.db")]
    [InlineData("Data Source=:memory:")]
    [InlineData("Data Source=/path/to/database.sqlite")]
    [InlineData("Data Source=C:\\data\\test.sqlite3")]
    [InlineData("Filename=mydb.db")]
    [InlineData("Data Source=test.db;Mode=Memory")]
    // A "file:" URI is SQLite's own spelling of a data source, whatever the name ends in.
    [InlineData("Data Source=file::memory:?cache=shared")]
    [InlineData("Data Source=file:shop?mode=memory&cache=shared")]
    [InlineData("Data Source=file:shop.db?mode=ro")]
    [InlineData("Data Source=file:data/shop")]
    // A builder quotes a path that holds a space or an "=".
    [InlineData("Data Source=\"my shop.db\"")]
    [InlineData("Data Source='my shop.db'")]
    [InlineData("Data Source=\"file:shop?mode=ro\"")]
    public void DetectProvider_Sqlite_ConnectionStrings_ReturnsSqlite(string connectionString)
    {
        DbConnFactoryResolver.DetectProvider(connectionString).Should().Be(BifrostDbProvider.Sqlite);
    }

    #endregion

    #region DetectProvider - Edge Cases

    [Fact]
    public void DetectProvider_EmptyString_ThrowsArgumentException()
    {
        var act = () => DbConnFactoryResolver.DetectProvider("");
        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void DetectProvider_NullString_ThrowsArgumentException()
    {
        var act = () => DbConnFactoryResolver.DetectProvider(null!);
        act.Should().Throw<ArgumentException>();
    }

    [Theory]
    [InlineData("Foo=bar;Baz=qux")]
    [InlineData("Uri=https://example.com")]
    public void DetectProvider_UnrecognizedConnectionString_Throws(string connectionString)
    {
        // Fail fast rather than silently routing an unknown string to SQL Server.
        var act = () => DbConnFactoryResolver.DetectProvider(connectionString);
        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void DetectProvider_BareModeKey_DoesNotHijackAsSqlite()
    {
        // A "Mode=" key on a SQL Server string must not be mistaken for SQLite's
        // "Mode=Memory" — SQLite detection requires a data source / filename too.
        DbConnFactoryResolver
            .DetectProvider("Server=localhost;Database=mydb;User Id=sa;Password=x;Mode=ReadOnly")
            .Should().Be(BifrostDbProvider.SqlServer);
    }

    #endregion

    #region ParseProviderName

    [Theory]
    [InlineData("sqlserver", BifrostDbProvider.SqlServer)]
    [InlineData("SqlServer", BifrostDbProvider.SqlServer)]
    [InlineData("SQLSERVER", BifrostDbProvider.SqlServer)]
    [InlineData("mssql", BifrostDbProvider.SqlServer)]
    [InlineData("postgresql", BifrostDbProvider.PostgreSql)]
    [InlineData("postgres", BifrostDbProvider.PostgreSql)]
    [InlineData("npgsql", BifrostDbProvider.PostgreSql)]
    [InlineData("pgsql", BifrostDbProvider.PostgreSql)]
    [InlineData("mysql", BifrostDbProvider.MySql)]
    [InlineData("mariadb", BifrostDbProvider.MySql)]
    [InlineData("sqlite", BifrostDbProvider.Sqlite)]
    public void ParseProviderName_ValidNames_ReturnsCorrectProvider(string name, BifrostDbProvider expected)
    {
        DbConnFactoryResolver.ParseProviderName(name).Should().Be(expected);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void ParseProviderName_EmptyOrWhitespace_ThrowsArgumentException(string name)
    {
        var act = () => DbConnFactoryResolver.ParseProviderName(name);
        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void ParseProviderName_UnknownProvider_ThrowsArgumentException()
    {
        var act = () => DbConnFactoryResolver.ParseProviderName("oracle");
        act.Should().Throw<ArgumentException>()
            .WithMessage("*Unknown provider*oracle*");
    }

    #endregion

    #region Create - Registered SQL Server

    [Fact]
    public void Create_NoProvider_SqlServerConnectionString_ReturnsRegisteredFactory()
    {
        _registry.Register(BifrostDbProvider.SqlServer, cs => new SqlServerDbConnFactory(cs));

        var factory = _registry.Create("Server=localhost;Database=mydb;User Id=sa;Password=xxx;");

        factory.Should().BeOfType<SqlServerDbConnFactory>();
        factory.Dialect.Should().BeAssignableTo<ISqlDialect>();
    }

    [Fact]
    public void Create_ExplicitSqlServer_ReturnsRegisteredFactory()
    {
        _registry.Register(BifrostDbProvider.SqlServer, cs => new SqlServerDbConnFactory(cs));

        var factory = _registry.Create("Server=localhost;Database=mydb;", BifrostDbProvider.SqlServer);

        factory.Should().BeOfType<SqlServerDbConnFactory>();
    }

    [Fact]
    public void Create_UnregisteredSqlServer_ThrowsInvalidOperation()
    {
        var act = () => _registry.Create("Server=localhost;Database=mydb;", BifrostDbProvider.SqlServer);

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*No factory registered*SqlServer*");
    }

    #endregion

    #region Create - Registered Provider

    [Fact]
    public void Create_RegisteredProvider_UsesRegisteredFactory()
    {
        var mockFactory = NSubstitute.Substitute.For<IDbConnFactory>();
        _registry.Register(BifrostDbProvider.Sqlite, cs => mockFactory);

        var result = _registry.Create("Data Source=test.db", BifrostDbProvider.Sqlite);

        result.Should().BeSameAs(mockFactory);
    }

    [Fact]
    public void Create_RegisteredProvider_AutoDetected_UsesRegisteredFactory()
    {
        var mockFactory = NSubstitute.Substitute.For<IDbConnFactory>();
        _registry.Register(BifrostDbProvider.Sqlite, cs => mockFactory);

        var result = _registry.Create("Data Source=test.db");

        result.Should().BeSameAs(mockFactory);
    }

    [Fact]
    public void Create_UnregisteredNonSqlServer_ThrowsInvalidOperation()
    {
        var act = () => _registry.Create(
            "Host=localhost;Database=mydb;Username=postgres;Password=xxx;",
            BifrostDbProvider.PostgreSql);

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*No factory registered*PostgreSql*");
    }

    #endregion

    #region Create - Validation

    [Fact]
    public void Create_EmptyConnectionString_ThrowsArgumentException()
    {
        var act = () => _registry.Create("");
        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Create_NullConnectionString_ThrowsArgumentException()
    {
        var act = () => _registry.Create(null!);
        act.Should().Throw<ArgumentException>();
    }

    #endregion

    #region Register

    [Fact]
    public void Register_OverwritesPrevious()
    {
        var factory1 = NSubstitute.Substitute.For<IDbConnFactory>();
        var factory2 = NSubstitute.Substitute.For<IDbConnFactory>();

        _registry.Register(BifrostDbProvider.MySql, cs => factory1);
        _registry.Register(BifrostDbProvider.MySql, cs => factory2);

        var result = _registry.Create("Server=localhost;Uid=root;Pwd=xxx;", BifrostDbProvider.MySql);
        result.Should().BeSameAs(factory2);
    }

    [Fact]
    public void Register_NullCreator_ThrowsArgumentNullException()
    {
        var act = () => _registry.Register(BifrostDbProvider.Sqlite, null!);
        act.Should().Throw<ArgumentNullException>();
    }

    #endregion

    #region ParseConnectionStringParts

    [Fact]
    public void ParseConnectionStringParts_BasicParsing_ReturnsKeyValuePairs()
    {
        var parts = DbConnFactoryResolver.ParseConnectionStringParts("Server=localhost;Database=mydb;User Id=sa;");

        parts.Should().ContainKey("Server");
        parts.Should().ContainKey("Database");
        parts.Should().ContainKey("User Id");
        parts["Server"].Should().Be("localhost");
        parts["Database"].Should().Be("mydb");
    }

    [Fact]
    public void ParseConnectionStringParts_CaseInsensitiveLookup()
    {
        var parts = DbConnFactoryResolver.ParseConnectionStringParts("Server=localhost;Database=mydb;");

        parts.Should().ContainKey("server");
        parts.Should().ContainKey("DATABASE");
    }

    [Fact]
    public void ParseConnectionStringParts_TrimsWhitespace()
    {
        var parts = DbConnFactoryResolver.ParseConnectionStringParts(" Server = localhost ; Database = mydb ;");

        parts["Server"].Should().Be("localhost");
        parts["Database"].Should().Be("mydb");
    }

    [Fact]
    public void ParseConnectionStringParts_EmptySemicolons_Ignored()
    {
        var parts = DbConnFactoryResolver.ParseConnectionStringParts("Server=localhost;;Database=mydb;");

        parts.Should().HaveCount(2);
    }

    [Fact]
    public void ParseConnectionStringParts_NoEquals_SkipsSegment()
    {
        var parts = DbConnFactoryResolver.ParseConnectionStringParts("Server=localhost;garbage;Database=mydb;");

        parts.Should().HaveCount(2);
    }

    #endregion
}
