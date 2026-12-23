using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;

namespace Gheychi.Core.Backup;

public enum BackupError
{
    NotABackup,
    NewerVersion,
    WrongPassword,
    Damaged
}

public sealed class BackupException(BackupError error, Exception? inner = null) : Exception($"Backup: {error}", inner)
{
    public BackupError Error { get; } = error;
}

/// <summary>
/// The backup file: "GHEYCHI", a format version, whether it is encrypted, then the data as gzipped JSON. With a password
/// the data is AES-256-GCM encrypted under a PBKDF2 key, and its salt, nonce and tag come before it.
/// </summary>
public static class BackupFile
{
    public const int HeaderSize = 9;

    private const byte Version = 1;
    private const int SaltSize = 16;
    private const int NonceSize = 12;
    private const int TagSize = 16;
    private const int KeySize = 32;
    // Part of the format: another count needs another version.
    private const int Iterations = 600_000;

    private static ReadOnlySpan<byte> Magic => "GHEYCHI"u8;

    /// <summary>Without a password the file is readable by anyone who has it.</summary>
    public static void Write(Stream output, BackupData data, string? password)
    {
        using var packed = new MemoryStream();
        using (var gzip = new GZipStream(packed, CompressionLevel.Optimal, leaveOpen: true))
            JsonSerializer.Serialize(gzip, data, BackupJsonContext.Compact.BackupData);
        var plain = packed.GetBuffer().AsSpan(0, (int)packed.Length);

        var encrypt = !string.IsNullOrEmpty(password);
        byte[] header = [.. Magic, Version, encrypt ? (byte)1 : (byte)0];
        output.Write(header);
        if (!encrypt)
        {
            output.Write(plain);
            return;
        }

        var salt = RandomNumberGenerator.GetBytes(SaltSize);
        var nonce = RandomNumberGenerator.GetBytes(NonceSize);
        var tag = new byte[TagSize];
        var cipher = new byte[plain.Length];
        using (var aes = new AesGcm(DeriveKey(password!, salt), TagSize))
            aes.Encrypt(nonce, plain, cipher, tag, header);

        output.Write(salt);
        output.Write(nonce);
        output.Write(tag);
        output.Write(cipher);
    }

    /// <summary>Needs only the first <see cref="HeaderSize"/> bytes. Throws when the file is not a backup this version can read.</summary>
    public static bool IsEncrypted(ReadOnlySpan<byte> file)
    {
        if (file.Length < HeaderSize || !file.StartsWith(Magic))
            throw new BackupException(BackupError.NotABackup);
        if (file[Magic.Length] > Version)
            throw new BackupException(BackupError.NewerVersion);

        return file[Magic.Length + 1] != 0;
    }

    public static BackupData Read(byte[] file, string? password)
    {
        var plain = IsEncrypted(file) ? Decrypt(file, password) : file.AsMemory(HeaderSize).ToArray();
        try
        {
            using var gzip = new GZipStream(new MemoryStream(plain), CompressionMode.Decompress);
            return JsonSerializer.Deserialize(gzip, BackupJsonContext.Compact.BackupData)
                ?? throw new BackupException(BackupError.Damaged);
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException)
        {
            throw new BackupException(BackupError.Damaged, ex);
        }
    }

    private static byte[] Decrypt(byte[] file, string? password)
    {
        var rest = file.AsSpan(HeaderSize);
        if (rest.Length < SaltSize + NonceSize + TagSize)
            throw new BackupException(BackupError.Damaged);
        if (string.IsNullOrEmpty(password))
            throw new BackupException(BackupError.WrongPassword);

        var salt = rest[..SaltSize];
        var nonce = rest.Slice(SaltSize, NonceSize);
        var tag = rest.Slice(SaltSize + NonceSize, TagSize);
        var cipher = rest[(SaltSize + NonceSize + TagSize)..];
        var plain = new byte[cipher.Length];
        try
        {
            using var aes = new AesGcm(DeriveKey(password, salt), TagSize);
            aes.Decrypt(nonce, cipher, tag, plain, file.AsSpan(0, HeaderSize));
            return plain;
        }
        catch (AuthenticationTagMismatchException ex)
        {
            // A changed file looks exactly like a wrong password here.
            throw new BackupException(BackupError.WrongPassword, ex);
        }
    }

    private static byte[] DeriveKey(string password, ReadOnlySpan<byte> salt) =>
        Rfc2898DeriveBytes.Pbkdf2(password, salt, Iterations, HashAlgorithmName.SHA256, KeySize);
}
