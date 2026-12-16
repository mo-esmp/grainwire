using GrainWire.Protocol;

namespace GrainWire.Server.Internal;

/// <summary>
/// A place in the stream of batches one room sends this gateway: the batch's epoch, the epoch's rank, and the batch's
/// number within the epoch (see <see cref="DeliveryBatch"/>).
/// </summary>
/// <param name="Epoch">The epoch id.</param>
/// <param name="Order">The epoch's rank when the mark was made.</param>
/// <param name="Number">The batch's number; 0 for none yet.</param>
internal readonly record struct BatchMark(string Epoch, long Order, long Number)
{
    /// <summary>The last batch the room had sent this gateway when it let a connection in, or null when it had sent none.</summary>
    public static BatchMark? Of(RoomReply reply) =>
        reply.BatchEpoch.Epoch is { } epoch && reply.BatchNumber > 0 ? new BatchMark(epoch, reply.BatchEpoch.Order, reply.BatchNumber) : null;

    /// <summary>
    /// True when <paramref name="batch"/> was sent after this mark. A batch of another epoch is ranked by the epoch's
    /// order, as the batch sequencer ranks it: the room ranks a new activation above every epoch the gateway has seen.
    /// </summary>
    public bool IsBefore(DeliveryBatch batch) =>
        batch.Epoch == Epoch ? batch.Number > Number : batch.EpochOrder > Order;

    /// <summary>True when <paramref name="batch"/> is this mark's batch or comes after it: nothing sent before the mark can follow it.</summary>
    public bool IsPassedBy(DeliveryBatch batch) =>
        batch.Epoch == Epoch ? batch.Number >= Number : batch.EpochOrder > Order;
}
