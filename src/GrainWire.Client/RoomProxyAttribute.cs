namespace GrainWire.Client;

/// <summary>
/// Makes a partial class the typed proxy of a room: a source generator gives it the commands and events of a room
/// contract, an interface with <c>[RoomContract]</c> that the room's server shares.
/// </summary>
/// <remarks>
/// <para>
/// The class gets a constructor over the <see cref="Room{TView}"/> of the contract's view type, a <c>Room</c>
/// property with that room, a static <c>JoinAsync(client, id, options, cancellationToken)</c>, a constant
/// <c>RoomType</c>, one method for every command and an <c>On{Event}</c> method for every event:
/// </para>
/// <code>
/// [RoomProxy(typeof(IChessRoom))]
/// public sealed partial class ChessRoom;
///
/// ChessRoom chess = await ChessRoom.JoinAsync(client, id);
/// await chess.Move(new MoveRequest("e2", "e4"));
/// IDisposable subscription = chess.OnMoved(moved => Show(moved));
/// </code>
/// <para>
/// A command that returns <see cref="Task"/> or <see cref="Task{TResult}"/> in the contract is sent with
/// <see cref="Room.RequestAsync{TResult}"/>, and one that returns <see langword="void"/> with <see cref="Room.Send"/>;
/// an event is followed with <see cref="Room.On{TData}(string, Action{TData, EventMeta})"/>. The proxy adds nothing
/// to them: ordering, retries and exceptions are the room's.
/// </para>
/// </remarks>
/// <param name="contract">The contract: an interface that has <c>[RoomContract]</c>.</param>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class RoomProxyAttribute(Type contract) : Attribute
{
    /// <summary>
    /// The contract the proxy is generated from.
    /// </summary>
    public Type Contract { get; } = contract;
}
