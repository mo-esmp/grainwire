using ChessBridge.Server.Bridge;
using GrainWire;

namespace ChessBridge.Server;

/// <summary>
/// The chess room. Everything about the game, including which commands exist and who may send them, is decided by
/// the Python service (samples/Chess/rules-python). Same room type and messages as Chess.Server, so both chess
/// clients work unchanged.
/// </summary>
[RoomType("chess")]
public sealed class ChessRoom(RulesClient rules) : ExternalRoomGrain(rules);
