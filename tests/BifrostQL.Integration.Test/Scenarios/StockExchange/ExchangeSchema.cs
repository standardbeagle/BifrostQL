namespace BifrostQL.Integration.Test.Scenarios.StockExchange;

/// <summary>
/// The exchange's DDL on each engine: accounts, instruments, orders, fills, positions (composite
/// key), a double-entry ledger whose insert trigger keeps <c>accounts.cash</c> and refuses a client
/// overdraft with a custom error code, and the CDC outbox with the claim columns two hosts need.
/// Prices are <c>decimal(19,4)</c> and every value the scenario writes is a multiple of 0.25, so
/// SQLite's binary floating point sums them exactly.
/// </summary>
internal static class ExchangeSchema
{
    public const string OverdraftMessage = "Overdraft refused: a client account cannot go below zero.";

    /// <summary>The custom code each engine's overdraft refusal raises, listed in <c>db-error-passthrough</c>.</summary>
    public static string OverdraftCode(ExchangeEngine engine) => engine switch
    {
        ExchangeEngine.Postgres => "OVD01",
        ExchangeEngine.MySql => "45001",
        ExchangeEngine.SqlServer => "51001",
        _ => "1811", // SQLITE_CONSTRAINT_TRIGGER: RAISE(ABORT, ...) has no code of its own.
    };

    public const string ReloadChannel = "exchange_schema";

    public static IReadOnlyList<string> Ddl(ExchangeEngine engine) => engine switch
    {
        ExchangeEngine.Postgres => Postgres,
        ExchangeEngine.SqlServer => SqlServer,
        ExchangeEngine.MySql => MySql,
        _ => Sqlite,
    };

    /// <summary>The mid-run migration: a nullable column on <c>orders</c>.</summary>
    public static string AddClientTag(ExchangeEngine engine) => engine switch
    {
        ExchangeEngine.SqlServer => "ALTER TABLE orders ADD client_tag NVARCHAR(32) NULL",
        _ => "ALTER TABLE orders ADD COLUMN client_tag VARCHAR(32) NULL",
    };

