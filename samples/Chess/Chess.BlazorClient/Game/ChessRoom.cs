using ChessFromScratch.Contracts;
using GrainWire.Client;

namespace ChessFromScratch.BlazorClient.Game;

/// <summary>
/// The chess room as this client uses it. The build writes the rest of the class from <see cref="IChessRoom"/>:
/// <c>JoinAsync</c>, <c>Move</c> and <c>Resign</c> for the commands, and <c>OnStarted</c>, <c>OnMoved</c> and
/// <c>OnFinished</c> for the events. <c>Room</c> is the room itself, for everything a contract does not cover.
/// </summary>
[RoomProxy(typeof(IChessRoom))]
public sealed partial class ChessRoom;
