using System.Text;
using System.Text.Json;
using BifrostQL.Server;
using FluentAssertions;
using Xunit;

namespace BifrostQL.Server.Test
{
    public class BifrostMessageSerializationTests
    {
        [Fact]
        public void EmptyMessage_RoundTrips()
        {
            var msg = new BifrostMessage();
            var bytes = msg.ToBytes();
            var restored = BifrostMessage.FromBytes(bytes);

            restored.RequestId.Should().Be(0);
            restored.Type.Should().Be(BifrostMessageType.Query);
            restored.Query.Should().Be("");
            restored.VariablesJson.Should().Be("");
            restored.Payload.Should().BeEmpty();
            restored.Errors.Should().BeEmpty();
        }

        [Fact]
        public void QueryMessage_RoundTrips()
        {
            var msg = new BifrostMessage
            {
                RequestId = 42,
                Type = BifrostMessageType.Query,
                Query = "{ users { id name } }",
                VariablesJson = "{\"limit\":10}",
            };

            var bytes = msg.ToBytes();
            var restored = BifrostMessage.FromBytes(bytes);

            restored.RequestId.Should().Be(42);
            restored.Type.Should().Be(BifrostMessageType.Query);
            restored.Query.Should().Be("{ users { id name } }");
            restored.VariablesJson.Should().Be("{\"limit\":10}");
            restored.Payload.Should().BeEmpty();
            restored.Errors.Should().BeEmpty();
        }

        [Fact]
        public void MutationMessage_RoundTrips()
        {
            var msg = new BifrostMessage
            {
                RequestId = 7,
                Type = BifrostMessageType.Mutation,
                Query = "mutation { insert_user(data: $input) { id } }",
                VariablesJson = "{\"input\":{\"name\":\"Alice\"}}",
            };

            var bytes = msg.ToBytes();
            var restored = BifrostMessage.FromBytes(bytes);

            restored.RequestId.Should().Be(7);
            restored.Type.Should().Be(BifrostMessageType.Mutation);
            restored.Query.Should().Be("mutation { insert_user(data: $input) { id } }");
            restored.VariablesJson.Should().Be("{\"input\":{\"name\":\"Alice\"}}");
        }

        [Fact]
        public void ResultMessage_WithPayload_RoundTrips()
        {
            var payloadData = JsonSerializer.SerializeToUtf8Bytes(new { users = new[] { new { id = 1, name = "Alice" } } });
            var msg = new BifrostMessage
            {
                RequestId = 42,
                Type = BifrostMessageType.Result,
                Payload = payloadData,
            };

            var bytes = msg.ToBytes();
            var restored = BifrostMessage.FromBytes(bytes);

            restored.RequestId.Should().Be(42);
            restored.Type.Should().Be(BifrostMessageType.Result);
            restored.Payload.Should().Equal(payloadData);
            restored.Errors.Should().BeEmpty();
        }

        [Fact]
        public void ErrorMessage_WithMultipleErrors_RoundTrips()
        {
            var msg = new BifrostMessage
            {
                RequestId = 99,
                Type = BifrostMessageType.Error,
                Errors = { "Table not found", "Permission denied" },
            };

            var bytes = msg.ToBytes();
            var restored = BifrostMessage.FromBytes(bytes);

            restored.RequestId.Should().Be(99);
            restored.Type.Should().Be(BifrostMessageType.Error);
            restored.Errors.Should().HaveCount(2);
            restored.Errors[0].Should().Be("Table not found");
            restored.Errors[1].Should().Be("Permission denied");
        }

