/// Client for GrainWire: real-time rooms over MQTT, with each room's state owned by an Orleans grain on the server.
///
/// Start with [GrainWireClient.connect], then [GrainWireClient.join].
library;

export 'src/client.dart' show EventHandler, GrainWireClient, Room, UserChannel;
export 'src/errors.dart';
export 'src/model.dart';
