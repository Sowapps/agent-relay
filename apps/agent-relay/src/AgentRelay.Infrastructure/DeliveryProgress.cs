using AgentRelay.Core;

namespace AgentRelay.Infrastructure;

public sealed record DeliveryProgress(Guid RequestId, Guid SessionId, DateTimeOffset RegisteredAt, string State,
    NativeDeliveryReceipt? Receipt, bool AgentAcknowledged, string? WaitOutcome, string? MissingProof = null,
    string? NextAction = null, string? ObservationError = null)
{
    internal static DeliveryProgress? From(WorkRecord work, string? wait = null)
    {
        if (work.Request.Kind != "message" || work.Request.SessionId is not { } session) return null;
        var receipt = work.NativeAttempts?.LastOrDefault(attempt => attempt.Delivery is not null)?.Delivery;
        var state = receipt is not null ? "delivered" :
            work.NativeAttempts is [.., { Dispatched: false }] || work.ErrorCode == "host_stopped_before_dispatch" ? "not_delivered" :
            work.State is "pending" or "running" or "retry_wait" && work.ReplyDispatch is null ? "waiting" : "unconfirmed";
        return new(work.Request.Id, session, work.CreatedAt, state, receipt, work.Result is not null && work.State == "completed", wait,
            state == "unconfirmed" ? "No durable receipt confirms terminal input for this request." : null,
            receipt is null ? "get_result" : null, work.ReadRecoveryError);
    }
}
