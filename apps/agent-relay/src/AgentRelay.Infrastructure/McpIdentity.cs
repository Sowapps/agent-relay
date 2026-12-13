using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AgentRelay.Core;
using AgentRelay.Protocol;

namespace AgentRelay.Infrastructure;

public sealed record McpFailureData(string Code, string Message, string Recovery, string Execution, string? DiagnosticId, SessionBlocker[]? Blockers = null,
    AdmissionConflict? AdmissionConflict = null, bool? IncidentRecorded = null);
public sealed record McpFailureEnvelope(McpFailureData Error);
public sealed record McpConnectionStatus(string Version, string ContractHash, string Generation, McpHostStatus Host, string? InstanceId, string? BrokerVersion, bool ClientRefreshRequired, bool AutomaticClientReload, string Recovery,
    UpdateFailureSummary? LastUpdateError = null, InstallationUpdateView? Update = null);
public sealed record McpHostStatus(McpIdentity Identity, Guid ConnectionId, Guid EndpointId, Guid[] ProjectIds,
    int? ProcessId = null, DateTimeOffset? ProcessStartedAt = null);
public sealed record McpContractCompatibility(McpTransportRequirement Transport, string OperationsHash, string DocumentationHash);
public sealed record McpIdentity(string Version, string ContractHash, string Generation)
{
    public McpContractCompatibility? Compatibility { get; init; }
    private static readonly Lazy<McpIdentity> current = new(Create);
    public static McpIdentity Current => current.Value;
    private static McpIdentity Create()
    {
        var version = typeof(McpIdentity).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion.Split('+')[0];
        if (!Regex.IsMatch(version, @"^\d+\.\d+\.\d+(?:-rc\.[1-9]\d*)?$")) throw new InvalidDataException("Only stable and numbered RC versions are supported.");
        var contract = Hash(JsonSerializer.Serialize(new { revision = 3, transport = McpStableProtocol.Requirement,
            operations = McpToolCatalog.OperationsHash, envelopes = EnvelopeSchema(), tools = McpFacade.ToolDefinitions, guides = McpFacade.GuideContents() }, RelayJson.Options));
        var assemblies = new[] { "AgentRelay.Core.dll", "AgentRelay.Protocol.dll", "AgentRelay.Infrastructure.dll", "AgentRelay.Windows.dll" };
        var generation = Hash(version + contract + string.Join("", assemblies.Select(name => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, name)))))));
        return new(version, contract, generation) { Compatibility = new(McpStableProtocol.Requirement,
            McpToolCatalog.OperationsHash, Hash(JsonSerializer.Serialize(McpFacade.GuideContents(), RelayJson.Options))) };
    }
    private static object EnvelopeSchema()
    {
        var types = new SortedDictionary<string, object>(StringComparer.Ordinal);
        void Visit(Type type)
        {
            if (type.IsArray) { Visit(type.GetElementType()!); return; }
            if (type.IsGenericType) { foreach (var item in type.GetGenericArguments()) Visit(item); return; }
            if (type.Namespace is not ("AgentRelay.Core" or "AgentRelay.Infrastructure") || types.ContainsKey(type.FullName!)) return;
            types[type.FullName!] = new { };
            var properties = type.GetProperties(BindingFlags.Instance | BindingFlags.Public).OrderBy(item => item.Name, StringComparer.Ordinal).ToArray();
            var nullable = new NullabilityInfoContext();
            types[type.FullName!] = properties.Select(item => new { name = RelayJson.Options.PropertyNamingPolicy!.ConvertName(item.Name), type = item.PropertyType.ToString(), nullable = nullable.Create(item).ReadState.ToString() }).ToArray();
            foreach (var property in properties) Visit(property.PropertyType);
        }
        foreach (var type in new[] { typeof(PipeResponse), typeof(ProjectReply), typeof(McpConnectionStatus), typeof(McpFailureEnvelope) }) Visit(type);
        return types;
    }
    private static string Hash(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
}

public static class McpErrors
{
    public static object Result(Exception error, string? diagnosticId = null)
    {
        var failure = Describe(error, diagnosticId);
        return new { isError = true, structuredContent = new McpFailureEnvelope(failure), content = new[] { new { type = "text", text = failure.Message + " [" + failure.Code + "]" } } };
    }

