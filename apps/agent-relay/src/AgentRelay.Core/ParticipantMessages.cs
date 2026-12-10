namespace AgentRelay.Core;

public sealed record ParticipantMessageStatus(InboxMessage Message, InboxMessage? Reply);

/// <summary>Durable messages between project participants, independent of their client or runtime.</summary>
public sealed partial class RelayApplication
{
    public async Task<InboxMessage> SendParticipantMessageAsync(CallerIdentity caller, Guid project, Guid recipient,
        Guid id, string text, Guid? inReplyTo, CancellationToken token)
    {
        if (id == Guid.Empty || recipient == Guid.Empty || inReplyTo == Guid.Empty ||
            string.IsNullOrWhiteSpace(text) || text.Length > 8000 || id == inReplyTo)
            throw new RelayException("invalid_message", "A participant message needs its own ID, a recipient and non-empty text of at most 8000 characters.", false);
        using var admission = Admission.EnterWork(project, "send_participant_message");
        using var snapshot = policy.Pin();
        _ = policy.Message(caller, project, recipient);
        var bound = policy.Configuration();
        var senderName = bound.Endpoints.Single(endpoint => endpoint.Id == caller.EndpointId).Name;
        var recipientName = bound.Endpoints.Single(endpoint => endpoint.Id == recipient).Name;
        var candidate = new InboxMessage(id, caller.EndpointId.ToString("D"), senderName, recipientName, text,
            inReplyTo, DateTimeOffset.UtcNow, ProjectId: project, SenderEndpointId: caller.EndpointId,
            RecipientEndpointId: recipient, Channel: "participant");
        if (await journal.FindParticipantMessageAsync(project, id, token) is { } retained)
            return RequireSameMessage(candidate, retained);
        if (inReplyTo is { } parent &&
            (await journal.FindParticipantMessageAsync(project, parent, token) is not { } source ||
             source.SenderEndpointId != recipient || source.RecipientEndpointId != caller.EndpointId))
            throw new RelayException("message_reply_mismatch", "The original message does not authorize this reply route.", false);
        return RequireSameMessage(candidate, await journal.AddParticipantMessageAsync(candidate, token));
    }

    public async Task<ParticipantMessageStatus> ParticipantMessageAsync(CallerIdentity caller, Guid project, Guid id, CancellationToken token)
    {
        using var snapshot = policy.Pin();
        var message = await VisibleParticipantMessageAsync(caller, project, id, token);
        return new(message, await journal.FindParticipantReplyAsync(message, token));
    }

    public async Task<InboxMessage> AcknowledgeParticipantMessageAsync(CallerIdentity caller, Guid project, Guid id, CancellationToken token)
    {
        using var admission = Admission.EnterWork(project, "ack_participant_message");
        using var snapshot = policy.Pin();
        policy.Demand(caller, project, RelayCapabilities.ReceiveMessage);
        var message = await VisibleParticipantMessageAsync(caller, project, id, token);
        if (message.RecipientEndpointId != caller.EndpointId) throw MissingParticipantMessage();
        return await journal.AcknowledgeParticipantMessageAsync(project, id, caller.EndpointId, token);
    }

    public Task<ReadPage<InboxMessage>> ParticipantInboxAsync(CallerIdentity caller, ReadQuery query, CancellationToken token)
    {
        using var snapshot = policy.Pin();
        policy.Demand(caller, query.ProjectId, RelayCapabilities.ReceiveMessage);
        return journal.MessagesAsync(query with { Kind = "participant" }, caller.EndpointId, token);
    }

    private async Task<InboxMessage> VisibleParticipantMessageAsync(CallerIdentity caller, Guid project, Guid id, CancellationToken token)
    {
        if (!caller.ProjectIds.Contains(project)) throw MissingParticipantMessage();
        var message = await journal.FindParticipantMessageAsync(project, id, token);
        if (message is null) throw MissingParticipantMessage();
        if (message.RecipientEndpointId == caller.EndpointId) policy.Demand(caller, project, RelayCapabilities.ReceiveMessage);
        else if (message.SenderEndpointId == caller.EndpointId) policy.DemandRetainedSender(caller, project);
        else throw MissingParticipantMessage();
        return message;
    }

    private static InboxMessage RequireSameMessage(InboxMessage expected, InboxMessage retained)
    {
        if (retained.ProjectId != expected.ProjectId || retained.SenderEndpointId != expected.SenderEndpointId ||
            retained.RecipientEndpointId != expected.RecipientEndpointId || retained.InReplyTo != expected.InReplyTo ||
            retained.Channel != expected.Channel || !string.Equals(retained.Text, expected.Text, StringComparison.Ordinal))
            throw new RelayException("message_id_conflict", "This message ID is already bound to another message.", false);
        return retained;
    }

    private static RelayException MissingParticipantMessage() =>
        new("not_found", "No participant message is visible with this project and ID.", false);
}
