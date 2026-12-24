# GrainWire chess for Flutter

A small app for the [chess sample](https://github.com/mo-esmp/grainwire/tree/main/samples/Chess). It plays against
the sample's browser and Blazor clients, and keeps your seat while the phone is locked.

- [`lib/game.dart`](lib/game.dart): the client. It keeps a copy of the game from the room's snapshot, and applies the
  events that follow.
- [`lib/main.dart`](lib/main.dart): the widgets, and the two lines that pause and resume the client with the app.

## Run it

Start the chess server from the root of the repository (its [README](https://github.com/mo-esmp/grainwire/blob/main/samples/Chess/README.md)
says how to build the browser client first):

```bash
dotnet run -f net11.0 --project samples/Chess/Chess.Server --urls http://0.0.0.0:5200
```

Write the platform folders once, which are not in the repository, and run the app:

```bash
cd clients/dart/example && flutter create . && flutter run
```

The app asks for the server's address: `ws://localhost:5200/mqtt` for a desktop app or an iOS simulator,
`ws://10.0.2.2:5200/mqtt` in the Android emulator, and your computer's address in the same network on a phone.
Create a game, and open `http://localhost:5200/#/g/<game>` in a browser to play the other side.

`flutter create` writes a network permission for debug builds only. For a release build, or on macOS, see
[Platforms](https://github.com/mo-esmp/grainwire/blob/main/clients/dart/README.md#platforms).
