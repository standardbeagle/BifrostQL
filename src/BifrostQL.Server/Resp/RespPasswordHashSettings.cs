using System.Buffers.Binary;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Cryptography.KeyDerivation;

namespace BifrostQL.Server.Resp
{
    /// <summary>
    /// What one verification of a <see cref="Microsoft.AspNetCore.Identity.PasswordHasher{TUser}"/> hash
    /// costs: the PBKDF2 algorithm and iteration count its header names. The header is a marker byte, the
    /// algorithm, the iteration count and the salt length; the salt and the subkey follow.
    /// </summary>
    internal readonly record struct RespPasswordHashSettings(KeyDerivationPrf Algorithm, int Iterations)
    {
        private const byte FormatMarker = 0x01;
        private const int HeaderLength = 13;
        private const int SaltLength = 16;
        private const int SubkeyLength = 32;

        /// <summary>The settings <paramref name="passwordHash"/> was made with, or null when it is not such a hash.</summary>
        public static RespPasswordHashSettings? Of(string passwordHash)
        {
            Span<byte> hash = stackalloc byte[HeaderLength + SaltLength + SubkeyLength];
            if (!Convert.TryFromBase64String(passwordHash, hash, out var length)
                || length != hash.Length
                || hash[0] != FormatMarker
                || BinaryPrimitives.ReadInt32BigEndian(hash[9..]) != SaltLength)
                return null;
            return new RespPasswordHashSettings(
                (KeyDerivationPrf)BinaryPrimitives.ReadInt32BigEndian(hash[1..]),
                BinaryPrimitives.ReadInt32BigEndian(hash[5..]));
        }

        /// <summary>A hash with these settings that no password is known for.</summary>
        public string NewStandIn()
        {
            Span<byte> hash = stackalloc byte[HeaderLength + SaltLength + SubkeyLength];
            hash[0] = FormatMarker;
            BinaryPrimitives.WriteInt32BigEndian(hash[1..], (int)Algorithm);
            BinaryPrimitives.WriteInt32BigEndian(hash[5..], Iterations);
            BinaryPrimitives.WriteInt32BigEndian(hash[9..], SaltLength);
            RandomNumberGenerator.Fill(hash[HeaderLength..]);
            return Convert.ToBase64String(hash);
        }
    }
}
