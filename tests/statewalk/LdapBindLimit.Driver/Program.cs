using System.Buffers.Binary;
using System.IO.Pipelines;
using System.Security.Claims;
using System.Text;
using BifrostQL.Server;
using BifrostQL.Server.Ldap;
using BifrostQL.Server.Pgwire;
using BifrostQL.Server.Resp;
using Microsoft.AspNetCore.Cryptography.KeyDerivation;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Statewalk.Driver;

return await DriverHost.RunAsync(new SignInLimitDriver(args.Single()));

/// <summary>
/// Drives models/ldap-bind-limit.kdl through the sign-in code of one door, named by the argument: ldap, resp or pgwire.
/// The door makes its limiter from its own options. Its credential store holds each lookup until the model says how the
/// sign-in ends. The windows and whether an address is known are read from the limiter; the passwords sent and verified
/// are counted here.
/// </summary>
sealed class SignInLimitDriver(string doorName) : IDriverHandler
{
    private ManualClock _clock = null!;
    private HeldLookups _lookups = null!;
    private Door _door = null!;
    private Dictionary<string, List<SignIn>> _inProgress = null!;
    private HashSet<string> _known = null!;
    private Dictionary<string, int> _wrong = null!;
    private int _guessed;

    /// <summary>One sign-in that waits in the store. <paramref name="Known"/>: the address had signed in before it began.</summary>
    private sealed record SignIn(bool Right, bool Known, TaskCompletionSource Lookup, Task<Answer> Answer);

    public Reply Hello(Request request) => new() { Result = "ok", Driver = "ldap-bind-limit", Adapters = [doorName] };

    public Task<Reply> ResetAsync(Request request, CancellationToken ct)
    {
        if (request.Fixture != "nobody-has-signed-in")
            return Task.FromResult(DriverHost.Unsupported($"no fixture '{request.Fixture}'"));
        _clock = new ManualClock();
        _lookups = new HeldLookups();
        _inProgress = new() { ["home"] = [], ["away"] = [] };
        _known = [];
        StartWindow();
        _door = doorName switch
        {
            "ldap" => new LdapDoor(_lookups, _clock),
            "resp" => new RespDoor(_lookups, _clock),
            "pgwire" => new PgDoor(_lookups, _clock),
            _ => throw new ArgumentException($"no door '{doorName}'"),
        };
        return Task.FromResult(DriverHost.Ok());
    }

    public async Task<Reply> PerformAsync(Request request, CancellationToken ct)
    {
        var address = request.Instance!;
        switch (request.Action)
        {
            case "beginRight":
                return await BeginAsync(address, right: true);
            case "beginWrong":
                return await BeginAsync(address, right: false);
            case "beginWrongOtherCase":
                return await BeginAsync(address, right: false, _door.Account.ToUpperInvariant());
            case "heldSignsIn":
                return await EndAsync(address, right: true, known: false);
            case "heldFails":
                return await EndAsync(address, right: false, known: false);
            case "heldLosesTheStore":
                return await EndAsync(address, right: false, known: false, storeAnswers: false);
            case "knownSignsIn":
                return await EndAsync(address, right: true, known: true);
            case "knownFails":
                return await EndAsync(address, right: false, known: true);
            case "knownLosesTheStore":
                return await EndAsync(address, right: false, known: true, storeAnswers: false);
            case "windowEnds":
                _clock.Now += TimeSpan.FromMinutes(1);
                StartWindow();
                return DriverHost.Done();
            case "dayPasses":
                _clock.Now += TimeSpan.FromHours(24);
                _known.Clear();
                StartWindow();
                return DriverHost.Done();
            default:
                return DriverHost.Unsupported($"no binding for {request.Action}");
        }
    }

    public Task<Reply> ObserveAsync(Request request, CancellationToken ct)
    {
        if (request.Machine == "Account")
            return Task.FromResult(DriverHost.Ok("Served") with
            {
                Fields = new()
                {
                    ["failures"] = _door.Limiter.Counts("home", _door.Account).PerAccount,
                    ["guessed"] = _guessed,
                },
            });
        var address = request.Instance!;
        var signIns = _inProgress[address];
        var counts = _door.Limiter.Counts(address, _door.Account);
        return Task.FromResult(DriverHost.Ok("Connected") with
        {
            Fields = new()
            {
                ["inProgress"] = signIns.Count,
                ["known"] = counts.Known,
                ["failures"] = counts.PerSourceAndAccount,
                ["slots"] = counts.PerSource,
                ["wrong"] = _wrong[address],
                ["heldRight"] = signIns.Count(s => s.Right && !s.Known),
                ["heldWrong"] = signIns.Count(s => !s.Right && !s.Known),
                ["freeRight"] = signIns.Count(s => s.Right && s.Known),
                ["freeWrong"] = signIns.Count(s => !s.Right && s.Known),
            },
        });
    }

