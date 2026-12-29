using FourCommas.Domain.Trading;
using FourCommas.Persistence.Entities;

namespace FourCommas.Persistence;

public interface IDurableIntentStore
{
    Task<OrderIntent> PersistBeforeDispatchAsync(OrderIntent intent, CancellationToken cancellationToken = default);
    Task<OrderIntent?> FindByIdempotencyKeyAsync(string idempotencyKey, CancellationToken cancellationToken = default);
    Task<DurableOperationRow> PrepareOperationAsync(Guid intentId, long expectedIntentVersion, DurableOperationRequest request, CancellationToken cancellationToken = default);
    Task<long> MarkOperationUnknownAsync(Guid intentId, long expectedIntentVersion, CancellationToken cancellationToken = default);
    Task<DurableReceiptBinding> BindReceiptAsync(Guid intentId, long expectedIntentVersion, ReservationReceiptV1 receipt, CancellationToken cancellationToken = default);
    Task<DurableOperationRow?> FindOperationAsync(Guid intentId, CancellationToken cancellationToken = default);
    Task<DurableReceiptBinding?> FindReceiptBindingAsync(Guid intentId, CancellationToken cancellationToken = default);
}
