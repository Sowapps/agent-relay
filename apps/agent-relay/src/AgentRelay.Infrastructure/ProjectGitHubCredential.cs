using System.Security.Cryptography;
using System.Text;
using AgentRelay.Core;

namespace AgentRelay.Infrastructure;

public sealed record ProjectGitHubCredentialOffer(Guid RequestId, string PublicKey, DateTimeOffset ExpiresAt);

internal sealed record ProjectGitHubCredentialRequest(ProjectGitHubCredentialOffer Offer, byte[] PrivateKey);

/// <summary>Protects project credentials before they enter the project connector store.</summary>
public static class ProjectGitHubCredential
{
    public static string Seal(string publicKey, ReadOnlySpan<char> credential)
    {
        if (credential.Length is < 20 or > 446)
            throw new RelayException("github_credential_invalid", "Supply a GitHub credential of 20 to 446 characters.", false);
        foreach (var character in credential)
            if (character is < '!' or > '~')
                throw new RelayException("github_credential_invalid", "Supply a GitHub credential without whitespace.", false);
        var clear = GC.AllocateUninitializedArray<byte>(credential.Length);
        try
        {
            Encoding.ASCII.GetBytes(credential, clear);
            using var key = RSA.Create();
            key.ImportFromPem(publicKey);
            if (key.KeySize != 4096)
                throw new RelayException("github_credential_envelope_invalid", "Use the public key returned by Agent Relay.", false);
            return Convert.ToBase64String(key.Encrypt(clear, RSAEncryptionPadding.OaepSHA256));
        }
        finally { CryptographicOperations.ZeroMemory(clear); }
    }

    internal static ProjectGitHubCredentialRequest Begin(Guid request, DateTimeOffset expires)
    {
        using var key = RSA.Create(4096);
        var privateKey = key.ExportPkcs8PrivateKey();
        try { return new(new(request, key.ExportSubjectPublicKeyInfoPem(), expires), ProtectedSecret.Protect(privateKey)); }
        finally { CryptographicOperations.ZeroMemory(privateKey); }
    }

    internal static byte[] Receive(ProjectGitHubCredentialRequest request, string ciphertext)
    {
        var privateKey = ProtectedSecret.Unprotect(request.PrivateKey);
        try
        {
            using var key = RSA.Create();
            key.ImportPkcs8PrivateKey(privateKey, out _);
            var clear = key.Decrypt(Convert.FromBase64String(ciphertext), RSAEncryptionPadding.OaepSHA256);
            try
            {
                if (clear.Length < 20 || clear.Any(value => value is < 33 or > 126))
                    throw new RelayException("github_credential_invalid", "Supply a sealed GitHub credential without whitespace.", false);
                return ProtectedSecret.Protect(clear);
            }
            finally { CryptographicOperations.ZeroMemory(clear); }
        }
        catch (Exception error) when (error is CryptographicException or FormatException)
        {
            throw new RelayException("github_credential_envelope_invalid", "Seal the credential using the current request public key.", false);
        }
        finally { CryptographicOperations.ZeroMemory(privateKey); }
    }

    internal static HttpClient? Open(byte[]? protectedCredential, Func<string, HttpClient> create)
    {
        if (protectedCredential is null) return null;
        var secret = ProtectedSecret.Unprotect(protectedCredential);
        try { return create(Encoding.ASCII.GetString(secret)); }
        finally { CryptographicOperations.ZeroMemory(secret); }
    }
}