    private void StartWindow()
    {
        _wrong = new() { ["home"] = 0, ["away"] = 0 };
        _guessed = 0;
    }

    public Task ShutdownAsync() => Task.CompletedTask;

    private async Task<Reply> BeginAsync(string address, bool right, string? account = null)
    {
        var (reached, lookup) = _lookups.ExpectOne();
        var answer = _door.SignInAsync(address, account ?? _door.Account, right ? Door.RightPassword : "wrong");
        // A refused sign-in never reaches the store; an admitted one waits there.
        if (await Task.WhenAny(reached, answer) == answer)
            return await answer == Answer.RateLimited
                ? DriverHost.Refused("rate-limited")
                : Reply.Fault($"a sign-in was answered without a lookup: {await answer}");
        if (!right && !_known.Contains(address))
            _guessed++;
        _inProgress[address].Add(new SignIn(right, _known.Contains(address), lookup, answer));
        return DriverHost.Done();
    }

    private async Task<Reply> EndAsync(string address, bool right, bool known, bool storeAnswers = true)
    {
        var signIn = _inProgress[address].First(s => s.Right == right && s.Known == known);
        _inProgress[address].Remove(signIn);
        if (storeAnswers)
            signIn.Lookup.SetResult();
        else
            signIn.Lookup.SetException(new TimeoutException("the credential store cannot be reached"));
        var answer = await signIn.Answer;
        if (answer != (right ? Answer.SignedIn : Answer.Failed))
            return Reply.Fault($"a sign-in ended as {answer}");
        if (right)
            _known.Add(address);
        else if (storeAnswers)
            _wrong[address]++;
        else if (!known)
            _guessed--;
        return DriverHost.Done();
    }
}

enum Answer { SignedIn, Failed, RateLimited }

/// <summary>One door with one account. Its limits are the model's: 2 per address and account, 3 per address, 3 per account.</summary>
abstract class Door
{
    public const string RightPassword = "right";

    public virtual string Account => "svc";

    public abstract ProtocolAuthAttemptLimiter Limiter { get; }

    /// <summary>One sign-in from <paramref name="address"/> as <paramref name="account"/>, on a connection of its own; completes with its answer.</summary>
    public abstract Task<Answer> SignInAsync(string address, string account, string password);

    protected static ClaimsPrincipal Principal(string transport) =>
        new(new ClaimsIdentity([new Claim(ClaimTypes.Name, "svc")], authenticationType: transport));
}

sealed class LdapDoor : Door, ILdapCredentialStore, ILdapPasswordHasher
{
    private readonly HeldLookups _lookups;
    private readonly LdapBindAuthenticator _authenticator;
    private readonly Outcomes _outcomes = new();

    public LdapDoor(HeldLookups lookups, ManualClock clock)
    {
        _lookups = lookups;
        _authenticator = new LdapBindAuthenticator(this, this, new Identities(),
            new LdapWireOptions
            {
                MaxBindAttemptsPerAccount = 2,
                MaxBindAttemptsPerSource = 3,
                MaxBindAttemptsPerAccountAcrossSources = 3,
            },
            observer: _outcomes, clock: clock.GetUtcNow);
    }

    public override string Account => "uid=svc,dc=example,dc=test";

    public override ProtocolAuthAttemptLimiter Limiter => _authenticator.RateLimiter;

    public override async Task<Answer> SignInAsync(string address, string account, string password)
    {
        var bind = new LdapBindRequest(Version: 3, account, LdapBindAuthKind.Simple, Encoding.UTF8.GetBytes(password));
        var result = await _authenticator.AuthenticateAsync(bind, address, CancellationToken.None);
        if (result.Succeeded)
            return Answer.SignedIn;
        return _outcomes.Last == LdapBindOutcome.RateLimited ? Answer.RateLimited : Answer.Failed;
    }