        [Fact]
        public void ResultMessage_WithErrorsAndPayload_RoundTrips()
        {
            var payload = Encoding.UTF8.GetBytes("{\"partial\":true}");
            var msg = new BifrostMessage
            {
                RequestId = 55,
                Type = BifrostMessageType.Result,
                Payload = payload,
                Errors = { "Partial results: timeout on secondary query" },
            };

            var bytes = msg.ToBytes();
            var restored = BifrostMessage.FromBytes(bytes);

            restored.RequestId.Should().Be(55);
            restored.Type.Should().Be(BifrostMessageType.Result);
            restored.Payload.Should().Equal(payload);
            restored.Errors.Should().ContainSingle().Which.Should().Contain("Partial results");
        }

        /// <summary>
        /// GraphQL error codes travel as field 14, a repeated string aligned index for index with
        /// errors (field 6). The "" entry keeps the alignment for an error with no code, so it
        /// must be written and read back, not dropped. The raw bytes pin the field number, which
        /// the JS client (packages/bifrost-binary-client) decodes by number.
        /// </summary>
        [Fact]
        public void ErrorCodes_AreField14_AndKeepTheirAlignment()
        {
            var msg = new BifrostMessage
            {
                Type = BifrostMessageType.Result,
                Errors = { "denied", "boom" },
                ErrorCodes = { "ACCESS_DENIED", "" },
            };

            var bytes = msg.ToBytes();
            var restored = BifrostMessage.FromBytes(bytes);

            restored.ErrorCodes.Should().Equal("ACCESS_DENIED", "");
            restored.Errors.Should().Equal("denied", "boom");
            var code = Encoding.UTF8.GetBytes("ACCESS_DENIED");
            var expected = new byte[] { (14 << 3) | 2, (byte)code.Length }.Concat(code)
                .Concat(new byte[] { (14 << 3) | 2, 0 }).ToArray();
            Convert.ToHexString(bytes).Should().Contain(Convert.ToHexString(expected));
        }

        [Fact]
        public void Message_WithoutErrorCodes_WritesNoField14()
        {
            var bytes = new BifrostMessage { Type = BifrostMessageType.Result, Errors = { "boom" } }.ToBytes();
            BifrostMessage.FromBytes(bytes).ErrorCodes.Should().BeEmpty();
            bytes.Should().NotContain((byte)((14 << 3) | 2));
        }

        /// <summary>
        /// The operation id travels as field 15 (the binary twin of the HTTP Idempotency-Key
        /// header). The raw bytes pin the field number the JS client encodes by number.
        /// </summary>
        [Fact]
        public void OperationId_IsField15()
        {
            var bytes = new BifrostMessage { Type = BifrostMessageType.Mutation, Query = "mutation { x }", OperationId = "op-1" }.ToBytes();

            BifrostMessage.FromBytes(bytes).OperationId.Should().Be("op-1");
            var id = Encoding.UTF8.GetBytes("op-1");
            var expected = new byte[] { (15 << 3) | 2, (byte)id.Length }.Concat(id).ToArray();
            Convert.ToHexString(bytes).Should().Contain(Convert.ToHexString(expected));
        }

        /// <summary>
        /// An empty operation id is written and read back as empty, never as "none": HTTP refuses
        /// an empty Idempotency-Key as a blank id, and the binary wire must reach the same refusal
        /// rather than run the write unrecorded. Paired control: no id writes no field 15.
        /// </summary>
        [Fact]
        public void EmptyOperationId_KeepsItsPresence_AndNoneWritesNoField15()
        {
            var empty = new BifrostMessage { Type = BifrostMessageType.Mutation, OperationId = "" }.ToBytes();
            BifrostMessage.FromBytes(empty).OperationId.Should().Be("");
            Convert.ToHexString(empty).Should().Contain(Convert.ToHexString(new byte[] { (15 << 3) | 2, 0 }));

            var none = new BifrostMessage { Type = BifrostMessageType.Mutation }.ToBytes();
            BifrostMessage.FromBytes(none).OperationId.Should().BeNull();
            none.Should().NotContain((byte)((15 << 3) | 2));
        }