    private static readonly string[] Postgres =
    {
        "CREATE TYPE order_side AS ENUM ('buy', 'sell')",
        "CREATE TABLE accounts (id INT PRIMARY KEY, name VARCHAR(40) NOT NULL, kind VARCHAR(10) NOT NULL CONSTRAINT accounts_kind_enum CHECK (kind IN ('client', 'house')), cash DECIMAL(19,4) NOT NULL DEFAULT 0)",
        "CREATE TABLE instruments (id INT PRIMARY KEY, symbol VARCHAR(10) NOT NULL UNIQUE, price DECIMAL(19,4) NOT NULL CONSTRAINT instruments_price_positive CHECK (price > 0))",
        """
        CREATE TABLE orders (
            id INT PRIMARY KEY,
            account_id INT NOT NULL CONSTRAINT orders_account_fk REFERENCES accounts (id),
            instrument_id INT NOT NULL CONSTRAINT orders_instrument_fk REFERENCES instruments (id),
            side order_side NOT NULL,
            quantity INT NOT NULL CONSTRAINT orders_quantity_positive CHECK (quantity > 0),
            price DECIMAL(19,4) NOT NULL CONSTRAINT orders_price_positive CHECK (price > 0),
            status VARCHAR(10) NOT NULL CONSTRAINT orders_status_enum CHECK (status IN ('open', 'filled', 'cancelled')),
            trade_day DATE NOT NULL)
        """,
        """
        CREATE TABLE fills (
            id INT PRIMARY KEY,
            order_id INT NOT NULL CONSTRAINT fills_order_fk REFERENCES orders (id),
            instrument_id INT NOT NULL CONSTRAINT fills_instrument_fk REFERENCES instruments (id),
            quantity INT NOT NULL CONSTRAINT fills_quantity_positive CHECK (quantity > 0),
            price DECIMAL(19,4) NOT NULL CONSTRAINT fills_price_positive CHECK (price > 0),
            trade_day DATE NOT NULL)
        """,
        """
        CREATE TABLE positions (
            account_id INT NOT NULL CONSTRAINT positions_account_fk REFERENCES accounts (id),
            instrument_id INT NOT NULL CONSTRAINT positions_instrument_fk REFERENCES instruments (id),
            quantity INT NOT NULL CONSTRAINT positions_quantity_nonnegative CHECK (quantity >= 0),
            PRIMARY KEY (account_id, instrument_id))
        """,
        """
        CREATE TABLE ledger_entries (
            id INT PRIMARY KEY,
            txn_id INT NOT NULL,
            account_id INT NOT NULL CONSTRAINT ledger_account_fk REFERENCES accounts (id),
            side CHAR(1) NOT NULL CONSTRAINT ledger_side_enum CHECK (side IN ('D', 'C')),
            amount DECIMAL(19,4) NOT NULL CONSTRAINT ledger_amount_positive CHECK (amount > 0))
        """,
        $$"""
        CREATE FUNCTION ledger_apply() RETURNS trigger LANGUAGE plpgsql AS $$
        DECLARE new_cash DECIMAL(19,4); account_kind VARCHAR(10);
        BEGIN
            UPDATE accounts SET cash = cash + CASE WHEN NEW.side = 'C' THEN NEW.amount ELSE -NEW.amount END
            WHERE id = NEW.account_id RETURNING cash, kind INTO new_cash, account_kind;
            IF account_kind = 'client' AND new_cash < 0 THEN
                RAISE EXCEPTION '{{OverdraftMessage}}' USING ERRCODE = 'OVD01', CONSTRAINT = 'ledger_no_overdraft';
            END IF;
            RETURN NEW;
        END $$
        """,
        "CREATE TRIGGER ledger_apply AFTER INSERT ON ledger_entries FOR EACH ROW EXECUTE FUNCTION ledger_apply()",
        """
        CREATE TABLE __outbox (
            id BIGSERIAL PRIMARY KEY, aggregate TEXT NOT NULL, op TEXT NOT NULL, payload JSONB NOT NULL,
            tenant TEXT NULL, created_at TIMESTAMPTZ NOT NULL DEFAULT now(), dispatched_at TIMESTAMPTZ NULL,
            attempts INT NOT NULL DEFAULT 0, dead BOOLEAN NOT NULL DEFAULT false,
            claimed_by TEXT NULL, claimed_until TIMESTAMPTZ NULL)
        """,
    };

