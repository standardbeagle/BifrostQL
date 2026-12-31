using System.Security.Claims;
using System.Text;
using BifrostQL.Server;
using BifrostQL.Server.Ldap;
using Microsoft.AspNetCore.Http;
using Statewalk.Driver;

return await DriverHost.RunAsync(new LdapBindLimitDriver());

/// <summary>
/// Drives models/ldap-bind-limit.kdl through LdapBindAuthenticator, the code every LDAP bind runs, with the limiter it
/// makes from LdapWireOptions. The credential store holds each lookup until the model says how the bind ends.
/// </summary>
sealed class LdapBindLimitDriver : IDriverHandler
{
    private const string Account = "uid=svc,dc=example,dc=test";
    private const string RightPassword = "right";

    private DateTimeOffset _now;
    private Outcomes _outcomes = null!;
    private HeldStore _store = null!;
    private LdapBindAuthenticator _door = null!;
    private Dictionary<string, List<Bind>> _inProgress = null!;
    private HashSet<string> _known = null!;

    /// <summary>One bind that waits in the store. <paramref name="Known"/>: the address had signed in before it began.</summary>
    private sealed record Bind(bool Right, bool Known, TaskCompletionSource Lookup, Task<LdapBindResult> Answer);

    public Reply Hello(Request request) => new() { Result = "ok", Driver = "ldap-bind-limit", Adapters = ["bind"] };

    public Task<Reply> ResetAsync(Request request, CancellationToken ct)
    {
        if (request.Fixture != "nobody-has-bound")
            return Task.FromResult(DriverHost.Unsupported($"no fixture '{request.Fixture}'"));
        _now = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        _outcomes = new Outcomes();
        _store = new HeldStore();
        _inProgress = new() { ["home"] = [], ["away"] = [] };
        _known = [];
        _door = new LdapBindAuthenticator(_store, new Hasher(), new Identities(),
            new LdapWireOptions
            {
                MaxBindAttemptsPerAccount = 2,
                MaxBindAttemptsPerSource = 3,
                MaxBindAttemptsPerAccountAcrossSources = 3,
            },
            observer: _outcomes, clock: () => _now);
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
            case "heldSignsIn":
                return await EndAsync(address, right: true, known: false);
            case "heldFails":
                return await EndAsync(address, right: false, known: false);
            case "knownSignsIn":
                return await EndAsync(address, right: true, known: true);
            case "knownFails":
                return await EndAsync(address, right: false, known: true);
            case "windowEnds":
                _now += TimeSpan.FromMinutes(1);
                return DriverHost.Done();
            case "dayPasses":
                _now += TimeSpan.FromHours(24);
                _known.Clear();
                return DriverHost.Done();
            default:
                return DriverHost.Unsupported($"no binding for {request.Action}");
        }
    }

    public Task<Reply> ObserveAsync(Request request, CancellationToken ct) => Task.FromResult(request.Machine == "Account"
        ? DriverHost.Ok("Served")
        : DriverHost.Ok("Connected") with { Fields = new() { ["inProgress"] = _inProgress[request.Instance!].Count } });

    public Task ShutdownAsync() => Task.CompletedTask;

    private async Task<Reply> BeginAsync(string address, bool right)
    {
        var lookup = _store.Next = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var password = Encoding.UTF8.GetBytes(right ? RightPassword : "wrong");
        var answer = _door.AuthenticateAsync(
            new LdapBindRequest(Version: 3, Account, LdapBindAuthKind.Simple, password), address, CancellationToken.None);
        // A refused bind never reaches the store, so it is answered at once; an admitted one waits there.
        if (answer.IsCompleted)
            return (await answer).Succeeded || _outcomes.Last != LdapBindOutcome.RateLimited
                ? Reply.Fault($"a bind was answered without a lookup: {_outcomes.Last}")
                : DriverHost.Refused("rate-limited");
        _inProgress[address].Add(new Bind(right, _known.Contains(address), lookup, answer));
        return DriverHost.Done();
    }

    private async Task<Reply> EndAsync(string address, bool right, bool known)
    {
        var bind = _inProgress[address].First(b => b.Right == right && b.Known == known);
        _inProgress[address].Remove(bind);
        bind.Lookup.SetResult();
        if ((await bind.Answer).Succeeded != right)
            return Reply.Fault($"a bind ended as {_outcomes.Last}");
        if (right)
            _known.Add(address);
        return DriverHost.Done();
    }

    private sealed class HeldStore : ILdapCredentialStore
    {
        public TaskCompletionSource Next { get; set; } = null!;

        public async Task<LdapCredentialRecord?> FindAsync(string bindDn, CancellationToken cancellationToken)
        {
            await Next.Task;
            var identity = new ClaimsIdentity([new Claim(ClaimTypes.Name, "svc")], authenticationType: "ldap");
            return new LdapCredentialRecord(RightPassword, new ClaimsPrincipal(identity), Enabled: true);
        }
    }

    private sealed class Hasher : ILdapPasswordHasher
    {
        public string DecoyHash => "decoy";

        public bool Verify(ReadOnlySpan<byte> password, string passwordHash) => Encoding.UTF8.GetString(password) == passwordHash;
    }

    private sealed class Identities : IBifrostAuthContextFactory
    {
        public IDictionary<string, object?> CreateUserContext(HttpContext context) =>
            new Dictionary<string, object?> { ["sub"] = context.User.Identity!.Name };

        public IDictionary<string, object?> CreateUserContext(HttpContext context, IDictionary<string, object?> existing) =>
            CreateUserContext(context);
    }

    private sealed class Outcomes : ILdapBindObserver
    {
        public LdapBindOutcome? Last { get; private set; }

        public void OnBind(LdapBindAuditRecord record) => Last = record.Outcome;
    }
}
