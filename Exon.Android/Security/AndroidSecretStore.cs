using System;
using System.Text;
using Android.Security.Keystore;
using Exon.Android.Diagnostics;
using Java.Security;
using Javax.Crypto;
using Javax.Crypto.Spec;

namespace Exon.Android.Security;

/// <summary>
/// Encrypts sensitive credentials (such as Navidrome password) with an AES-256-GCM key
/// backed by AndroidKeyStore before persisting them in SQLite.
/// </summary>
internal static class AndroidSecretStore
{
    private const string KeyStoreType = "AndroidKeyStore";
    private const string KeyAlias = "exon_navidrome_creds_v1";
    private const string Prefix = "enc:v1:";
    private const string Transformation = "AES/GCM/NoPadding";
    private const int GcmIvLength = 12;
    private const int GcmTagBits = 128;

    public static bool IsProtected(string? value)
        => !string.IsNullOrEmpty(value) && value.StartsWith(Prefix, StringComparison.Ordinal);

    public static string Protect(string plaintext)
    {
        if (string.IsNullOrEmpty(plaintext))
            return string.Empty;

        try
        {
            IKey key = GetOrCreateKey();
            using Cipher cipher = Cipher.GetInstance(Transformation)!;
            cipher.Init(CipherMode.EncryptMode, key);
            byte[] iv = cipher.GetIV() ?? throw new InvalidOperationException("Missing GCM IV.");
            byte[] encrypted = cipher.DoFinal(Encoding.UTF8.GetBytes(plaintext))!;

            byte[] payload = new byte[iv.Length + encrypted.Length];
            Buffer.BlockCopy(iv, 0, payload, 0, iv.Length);
            Buffer.BlockCopy(encrypted, 0, payload, iv.Length, encrypted.Length);
            return Prefix + Convert.ToBase64String(payload);
        }
        catch (Exception ex)
        {
            ExonLog.Error("Security", "AndroidKeyStore encryption failed.", ex);
            throw new InvalidOperationException("Не удалось защитить пароль в хранилище Android. Настройки не сохранены.", ex);
        }
    }

    public static string Unprotect(string? storedValue)
    {
        if (string.IsNullOrEmpty(storedValue))
            return string.Empty;

        if (!IsProtected(storedValue))
            return storedValue;

        try
        {
            byte[] payload = Convert.FromBase64String(storedValue[Prefix.Length..]);
            if (payload.Length <= GcmIvLength)
                return string.Empty;

            byte[] iv = new byte[GcmIvLength];
            byte[] ciphertext = new byte[payload.Length - GcmIvLength];
            Buffer.BlockCopy(payload, 0, iv, 0, GcmIvLength);
            Buffer.BlockCopy(payload, GcmIvLength, ciphertext, 0, ciphertext.Length);

            IKey key = GetOrCreateKey();
            using Cipher cipher = Cipher.GetInstance(Transformation)!;
            using GCMParameterSpec spec = new(GcmTagBits, iv);
            cipher.Init(CipherMode.DecryptMode, key, spec);
            byte[] plain = cipher.DoFinal(ciphertext)!;
            return Encoding.UTF8.GetString(plain);
        }
        catch (Exception ex)
        {
            ExonLog.Warn("Security", "AndroidKeyStore decryption failed.", ex);
            return string.Empty;
        }
    }

    private static IKey GetOrCreateKey()
    {
        using KeyStore ks = KeyStore.GetInstance(KeyStoreType)!;
        ks.Load(null);
        IKey? existing = ks.GetKey(KeyAlias, null);
        if (existing is not null)
            return existing;

        using KeyGenerator generator = KeyGenerator.GetInstance(KeyProperties.KeyAlgorithmAes, KeyStoreType)!;
        using KeyGenParameterSpec spec = new KeyGenParameterSpec.Builder(
                KeyAlias,
                KeyStorePurpose.Encrypt | KeyStorePurpose.Decrypt)
            .SetBlockModes(KeyProperties.BlockModeGcm)!
            .SetEncryptionPaddings(KeyProperties.EncryptionPaddingNone)!
            .SetKeySize(256)!
            .Build();
        generator.Init(spec);
        return generator.GenerateKey()!;
    }
}