    internal static McpFailureData Describe(Exception error, string? diagnosticId = null)
    {
        var relay = error as RelayException;
        var code = relay?.Code ?? (error is UnauthorizedAccessException or IOException ? "storage_unavailable" : "internal_error");
        var message = code switch
        {
            "relay_migrated" => "This relay data scope was migrated. Reload the MCP connection using the current installation; do not recreate the old database.",
            "connection_outdated" => "The relay contract has changed. Refresh this client's MCP tools before continuing. No new work was submitted by this check.",
            "runtime_unconfigured" => "The relay installation is not prepared. Initialize its runtime and explicit participant connection.",
            "relay_unavailable" or "relay_timeout" or "mcp_transport_lost" => "The relay host is unavailable or its response was lost. Start/check the relay and inspect retained results before resubmitting work.",
            "storage_unavailable" => "Relay storage cannot be read. Check the configured installation/data location and its permissions; do not create a replacement database.",
            "internal_error" => "The relay request could not be completed. Inspect the local diagnostic before retrying; completion is not confirmed.",
            _ => error is RelayException ? error.Message : "The relay request could not be completed."
        };
        var recovery = code switch
        {
            "busy" when relay?.AdmissionConflict is not null => "wait_for_admission_then_retry_if_not_started",
            "capability_denied" => "inspect_project_access",
            "project_creation_conflict" => "reuse_original_creation_arguments_or_choose_a_new_request_id",
            "project_invitation_required" or "project_invitation_invalid" => "verify_project_invitation_with_its_responsible_participant",
            "project_environment_unavailable" => "get_project_environments",
            "results_snapshot_expired" or "results_snapshot_access_changed" => "begin_consistent_results_read",
            "results_snapshot_query_changed" => "reuse_result_snapshot_filters",
            "results_snapshot_too_large" => "narrow_result_filters",
            "results_snapshot_capacity" => "release_result_snapshot_or_wait_for_expiry",
            "github_not_configured" => "configure_project_github",
            "github_owner_approval_required" or "github_owner_approval_invalid" => "request_or_refresh_project_github_owner_approval",
            "github_owner_approval_expired" or "github_owner_approval_refused" or "github_owner_approval_cancelled" => "renew_with_configure_project_github",
            "github_credential_missing" or "github_credential_unavailable" or "github_credential_request_expired" => "begin_project_github_credential",
            "github_credential_envelope_invalid" or "github_credential_invalid" => "seal_and_submit_project_github_credential",
            "github_connector_busy" or "github_connector_conflict" or "github_traffic_budget" or "github_rate_limited" => "get_project_github",
            "operation_unknown" or "operation_revision_unsupported" => "discover_operations",
            "client_catalog_outdated" or "connection_outdated" or "relay_migrated" => "reload_client_connection",
            "runtime_contract_mismatch" => "inspect_relay_runtime",
            "relay_start_failed" => "start_relay_or_contact_maintainer",
            "maintenance" => "wait_for_relay_maintenance",
            "transfer_destination_busy" => "wait_for_transfer",
            "operation_cancellation_required" => "cancel_operation_then_close_session",
            "approval_already_resolved" => "read_inbox",
            "terminal_approval_changed" or "terminal_decision_recorded" or "terminal_changed" or "terminal_signal_unconfirmed" or
                "session_input_required" => "read_session_terminal",
            "terminal_unavailable" => "get_session",
            "approval_stop_mismatch" => "inspect_result",
            "cancellation_unconfirmed" => "inspect_native_cancellation",
            "session_retired_for_cancellation" => "open_new_session",
            "workspace_unavailable" or "workspace_identity_changed" or "session_workspace_changed" or
                "session_workspace_environment" or "session_workspace_alias" or "session_workspace_protected" => "verify_workspace_assignment",
            "session_workspaces_pending" or "session_workspaces_conflict" or "session_idle_unverified" or "session_idle_unavailable" => "get_session",
            "session_workspace_adapter_unavailable" => "inspect_relay_runtime",
            "session_not_ready" or "session_generation_changed" or "session_awaiting_approval" or "context_lost" or
                "session_runtime_still_active" or "session_closure_changed" => "inspect_session",
            _ => "inspect_before_retry"
        };
        return new(code, message, recovery, relay?.EffectsPossible == false ? "not_started" : "unconfirmed",
            relay?.IncidentId?.ToString("D") ?? diagnosticId, relay?.Blockers, relay?.AdmissionConflict, relay?.IncidentRecorded);
    }
}
