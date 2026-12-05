using System.IO.Hashing;
using BifrostQL.Server;
using FluentAssertions;
using Xunit;

namespace BifrostQL.Server.Test
{
    /// <summary>
    /// Adversarial and boundary coverage for ChunkReceiver reassembly: oversized
    /// transfers, hostile offsets, degenerate chunk counts, empty fragments, and
    /// empty transfers.
    /// </summary>
    public class ChunkReceiverEdgeTests
    {
        private static BifrostMessage Chunk(
            uint requestId, byte[] data, uint sequence, uint total, ulong offset, ulong totalBytes,
            uint? checksumOverride = null)
        {
            return new BifrostMessage
            {
                RequestId = requestId,
                Type = BifrostMessageType.Chunk,
                Payload = data,
                ChunkSequence = sequence,
                ChunkTotal = total,
                ChunkOffset = offset,
                TotalBytes = totalBytes,
                ChunkChecksum = checksumOverride ?? Crc32.HashToUInt32(data),
            };
        }

        [Fact]
        public void TotalBytesExceedingIntMax_Throws()
        {
            var receiver = new ChunkReceiver();
            var data = new byte[] { 1, 2, 3 };
            // Checksum valid; the oversize guard must fire before any allocation.
            var chunk = Chunk(1, data, 0, 1, 0, (ulong)int.MaxValue + 1);

            var act = () => receiver.AddChunk(chunk);

            act.Should().Throw<InvalidOperationException>().WithMessage("*too large*");
        }

        [Fact]
        public void OutOfBoundsOffset_Throws()
        {
            var receiver = new ChunkReceiver();
            var data = new byte[] { 1, 2, 3, 4, 5 };
            // CRC matches but the offset pushes the copy past the declared buffer length.
            var chunk = Chunk(1, data, 0, 1, offset: 4, totalBytes: 5);

            var act = () => receiver.AddChunk(chunk);

            act.Should().Throw<InvalidOperationException>().WithMessage("*exceeds payload size*");
        }

        [Fact]
        public void OffsetNearUlongMax_Throws_WithoutOverflow()
        {
            // A hostile offset close to ulong.MaxValue must be rejected by the guard.
            // If the guard summed offset+length it would wrap to a small value, slip
            // past the check, and let (int)offset truncate negative — surfacing a raw
            // ArgumentException from Buffer.BlockCopy instead of a clear domain error.
            var receiver = new ChunkReceiver();
            var data = new byte[] { 1, 2, 3 };
            var chunk = Chunk(1, data, 0, 1, offset: ulong.MaxValue - 2, totalBytes: 5);

            var act = () => receiver.AddChunk(chunk);

            act.Should().Throw<InvalidOperationException>().WithMessage("*exceeds payload size*");
        }

        [Fact]
        public void ChunkTotalZero_Throws()
        {
            var receiver = new ChunkReceiver();
            var data = new byte[] { 1 };
            var chunk = Chunk(1, data, 0, total: 0, offset: 0, totalBytes: 1);

            var act = () => receiver.AddChunk(chunk);

            act.Should().Throw<InvalidOperationException>().WithMessage("*exceeds*");
        }

        [Fact]
        public void ZeroLengthMiddleChunk_ReassemblesCorrectly()
        {
            var receiver = new ChunkReceiver();
            // Three chunks where the middle fragment is empty (CRC32 of empty data is 0).
            receiver.AddChunk(Chunk(1, new byte[] { 1, 2, 3 }, 0, 3, 0, 6)).Should().BeNull();
            receiver.AddChunk(Chunk(1, Array.Empty<byte>(), 1, 3, 3, 6)).Should().BeNull();
            var result = receiver.AddChunk(Chunk(1, new byte[] { 4, 5, 6 }, 2, 3, 3, 6));

            result.Should().Equal(1, 2, 3, 4, 5, 6);
        }

        // An empty fragment is legal, but the receiver still keeps one entry for it until the
        // transfer completes. Sixteen sessions of 65535 empty fragments each held about a million
        // entries per connection while AllocatedBytes stayed at 0, so the per-connection cap never
        // saw that memory. Each retained fragment is now charged a fixed bookkeeping cost.
        [Fact]
        public void EmptyFragments_AreChargedToThePerConnectionCap()
        {
            var receiver = new ChunkReceiver(
                ChunkReceiver.DefaultMaxReassemblyBytes, maxPendingReassemblies: 16,
                TimeSpan.FromMinutes(2), maxTotalReassemblyBytes: 64 * 1024);

            var act = () =>
            {
                // Never sends the last fragment, so the session stays pending throughout.
                for (uint seq = 0; seq < ChunkReceiver.MaxChunkCount - 1; seq++)
                    receiver.AddChunk(Chunk(1, Array.Empty<byte>(), seq, ChunkReceiver.MaxChunkCount, 0, 1));
            };

            act.Should().Throw<InvalidOperationException>().WithMessage("*per-connection limit*");
            receiver.AllocatedBytes.Should().BeGreaterThan(0).And.BeLessThanOrEqualTo(64 * 1024);
        }

