using System.Text.Json;
using AgentRelay.Core;
using AgentRelay.Protocol;

namespace AgentRelay.Infrastructure;

/// <summary>Scoped access to the project operation contract, independent of the client transport.</summary>
internal interface IProjectOperationConnection
{
    Task<JsonElement> DispatchAsync(ProjectOperationCall call, CancellationToken token);
}

internal sealed record ProjectOperationCall(ProjectAction Action, JsonElement Discovery = default)
{
    internal static ProjectOperationCall Resolve(string method, JsonElement arguments, Guid correlation)
    {
        try { McpStableProtocol.Validate(method, arguments); }
        catch (McpProtocolException error) { throw new RelayException(error.Code, error.Message, false); }
        return method switch
        {
            "invoke_operation" => new(McpToolCatalog.ResolveOperation(McpStableProtocol.Invocation(arguments))),
            "get_result" => new(McpToolCatalog.ResolveOperation(new(correlation, "get_result", 1, arguments))),
            "discover_operations" => new(new("configuration"), arguments),
            _ => throw new RelayException("tool_denied", "This method is local to the client transport.", false)
        };
    }

    internal object Discover(JsonElement reply)
    {
        var hash = McpToolCatalog.OperationsHash;
        var cursor = Discovery.TryGetProperty("cursor", out var offset) ? offset.GetInt32() : 0;
        if (Discovery.TryGetProperty("registry_hash", out var supplied) && supplied.GetString() != hash ||
            cursor > 0 && !Discovery.TryGetProperty("registry_hash", out _))
            throw new RelayException("operation_registry_changed", "Restart operation discovery from cursor zero with the current registry hash.", false);
        var configuration = reply.GetProperty("configuration").Deserialize<ProjectConfiguration>(RelayJson.Options)!;
        if (Discovery.TryGetProperty("project_id", out var project))
        {
            var id = project.GetGuid();
            if (!configuration.Projects.Any(item => item.Id == id))
                throw new RelayException("capability_denied", "The selected project is not visible to this connection.", false);
            var members = configuration.Memberships.Where(item => item.ProjectId == id).ToArray();
            configuration = configuration with { Projects = configuration.Projects.Where(item => item.Id == id).ToArray(), Memberships = members,
                Workspaces = configuration.Workspaces.Where(item => members.SelectMany(member => member.Workspaces).Any(access => access.WorkspaceId == item.Id)).ToArray() };
        }
        var limit = Discovery.TryGetProperty("limit", out var count) ? count.GetInt32() : 50;
        var operations = McpToolCatalog.Operations.Skip(cursor).Take(limit).ToArray();
        int? next = cursor + operations.Length < McpToolCatalog.Operations.Count ? cursor + operations.Length : null;
        return new { registryHash = hash, operations, nextCursor = next, context = configuration };
    }
}

internal sealed class PipeProjectOperationConnection(RelayPipeClient client, string? credential = null, Guid? restrictedProjectId = null) : IProjectOperationConnection
{
    public async Task<JsonElement> DispatchAsync(ProjectOperationCall call, CancellationToken token)
    {
        var response = (await client.RequestRawAsync(new("project", ProjectAction: call.Action, AccessToken: credential,
            RestrictedProjectId: restrictedProjectId), token))
            .GetProperty("project");
        return call.Discovery.ValueKind == JsonValueKind.Undefined ? response.Clone() :
            JsonSerializer.SerializeToElement(call.Discover(response), RelayJson.Options);
    }
}
