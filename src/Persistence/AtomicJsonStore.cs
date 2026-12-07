using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace BetterConnection.Persistence
{
    public sealed class IntegrityEnvelope<T>
    {
        public int SchemaVersion { get; set; }
        public string Sha256 { get; set; } = string.Empty;
        public string PayloadJson { get; set; } = string.Empty;
    }

    public sealed class LoadEnvelopeResult<T>
    {
        public LoadEnvelopeResult(bool success, bool usedBackup, T? value, string error)
        {
            Success = success;
            UsedBackup = usedBackup;
            Value = value;
            Error = error;
        }

        public bool Success { get; }
        public bool UsedBackup { get; }
        public T? Value { get; }
        public string Error { get; }
    }

    /// <summary>
    /// Atomic temp-file + disk-flush + checksum-verified JSON store preserving a .bak fallback.
    /// </summary>
    public static class AtomicJsonStore
    {
        private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions
        {
            WriteIndented = true
        };

        public static void Save<T>(string targetPath, int schemaVersion, T payload)
        {
            if (string.IsNullOrWhiteSpace(targetPath)) throw new ArgumentException("Path required.", nameof(targetPath));

            string? dir = Path.GetDirectoryName(targetPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            string payloadJson = JsonSerializer.Serialize(payload, JsonOptions);
            var envelope = new IntegrityEnvelope<T>
            {
                SchemaVersion = schemaVersion,
                Sha256 = ComputeSha256(payloadJson),
                PayloadJson = payloadJson
            };

            string envelopeJson = JsonSerializer.Serialize(envelope, JsonOptions);
            string tempPath = targetPath + ".tmp";
            string backupPath = targetPath + ".bak";

            using (var fs = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
            using (var writer = new StreamWriter(fs, new UTF8Encoding(false)))
            {
                writer.Write(envelopeJson);
                writer.Flush();
                fs.Flush(flushToDisk: true);
            }

            if (File.Exists(targetPath))
            {
                if (TryReadValidated<T>(targetPath, schemaVersion, out _, out _))
                {
                    File.Copy(targetPath, backupPath, overwrite: true);
                }
                File.Move(tempPath, targetPath, overwrite: true);
            }
            else
            {
                File.Move(tempPath, targetPath);
            }
        }

        public static LoadEnvelopeResult<T> Load<T>(string targetPath, int expectedSchemaVersion) =>
            Load<T>(targetPath, expectedSchemaVersion, allowBackup: true);

        public static LoadEnvelopeResult<T> Load<T>(string targetPath, int expectedSchemaVersion, bool allowBackup)
        {
            if (TryReadValidated<T>(targetPath, expectedSchemaVersion, out var primaryValue, out string primaryError))
                return new LoadEnvelopeResult<T>(true, false, primaryValue, string.Empty);
            if (!allowBackup)
                return new LoadEnvelopeResult<T>(false, false, default, primaryError);

            string backupPath = targetPath + ".bak";
            if (TryReadValidated<T>(backupPath, expectedSchemaVersion, out var backupValue, out string backupError))
                return new LoadEnvelopeResult<T>(true, true, backupValue, $"Primary failed ({primaryError}); fell back to backup.");

            return new LoadEnvelopeResult<T>(false, false, default, $"Primary: {primaryError}; Backup: {backupError}");
        }

        private static bool TryReadValidated<T>(string path, int expectedSchemaVersion, out T? value, out string error)
        {
            value = default;
            if (!File.Exists(path))
            {
                error = "File missing";
                return false;
            }

            try
            {
                string raw = File.ReadAllText(path, Encoding.UTF8);
                var envelope = JsonSerializer.Deserialize<IntegrityEnvelope<T>>(raw, JsonOptions);
                if (envelope == null)
                {
                    error = "Null envelope";
                    return false;
                }

                if (envelope.SchemaVersion != expectedSchemaVersion)
                {
                    error = $"Schema mismatch (got {envelope.SchemaVersion}, expected {expectedSchemaVersion})";
                    return false;
                }

                string actualHash = ComputeSha256(envelope.PayloadJson);
                if (!string.Equals(actualHash, envelope.Sha256, StringComparison.OrdinalIgnoreCase))
                {
                    error = "Checksum mismatch";
                    return false;
                }

                value = JsonSerializer.Deserialize<T>(envelope.PayloadJson, JsonOptions);
                if (value == null)
                {
                    error = "Null payload";
                    return false;
                }

                error = string.Empty;
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
        }

        private static string ComputeSha256(string content)
        {
            using var sha = SHA256.Create();
            byte[] bytes = sha.ComputeHash(Encoding.UTF8.GetBytes(content ?? string.Empty));
            return Convert.ToHexString(bytes);
        }
    }
}