        [Fact]
        public void FragmentBookkeeping_IsReleasedOnAssembly_LeavingOnlyThePayloadCharged()
        {
            var receiver = new ChunkReceiver();
            receiver.AddChunk(Chunk(1, new byte[] { 1, 2, 3 }, 0, 3, 0, 6));
            receiver.AddChunk(Chunk(1, Array.Empty<byte>(), 1, 3, 3, 6));
            receiver.AllocatedBytes.Should().BeGreaterThan(3, "two retained fragments carry bookkeeping");

            var result = receiver.AddChunk(Chunk(1, new byte[] { 4, 5, 6 }, 2, 3, 3, 6));

            result.Should().Equal(1, 2, 3, 4, 5, 6);
            receiver.AllocatedBytes.Should().Be(6, "the assembled payload stays charged until released");
            receiver.ReleaseAssembled(result!.Length);
            receiver.AllocatedBytes.Should().Be(0);
        }

        [Fact]
        public void EmptyTransfer_ReturnsEmptyPayload()
        {
            var receiver = new ChunkReceiver();
            var chunk = Chunk(1, Array.Empty<byte>(), 0, 1, 0, 0);

            var result = receiver.AddChunk(chunk);

            result.Should().NotBeNull();
            result.Should().BeEmpty();
            receiver.PendingCount.Should().Be(0);
        }

        [Fact]
        public void TotalBytesExceedingConfiguredCap_ThrowsBeforeAllocation()
        {
            var receiver = new ChunkReceiver();
            var data = new byte[] { 1, 2, 3 };
            // Just over the 64 MB default cap: must be rejected up front, not allocated.
            var chunk = Chunk(1, data, 0, 1, 0, (ulong)ChunkReceiver.DefaultMaxReassemblyBytes + 1);

            var act = () => receiver.AddChunk(chunk);

            act.Should().Throw<InvalidOperationException>().WithMessage("*too large*");
            receiver.PendingCount.Should().Be(0);
        }

        [Fact]
        public void HugeChunkTotal_ThrowsInsteadOfAllocatingTrackingArray()
        {
            var receiver = new ChunkReceiver();
            var data = new byte[] { 1 };
            // A hostile ChunkTotal near uint.MaxValue would previously allocate a ~4 GB
            // bool[] from a single frame; it must be rejected before any allocation.
            var chunk = Chunk(1, data, 0, total: uint.MaxValue, offset: 0, totalBytes: 1);

            var act = () => receiver.AddChunk(chunk);

            act.Should().Throw<InvalidOperationException>().WithMessage("*chunk*limit*");
            receiver.PendingCount.Should().Be(0);
        }

        [Fact]
        public void ChunkTotalJustAboveCap_Throws_AtCapSucceeds()
        {
            var receiver = new ChunkReceiver();
            var overCap = Chunk(1, new byte[] { 1 }, 0, total: (uint)ChunkReceiver.MaxChunkCount + 1, offset: 0, totalBytes: 1);
            var act = () => receiver.AddChunk(overCap);
            act.Should().Throw<InvalidOperationException>();

            var atCap = Chunk(2, new byte[] { 1 }, 0, total: ChunkReceiver.MaxChunkCount, offset: 0, totalBytes: 1);
            receiver.AddChunk(atCap).Should().BeNull("only 1 of 65536 chunks arrived");
            receiver.PendingCount.Should().Be(1);
        }

        [Fact]
        public void PendingReassemblyLimit_RejectsNewTransfersWhenFull()
        {
            var receiver = new ChunkReceiver(
                maxReassemblyBytes: 1024, maxPendingReassemblies: 2, reassemblyTtl: TimeSpan.FromMinutes(5));

            // Two incomplete transfers occupy the pending table.
            receiver.AddChunk(Chunk(1, new byte[] { 1 }, 0, 2, 0, 2)).Should().BeNull();
            receiver.AddChunk(Chunk(2, new byte[] { 1 }, 0, 2, 0, 2)).Should().BeNull();

            var act = () => receiver.AddChunk(Chunk(3, new byte[] { 1 }, 0, 2, 0, 2));

            act.Should().Throw<InvalidOperationException>().WithMessage("*pending*");
            // Existing transfers keep working: completing transfer 1 still succeeds.
            receiver.AddChunk(Chunk(1, new byte[] { 2 }, 1, 2, 1, 2)).Should().Equal(1, 2);
        }

