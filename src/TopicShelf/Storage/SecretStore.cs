using System.Security.Cryptography;
using System.Text.Json;

namespace TopicShelf.Storage;

public sealed record Secrets
{
    public int ApiId { get; init; }
    public string ApiHash { get; init; } = "";

    /// <summary>Ключ, которым TDLib шифрует сеанс на диске.</summary>
    public string DatabaseKey { get; init; } = "";

    public bool HasKeys => ApiId != 0 && ApiHash.Length > 0;

    /// <summary>Чтобы ключи не попали в журнал ошибок, если кто-то выведет запись целиком.</summary>
    public override string ToString() => HasKeys ? "Ключи введены" : "Ключей нет";
}

public interface ICipher
{
    byte[] Protect(byte[] data);

    /// <summary>Null, если расшифровать нельзя.</summary>
    byte[]? Unprotect(byte[] data);
}

/// <summary>Шифрование средствами Windows (DPAPI): прочитать запись может только эта учётная запись на этом компьютере.</summary>
public sealed class WindowsCipher : ICipher
{
    private static readonly byte[] Purpose = "TopicShelf"u8.ToArray();

    public byte[] Protect(byte[] data) => ProtectedData.Protect(data, Purpose, DataProtectionScope.CurrentUser);

    public byte[]? Unprotect(byte[] data)
    {
        try
        {
            return ProtectedData.Unprotect(data, Purpose, DataProtectionScope.CurrentUser);
        }
        catch (CryptographicException)
        {
            return null;
        }
    }
}

/// <summary>api_id, api_hash и ключ сеанса.</summary>
public sealed class SecretStore(string path, ICipher cipher)
{
    private readonly Lock gate = new();
    private Secrets? known;

    public Secrets Current
    {
        get
        {
            lock (gate) return known ??= Read();
        }
    }

    public void Update(Func<Secrets, Secrets> change)
    {
        lock (gate)
        {
            var next = change(Current);
            Write(next);
            known = next;
        }
    }

    private Secrets Read()
    {
        var saved = File.Exists(path) ? Open(File.ReadAllBytes(path)) : null;
        if (saved is not null) return saved;
        var fresh = new Secrets { DatabaseKey = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)) };
        // Если запись есть, но не расшифровалась, не затираем её, пока пользователь не введёт ключи заново.
        if (!File.Exists(path)) Write(fresh);
        return fresh;
    }

    private Secrets? Open(byte[] data)
    {
        try
        {
            return cipher.Unprotect(data) is { } plain ? JsonSerializer.Deserialize(plain, StorageJson.Default.Secrets) : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private void Write(Secrets secrets) =>
        SafeFile.Write(path, cipher.Protect(JsonSerializer.SerializeToUtf8Bytes(secrets, StorageJson.Default.Secrets)));
}
