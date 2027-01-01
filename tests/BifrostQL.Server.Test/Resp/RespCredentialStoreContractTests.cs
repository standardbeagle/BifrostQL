using System.Buffers.Binary;
using System.Security.Claims;
using System.Security.Cryptography;
using BifrostQL.Server.Auth;
using BifrostQL.Server.Resp;
using FluentAssertions;
using Microsoft.AspNetCore.Cryptography.KeyDerivation;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Logging;
using Xunit;

namespace BifrostQL.Server.Test.Resp
{
    /// <summary>
    /// Contract facts for the RESP credential store: the store must hold only a one-way
    /// password hash, never a plaintext(-equivalent) secret, so a leaked store does not
    /// hand an attacker wire-usable credentials.
    /// </summary>
    public sealed class RespCredentialStoreContractTests
    {
        private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

        [Fact]
        public void Login_contract_carries_no_plaintext_secret()
        {
            // Arrange + Act
            var propertyNames = typeof(RespLogin).GetProperties().Select(p => p.Name).ToList();

            // Assert: the record carries a one-way hash, not the shared secret itself.
            propertyNames.Should().NotContain("Secret",
                "the store must hold a PasswordHasher hash, not a plaintext-equivalent secret");
            propertyNames.Should().Contain("PasswordHash");
        }

        [Fact]
        public async Task Hash_only_store_authenticates_the_correct_password()
        {
            // Arrange: the store was provisioned with ONLY a PasswordHasher hash of the
            // password (FakeRespCredentialStore.Add hashes at add time) — no plaintext exists.
            var store = new FakeRespCredentialStore().Add("alice", "s3cret", Principal("user-alice"));
            await using var fixture = await RespFixture.StartAsync(
                store, RespFixture.EmptyServices(),
                new RespWireOptions { AllowCleartextAuth = true });

            // Act
            await fixture.Client.SendCommandAsync("AUTH", "alice", "s3cret");
            var reply = await fixture.Client.ReadReplyAsync().WaitAsync(Timeout);

            // Assert
            reply.Should().BeOfType<RespSimpleString>(
                "a verifier-only store must still authenticate the correct password");
        }

        [Fact]
        public async Task Wrong_password_against_hash_only_store_is_refused()
        {
            // Arrange
            var store = new FakeRespCredentialStore().Add("alice", "s3cret", Principal("user-alice"));
            await using var fixture = await RespFixture.StartAsync(
                store, RespFixture.EmptyServices(),
                new RespWireOptions { AllowCleartextAuth = true });

            // Act
            await fixture.Client.SendCommandAsync("AUTH", "alice", "wr0ng");
            var reply = await fixture.Client.ReadReplyAsync().WaitAsync(Timeout);

            // Assert
            reply.Should().BeOfType<RespError>();
        }

        [Fact]
        public async Task Unknown_user_still_pays_one_hash_verification()
        {
            // Arrange: a counting hasher proves the verify runs UNCONDITIONALLY — gating it on
            // user existence (the mutant) makes the unknown-user path run zero verifications
            // and turns the hashing cost into a user-existence timing oracle (invariant 2).
            var hasher = new CountingPasswordHasher();
            var store = new FakeRespCredentialStore().Add("alice", "s3cret", Principal("user-alice"));
            await using var fixture = await RespFixture.StartAsync(
                store, RespFixture.EmptyServices(),
                new RespWireOptions { AllowCleartextAuth = true },
                timeProvider: null, passwordHasher: hasher);

            // Act: one AUTH for an unknown user, one for a wrong password on a known user.
            await fixture.Client.SendCommandAsync("AUTH", "mallory", "whatever");
            (await fixture.Client.ReadReplyAsync().WaitAsync(Timeout)).Should().BeOfType<RespError>();
            await fixture.Client.SendCommandAsync("AUTH", "alice", "wr0ng");
            (await fixture.Client.ReadReplyAsync().WaitAsync(Timeout)).Should().BeOfType<RespError>();

            // Assert: both attempts paid exactly one verification each.
            hasher.VerifyCount.Should().Be(2,
                "an unknown user must spend the same PBKDF2 work as a wrong password");
        }

        [Theory]
        [InlineData(KeyDerivationPrf.HMACSHA512, 100_000)]
        [InlineData(KeyDerivationPrf.HMACSHA512, 1_000)]
        [InlineData(KeyDerivationPrf.HMACSHA256, 10_000)]
        public async Task Unknown_user_is_verified_at_the_declared_cost(KeyDerivationPrf algorithm, int iterations)
        {
            var hasher = new CountingPasswordHasher();
            await using var fixture = await StartAsync(
                new SingleHashStore(Hash("s3cret", algorithm, iterations)), Declaring(algorithm, iterations), hasher);

            (await AuthAsync(fixture, "mallory", "s3cret")).Should().BeOfType<RespError>();
            (await AuthAsync(fixture, "alice", "wr0ng")).Should().BeOfType<RespError>();
            (await AuthAsync(fixture, "alice", "s3cret")).Should().BeOfType<RespSimpleString>();

            hasher.VerifiedSettings.Should().Equal(Enumerable.Repeat(new RespPasswordHashSettings(algorithm, iterations), 3).Cast<RespPasswordHashSettings?>());
        }