        [Fact]
        public void RefusedFirstChunk_DoesNotTakeAPendingSlot()
        {
            // The session used to enter the pending table before its first chunk was checked,
            // so a refused first chunk left an empty session holding a slot until the TTL.
            // Two refused first chunks filled a two-slot table and the next real upload was
            // refused as "too many pending".
            var receiver = new ChunkReceiver(
                maxReassemblyBytes: 1024, maxPendingReassemblies: 2, reassemblyTtl: TimeSpan.FromMinutes(5));

            var sequencePastTotal = () => receiver.AddChunk(Chunk(1, new byte[] { 1 }, 5, 2, 0, 2));
            var offsetPastDeclared = () => receiver.AddChunk(Chunk(2, new byte[] { 1 }, 0, 2, 9, 2));
            sequencePastTotal.Should().Throw<InvalidOperationException>().WithMessage("*exceeds total*");
            offsetPastDeclared.Should().Throw<InvalidOperationException>().WithMessage("*exceeds payload size*");

            receiver.PendingCount.Should().Be(0, "a refused first chunk opens no session");
            receiver.AddChunk(Chunk(3, new byte[] { 1 }, 0, 2, 0, 2)).Should().BeNull(
                "a real upload still gets a slot");
            receiver.PendingCount.Should().Be(1);
        }

        [Fact]
        public void AggregateInFlightBytes_OverConfiguredTotal_IsRejected()
        {
            // Finding 8: many concurrent sessions must not sum past the aggregate cap even
            // when each individual session is under the per-session limit. Per-session cap
            // 1000, up to 8 sessions, but aggregate capped at 1500 bytes total.
            var receiver = new ChunkReceiver(
                maxReassemblyBytes: 1000,
                maxPendingReassemblies: 8,
                reassemblyTtl: TimeSpan.FromMinutes(5),
                maxTotalReassemblyBytes: 1500);

            // Two sessions each delivering 800 bytes: the first is held (800 <= 1500), the second
            // would push the held bytes to 1600 > 1500 and is refused before it is retained.
            receiver.AddChunk(Chunk(1, new byte[800], 0, 2, 0, 900)).Should().BeNull();
            var act = () => receiver.AddChunk(Chunk(2, new byte[800], 0, 2, 0, 900));

            act.Should().Throw<InvalidOperationException>().WithMessage("*Aggregate*");
            receiver.AllocatedBytes.Should().Be(800 + ChunkReceiver.FragmentOverheadBytes, "the refused chunk is not retained");
        }

        [Fact]
        public void AggregateCap_CountsReceivedBytes_NotDeclaredTotals()
        {
            // The aggregate used to admit sessions by their DECLARED totals, so two one-byte
            // frames declaring 800 bytes each used up the 1500-byte budget and every later
            // chunked upload on the connection was refused, though only 2 bytes were held.
            var receiver = new ChunkReceiver(
                maxReassemblyBytes: 1000,
                maxPendingReassemblies: 8,
                reassemblyTtl: TimeSpan.FromMinutes(5),
                maxTotalReassemblyBytes: 1500);

            receiver.AddChunk(Chunk(1, new byte[] { 1 }, 0, 2, 0, 800)).Should().BeNull();
            receiver.AddChunk(Chunk(2, new byte[] { 1 }, 0, 2, 0, 800)).Should().BeNull();
            receiver.AddChunk(Chunk(3, new byte[] { 1, 2 }, 0, 1, 0, 2)).Should().Equal(1, 2);
        }

