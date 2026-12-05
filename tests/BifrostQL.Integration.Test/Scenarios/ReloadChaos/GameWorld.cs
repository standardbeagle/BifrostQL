namespace BifrostQL.Integration.Test.Scenarios.ReloadChaos;

/// <summary>
/// The game world: worlds are the tenants (<c>world_id</c>), players carry a secret session
/// token the game master can deny, and the chat log is the one table a gRPC client may write.
/// DDL is portable across the four engines (VARCHAR/INT only). The C# rows below are the oracle
/// every front door is checked against.
/// </summary>
internal static class GameWorld
{
    public sealed record Player(int Id, string WorldId, string Handle, string DisplayName, int Level, string SecretToken);

    public sealed record Item(int Id, string WorldId, string Name, string Rarity);

    public sealed record Chat(int Id, string WorldId, int PlayerId, string Body);

    public static readonly Player[] Players =
    {
        new(1, "w1", "ash", "Ash of Emberfall", 12, "tok-ash"),
        new(2, "w1", "brim", "Brimstone", 30, "tok-brim"),
        new(3, "w1", "cinder", "Cinder Vale", 7, "tok-cinder"),
        new(4, "w2", "drift", "Driftwood", 41, "tok-drift"),
        new(5, "w2", "eira", "Eira Frost", 18, "tok-eira"),
        new(6, "w2", "fjord", "Fjord Runner", 3, "tok-fjord"),
    };

    public static readonly Item[] Items =
    {
        new(1, "w1", "Ember Blade", "rare"),
        new(2, "w1", "Ash Shield", "common"),
        new(3, "w2", "Frost Bow", "epic"),
        new(4, "w2", "Ice Charm", "common"),
    };

    public static readonly Chat[] ChatLog =
    {
        new(1, "w1", 1, "anyone up for the volcano raid?"),
        new(2, "w1", 2, "bring fire resist"),
        new(3, "w2", 4, "frost wyrm spotted at the fjord"),
    };

    public static IEnumerable<Player> PlayersIn(string world) => Players.Where(p => p.WorldId == world);

    public static string[] CreateSchema => new[]
    {
        "CREATE TABLE worlds (id VARCHAR(20) NOT NULL PRIMARY KEY, name VARCHAR(40) NOT NULL)",
        """
        CREATE TABLE players (
            id INT NOT NULL PRIMARY KEY,
            world_id VARCHAR(20) NOT NULL,
            handle VARCHAR(40) NOT NULL,
            display_name VARCHAR(80) NOT NULL,
            level INT NOT NULL,
            secret_token VARCHAR(40) NOT NULL)
        """,
        "CREATE TABLE guilds (id INT NOT NULL PRIMARY KEY, world_id VARCHAR(20) NOT NULL, name VARCHAR(40) NOT NULL)",
        "CREATE TABLE items (id INT NOT NULL PRIMARY KEY, world_id VARCHAR(20) NOT NULL, name VARCHAR(40) NOT NULL, rarity VARCHAR(20) NOT NULL)",
        "CREATE TABLE inventories (id INT NOT NULL PRIMARY KEY, world_id VARCHAR(20) NOT NULL, player_id INT NOT NULL, item_id INT NOT NULL, qty INT NOT NULL)",
        "CREATE TABLE chat_log (id INT NOT NULL PRIMARY KEY, world_id VARCHAR(20) NOT NULL, player_id INT NOT NULL, body VARCHAR(200) NOT NULL)",
    };

    public static IEnumerable<string> Seed()
    {
        yield return "INSERT INTO worlds (id, name) VALUES ('w1', 'Emberfall')";
        yield return "INSERT INTO worlds (id, name) VALUES ('w2', 'Frostmere')";
        foreach (var p in Players)
            yield return $"INSERT INTO players (id, world_id, handle, display_name, level, secret_token) VALUES ({p.Id}, '{p.WorldId}', '{p.Handle}', '{p.DisplayName}', {p.Level}, '{p.SecretToken}')";
        yield return "INSERT INTO guilds (id, world_id, name) VALUES (1, 'w1', 'Cinderborn')";
        yield return "INSERT INTO guilds (id, world_id, name) VALUES (2, 'w2', 'Rimewardens')";
        foreach (var i in Items)
            yield return $"INSERT INTO items (id, world_id, name, rarity) VALUES ({i.Id}, '{i.WorldId}', '{i.Name}', '{i.Rarity}')";
        yield return "INSERT INTO inventories (id, world_id, player_id, item_id, qty) VALUES (1, 'w1', 1, 1, 1)";
        yield return "INSERT INTO inventories (id, world_id, player_id, item_id, qty) VALUES (2, 'w2', 4, 3, 2)";
        foreach (var c in ChatLog)
            yield return $"INSERT INTO chat_log (id, world_id, player_id, body) VALUES ({c.Id}, '{c.WorldId}', {c.PlayerId}, '{c.Body}')";
    }

    /// <summary>The game master's migrations, as each engine spells them.</summary>
    public static class Migrations
    {
        public static string[] AddMood(ChaosEngine engine) => new[]
        {
            "ALTER TABLE players ADD mood VARCHAR(20) NULL",
            "UPDATE players SET mood = 'calm'",
        };

        public static string[] DropMood(ChaosEngine engine) => new[] { "ALTER TABLE players DROP COLUMN mood" };

        /// <summary>items.rarity becomes items.tier: add, copy, drop.</summary>
        public static string[] RenameRarityToTier(ChaosEngine engine) => new[]
        {
            "ALTER TABLE items ADD tier VARCHAR(20) NULL",
            "UPDATE items SET tier = rarity",
            "ALTER TABLE items DROP COLUMN rarity",
        };

        public static string[] AddQuests(ChaosEngine engine) => new[]
        {
            "CREATE TABLE quests (id INT NOT NULL PRIMARY KEY, world_id VARCHAR(20) NOT NULL, title VARCHAR(80) NOT NULL)",
            "INSERT INTO quests (id, world_id, title) VALUES (1, 'w1', 'Quench the Caldera')",
            "INSERT INTO quests (id, world_id, title) VALUES (2, 'w2', 'Thaw the Hollow')",
        };

        public static string[] DropQuests(ChaosEngine engine) => new[] { "DROP TABLE quests" };
    }
}
