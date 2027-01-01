using BifrostQL.Core.Auth;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using BifrostQL.AdapterConformance;
using BifrostQL.Core.Model;
using BifrostQL.Core.Resolvers;
using BifrostQL.Server;
using BifrostQL.Server.Auth;
using BifrostQL.Server.Grpc;
using Grpc.Core;
using Grpc.Net.Client;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using FluentAssertions;
using Xunit;

namespace BifrostQL.Server.Test.Grpc
{
    /// <summary>
    /// Runs the shared protocol-adapter security-conformance suite against the gRPC HTTP/2 front door.
    /// Every read and write is issued as REAL gRPC wire traffic — a dynamically-dispatched
    /// Get/List/Insert/Update/Delete over a live <see cref="GrpcChannel"/> — through the actual
    /// <see cref="BifrostDynamicGrpcService"/> against the base fixture's real transformer-pipeline
    /// <see cref="IQueryIntentExecutor"/> / <see cref="IMutationIntentExecutor"/> and shared
    /// <see cref="IBifrostAuthContextFactory"/>. So tenant isolation, soft-delete, policy read guards,
    /// parameterization and the mutation transformer chain are proven on the wire, not shortcut into
    /// core (slice-7 acceptance criterion 1).
    ///
    /// <para><b>Write-capable with a real INSERT.</b> The gRPC surface exposes Insert/Update/Delete
    /// (slice 6), so <see cref="AdapterSupportsMutations"/> is true AND
    /// <see cref="AdapterSupportsInserts"/> stays true — unlike RESP's key-addressed wire, gRPC has a
    /// genuine row-creating verb, so every mutation fact (including the two INSERT-specific ones) runs
    /// against the real pipeline. Writes are gated a second time per-table by the <c>grpc-write</c>
    /// allow-list, so this derivation adds that opt-in to the fixture's <c>orders</c> table via the
    /// <see cref="MetadataRules"/> override (the tenant/soft-delete semantics the kit asserts are
    /// unchanged — only the adapter's write opt-in is added) and enables writes on the front door.</para>
    ///
    /// <para><b>Driven on its own front door bound to the base executors.</b> Like RESP/OData/pgwire,
    /// the gRPC door is a second in-process host whose DI binds the base fixture's real executors and
    /// shared auth factory, so the SQL-capture observer and metadata pipeline the kit's SQL assertions
    /// rely on are the SAME ones the reads travel. Nothing is registered on the HTTP endpoint options
    /// (<see cref="RegisterAdapter"/> is a no-op).</para>
    ///
    /// <para><b>Sanitized rejections (documented exemption from the canonical wire text, NOT from the
    /// fail-closed assertion).</b> Per protocol-adapter-security invariant 3 the gRPC status mapper
    /// funnels every fail-closed authorization fault (tenant-context-required, policy-read-deny) to a
    /// single generic status; the specific reason is logged server-side, never sent to the client. So
    /// <see cref="ExpectedRejectionFragment"/> is overridden to that sanitized wire text — the
    /// fail-closed facts still prove the read/write is REJECTED (the wire faults with an RpcException
    /// and no rows/writes land), while honoring the no-leak contract, exactly like pgwire and RESP.</para>
    /// </summary>
    public sealed class GrpcProtocolAdapterConformanceTests : ProtocolAdapterConformanceTests
    {
        private IHost _grpcHost = null!;
        private GrpcChannel _channel = null!;
        private GrpcWireTestClient _client = null!;
        private IDbModel _model = null!;

        // The gRPC write surface is gated per-table by the grpc-write allow-list; add that opt-in to the
        // orders table the mutation facts write to. tenant-filter + soft-delete (the semantics the kit
        // asserts) are unchanged — only the write opt-in is added.
        protected override IReadOnlyList<string> MetadataRules => new[]
        {
            "*.orders { tenant-filter: tenant_id; soft-delete: deleted_at; grpc-write: enabled }",
            // policy-write-deny mirrors the existing policy-read-deny on the same column so the
            // write path has a real policy-deny to exercise; grpc-write opts the table into the
            // write allow-list so the deny is reached at the mutation pipeline, not the door gate.
            "*.documents { policy-actions: read; policy-read-deny: body; policy-write-deny: body; grpc-write: enabled }",
        };