        [Fact]
        public void AssembledPayload_StaysCharged_UntilReleased()
        {
            // The assembled payload used to leave the aggregate the moment AddChunk returned it,
            // though the server holds the request it carries until the request ends. Sixteen
            // 64 MiB requests in flight then held about 1 GiB under a 128 MiB cap.
            var receiver = new ChunkReceiver(
                maxReassemblyBytes: 1000,
                maxPendingReassemblies: 8,
                reassemblyTtl: TimeSpan.FromMinutes(5),
                maxTotalReassemblyBytes: 1500);

            receiver.AddChunk(Chunk(1, new byte[500], 0, 2, 0, 1000)).Should().BeNull();
            var assembled = receiver.AddChunk(Chunk(1, new byte[500], 1, 2, 500, 1000));
            assembled.Should().HaveCount(1000);
            receiver.AllocatedBytes.Should().Be(1000, "the assembled payload is still held by its caller");

            var overCap = () => receiver.AddChunk(Chunk(2, new byte[600], 0, 2, 0, 900));
            overCap.Should().Throw<InvalidOperationException>().WithMessage("*Aggregate*");

            receiver.ReleaseAssembled(assembled!.Length);
            receiver.AllocatedBytes.Should().Be(0);
            receiver.AddChunk(Chunk(2, new byte[600], 0, 2, 0, 900)).Should().BeNull(
                "control: once released, the same chunk fits");
        }

        [Fact]
        public void StalePendingReassembly_IsEvicted_MakingRoomForNewTransfers()
        {
            var receiver = new ChunkReceiver(
                maxReassemblyBytes: 1024, maxPendingReassemblies: 1, reassemblyTtl: TimeSpan.FromMilliseconds(50));

            receiver.AddChunk(Chunk(1, new byte[] { 1 }, 0, 2, 0, 2)).Should().BeNull();
            receiver.PendingCount.Should().Be(1);

            Thread.Sleep(100); // let the abandoned transfer go stale

            // A new transfer evicts the stale one instead of being rejected.
            receiver.AddChunk(Chunk(2, new byte[] { 1 }, 0, 2, 0, 2)).Should().BeNull();
            receiver.PendingCount.Should().Be(1);
        }

        [Fact]
        public void ReceiverConstructor_RejectsNonPositiveLimits()
        {
            ((Action)(() => new ChunkReceiver(0, 1, TimeSpan.FromSeconds(1))))
                .Should().Throw<ArgumentOutOfRangeException>();
            ((Action)(() => new ChunkReceiver(1024, 0, TimeSpan.FromSeconds(1))))
                .Should().Throw<ArgumentOutOfRangeException>();
            ((Action)(() => new ChunkReceiver(1024, 1, TimeSpan.Zero)))
                .Should().Throw<ArgumentOutOfRangeException>();
        }

        [Fact]
        public void PartialTransfer_DeclaringHugeTotal_AllocatesOnlyWhatArrived()
        {
            // H8(b): the reassembly buffer was sized from the CLIENT-DECLARED TotalBytes on
            // the first chunk, so two 20-byte frames pinned 64 MB of server memory for the
            // whole reassembly TTL. Memory must grow from bytes actually RECEIVED.
            var receiver = new ChunkReceiver();
            var data = new byte[20];
            const ulong declared = 64UL * 1024 * 1024;

            receiver.AddChunk(Chunk(1, data, 0, total: 4, offset: 0, totalBytes: declared)).Should().BeNull();
            receiver.AddChunk(Chunk(1, data, 1, total: 4, offset: 20, totalBytes: declared)).Should().BeNull();

            receiver.AllocatedBytes.Should().BeLessThan(1024 * 1024,
                "40 bytes arrived; a 64 MB declaration is a promise, not an allocation");
        }

        [Fact]
        public void TransferDeliveringFewerBytesThanDeclared_IsRejected()
        {
            // The completion counterpart: a client that declares 64 MB, sends all its
            // declared chunks, and delivers 40 bytes must be refused rather than have the
            // server materialize the declared size at assembly time.
            var receiver = new ChunkReceiver();
            var data = new byte[20];
            const ulong declared = 64UL * 1024 * 1024;

            receiver.AddChunk(Chunk(1, data, 0, total: 2, offset: 0, totalBytes: declared)).Should().BeNull();
            var act = () => receiver.AddChunk(Chunk(1, data, 1, total: 2, offset: 20, totalBytes: declared));

            act.Should().Throw<InvalidOperationException>().WithMessage("*declared*");
            receiver.AllocatedBytes.Should().BeLessThan(1024 * 1024);
        }

        [Fact]
        public void AssembledBufferLength_MatchesDeclaredTotalBytes()
        {
            var receiver = new ChunkReceiver();
            receiver.AddChunk(Chunk(1, new byte[] { 1, 2 }, 0, 2, 0, 5));
            var result = receiver.AddChunk(Chunk(1, new byte[] { 3, 4, 5 }, 1, 2, 2, 5));

            result.Should().NotBeNull();
            result!.Length.Should().Be(5);
        }
    }
}
