using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using AgentRelay.Core;

namespace AgentRelay.Infrastructure;

public sealed record ConnectionBinding(Guid Id, Guid EndpointId, Guid[] ProjectIds, string Digest, bool Administrator = false, bool Revoked = false);
public sealed record AuthenticatedConnection(CallerIdentity Caller, bool Administrator, Guid ConnectionId = default);

public sealed class ConnectionStore(string dataDirectory)
{
    private readonly string directory = Path.Combine(dataDirectory, "connections");
    private readonly RelayDatabase database = new(dataDirectory);
    private SqliteDocuments<ConnectionBinding> Bindings => new(database, "connections");
    private static readonly Guid AdministratorId = Guid.Parse("28c10e25-b802-42da-92f5-98723e6b54ae");

    public void EnsureAdministrator()
    {
        if (!File.Exists(Path.Combine(directory, AdministratorId.ToString("N") + ".bin")))
            CreateAsync(AdministratorId, Guid.Empty, [], administrator: true, CancellationToken.None).GetAwaiter().GetResult();
    }

    public async Task<ConnectionBinding> CreateAsync(Guid id, Guid endpointId, Guid[] projects, bool administrator, CancellationToken token)
    {
        if (id == Guid.Empty || (!administrator && (endpointId == Guid.Empty || projects.Length == 0))) throw new RelayException("invalid_configuration", "A scoped connection needs a participant and projects.");
        if (await Bindings.FindAsync(id, token) is not null) throw new RelayException("id_conflict", "Connection already exists; use explicit rotation/revocation.");
        Directory.CreateDirectory(directory);
        var secret = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        var binding = new ConnectionBinding(id, endpointId, projects.Distinct().ToArray(), Hash(secret), administrator);
        var file = Path.Combine(directory, id.ToString("N") + ".bin");
        // A crash may leave an unbound protected file; it never grants access on its own.
        await File.WriteAllBytesAsync(file, ProtectedSecret.Protect(Encoding.UTF8.GetBytes(secret)), token);
        await Bindings.SaveAsync(id, binding, token); return binding;
    }

    public string Secret(Guid? connectionId) => ReadSecret(dataDirectory, connectionId);

    internal async Task DemandParticipantBindingAsync(Guid id, Guid endpointId, Guid projectId, CancellationToken token)
    {
        var binding = await Bindings.FindAsync(id, token);
        if (binding is not { Administrator: false, Revoked: false } || binding.EndpointId != endpointId ||
            binding.ProjectIds.Length != 1 || binding.ProjectIds[0] != projectId)
            throw new RelayException("authentication_required", "Native participant MCP requires an active connection for this exact participant and project.", false);
    }
    public static string ReadSecret(string dataDirectory, Guid? connectionId)
    {
        RuntimePaths.DemandActive(dataDirectory);
        var id = connectionId ?? AdministratorId;
        var path = Path.Combine(dataDirectory, "connections", id.ToString("N") + ".bin");
        if (!File.Exists(path)) throw new RelayException("authentication_required", "This MCP connection has no scoped credential. Configure its endpoint/project binding.");
        try { return Encoding.UTF8.GetString(ProtectedSecret.Unprotect(File.ReadAllBytes(path))); }
        catch (Win32Exception) { throw new RelayException("credential_unavailable", "This Windows account cannot read the configured protected credential. Repair that explicit binding with authorization; no new principal was selected.", false); }
    }

    public async Task<AuthenticatedConnection> AuthenticateAsync(string? secret, CancellationToken token)
    {
        if (string.IsNullOrEmpty(secret) || secret.Length != 64) throw new RelayException("authentication_required", "A scoped connection credential is required.");
        var digest = Encoding.ASCII.GetBytes(Hash(secret));
        foreach (var binding in await Bindings.ListAsync(token))
            if (Matches(binding, digest))
            {
                var projects = binding.Administrator ? binding.ProjectIds : await ProjectOnboarding.ProjectsAsync(database, binding, token);
                return new(new(binding.EndpointId, projects), binding.Administrator, binding.Id);
            }
        throw new RelayException("authentication_required", "The connection credential is invalid or revoked.");
    }

    internal Task<ConnectionBinding?> FindBindingAsync(Guid id, CancellationToken token) => Bindings.FindAsync(id, token);

    internal static async Task DemandStartupAsync(string data, Guid id, string secret, CancellationToken token)
    {
        var records = new SqliteDocuments<ConnectionBinding>(new RelayDatabase(data, readOnly: true), "connections");
        var binding = await records.FindAsync(id, token);
        if (secret.Length != 64 || binding is not { Administrator: false } || !Matches(binding, Encoding.ASCII.GetBytes(Hash(secret))))
            throw new RelayException("authentication_required", "An active participant credential is required to start the relay.", false);
    }

    private static bool Matches(ConnectionBinding binding, byte[] digest) =>
        !binding.Revoked && CryptographicOperations.FixedTimeEquals(digest, Encoding.ASCII.GetBytes(binding.Digest));

    public async Task RevokeAsync(Guid id, CancellationToken token)
    {
        var binding = await Bindings.FindAsync(id, token) ?? throw new RelayException("not_found", "Unknown connection.");
        if (binding.Administrator) throw new RelayException("capability_denied", "Administrative connection requires a separate maintenance rotation.");
        await Bindings.SaveAsync(id, binding with { Revoked = true }, token);
    }
    private static string Hash(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
}

public static class ProtectedSecret
{
    [StructLayout(LayoutKind.Sequential)]
    private struct Blob { public int Length; public IntPtr Data; }
    [DllImport("crypt32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptProtectData(ref Blob input, string? description, IntPtr entropy, IntPtr reserved, IntPtr prompt, uint flags, out Blob output);
    [DllImport("crypt32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUnprotectData(ref Blob input, IntPtr description, IntPtr entropy, IntPtr reserved, IntPtr prompt, uint flags, out Blob output);
    [DllImport("kernel32.dll")] private static extern IntPtr LocalFree(IntPtr memory);
    public static byte[] Protect(byte[] value) => Transform(value, true);
    public static byte[] Unprotect(byte[] value) => Transform(value, false);
    private static byte[] Transform(byte[] value, bool protect)
    {
        var input = new Blob { Length = value.Length, Data = Marshal.AllocHGlobal(value.Length) }; Blob output = default;
        try
        {
            Marshal.Copy(value, 0, input.Data, value.Length);
            var success = protect ? CryptProtectData(ref input, "Agent Relay scoped connection", IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 1, out output) :
                CryptUnprotectData(ref input, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 1, out output);
            if (!success) throw new Win32Exception(Marshal.GetLastWin32Error(), "The current Windows account could not protect/unprotect the relay credential.");
            var result = new byte[output.Length]; Marshal.Copy(output.Data, result, 0, output.Length); return result;
        }
        finally
        {
            for (var index = 0; index < input.Length; index++) Marshal.WriteByte(input.Data, index, 0);
            Marshal.FreeHGlobal(input.Data);
            if (output.Data != IntPtr.Zero)
            {
                for (var index = 0; index < output.Length; index++) Marshal.WriteByte(output.Data, index, 0);
                LocalFree(output.Data);
            }
        }
    }
}