        // gRPC is driven on its own HTTP/2 front door bound to the base fixture's real executors, so
        // nothing is registered on the HTTP endpoint options.
        protected override void RegisterAdapter(BifrostMultiDbOptions options) { }

        protected override bool AdapterSupportsMutations => true;

        // gRPC has a genuine INSERT verb (unlike the key-addressed RESP wire), so the insert facts run.
        protected override bool AdapterSupportsInserts => true;

        // The host's own URLs still bind beside this adapter's code-declared listener (kit fact
        // HostingUrls_StillBind_BesideTheAdaptersListener; ProtocolHostUrlCarryOver).
        protected override bool AdapterDeclaresItsOwnListener => true;

        protected override void AddAdapterOnPort(IServiceCollection services, int port)
        {
            // The base fixture's real executors: the adapter builds its contract from the model at start.
            services.AddSingleton(Host.Services.GetRequiredService<IQueryIntentExecutor>());
            services.AddSingleton(Host.Services.GetRequiredService<IMutationIntentExecutor>());
            services.AddSingleton<IBifrostAuthContextFactory, HeaderTestAuthContextFactory>();
            services.AddBifrostGrpc(o =>
            {
                o.Port = port;
                o.Endpoint = EndpointPath;
            });
        }

        protected override bool AdapterSupportsOperationIdRefusal => true;

        // The ledger needs the same grpc-write opt-in so the refusal is reached at the mutation
        // pipeline, not at the door's write allow-list.
        protected override string OperationIdLedgerRule => "*.ledger { operation-id: required; grpc-write: enabled }";

        // A write RPC carries its operation id as idempotency-key metadata (#89). Every gRPC write
        // records it, so there is no unrecordable write to refuse as unsupported.
        protected override bool AdapterCarriesOperationId => true;
        protected override bool AdapterSupportsUnrecordableWrite => false;
        // The door answers an identity-less call UNAUTHENTICATED before any write runs.
        protected override bool AdapterAdmitsAnonymousWrites => false;
        protected override string InvalidValueWireFragment => GrpcStatusMapper.InvalidValueMessage;

        // Every fail-closed authorization fault is sanitized to one generic status (invariant 3); the
        // fail-closed facts assert the sanitized text the client actually receives, never the internal
        // reason. The read is still rejected with zero rows / zero writes — only the EXPECTED text is
        // relaxed, never the ASSERT (Lesson 1: adapt what you EXPECT, never what you ASSERT).
        protected override string ExpectedRejectionFragment(string canonicalServerFragment)
            => GrpcStatusMapper.UnimplementedMethodMessage;

        // Filtering a policy-denied column hits the read compiler's field validation FIRST: a hidden
        // column is rejected as an unknown/unreadable field — deliberately indistinguishable from a
        // nonexistent field (invariant 4 anti-oracle), a different sanitized signal than the
        // table-level absent-method status that selecting the denied column's (invisible) table produces.
        protected override string ExpectedFilterRejectionFragment(string canonicalServerFragment)
            => "Unknown or unreadable field.";

        // RECONCILED (was a cross-op divergence): a missing-tenant fail-closed fault now surfaces the
        // SAME sanitized denial status on the WRITE path as on the READ path: UNIMPLEMENTED with the
        // host's own "Method is unimplemented." text, since deny equals absent (invariant 9). The write-side TenantMutationTransformer now tags its
        // fail-closed throw with AccessDeniedCode (matching the read-side TenantFilterTransformer), so the
        // single GrpcStatusMapper funnel maps it to that status instead of a generic INTERNAL. Both
        // still fail closed (nothing is written); only the surfaced status/text is reconciled, and it
        // stays generic (invariant 3 — no tenant/column/SQL text on the wire). See the cross-op parity
        // fact MissingTenant_ReadAndWrite_SurfaceTheSameDeniedStatus.
        protected override string ExpectedWriteRejectionFragment(string canonicalServerFragment)
            => GrpcStatusMapper.UnimplementedMethodMessage;

        // Omit: a gRPC read names no columns, and the generated message type already leaves the
        // denied field out (GrpcSchemaVisibility), so Get/List/Stream select exactly the caller's
        // readable columns. Selecting the whole table made one denied column refuse every read.
        protected override DeniedColumnSelectionExpectation DeniedColumnSelection => DeniedColumnSelectionExpectation.Omit;

