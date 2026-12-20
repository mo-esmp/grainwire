; Unshipped analyzer release
; https://github.com/dotnet/roslyn-analyzers/blob/main/src/Microsoft.CodeAnalysis.Analyzers/ReleaseTrackingAnalyzers.Help.md

### New Rules

Rule ID | Category | Severity | Notes
--------|----------|----------|-------
GW0001 | GrainWire.Contracts | Error | A room contract names a room type
GW0002 | GrainWire.Contracts | Error | A command or an event of a room contract has a name the wire can carry
GW0003 | GrainWire.Contracts | Error | Every member of a room contract is a command or an event
GW0004 | GrainWire.Contracts | Error | A command of a room contract has a signature a client can send
GW0005 | GrainWire.Contracts | Error | An event of a room contract has a signature a room can send
GW0006 | GrainWire.Contracts | Error | A room contract declares each command and each event once
GW0007 | GrainWire.Contracts | Error | The members of a room contract give its room proxy members with different names
GW0008 | GrainWire.Contracts | Error | A room contract is not generic
GW0009 | GrainWire.Contracts | Error | The type named is a room contract
GW0010 | GrainWire.Contracts | Error | A room proxy is a partial class
GW0011 | GrainWire.Contracts | Error | Only a room implements a room contract
GW0012 | GrainWire.Contracts | Error | A room has the room type of its contract
GW0013 | GrainWire.Contracts | Error | A room handles every command of its contract
GW0014 | GrainWire.Contracts | Error | A handler takes the payload its contract declares
GW0015 | GrainWire.Contracts | Error | A handler returns the result its contract declares
GW0016 | GrainWire.Contracts | Warning | A room contract declares every command members may send
GW0017 | GrainWire.Contracts | Warning | A room contract declares every event the room sends
GW0018 | GrainWire.Contracts | Warning | An event carries the data its contract declares
GW0019 | GrainWire.Contracts | Warning | The types written as TypeScript have different names