    async Task<LdapCredentialRecord?> ILdapCredentialStore.FindAsync(string bindDn, CancellationToken cancellationToken)
    {
        await _lookups.WaitAsync();
        return new LdapCredentialRecord(RightPassword, Principal("ldap"), Enabled: true);
    }

    string ILdapPasswordHasher.DecoyHash => "decoy";

    bool ILdapPasswordHasher.Verify(ReadOnlySpan<byte> password, string passwordHash) =>
        Encoding.UTF8.GetString(password) == passwordHash;

    private sealed class Outcomes : ILdapBindObserver
    {
        public LdapBindOutcome? Last { get; private set; }

        public void OnBind(LdapBindAuditRecord record) => Last = record.Outcome;
    }
}

sealed class RespDoor : Door, IRespCredentialStore
{
    private static readonly string Hash = new PasswordHasher<string>(Options.Create(new PasswordHasherOptions { IterationCount = 1 }))
        .HashPassword("svc", RightPassword);

    private readonly HeldLookups _lookups;
    private readonly RespConnectionHandler _handler;

    public RespDoor(HeldLookups lookups, ManualClock clock)
    {
        _lookups = lookups;
        _handler = new RespConnectionHandler(this, new Identities(), new ServiceCollection().BuildServiceProvider(),
            new RespWireOptions
            {
                AllowCleartextAuth = true, // the connections are in memory
                PasswordHashIterations = 1,
                PasswordHashAlgorithm = KeyDerivationPrf.HMACSHA512,
                MaxAuthAttemptsPerAccount = 2,
                MaxAuthAttemptsPerSource = 3,
                MaxAuthAttemptsPerAccountAcrossSources = 3,
            },
            timeProvider: clock);
    }

    public override ProtocolAuthAttemptLimiter Limiter => _handler.RateLimiter;

    public override async Task<Answer> SignInAsync(string address, string account, string password)
    {
        await using var connection = new Connection(stream => _handler.HandleConnectionAsync(stream, CancellationToken.None, source: address));
        await connection.SendAsync(Encoding.ASCII.GetBytes(
            $"*3\r\n$4\r\nAUTH\r\n${account.Length}\r\n{account}\r\n${password.Length}\r\n{password}\r\n"));
        // The door closes the connection without a reply when the store gives no answer.
        var reply = Encoding.ASCII.GetString(await connection.ReadUntilAsync(read => read is [.., (byte)'\n']));
        return reply switch
        {
            "+OK\r\n" => Answer.SignedIn,
            "-" + RespProtocol.AuthRateLimitedError + "\r\n" => Answer.RateLimited,
            "-" + RespProtocol.WrongPassError + "\r\n" or "" => Answer.Failed,
            _ => throw new InvalidOperationException($"unexpected reply: {reply}"),
        };
    }

    async Task<RespLogin?> IRespCredentialStore.FindAsync(string username, CancellationToken cancellationToken)
    {
        await _lookups.WaitAsync();
        return new RespLogin(Hash, Principal("resp"));
    }
}

sealed class PgDoor : Door, IPgCredentialStore
{
    private static readonly PgScramVerifier Verifier = PgScramVerifier.Derive(RightPassword, iterations: 1);

    private readonly HeldLookups _lookups;
    private readonly PgConnectionHandler _handler;

    public PgDoor(HeldLookups lookups, ManualClock clock)
    {
        _lookups = lookups;
        _handler = new PgConnectionHandler(this, new Identities(), new ServiceCollection().BuildServiceProvider(),
            new PgWireOptions
            {
                AuthMethod = PgAuthMethod.Cleartext,
                AllowCleartextPasswordWithoutTls = true, // the connections are in memory
                ScramIterations = 1,
                MaxAuthAttemptsPerAccount = 2,
                MaxAuthAttemptsPerSource = 3,
                MaxAuthAttemptsPerAccountAcrossSources = 3,
            },
            timeProvider: clock);
    }

    public override ProtocolAuthAttemptLimiter Limiter => _handler.RateLimiter;

