namespace FourCommas.Domain.Trading;

public sealed record DomainEvent(
    Guid EventId,
    string EventType,
    string AggregateType,
    Guid AggregateId,
    string PayloadJson,
    DateTimeOffset OccurredAtUtc,
    long Sequence = 0);
