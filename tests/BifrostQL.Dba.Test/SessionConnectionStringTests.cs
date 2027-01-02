using BifrostQL.Core.Model;
using BifrostQL.Dba.Session;
using FluentAssertions;
using MySqlConnector;
using Xunit;

namespace BifrostQL.Dba.Test;

public sealed class SessionConnectionStringTests
{
    /// <summary>With the option the driver answers every date in a type of its own, which no pane can show.</summary>
    [Fact]
    public void A_mysql_session_does_not_take_over_AllowZeroDateTime()
    {
        var stamped = new MySqlConnectionStringBuilder(
            DbaSession.Stamp(BifrostDbProvider.MySql, "Server=db;Database=shop;AllowZeroDateTime=True"));

        stamped.AllowZeroDateTime.Should().BeFalse();
        stamped.Database.Should().Be("shop");
    }
}