    public override async Task<Answer> SignInAsync(string address, string account, string password)
    {
        await using var connection = new Connection(stream => _handler.HandleConnectionAsync(stream, CancellationToken.None, address));
        var startup = Encoding.ASCII.GetBytes($"user\0{account}\0\0");
        await connection.SendAsync([.. Int32(8 + startup.Length), .. Int32(PgWireProtocol.ProtocolVersion3), .. startup]);
        // A refused sign-in is answered with an error in place of the password request.
        switch (await ReadMessageTypeAsync(connection))
        {
            case null:
                return Answer.Failed; // the door closes the connection when the store gives no answer
            case PgWireProtocol.ErrorResponse:
                return Answer.RateLimited;
        }
        var body = Encoding.UTF8.GetBytes(password + "\0");
        await connection.SendAsync([PgWireProtocol.PasswordMessage, .. Int32(4 + body.Length), .. body]);
        return await ReadMessageTypeAsync(connection) == PgWireProtocol.AuthenticationRequest ? Answer.SignedIn : Answer.Failed;
    }

    async Task<PgLogin?> IPgCredentialStore.FindAsync(string username, CancellationToken cancellationToken)
    {
        await _lookups.WaitAsync();
        return new PgLogin(Verifier, Principal("pgwire"));
    }

    private static byte[] Int32(int value)
    {
        var bytes = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(bytes, value);
        return bytes;
    }

    /// <summary>Reads one message and returns its type, or null when the connection ended.</summary>
    private static async Task<byte?> ReadMessageTypeAsync(Connection connection)
    {
        var header = await connection.ReadUntilAsync(read => read.Length == 5);
        if (header.Length < 5)
            return null;
        var rest = BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(1)) - 4;
        await connection.ReadUntilAsync(read => read.Length == rest);
        return header[0];
    }
}

/// <summary>One client connection in memory, with the door's handler at the other end.</summary>
sealed class Connection : IAsyncDisposable
{
    private readonly Pipe _toServer = new();
    private readonly Pipe _toClient = new();
    private readonly Stream _replies;
    private readonly Task _session;

    public Connection(Func<Stream, Task> serve)
    {
        _replies = _toClient.Reader.AsStream();
        _session = ServeAsync(serve);
    }

    public async Task SendAsync(byte[] bytes) => await _toServer.Writer.WriteAsync(bytes);

    /// <summary>Reads byte by byte until <paramref name="complete"/> holds or the connection ends.</summary>
    public async Task<byte[]> ReadUntilAsync(Func<byte[], bool> complete)
    {
        byte[] read = [];
        var next = new byte[1];
        while (!complete(read) && await _replies.ReadAsync(next) == 1)
            read = [.. read, next[0]];
        return read;
    }

    public async ValueTask DisposeAsync()
    {
        await _toServer.Writer.CompleteAsync();
        await _session;
    }

    // What ends a session by an exception closes its connection, as Kestrel does it: the store's fault, or a
    // pgwire session that has signed in to a host with no query executor.
    private async Task ServeAsync(Func<Stream, Task> serve)
    {
        try
        {
            await serve(new DuplexPipeStream(new Transport(_toServer.Reader, _toClient.Writer)));
        }
        catch (Exception ex) when (ex is TimeoutException or BifrostQL.Core.Resolvers.BifrostExecutionError)
        {
        }
        await _toClient.Writer.CompleteAsync();
    }

    private sealed record Transport(PipeReader Input, PipeWriter Output) : IDuplexPipe;
}

/// <summary>The credential store's lookups: each waits until the model ends it.</summary>
sealed class HeldLookups
{
    private TaskCompletionSource _reached = null!;
    private TaskCompletionSource _release = null!;

    /// <summary>Prepares for the next lookup: a task that completes when it arrives, and what ends it.</summary>
    public (Task Reached, TaskCompletionSource Release) ExpectOne()
    {
        _reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        return (_reached.Task, _release);
    }

    public Task WaitAsync()
    {
        var release = _release.Task;
        _reached.SetResult();
        return release;
    }
}

/// <summary>The time the limits read. Timers run on the machine's clock, so no deadline passes when the model moves it.</summary>
sealed class ManualClock : TimeProvider
{
    public DateTimeOffset Now { get; set; } = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    public override DateTimeOffset GetUtcNow() => Now;
}

sealed class Identities : IBifrostAuthContextFactory
{
    public IDictionary<string, object?> CreateUserContext(HttpContext context) =>
        new Dictionary<string, object?> { ["sub"] = context.User.Identity!.Name };

    public IDictionary<string, object?> CreateUserContext(HttpContext context, IDictionary<string, object?> existing) =>
        CreateUserContext(context);
}
