using BifrostQL.Server.S3;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace BifrostQL.Server.Test.S3
{
    /// <summary>
    /// Exercises the SigV4 auth core against every acceptance-criterion reject case for both
    /// the header-authorization and presigned-GET paths, plus the fail-closed identity
    /// projection. Requests are built by <see cref="S3TestSigner"/> from the same
    /// canonicalization the verifier uses, so a rejection is a real signature/scope/clock
    /// failure and not signer drift.
    /// </summary>
    public sealed class S3SigV4VerifierTests
    {
        private static readonly DateTimeOffset SignTime = new(2026, 07, 16, 12, 00, 00, TimeSpan.Zero);

        private sealed class TestClock(DateTimeOffset now) : TimeProvider
        {
            public override DateTimeOffset GetUtcNow() => now;
        }

        private static S3SigV4Verifier Verifier(
            IS3AccessKeyStore store,
            DateTimeOffset? now = null,
            string region = S3TestSigner.Region,
            S3Options? options = null)
        {
            var opts = options ?? new S3Options { Region = region };
            return new S3SigV4Verifier(store, BifrostAuthContextFactory.Instance, opts, new TestClock(now ?? SignTime));
        }

        private static FakeS3AccessKeyStore StoreWith(bool enabled = true, string subject = "s3-user", string? tenant = null)
            => new FakeS3AccessKeyStore().Add(S3TestSigner.AccessKeyId, S3TestSigner.Secret,
                S3TestSigner.Principal(subject, tenant), enabled);

        [Fact]
        public async Task Header_valid_signature_projects_identity()
        {
            var ctx = S3TestSigner.BuildHeaderSigned(signTime: SignTime, path: "/bucket/report.csv");
            var verifier = Verifier(StoreWith(tenant: "tenant-a"));

            var userContext = await verifier.VerifyAsync(ctx.Request, CancellationToken.None);

            userContext.Should().NotBeEmpty("a verified request must yield a projected identity");
            userContext.Should().ContainKey("user");
        }

        // An AWS client URI-encodes the object key ONCE when it signs (a space is %20). The server read
        // the request path through PathString.ToString(), which is already escaped, and encoded it
        // again (%2520), so every key with a space or a non-ASCII character failed SignatureDoesNotMatch.
        [Theory]
        [InlineData("/bucket/a b.txt")]
        [InlineData("/bucket/café.txt")]
        [InlineData("/bucket/x{1}|y.txt")]
        public async Task A_key_that_needs_percent_encoding_verifies_header_signed_and_presigned(string path)
        {
            var header = S3TestSigner.BuildHeaderSigned(signTime: SignTime, path: path);
            (await Verifier(StoreWith()).VerifyAsync(header.Request, CancellationToken.None))
                .Should().NotBeEmpty();

            var presigned = S3TestSigner.BuildPresigned(signTime: SignTime, path: path, expires: 3600);
            (await Verifier(StoreWith()).VerifyAsync(presigned.Request, CancellationToken.None))
                .Should().NotBeEmpty();
        }

        [Fact]
        public async Task Presigned_get_valid_signature_projects_identity()
        {
            var ctx = S3TestSigner.BuildPresigned(signTime: SignTime, expires: 3600);
            var verifier = Verifier(StoreWith());

            var userContext = await verifier.VerifyAsync(ctx.Request, CancellationToken.None);

            userContext.Should().NotBeEmpty();
        }

        [Fact]
        public async Task Header_bad_signature_is_rejected()
        {
            var ctx = S3TestSigner.BuildHeaderSigned(signTime: SignTime);
            var auth = ctx.Request.Headers["Authorization"].ToString();
            ctx.Request.Headers["Authorization"] = auth[..^8] + "deadbeef"; // corrupt trailing signature

            await Verify(ctx).Should().ThrowAsync<S3ProtocolException>()
                .Where(e => e.Code == "SignatureDoesNotMatch");
        }

        [Fact]
        public async Task Unknown_access_key_is_rejected_as_signature_mismatch()
        {
            // Anti-enumeration: an unknown key fails the SAME way (code + status) as a wrong
            // signature, because the compare runs unconditionally against a decoy secret.
            var ctx = S3TestSigner.BuildHeaderSigned(signTime: SignTime);
            var verifier = Verifier(new FakeS3AccessKeyStore()); // no keys

            await verifier.Invoking(v => v.VerifyAsync(ctx.Request, CancellationToken.None))
                .Should().ThrowAsync<S3ProtocolException>()
                .Where(e => e.Code == "SignatureDoesNotMatch" && e.HttpStatus == 403);
        }

        [Fact]
        public async Task Unknown_disabled_and_wrongly_signed_keys_get_the_same_answer()
        {
            async Task<(int, string, string)> Answer(IS3AccessKeyStore store, bool corrupt)
            {
                var ctx = S3TestSigner.BuildHeaderSigned(signTime: SignTime);
                if (corrupt)
                    ctx.Request.Headers["Authorization"] = ctx.Request.Headers["Authorization"].ToString()[..^8] + "deadbeef";
                var refusal = (await Verifier(store).Invoking(v => v.VerifyAsync(ctx.Request, CancellationToken.None))
                    .Should().ThrowAsync<S3ProtocolException>()).Which;
                return (refusal.HttpStatus, refusal.Code, refusal.Message);
            }

            var unknown = await Answer(new FakeS3AccessKeyStore(), corrupt: false);

            (await Answer(StoreWith(enabled: false), corrupt: false)).Should().Be(unknown);
            (await Answer(StoreWith(), corrupt: true)).Should().Be(unknown);
        }

        [Fact]
        public async Task Disabled_access_key_is_rejected_indistinguishably()
        {
            var ctx = S3TestSigner.BuildHeaderSigned(signTime: SignTime);
            var verifier = Verifier(StoreWith(enabled: false));

            await verifier.Invoking(v => v.VerifyAsync(ctx.Request, CancellationToken.None))
                .Should().ThrowAsync<S3ProtocolException>()
                .Where(e => e.Code == "SignatureDoesNotMatch");
        }

        [Fact]
        public async Task Header_expired_date_beyond_skew_is_rejected()
        {
            var ctx = S3TestSigner.BuildHeaderSigned(signTime: SignTime);
            var verifier = Verifier(StoreWith(), now: SignTime.AddMinutes(20)); // > 15 min skew

            await verifier.Invoking(v => v.VerifyAsync(ctx.Request, CancellationToken.None))
                .Should().ThrowAsync<S3ProtocolException>()
                .Where(e => e.Code == "RequestTimeTooSkewed");
        }

        [Fact]
        public async Task Presigned_excessive_expiry_is_rejected_before_signature()
        {
            var eightDays = (int)TimeSpan.FromDays(8).TotalSeconds;
            var ctx = S3TestSigner.BuildPresigned(signTime: SignTime, expires: eightDays);
            var verifier = Verifier(StoreWith());

            await verifier.Invoking(v => v.VerifyAsync(ctx.Request, CancellationToken.None))
                .Should().ThrowAsync<S3ProtocolException>()
                .Where(e => e.Code == "AuthorizationQueryParametersError");
        }

        [Fact]
        public async Task Presigned_past_its_expiry_window_is_rejected()
        {
            var ctx = S3TestSigner.BuildPresigned(signTime: SignTime, expires: 60);
            var verifier = Verifier(StoreWith(), now: SignTime.AddMinutes(2)); // past sign+expiry

            await verifier.Invoking(v => v.VerifyAsync(ctx.Request, CancellationToken.None))
                .Should().ThrowAsync<S3ProtocolException>()
                .Where(e => e.Code == "AccessDenied");
        }

        [Fact]
        public async Task Missing_host_signed_header_is_rejected()
        {
            var ctx = S3TestSigner.BuildHeaderSigned(signTime: SignTime);
            var auth = ctx.Request.Headers["Authorization"].ToString();
            ctx.Request.Headers["Authorization"] =
                auth.Replace("SignedHeaders=host;x-amz-content-sha256;x-amz-date",
                             "SignedHeaders=x-amz-content-sha256;x-amz-date");

            await Verify(ctx).Should().ThrowAsync<S3ProtocolException>()
                .Where(e => e.Code == "AuthorizationHeaderMalformed");
        }

        [Fact]
        public async Task Altered_path_after_signing_is_rejected()
        {
            var ctx = S3TestSigner.BuildHeaderSigned(signTime: SignTime, path: "/bucket/original.txt");
            ctx.Request.Path = "/bucket/tampered.txt";

            await Verify(ctx).Should().ThrowAsync<S3ProtocolException>()
                .Where(e => e.Code == "SignatureDoesNotMatch");
        }

        [Fact]
        public async Task Altered_query_after_signing_is_rejected()
        {
            var ctx = S3TestSigner.BuildPresigned(signTime: SignTime);
            // Append an unsigned parameter — canonical query now differs from what was signed.
            ctx.Request.QueryString = ctx.Request.QueryString.Add("injected", "1");

            await Verify(ctx).Should().ThrowAsync<S3ProtocolException>()
                .Where(e => e.Code == "SignatureDoesNotMatch");
        }

        [Fact]
        public async Task Altered_payload_hash_after_signing_is_rejected()
        {
            var ctx = S3TestSigner.BuildHeaderSigned(signTime: SignTime);
            ctx.Request.Headers["x-amz-content-sha256"] = new string('a', 64); // different hash

            await Verify(ctx).Should().ThrowAsync<S3ProtocolException>()
                .Where(e => e.Code == "SignatureDoesNotMatch");
        }

        [Fact]
        public async Task Wrong_region_scope_is_rejected()
        {
            var ctx = S3TestSigner.BuildHeaderSigned(signTime: SignTime); // signed us-east-1
            var verifier = Verifier(StoreWith(), region: "us-west-2");     // endpoint expects us-west-2

            await verifier.Invoking(v => v.VerifyAsync(ctx.Request, CancellationToken.None))
                .Should().ThrowAsync<S3ProtocolException>()
                .Where(e => e.Code == "AuthorizationHeaderMalformed");
        }

        [Fact]
        public async Task Malformed_authorization_header_is_rejected()
        {
            var ctx = S3TestSigner.BuildHeaderSigned(signTime: SignTime);
            ctx.Request.Headers["Authorization"] = "not-a-sigv4-header";

            await Verify(ctx).Should().ThrowAsync<S3ProtocolException>()
                .Where(e => e.Code == "AuthorizationHeaderMalformed");
        }

        [Fact]
        public async Task Missing_authorization_is_rejected()
        {
            var ctx = S3TestSigner.BuildHeaderSigned(signTime: SignTime);
            ctx.Request.Headers.Remove("Authorization");

            await Verify(ctx).Should().ThrowAsync<S3ProtocolException>()
                .Where(e => e.Code == "AccessDenied");
        }

        [Fact]
        public async Task Subjectless_identity_fails_closed_after_valid_signature()
        {
            // A correct signature that maps to a principal with no subject claim must NOT
            // degrade to an anonymous context — it fails closed as AccessDenied.
            var store = new FakeS3AccessKeyStore().Add(
                S3TestSigner.AccessKeyId, S3TestSigner.Secret, S3TestSigner.SubjectlessPrincipal());
            var ctx = S3TestSigner.BuildHeaderSigned(signTime: SignTime);

            await Verifier(store).Invoking(v => v.VerifyAsync(ctx.Request, CancellationToken.None))
                .Should().ThrowAsync<S3ProtocolException>()
                .Where(e => e.Code == "AccessDenied");
        }

        [Fact]
        public async Task Presigned_bad_signature_is_rejected()
        {
            var ctx = S3TestSigner.BuildPresigned(signTime: SignTime);
            ctx.Request.QueryString = QueryString.Empty;
            foreach (var kv in S3TestSigner.BuildPresigned(signTime: SignTime).Request.Query)
            {
                var value = kv.Key == "X-Amz-Signature" ? new string('0', 64) : kv.Value.ToString();
                ctx.Request.QueryString = ctx.Request.QueryString.Add(kv.Key, value);
            }

            await Verify(ctx).Should().ThrowAsync<S3ProtocolException>()
                .Where(e => e.Code == "SignatureDoesNotMatch");
        }

        [Theory]
        [InlineData("PUT")]
        [InlineData("POST")]
        [InlineData("DELETE")]
        public async Task Presigned_write_method_is_rejected_before_signature(string method)
        {
            // A presigned URL binds its method into the signature, so this request carries a
            // VALID signature for the write method — the only thing stopping it is the method
            // gate. Presigned writes are a non-goal; a valid signature must not authenticate one.
            var ctx = S3TestSigner.BuildPresigned(method: method, signTime: SignTime, expires: 3600);
            var verifier = Verifier(StoreWith());

            await verifier.Invoking(v => v.VerifyAsync(ctx.Request, CancellationToken.None))
                .Should().ThrowAsync<S3ProtocolException>("a presigned {0} must never authenticate", method)
                .Where(e => e.Code == "AccessDenied" && e.HttpStatus == 403);
        }

        [Fact]
        public async Task Presigned_head_valid_signature_is_accepted()
        {
            // HEAD is a read verb (HeadObject, slice 4); it must pass the method gate and
            // authenticate like GET.
            var ctx = S3TestSigner.BuildPresigned(method: "HEAD", signTime: SignTime, expires: 3600);
            var verifier = Verifier(StoreWith());

            var userContext = await verifier.VerifyAsync(ctx.Request, CancellationToken.None);

            userContext.Should().NotBeEmpty();
        }

        // ---- every x-amz-* header must be signed (AWS SigV4) ----------------------------------

        /// <summary>
        /// A validly signed request with an x-amz-* header added after signing. The signature
        /// still matches, because the header is not in SignedHeaders, so before the fix the
        /// request authenticated and the added header took effect.
        /// </summary>
        [Theory]
        [InlineData("x-amz-copy-source", "/assets/data/1")]
        [InlineData("x-amz-metadata-directive", "REPLACE")]
        [InlineData("x-amz-meta-purpose", "forged")]
        [InlineData("X-Amz-Copy-Source", "/assets/data/1")]
        public async Task Header_auth_refuses_an_unsigned_amz_header(string name, string value)
        {
            var ctx = S3TestSigner.BuildHeaderSigned(method: "PUT", path: "/assets/data/5", signTime: SignTime);
            ctx.Request.Headers[name] = value;

            var ex = await Assert.ThrowsAsync<S3ProtocolException>(Verify(ctx));

            ex.Code.Should().Be("AccessDenied");
            ex.HttpStatus.Should().Be(403);
            ex.Message.Should().Be("There were headers present in the request which were not signed.");
        }

        [Fact]
        public async Task Header_auth_refuses_an_unsigned_content_sha256()
        {
            // AWS requires x-amz-content-sha256 to be signed on S3 header auth. A client that
            // leaves it out of SignedHeaders lets the payload hash be swapped.
            var ctx = S3TestSigner.BuildHeaderSigned(signTime: SignTime);
            var auth = ctx.Request.Headers["Authorization"].ToString();
            ctx.Request.Headers["Authorization"] = auth.Replace(
                "SignedHeaders=host;x-amz-content-sha256;x-amz-date", "SignedHeaders=host;x-amz-date");

            var ex = await Assert.ThrowsAsync<S3ProtocolException>(Verify(ctx));

            ex.Code.Should().Be("AccessDenied");
            ex.Message.Should().Be("There were headers present in the request which were not signed.");
        }

        [Fact]
        public async Task Presigned_refuses_an_unsigned_amz_header()
        {
            var ctx = S3TestSigner.BuildPresigned(signTime: SignTime, expires: 3600);
            ctx.Request.Headers["x-amz-meta-purpose"] = "forged";

            var ex = await Assert.ThrowsAsync<S3ProtocolException>(Verify(ctx));

            ex.Code.Should().Be("AccessDenied");
            ex.Message.Should().Be("There were headers present in the request which were not signed.");
        }

        [Fact]
        public async Task A_signed_amz_header_is_accepted()
        {
            // Control: the same header, signed, authenticates.
            var ctx = S3TestSigner.BuildHeaderSigned(
                method: "PUT", path: "/assets/data/5", signTime: SignTime,
                extraSignedHeaders: new Dictionary<string, string> { ["x-amz-copy-source"] = "/assets/data/1" });

            (await Verifier(StoreWith()).VerifyAsync(ctx.Request, CancellationToken.None)).Should().NotBeEmpty();
        }

        // ---- invariant 5: X-Amz-Expires grammar ------------------------------------------------

        /// <summary>
        /// X-Amz-Expires parses with the Integer style and the invariant culture. Under a thread
        /// culture whose negative sign is "NEG", a culture-sensitive parse read "NEG5" as -5 and
        /// answered "out of range"; the invariant parse refuses it as not an integer at all.
        /// </summary>
        [Fact]
        public async Task Presigned_expires_is_parsed_with_invariant_grammar_under_a_foreign_culture()
        {
            var culture = (System.Globalization.CultureInfo)System.Globalization.CultureInfo.InvariantCulture.Clone();
            culture.NumberFormat.NegativeSign = "NEG";
            var previous = System.Globalization.CultureInfo.CurrentCulture;
            System.Globalization.CultureInfo.CurrentCulture = culture;
            try
            {
                var ctx = S3TestSigner.BuildPresigned(signTime: SignTime, expiresText: "NEG5");
                var ex = await Assert.ThrowsAsync<S3ProtocolException>(Verify(ctx));
                ex.Message.Should().Be("Invalid X-Amz-Expires.");
            }
            finally
            {
                System.Globalization.CultureInfo.CurrentCulture = previous;
            }
        }

        [Theory]
        [InlineData("NEG5")]
        [InlineData("1e3")]
        [InlineData("\u0663")]
        public async Task Presigned_expires_outside_the_invariant_integer_grammar_is_refused(string raw)
        {
            var ctx = S3TestSigner.BuildPresigned(signTime: SignTime, expiresText: raw);
            var ex = await Assert.ThrowsAsync<S3ProtocolException>(Verify(ctx));
            ex.Message.Should().Be("Invalid X-Amz-Expires.");
        }

        private Func<Task> Verify(DefaultHttpContext ctx)
        {
            var verifier = Verifier(StoreWith());
            return () => verifier.VerifyAsync(ctx.Request, CancellationToken.None);
        }
    }
}