        public override async ValueTask InitializeAsync()
        {
            await base.InitializeAsync();
            await BuildGrpcFrontDoorAsync();
        }

        public override async ValueTask DisposeAsync()
        {
            _channel?.Dispose();
            if (_grpcHost is not null)
            {
                await _grpcHost.StopAsync();
                _grpcHost.Dispose();
            }
            await base.DisposeAsync();
        }

        /// <summary>
        /// Stands up the gRPC front door as a second in-process host whose DI binds the base fixture's
        /// real executors + shared auth factory, so reads/writes travel the base transformer pipeline
        /// and land the SQL in the kit's own capture observer.
        /// </summary>
        private async Task BuildGrpcFrontDoorAsync()
        {
            var baseReads = Host.Services.GetRequiredService<IQueryIntentExecutor>();
            var baseWrites = Host.Services.GetRequiredService<IMutationIntentExecutor>();

            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseTestServer();
            builder.Services.AddSingleton(baseReads);
            builder.Services.AddSingleton(baseWrites);
            builder.Services.AddSingleton(WithFixtureProfiles(new HeaderTestAuthContextFactory()));
            // TestServer has no listener port; stamp the gRPC one (see the shim).
            builder.Services.AddTransient<Microsoft.AspNetCore.Hosting.IStartupFilter, GrpcTestServerListenerShim>();
            builder.Services.AddBifrostGrpc(o =>
            {
                o.Endpoint = EndpointPath;
                o.EnableWrites = true;
            });
            var app = builder.Build();
            app.UseRouting();
            await app.MapBifrostGrpcAsync();
            await app.StartAsync();
            _grpcHost = app;

            var handler = _grpcHost.GetTestServer().CreateHandler();
            _channel = GrpcChannel.ForAddress("http://localhost", new GrpcChannelOptions { HttpHandler = handler });

            _model = await baseReads.GetModelAsync(EndpointPath);
            var visible = GrpcSchemaVisibility.ProjectAll(_model);
            var manifest = GrpcFieldNumberManifest.Empty().Reconcile(visible);
            var contract = GrpcSchemaGenerator.BuildContract(visible, manifest, true);
            _client = new GrpcWireTestClient(_channel.CreateCallInvoker(), contract);
        }

        protected override async Task<IReadOnlyList<IReadOnlyDictionary<string, object?>>> ExecuteReadAsync(
            ConformanceReadRequest request)
        {
            // A null principal models "no tenant identity": the wire cannot authenticate "nobody", so it
            // authenticates an identity carrying no tenant claim — the tenant transformer then fails closed.
            var headers = IdentityFor(request.Principal);
            var filter = BuildFilterJson(request.Filter);

            // List travels the same dynamic dispatch + read pipeline; a denied table (documents) or a
            // fail-closed tenant fault surfaces as an RpcException, which propagates so the kit's
            // fail-closed facts see the real rejection (never a swallowed error).
            var rows = await _client.ListAsync(request.Table, headers, filter: filter);
            return rows.Select(r => Project(r, request.Columns)).ToList();
        }

        protected override async Task<object?> ExecuteMutationAsync(ConformanceMutationRequest request)
        {
            var headers = IdentityFor(request.Principal);
            if (request.OperationId is not null)
                headers.Add(GrpcOperationIdMetadata.Key, request.OperationId);
            var table = _model.GetTableFromDbName(request.Table);
            var pkColumns = table.Columns.Where(c => c.IsPrimaryKey).Select(c => c.GraphQlName).ToList();

            switch (request.Action)
            {
                case ConformanceMutationAction.Insert:
                    return await _client.InsertAsync(request.Table, request.Data, headers);

                case ConformanceMutationAction.Update:
                {
                    var values = MergeKeyAndData(pkColumns, request.PrimaryKey, request.Data);
                    return await _client.UpdateAsync(request.Table, values, headers);
                }

                case ConformanceMutationAction.Delete:
                {
                    var key = MergeKeyAndData(pkColumns, request.PrimaryKey, new Dictionary<string, object?>());
                    return await _client.DeleteAsync(request.Table, key, headers);
                }

                default:
                    throw new ArgumentOutOfRangeException(nameof(request), request.Action, "unknown mutation action");
            }
        }