    private static readonly string[] SqlServer =
    {
        "CREATE TABLE accounts (id INT PRIMARY KEY, name NVARCHAR(40) NOT NULL, kind NVARCHAR(10) NOT NULL CONSTRAINT accounts_kind_enum CHECK (kind IN ('client', 'house')), cash DECIMAL(19,4) NOT NULL DEFAULT 0)",
        "CREATE TABLE instruments (id INT PRIMARY KEY, symbol NVARCHAR(10) NOT NULL UNIQUE, price DECIMAL(19,4) NOT NULL CONSTRAINT instruments_price_positive CHECK (price > 0))",
        """
        CREATE TABLE orders (
            id INT PRIMARY KEY,
            account_id INT NOT NULL CONSTRAINT orders_account_fk REFERENCES accounts (id),
            instrument_id INT NOT NULL CONSTRAINT orders_instrument_fk REFERENCES instruments (id),
            side NVARCHAR(4) NOT NULL CONSTRAINT orders_side_enum CHECK (side IN ('buy', 'sell')),
            quantity INT NOT NULL CONSTRAINT orders_quantity_positive CHECK (quantity > 0),
            price DECIMAL(19,4) NOT NULL CONSTRAINT orders_price_positive CHECK (price > 0),
            status NVARCHAR(10) NOT NULL CONSTRAINT orders_status_enum CHECK (status IN ('open', 'filled', 'cancelled')),
            trade_day DATE NOT NULL)
        """,
        """
        CREATE TABLE fills (
            id INT PRIMARY KEY,
            order_id INT NOT NULL CONSTRAINT fills_order_fk REFERENCES orders (id),
            instrument_id INT NOT NULL CONSTRAINT fills_instrument_fk REFERENCES instruments (id),
            quantity INT NOT NULL CONSTRAINT fills_quantity_positive CHECK (quantity > 0),
            price DECIMAL(19,4) NOT NULL CONSTRAINT fills_price_positive CHECK (price > 0),
            trade_day DATE NOT NULL)
        """,
        """
        CREATE TABLE positions (
            account_id INT NOT NULL CONSTRAINT positions_account_fk REFERENCES accounts (id),
            instrument_id INT NOT NULL CONSTRAINT positions_instrument_fk REFERENCES instruments (id),
            quantity INT NOT NULL CONSTRAINT positions_quantity_nonnegative CHECK (quantity >= 0),
            CONSTRAINT positions_pk PRIMARY KEY (account_id, instrument_id))
        """,
        """
        CREATE TABLE ledger_entries (
            id INT PRIMARY KEY,
            txn_id INT NOT NULL,
            account_id INT NOT NULL CONSTRAINT ledger_account_fk REFERENCES accounts (id),
            side NCHAR(1) NOT NULL CONSTRAINT ledger_side_enum CHECK (side IN ('D', 'C')),
            amount DECIMAL(19,4) NOT NULL CONSTRAINT ledger_amount_positive CHECK (amount > 0))
        """,
        $"""
        CREATE TRIGGER ledger_apply ON ledger_entries AFTER INSERT AS
        BEGIN
            SET NOCOUNT ON;
            -- The overdraft check reads the rows the UPDATE itself wrote (OUTPUT), never
            -- accounts again: a second read of accounts takes S locks that can wait on another
            -- trader's X-locked account while that trader waits on ours (a deadlock).
            DECLARE @applied TABLE (kind NVARCHAR(10) NOT NULL, cash DECIMAL(19,4) NOT NULL);
            UPDATE a SET cash = a.cash + d.delta
            OUTPUT inserted.kind, inserted.cash INTO @applied
            FROM accounts a
            JOIN (SELECT account_id, SUM(CASE WHEN side = 'C' THEN amount ELSE -amount END) AS delta
                  FROM inserted GROUP BY account_id) d ON d.account_id = a.id;
            IF EXISTS (SELECT 1 FROM @applied WHERE kind = 'client' AND cash < 0)
            BEGIN
                THROW 51001, N'{OverdraftMessage}', 1;
            END
        END
        """,
        """
        CREATE TABLE __outbox (
            id BIGINT IDENTITY(1,1) PRIMARY KEY, aggregate NVARCHAR(256) NOT NULL, op NVARCHAR(16) NOT NULL,
            payload NVARCHAR(MAX) NOT NULL, tenant NVARCHAR(128) NULL,
            created_at DATETIME2 NOT NULL DEFAULT SYSUTCDATETIME(), dispatched_at DATETIME2 NULL,
            attempts INT NOT NULL DEFAULT 0, dead BIT NOT NULL DEFAULT 0,
            claimed_by NVARCHAR(64) NULL, claimed_until DATETIME2 NULL)
        """,
    };