        [Theory]
        [InlineData(KeyDerivationPrf.HMACSHA512, 1_000)]
        [InlineData(KeyDerivationPrf.HMACSHA256, 100_000)]
        public async Task Login_outside_the_declared_settings_is_answered_like_an_unknown_name(KeyDerivationPrf algorithm, int iterations)
        {
            await RefusedAndLoggedAsync(Hash("s3cret", algorithm, iterations), $"{algorithm} with {iterations} iterations");
        }

        [Theory]
        [InlineData("")]
        [InlineData("not base64!")]
        [InlineData("AAAA")]
        public async Task Login_with_another_hash_format_is_answered_like_an_unknown_name(string hash)
        {
            await RefusedAndLoggedAsync(hash, "another format");
        }

        [Theory]
        [InlineData(0, KeyDerivationPrf.HMACSHA512)]
        [InlineData(1, (KeyDerivationPrf)9)]
        public async Task Adapter_refuses_to_start_on_impossible_hash_settings(int iterations, KeyDerivationPrf algorithm)
        {
            var adapter = new RespWireAdapter(Declaring(algorithm, iterations), new FakeRespCredentialStore());

            await adapter.Awaiting(a => a.StartAsync(CancellationToken.None))
                .Should().ThrowAsync<ArgumentOutOfRangeException>().WithMessage("*PasswordHash*");
        }

        private static async Task RefusedAndLoggedAsync(string hash, string logged)
        {
            var hasher = new CountingPasswordHasher();
            using var logs = new CapturedLogs();
            using var loggers = LoggerFactory.Create(b => b.AddProvider(logs));
            await using var fixture = await StartAsync(new SingleHashStore(hash), new RespWireOptions { AllowCleartextAuth = true },
                hasher, loggers.CreateLogger<RespConnectionHandler>());

            var known = await AuthAsync(fixture, "alice", "s3cret");
            var unknown = await AuthAsync(fixture, "mallory", "s3cret");

            known.Should().BeOfType<RespError>().Which.Message.Should().Be(RespProtocol.WrongPassError);
            unknown.Should().BeOfType<RespError>().Which.Message.Should().Be(RespProtocol.WrongPassError);
            hasher.VerifiedSettings.Should().Equal(Enumerable.Repeat(
                new RespPasswordHashSettings(KeyDerivationPrf.HMACSHA512, 100_000), 2).Cast<RespPasswordHashSettings?>());
            logs.Messages.Should().ContainSingle(m => m.Contains("PasswordHashIterations")).Which
                .Should().StartWith("Error").And.Contain("alice").And.Contain(logged);
        }

        private static RespWireOptions Declaring(KeyDerivationPrf algorithm, int iterations) => new()
        {
            AllowCleartextAuth = true, PasswordHashAlgorithm = algorithm, PasswordHashIterations = iterations,
        };

        private static Task<RespFixture> StartAsync(
            IRespCredentialStore store, RespWireOptions options, IPasswordHasher<string> hasher, ILogger<RespConnectionHandler>? logger = null) =>
            RespFixture.StartAsync(store, RespFixture.EmptyServices(), options, timeProvider: null, hasher, logger);

        private static async Task<RespValue?> AuthAsync(RespFixture fixture, string user, string password)
        {
            await fixture.Client.SendCommandAsync("AUTH", user, password);
            return await fixture.Client.ReadReplyAsync().WaitAsync(Timeout);
        }

        /// <summary>A hash as PasswordHasher writes it, with an algorithm and count of the test's choice.</summary>
        private static string Hash(string password, KeyDerivationPrf algorithm, int iterations)
        {
            var salt = RandomNumberGenerator.GetBytes(16);
            var header = new byte[13];
            header[0] = 1;
            BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(1), (int)algorithm);
            BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(5), iterations);
            BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(9), salt.Length);
            return Convert.ToBase64String([.. header, .. salt, .. KeyDerivation.Pbkdf2(password, salt, algorithm, iterations, 32)]);
        }

        /// <summary>Knows alice, by the hash it is given.</summary>
        private sealed class SingleHashStore(string hash) : IRespCredentialStore
        {
            public Task<RespLogin?> FindAsync(string username, CancellationToken cancellationToken) =>
                Task.FromResult(username == "alice" ? new RespLogin(hash, Principal("user-alice")) : null);
        }

        private static ClaimsPrincipal Principal(string userId) =>
            new(new ClaimsIdentity(new[]
            {
                new Claim(ClaimTypes.NameIdentifier, userId),
                new Claim(LocalAuthClaims.Tenant, "tenant-a"),
            }, authenticationType: "resp"));

        /// <summary>Delegates to the real hasher and counts verifications.</summary>
        private sealed class CountingPasswordHasher : IPasswordHasher<string>
        {
            private readonly PasswordHasher<string> _inner = new();

            public int VerifyCount { get; private set; }

            public List<RespPasswordHashSettings?> VerifiedSettings { get; } = [];

            public string HashPassword(string user, string password) => _inner.HashPassword(user, password);

            public PasswordVerificationResult VerifyHashedPassword(
                string user, string hashedPassword, string providedPassword)
            {
                VerifyCount++;
                VerifiedSettings.Add(RespPasswordHashSettings.Of(hashedPassword));
                return _inner.VerifyHashedPassword(user, hashedPassword, providedPassword);
            }
        }
    }
}