        // ---- (c2) table existence probe -------------------------------------
        //
        // Raw calls on the dynamic service: the probe does not go through the contract-typed client,
        // because the contract (built from the visible schema) has no messages for either table.

        protected override bool AdapterSupportsTableExistenceProbe => true;

        // The write opt-in registers the table's write methods, so the write probe reaches the door.
        protected override string ReadDeniedTableRule => $"*.{ReadDeniedTable} {{ policy-read-deny: secret; grpc-write: enabled }}";

        protected override Task<string> ProbeTableReadAsync(string table, ClaimsPrincipal principal)
            => TranscriptAsync(table, principal, Array.Empty<byte>(),
                (MethodType.Unary, "Get"), (MethodType.Unary, "List"), (MethodType.ServerStreaming, "Stream"));

        protected override async Task<string> ProbeTableWriteAsync(string table, ClaimsPrincipal principal)
        {
            var verbs = new[] { (MethodType.Unary, "Insert"), (MethodType.Unary, "Update"), (MethodType.Unary, "Delete") };
            // No fields, field 1 = 999 as a varint, and bytes that are not a message.
            var transcript = new StringBuilder();
            foreach (var payload in new[] { Array.Empty<byte>(), new byte[] { 0x08, 0xE7, 0x07 }, new byte[] { 0xFF } })
                transcript.Append(await TranscriptAsync(table, principal, payload, verbs));
            return transcript.ToString();
        }

        private async Task<string> TranscriptAsync(
            string table, ClaimsPrincipal principal, byte[] payload, params (MethodType Type, string Verb)[] calls)
        {
            var invoker = _channel!.CreateCallInvoker();
            var bytes = Marshallers.Create<byte[]>(v => v, b => b);
            var transcript = new StringBuilder();
            foreach (var (type, verb) in calls)
            {
                var method = new Method<byte[], byte[]>(type, "bifrostql.BifrostQuery", verb + table, bytes, bytes);
                var options = new CallOptions(IdentityFor(principal));
                transcript.Append(verb).Append(" => ");
                try
                {
                    if (type == MethodType.Unary)
                    {
                        var response = await invoker.AsyncUnaryCall(method, null, options, payload);
                        transcript.Append("OK ").Append(Convert.ToHexString(response));
                    }
                    else
                    {
                        using var call = invoker.AsyncServerStreamingCall(method, null, options, payload);
                        while (await call.ResponseStream.MoveNext(CancellationToken.None))
                            transcript.Append(Convert.ToHexString(call.ResponseStream.Current)).Append(';');
                        transcript.Append("OK");
                    }
                }
                catch (RpcException ex)
                {
                    transcript.Append(ex.StatusCode).Append(" \"").Append(ex.Status.Detail).Append("\" trailers=")
                        .Append(string.Join(",", ex.Trailers.Select(t => $"{t.Key}:{(t.IsBinary ? Convert.ToHexString(t.ValueBytes) : t.Value)}")));
                }
                transcript.Append('\n');
            }
            return transcript.ToString();
        }

        /// <summary>Positionally binds the kit's primary-key values to the table's PK columns (composite-safe).</summary>
        private static IReadOnlyDictionary<string, object?> MergeKeyAndData(
            IReadOnlyList<string> pkColumns, IReadOnlyList<object?>? primaryKey, IReadOnlyDictionary<string, object?> data)
        {
            var values = new Dictionary<string, object?>(StringComparer.Ordinal);
            if (primaryKey is not null)
            {
                if (primaryKey.Count != pkColumns.Count)
                    throw new InvalidOperationException(
                        $"Expected {pkColumns.Count} primary-key value(s) for [{string.Join(", ", pkColumns)}], got {primaryKey.Count}.");
                for (var i = 0; i < pkColumns.Count; i++)
                    values[pkColumns[i]] = primaryKey[i];
            }
            foreach (var kv in data)
                values[kv.Key] = kv.Value;
            return values;
        }

        /// <summary>Serializes the kit's GraphQL-shaped filter dictionary into the gRPC filter JSON string.</summary>
        private static string? BuildFilterJson(IReadOnlyDictionary<string, object?>? filter)
            => filter is { Count: > 0 } ? JsonSerializer.Serialize(filter) : null;