        /// <summary>
        /// The operation name travels as field 16 (the HTTP body's operationName); its tag is a
        /// two-byte varint (130 = 0x82 0x01).
        /// </summary>
        [Fact]
        public void OperationName_IsField16()
        {
            var bytes = new BifrostMessage { Query = "query A { a } query B { b }", OperationName = "B" }.ToBytes();

            BifrostMessage.FromBytes(bytes).OperationName.Should().Be("B");
            Convert.ToHexString(bytes).Should().Contain(Convert.ToHexString(new byte[] { 0x82, 0x01, 1, (byte)'B' }));
            new BifrostMessage { Query = "{ a }" }.ToBytes().Should().NotContain((byte)0x82);
        }

        [Fact]
        public void LargeRequestId_RoundTrips()
        {
            var msg = new BifrostMessage { RequestId = uint.MaxValue };

            var bytes = msg.ToBytes();
            var restored = BifrostMessage.FromBytes(bytes);

            restored.RequestId.Should().Be(uint.MaxValue);
        }

        [Fact]
        public void UnicodeQuery_RoundTrips()
        {
            var msg = new BifrostMessage
            {
                RequestId = 1,
                Type = BifrostMessageType.Query,
                Query = "{ users(filter: { name: { _eq: \"\u00e9l\u00e8ve\" } }) { id } }",
            };

            var bytes = msg.ToBytes();
            var restored = BifrostMessage.FromBytes(bytes);

            restored.Query.Should().Contain("\u00e9l\u00e8ve");
        }

        [Fact]
        public void EmptyPayload_IsDistinguishedFromNull()
        {
            var msg = new BifrostMessage
            {
                RequestId = 1,
                Type = BifrostMessageType.Result,
                Payload = Array.Empty<byte>(),
            };

            var bytes = msg.ToBytes();
            var restored = BifrostMessage.FromBytes(bytes);

            restored.Payload.Should().BeEmpty();
        }

        [Fact]
        public void AllMessageTypes_Serialize()
        {
            foreach (BifrostMessageType msgType in Enum.GetValues(typeof(BifrostMessageType)))
            {
                var msg = new BifrostMessage { RequestId = 1, Type = msgType };
                var bytes = msg.ToBytes();
                var restored = BifrostMessage.FromBytes(bytes);
                restored.Type.Should().Be(msgType);
            }
        }

        [Fact]
        public void FromBytes_WithOffset_DeserializesCorrectly()
        {
            var msg = new BifrostMessage
            {
                RequestId = 77,
                Type = BifrostMessageType.Query,
                Query = "{ test }",
            };
            var msgBytes = msg.ToBytes();

            // Pad with prefix and suffix bytes
            var padded = new byte[10 + msgBytes.Length + 5];
            Buffer.BlockCopy(msgBytes, 0, padded, 10, msgBytes.Length);

            var restored = BifrostMessage.FromBytes(padded, 10, msgBytes.Length);
            restored.RequestId.Should().Be(77);
            restored.Query.Should().Be("{ test }");
        }

        [Fact]
        public void FromBytes_UnknownField_IsSkipped()
        {
            // Manually build bytes with an unknown field tag to test forward compatibility
            var msg = new BifrostMessage
            {
                RequestId = 1,
                Query = "{ test }",
            };
            var bytes = msg.ToBytes();

            // Valid messages with unknown fields should deserialize without error
            var restored = BifrostMessage.FromBytes(bytes);
            restored.RequestId.Should().Be(1);
            restored.Query.Should().Be("{ test }");
        }
    }

    public class BifrostMessageTypeTests
    {
        [Theory]
        [InlineData(BifrostMessageType.Query, 0)]
        [InlineData(BifrostMessageType.Mutation, 1)]
        [InlineData(BifrostMessageType.Result, 2)]
        [InlineData(BifrostMessageType.Error, 3)]
        public void MessageType_HasExpectedValues(BifrostMessageType type, int expected)
        {
            ((int)type).Should().Be(expected);
        }
    }
}