    private static readonly string[] MySql =
    {
        "CREATE TABLE accounts (id INT PRIMARY KEY, name VARCHAR(40) NOT NULL, kind VARCHAR(10) NOT NULL, cash DECIMAL(19,4) NOT NULL DEFAULT 0, CONSTRAINT accounts_kind_enum CHECK (kind IN ('client', 'house')))",
        "CREATE TABLE instruments (id INT PRIMARY KEY, symbol VARCHAR(10) NOT NULL UNIQUE, price DECIMAL(19,4) NOT NULL, CONSTRAINT instruments_price_positive CHECK (price > 0))",
        """
        CREATE TABLE orders (
            id INT PRIMARY KEY,
            account_id INT NOT NULL,
            instrument_id INT NOT NULL,
            side ENUM('buy', 'sell') NOT NULL,
            quantity INT NOT NULL,
            price DECIMAL(19,4) NOT NULL,
            status VARCHAR(10) NOT NULL,
            trade_day DATE NOT NULL,
            CONSTRAINT orders_account_fk FOREIGN KEY (account_id) REFERENCES accounts (id),
            CONSTRAINT orders_instrument_fk FOREIGN KEY (instrument_id) REFERENCES instruments (id),
            CONSTRAINT orders_quantity_positive CHECK (quantity > 0),
            CONSTRAINT orders_price_positive CHECK (price > 0),
            CONSTRAINT orders_status_enum CHECK (status IN ('open', 'filled', 'cancelled')))
        """,
        """
        CREATE TABLE fills (
            id INT PRIMARY KEY,
            order_id INT NOT NULL,
            instrument_id INT NOT NULL,
            quantity INT NOT NULL,
            price DECIMAL(19,4) NOT NULL,
            trade_day DATE NOT NULL,
            CONSTRAINT fills_order_fk FOREIGN KEY (order_id) REFERENCES orders (id),
            CONSTRAINT fills_instrument_fk FOREIGN KEY (instrument_id) REFERENCES instruments (id),
            CONSTRAINT fills_quantity_positive CHECK (quantity > 0),
            CONSTRAINT fills_price_positive CHECK (price > 0))
        """,
        """
        CREATE TABLE positions (
            account_id INT NOT NULL,
            instrument_id INT NOT NULL,
            quantity INT NOT NULL,
            PRIMARY KEY (account_id, instrument_id),
            CONSTRAINT positions_account_fk FOREIGN KEY (account_id) REFERENCES accounts (id),
            CONSTRAINT positions_instrument_fk FOREIGN KEY (instrument_id) REFERENCES instruments (id),
            CONSTRAINT positions_quantity_nonnegative CHECK (quantity >= 0))
        """,
        """
        CREATE TABLE ledger_entries (
            id INT PRIMARY KEY,
            txn_id INT NOT NULL,
            account_id INT NOT NULL,
            side CHAR(1) NOT NULL,
            amount DECIMAL(19,4) NOT NULL,
            CONSTRAINT ledger_account_fk FOREIGN KEY (account_id) REFERENCES accounts (id),
            CONSTRAINT ledger_side_enum CHECK (side IN ('D', 'C')),
            CONSTRAINT ledger_amount_positive CHECK (amount > 0))
        """,
        $"""
        CREATE TRIGGER ledger_apply AFTER INSERT ON ledger_entries FOR EACH ROW
        BEGIN
            UPDATE accounts SET cash = cash + IF(NEW.side = 'C', NEW.amount, -NEW.amount) WHERE id = NEW.account_id;
            IF (SELECT kind = 'client' AND cash < 0 FROM accounts WHERE id = NEW.account_id) THEN
                SIGNAL SQLSTATE '45001' SET MESSAGE_TEXT = '{OverdraftMessage}';
            END IF;
        END
        """,
        """
        CREATE TABLE __outbox (
            id BIGINT AUTO_INCREMENT PRIMARY KEY, aggregate VARCHAR(256) NOT NULL, op VARCHAR(16) NOT NULL,
            payload JSON NOT NULL, tenant VARCHAR(128) NULL,
            created_at DATETIME(6) NOT NULL DEFAULT CURRENT_TIMESTAMP(6), dispatched_at DATETIME(6) NULL,
            attempts INT NOT NULL DEFAULT 0, dead TINYINT(1) NOT NULL DEFAULT 0,
            claimed_by VARCHAR(64) NULL, claimed_until DATETIME(6) NULL)
        """,
    };