        /// <summary>
        /// Translates the kit's <see cref="ClaimsPrincipal"/> (or null → no-tenant identity) into the
        /// gRPC identity metadata the test auth factory projects. A null principal becomes an
        /// authenticated identity with no tenant claim — the wire equivalent of the kit's null principal.
        /// </summary>
        private static Metadata IdentityFor(ClaimsPrincipal? principal)
        {
            if (principal is null)
                return GrpcRealDbHarness.Identity("user-no-tenant");

            var user = principal.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? "user";
            var tenant = principal.FindFirst(LocalAuthClaims.Tenant)?.Value;
            return GrpcRealDbHarness.Identity(user, tenant);
        }

        private static IReadOnlyDictionary<string, object?> Project(
            IReadOnlyDictionary<string, object?> row, IReadOnlyList<string> columns)
        {
            var record = new Dictionary<string, object?>(columns.Count, StringComparer.Ordinal);
            foreach (var column in columns)
                if (row.TryGetValue(column, out var value))
                    record[column] = value;
            return record;
        }

        /// <summary>
        /// Cross-op-class denial parity (slice-7 conformance derivation gap): the IDENTICAL
        /// missing-tenant fail-closed condition must surface the SAME sanitized gRPC status on a READ
        /// (List) and a WRITE (Insert) — not one status on the read and a generic INTERNAL on the
        /// write. A differential status for one underlying condition is the anti-oracle/single-funnel
        /// class the S3 epic-close and OData single-funnel lessons warn against. Both still fail closed
        /// (the write lands nothing); this asserts only that the surfaced STATUS is reconciled, and that
        /// the reconciled write status stays generic (invariant 3 — no tenant/column/SQL text on the wire).
        /// </summary>
        [Fact]
        public async Task MissingTenant_ReadAndWrite_SurfaceTheSameDeniedStatus()
        {
            // Same "no tenant identity" condition on both op classes.
            var headers = GrpcRealDbHarness.Identity("user-no-tenant");

            var readFault = await Assert.ThrowsAsync<RpcException>(
                () => _client.ListAsync("orders", headers));

            var writeFault = await Assert.ThrowsAsync<RpcException>(
                () => _client.InsertAsync("orders", new Dictionary<string, object?> { ["name"] = "no-identity" }, headers));

            // Parity: the read denial and the write denial map to the SAME status through the single funnel.
            // Deny equals absent (invariant 9): the status a table the caller may not see answers.
            readFault.StatusCode.Should().Be(StatusCode.Unimplemented);
            readFault.Status.Detail.Should().Be(GrpcStatusMapper.UnimplementedMethodMessage);
            writeFault.StatusCode.Should().Be(
                readFault.StatusCode,
                "the identical missing-tenant condition must surface the same status on a write as on a read");
            writeFault.Status.Detail.Should().Be(readFault.Status.Detail);

            // The reconciled write status stays sanitized: the internal reason must not reach the wire.
            writeFault.Status.Detail.Should().NotContainAny("tenant_id", "Tenant context", "orders", "SQL");
        }

