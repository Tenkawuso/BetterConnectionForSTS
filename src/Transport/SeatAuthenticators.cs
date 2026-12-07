using System;
using System.Security.Cryptography;
using System.Text;
using BetterConnection.Session;

namespace BetterConnection.Transport
{
    /// <summary>
    /// Verifies seat identity for Steam (platform SteamID64) and ENet/LAN (per-seat cryptographic token).
    /// Raw tokens and IP endpoints are never emitted in diagnostic output.
    /// </summary>
    public sealed class DualTransportSeatVerifier : ISeatCredentialVerifier
    {
        public static (string RawToken, string TokenHash) IssueLanSeatToken()
        {
            byte[] bytes = new byte[32];
            using (var rng = RandomNumberGenerator.Create())
            {
                rng.GetBytes(bytes);
            }

            string rawToken = Convert.ToBase64String(bytes);
            return (rawToken, HashToken(rawToken));
        }

        public static string HashToken(string rawToken)
        {
            if (string.IsNullOrEmpty(rawToken)) return string.Empty;
            using var sha = SHA256.Create();
            byte[] hash = sha.ComputeHash(Encoding.UTF8.GetBytes(rawToken));
            return Convert.ToBase64String(hash);
        }

        public static string RedactEndpoint(string? endpoint)
        {
            return string.IsNullOrWhiteSpace(endpoint) ? "<none>" : "<redacted-endpoint>";
        }

        public bool Verify(
            SeatIdentity registeredSeat,
            TransportKind transport,
            ulong platformUserId,
            string? rawCredential,
            out string failureReason)
        {
            if (registeredSeat.Transport != transport)
            {
                failureReason = $"Transport mismatch: seat bound to {registeredSeat.Transport}, received {transport}.";
                return false;
            }

            if (transport == TransportKind.Steam)
            {
                if (platformUserId == 0 || platformUserId != registeredSeat.PlatformUserId)
                {
                    failureReason = "SteamID64 mismatch against seat owner.";
                    return false;
                }

                failureReason = string.Empty;
                return true;
            }

            if (string.IsNullOrEmpty(registeredSeat.LanTokenHash) || string.IsNullOrEmpty(rawCredential))
            {
                failureReason = "Missing LAN seat credential.";
                return false;
            }

            string candidateHash = HashToken(rawCredential!);
            if (!FixedTimeEquals(candidateHash, registeredSeat.LanTokenHash!))
            {
                failureReason = "Invalid LAN seat credential.";
                return false;
            }

            failureReason = string.Empty;
            return true;
        }

        private static bool FixedTimeEquals(string left, string right)
        {
            byte[] a = Encoding.UTF8.GetBytes(left);
            byte[] b = Encoding.UTF8.GetBytes(right);
            int diff = a.Length ^ b.Length;
            int len = Math.Min(a.Length, b.Length);
            for (int i = 0; i < len; i++)
            {
                diff |= a[i] ^ b[i];
            }
            return diff == 0;
        }
    }
}