    private static readonly string[] Sqlite =
    {
        "CREATE TABLE accounts (id INT PRIMARY KEY, name VARCHAR(40) NOT NULL, kind VARCHAR(10) NOT NULL CONSTRAINT accounts_kind_enum CHECK (kind IN ('client', 'house')), cash DECIMAL(19,4) NOT NULL DEFAULT 0)",
        "CREATE TABLE instruments (id INT PRIMARY KEY, symbol VARCHAR(10) NOT NULL UNIQUE, price DECIMAL(19,4) NOT NULL CONSTRAINT instruments_price_positive CHECK (price > 0))",
        """
        CREATE TABLE orders (
            id INT PRIMARY KEY,
            account_id INTEGER NOT NULL CONSTRAINT orders_account_fk REFERENCES accounts (id),
            instrument_id INTEGER NOT NULL CONSTRAINT orders_instrument_fk REFERENCES instruments (id),
            side VARCHAR(4) NOT NULL CONSTRAINT orders_side_enum CHECK (side IN ('buy', 'sell')),
            quantity INTEGER NOT NULL CONSTRAINT orders_quantity_positive CHECK (quantity > 0),
            price DECIMAL(19,4) NOT NULL CONSTRAINT orders_price_positive CHECK (price > 0),
            status VARCHAR(10) NOT NULL CONSTRAINT orders_status_enum CHECK (status IN ('open', 'filled', 'cancelled')),
            trade_day DATE NOT NULL)
        """,
        """
        CREATE TABLE fills (
            id INT PRIMARY KEY,
            order_id INTEGER NOT NULL CONSTRAINT fills_order_fk REFERENCES orders (id),
            instrument_id INTEGER NOT NULL CONSTRAINT fills_instrument_fk REFERENCES instruments (id),
            quantity INTEGER NOT NULL CONSTRAINT fills_quantity_positive CHECK (quantity > 0),
            price DECIMAL(19,4) NOT NULL CONSTRAINT fills_price_positive CHECK (price > 0),
            trade_day DATE NOT NULL)
        """,
        """
        CREATE TABLE positions (
            account_id INTEGER NOT NULL CONSTRAINT positions_account_fk REFERENCES accounts (id),
            instrument_id INTEGER NOT NULL CONSTRAINT positions_instrument_fk REFERENCES instruments (id),
            quantity INTEGER NOT NULL CONSTRAINT positions_quantity_nonnegative CHECK (quantity >= 0),
            PRIMARY KEY (account_id, instrument_id))
        """,
        """
        CREATE TABLE ledger_entries (
            id INT PRIMARY KEY,
            txn_id INTEGER NOT NULL,
            account_id INTEGER NOT NULL CONSTRAINT ledger_account_fk REFERENCES accounts (id),
            side CHAR(1) NOT NULL CONSTRAINT ledger_side_enum CHECK (side IN ('D', 'C')),
            amount DECIMAL(19,4) NOT NULL CONSTRAINT ledger_amount_positive CHECK (amount > 0))
        """,
        $"""
        CREATE TRIGGER ledger_apply AFTER INSERT ON ledger_entries
        BEGIN
            UPDATE accounts SET cash = cash + CASE WHEN NEW.side = 'C' THEN NEW.amount ELSE -NEW.amount END WHERE id = NEW.account_id;
            SELECT RAISE(ABORT, '{OverdraftMessage}')
            WHERE (SELECT kind = 'client' AND cash < 0 FROM accounts WHERE id = NEW.account_id);
        END
        """,
        """
        CREATE TABLE __outbox (
            id INTEGER PRIMARY KEY, aggregate TEXT NOT NULL, op TEXT NOT NULL, payload TEXT NOT NULL,
            tenant TEXT NULL, created_at TEXT NOT NULL DEFAULT (strftime('%Y-%m-%d %H:%M:%f', 'now')), dispatched_at TEXT NULL,
            attempts INTEGER NOT NULL DEFAULT 0, dead INTEGER NOT NULL DEFAULT 0,
            claimed_by TEXT NULL, claimed_until TEXT NULL)
        """,
    };
}
