using System.Security.Cryptography;
using Microsoft.Win32;

namespace SiteWindows.App.Services;

/// <summary>Remote access PIN: PBKDF2-SHA256 only. Never store or log plaintext.</summary>
public static class RemoteAccessCredential
{
    private const int SaltSize = 32;
    private const int HashSize = 32;
    private const int Iterations = 210000;
    private const string SaltName = "RemotePinSalt";
    private const string HashName = "RemotePinHash";
    private const string IterationsName = "RemotePinIterations";

    public static bool HasPin
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(AppSettingsService.AppKeyPath, writable: false);
            return key?.GetValue(HashName) is string hash && !string.IsNullOrEmpty(hash)
                && key.GetValue(SaltName) is string salt && !string.IsNullOrEmpty(salt);
        }
    }

    public static void SetPin(string pin)
    {
        if (pin is null || pin.Length < 6)
            throw new ArgumentException("length must be at least 6.", nameof(pin));

        var salt = RandomNumberGenerator.GetBytes(SaltSize);
        var hash = Rfc2898DeriveBytes.Pbkdf2(pin, salt, Iterations, HashAlgorithmName.SHA256, HashSize);
        using var key = Registry.CurrentUser.CreateSubKey(AppSettingsService.AppKeyPath, writable: true);
        key.SetValue(SaltName, Convert.ToBase64String(salt), RegistryValueKind.String);
        key.SetValue(HashName, Convert.ToBase64String(hash), RegistryValueKind.String);
        key.SetValue(IterationsName, Iterations, RegistryValueKind.DWord);
    }

    public static bool Verify(string pin)
    {
        if (!HasPin) return false;
        if (pin is null) return false;
        using var key = Registry.CurrentUser.OpenSubKey(AppSettingsService.AppKeyPath, writable: false);
        if (key is null) return false;
        if (key.GetValue(SaltName) is not string saltB64 || key.GetValue(HashName) is not string hashB64)
            return false;
        byte[] salt;
        byte[] expected;
        try
        {
            salt = Convert.FromBase64String(saltB64);
            expected = Convert.FromBase64String(hashB64);
        }
        catch (FormatException)
        {
            return false;
        }

        var iterations = Iterations;
        var storedIterations = key.GetValue(IterationsName);
        if (storedIterations is int i && i > 0) iterations = i;
        else if (storedIterations is not null &&
                 int.TryParse(Convert.ToString(storedIterations), out var parsed) && parsed > 0)
            iterations = parsed;

        var actual = Rfc2898DeriveBytes.Pbkdf2(pin, salt, iterations, HashAlgorithmName.SHA256, expected.Length);
        return CryptographicOperations.FixedTimeEquals(actual, expected);
    }

    public static void ClearPin()
    {
        using var key = Registry.CurrentUser.OpenSubKey(AppSettingsService.AppKeyPath, writable: true);
        if (key is null) return;
        key.DeleteValue(SaltName, throwOnMissingValue: false);
        key.DeleteValue(HashName, throwOnMissingValue: false);
        key.DeleteValue(IterationsName, throwOnMissingValue: false);
    }
}