        /// <summary>
        /// Cross-op-class denial parity for a POLICY write-deny (the residual instance the gRPC
        /// epic-close security review flagged: TableMutationPipeline threw a CODELESS
        /// BifrostExecutionError on a policy-denied write, which fell to the GrpcStatusMapper funnel's
        /// default → generic INTERNAL, while a read access denial surfaces the absent-method status).
        /// PolicyMutationTransformer now tags its denial with AccessDeniedCode (mirroring the
        /// read-side filters), so the single funnel maps the policy WRITE deny to the SAME
        /// UNIMPLEMENTED status and text as a read access denial — mapping by CONDITION, not op
        /// class. (A read of the policy-denied column itself is no longer a denial: gRPC omits it.) Both fail closed (nothing is written); the reconciled write status stays sanitized
        /// (invariant 3 — the transformer's internal "authorization policy" text must not reach the wire).
        /// </summary>
        [Fact]
        public async Task PolicyWriteDeny_ReadAndWrite_SurfaceTheSameDeniedStatus()
        {
            var headers = GrpcRealDbHarness.Identity("user-a", "tenant-a");

            // READ path: a read denial through the same funnel. A gRPC read of documents no longer
            // selects the denied body column (it is omitted, see DeniedColumnSelection), so the read
            // reference is the pipeline's other access denial: a tenant-scoped read with no tenant.
            var readFault = await Assert.ThrowsAsync<RpcException>(
                () => _client.ListAsync("orders", GrpcRealDbHarness.Identity("user-no-tenant")));

            // WRITE path: inserting the policy-write-denied column is rejected by the policy mutation
            // transformer — the condition this task tags so it stops mapping to a generic INTERNAL.
            var writeFault = await Assert.ThrowsAsync<RpcException>(
                () => _client.InsertAsync(
                    "documents",
                    new Dictionary<string, object?> { ["title"] = "denied-write", ["body"] = "x" },
                    headers));

            // Parity: the read deny and the write deny map to the SAME status through the single funnel.
            // Deny equals absent (invariant 9): the status a table the caller may not see answers.
            readFault.StatusCode.Should().Be(StatusCode.Unimplemented);
            readFault.Status.Detail.Should().Be(GrpcStatusMapper.UnimplementedMethodMessage);
            writeFault.StatusCode.Should().Be(
                readFault.StatusCode,
                "a policy WRITE deny must surface the same status as a READ access denial: one condition, one code");
            writeFault.Status.Detail.Should().Be(readFault.Status.Detail);

            // The reconciled write status stays sanitized: the transformer's internal reason
            // ("...not permitted by authorization policy") must not reach the wire (invariant 3).
            writeFault.Status.Detail.Should().NotContainAny("authorization", "body", "documents", "SQL");
        }

        // ---- (g) continuation-token integrity --------------------------------
        //
        // GrpcPageCursor MACs every List page token against a binding re-derived from the LIVE
        // request (table, query shape hash, page size, identity fingerprint); the wire refusal for
        // any invalid token is the single generic INVALID_ARGUMENT message through the one status
        // funnel, so all six tampers surface byte-identically.

        protected override bool AdapterSupportsContinuationTokens => true;

        protected override Task<ContinuationReplayOutcome> ReplayContinuationAsync(ContinuationTamper tamper)
        {
            var secret = new byte[32];
            for (var i = 0; i < secret.Length; i++) secret[i] = (byte)(i + 1);
            var wrongSecret = new byte[32]; // a key the server does not hold
            var now = new DateTimeOffset(2026, 9, 5, 0, 0, 0, TimeSpan.Zero);
            var ttl = TimeSpan.FromHours(1);
            var binding = new GrpcPageBinding("orders", "shape-hash", 100, "fingerprint-user-a");
            var replayBinding = tamper switch
            {
                // Cross-context target: a DIFFERENT table. The token position is a bare row offset
                // for EVERY table, so no payload arity check can refuse a cross-table replay —
                // only the MAC over the re-derived binding can.
                ContinuationTamper.CrossContext => binding with { Table = "documents" },
                ContinuationTamper.CrossIdentity => binding with { IdentityFingerprint = "fingerprint-user-b" },
                _ => binding,
            };
            string Issue(byte[] key, DateTimeOffset at) => GrpcPageCursor.Issue(7, at, binding, key);
            var token = tamper switch
            {
                ContinuationTamper.Forged => Issue(wrongSecret, now),
                ContinuationTamper.Tampered => TamperToken(Issue(secret, now)),
                ContinuationTamper.Expired => Issue(secret, now - ttl - ttl),
                ContinuationTamper.Unparseable => "not-a-token-at-all",
                _ => Issue(secret, now),
            };

            int? offset = null;
            string? wireText = null;
            try
            {
                offset = GrpcPageCursor.Decode(token, replayBinding, secret, now, ttl);
            }
            catch (GrpcRequestException ex)
            {
                wireText = ex.Message;
            }
            return Task.FromResult(new ContinuationReplayOutcome
            {
                Refused = wireText is not null,
                WireText = wireText,
                ResumedFromStart = offset == 0,
            });
        }

        /// <summary>Flips one payload character (before the MAC separator), keeping valid base64url.</summary>
        private static string TamperToken(string token)
        {
            var chars = token.ToCharArray();
            chars[0] = chars[0] == 'A' ? 'B' : 'A';
            return new string(chars);
        }
    }
}
