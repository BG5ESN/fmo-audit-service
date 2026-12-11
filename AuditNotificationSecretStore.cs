using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;

namespace EmqxMonitor;

internal sealed class AuditNotificationSecretStore(string path)
{
    private const int KeySize = 32;
    private const int NonceSize = 12;
    private const int TagSize = 16;
    private const UnixFileMode KeyPermissions = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    internal string Protect(string value, string purpose)
    {
        var key = ReadOrCreateKey();
        var plaintext = Encoding.UTF8.GetBytes(value);
        try
        {
            var payload = new byte[NonceSize + TagSize + plaintext.Length];
            var nonce = payload.AsSpan(0, NonceSize);
            RandomNumberGenerator.Fill(nonce);
            using var aes = new AesGcm(key, TagSize);
            aes.Encrypt(nonce, plaintext, payload.AsSpan(NonceSize + TagSize),
                payload.AsSpan(NonceSize, TagSize), AssociatedData(purpose));
            return Convert.ToBase64String(payload);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    internal string Unprotect(string value, string purpose)
    {
        var payload = Convert.FromBase64String(value);
        if (payload.Length <= NonceSize + TagSize) throw new CryptographicException();
        var key = ReadKey();
        var plaintext = new byte[payload.Length - NonceSize - TagSize];
        try
        {
            using var aes = new AesGcm(key, TagSize);
            aes.Decrypt(payload.AsSpan(0, NonceSize), payload.AsSpan(NonceSize + TagSize),
                payload.AsSpan(NonceSize, TagSize), plaintext, AssociatedData(purpose));
            return Encoding.UTF8.GetString(plaintext);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    private static byte[] AssociatedData(string purpose) => Encoding.UTF8.GetBytes("FAS audit notifications v1/" + purpose);

    private byte[] ReadKey()
    {
        if ((File.GetAttributes(path) & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
            throw new IOException();
        if (OperatingSystem.IsWindows())
        {
            using var identity = WindowsIdentity.GetCurrent();
            var account = identity.User;
            var acl = new FileInfo(path).GetAccessControl(AccessControlSections.Access | AccessControlSections.Owner);
            if (account == null || !account.Equals(acl.GetOwner(typeof(SecurityIdentifier))))
                throw new UnauthorizedAccessException();
            foreach (FileSystemAccessRule rule in acl.GetAccessRules(true, true, typeof(SecurityIdentifier)))
            {
                if (rule.AccessControlType == AccessControlType.Allow && !account.Equals(rule.IdentityReference))
                    throw new UnauthorizedAccessException();
            }
        }
        else if ((File.GetUnixFileMode(path) & ~KeyPermissions) != 0)
        {
            throw new UnauthorizedAccessException();
        }

        using var stream = File.OpenRead(path);
        if (stream.Length != KeySize) throw new IOException();
        var key = new byte[KeySize];
        try
        {
            stream.ReadExactly(key);
            return key;
        }
        catch
        {
            CryptographicOperations.ZeroMemory(key);
            throw;
        }
    }

    private byte[] ReadOrCreateKey()
    {
        try { return ReadKey(); }
        catch (FileNotFoundException) { }

        // Publish only after the complete key has been written with restrictive permissions.
        var temporaryPath = path + "." + Guid.NewGuid().ToString("N");
        var key = RandomNumberGenerator.GetBytes(KeySize);
        try
        {
            using (var stream = CreatePrivateFile(temporaryPath))
            {
                stream.Write(key);
                stream.Flush(flushToDisk: true);
            }
            try { File.Move(temporaryPath, path, overwrite: false); }
            catch (IOException) when (File.Exists(path)) { return ReadKey(); }
            return ReadKey();
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            File.Delete(temporaryPath);
        }
    }

    private static FileStream CreatePrivateFile(string temporaryPath)
    {
        if (OperatingSystem.IsWindows())
        {
            using var identity = WindowsIdentity.GetCurrent();
            var account = identity.User ?? throw new UnauthorizedAccessException();
            var security = new FileSecurity();
            security.SetOwner(account);
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            security.AddAccessRule(new FileSystemAccessRule(account, FileSystemRights.FullControl, AccessControlType.Allow));
            return new FileInfo(temporaryPath).Create(FileMode.CreateNew, FileSystemRights.FullControl,
                FileShare.None, 4096, FileOptions.None, security);
        }

        return new FileStream(temporaryPath, new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            UnixCreateMode = KeyPermissions,
        });
    }
}
