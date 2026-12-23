# Two target frameworks: amendment to the GrainWire design

Date: 2026-12-22
Status: written with the change itself; the owner has not approved it yet.
Amends: section 5 (Constraints, "Server") of [the GrainWire design](2026-11-15-grainwire-design.md), and section 4
(Constraints, its first item) of [GrainWire on MqttWire](2026-11-19-grainwire-on-mqttwire-design.md), which both say
.NET 10. It follows [MqttWire's own change](https://github.com/mo-esmp/mqttwire/blob/main/docs/specs/2026-11-27-net11-target-design.md).

## 1. What changes

A .NET 11 application could already use GrainWire, since a `net10.0` assembly runs on .NET 11. But nothing was compiled
against .NET 11 or tested on it. Now every package has a `net10.0` and a `net11.0` build, and every test runs on both
runtimes. `net10.0` stays: .NET 10 is the LTS release.

The protocol, the public API, the guarantees, the limits and the defaults are the same on both.

- **Targets.** `Directory.Build.props` builds every project for both: packages, tests, test host, samples, benchmark.
  One rule is simpler than a list of exceptions, and each has a use for both. The contract generator stays
  `netstandard2.0`, which is what a compiler loads.
- **SDK.** `global.json` asks for the .NET 11 SDK, which builds both. Whoever builds the repository needs it, and the
  .NET 10 runtime for the `net10.0` tests. Whoever uses the packages does not: a .NET 10 application still builds with
  the .NET 10 SDK.
- **Versions.** The ASP.NET Core, Entity Framework Core and Blazor packages, which only the samples use, have one
  version for each framework. No package of GrainWire gains a dependency.

## 2. What GrainWire stands on

- **MqttWire** has a `net11.0` build since 0.1.0-preview.3.
- **Orleans** 10.4.2, the latest, has none. A .NET 11 application uses its `net10.0` assemblies, on Microsoft.Extensions
  libraries that are part of .NET 11 itself. The whole test suite, the clusters and the failover included, passes that
  way. When Orleans has a `net11.0` build, `OrleansVersion` moves.

## 3. Decisions

1. **C# 14 for both.** C# 15 is supported on .NET 11 only, and one source is compiled for both.
2. **No code path for one framework.** The packages have no `#if NET11_0_OR_GREATER`. A later one is a design decision,
   measured on both runtimes.
3. **Runtime-async stays off.** .NET 11 can make the state machine of an `async` method in the runtime in place of the
   compiler. It is opt-in, it does not work in Blazor WebAssembly, where `GrainWire.Client` has to run, and it would be
   the first difference between the two builds.
4. **The contract generator stays on Roslyn 5.0.0**, the compiler of the first .NET 10 SDK. A compiler does not load a
   generator built on a newer version than its own.
5. **A contract project may build for both, and one compilation writes the TypeScript file.** If each wrote it, a
   contract with an `#if` would leave in the file whatever the last one made. The first framework writes it, or the one
   `GrainWireTypeScriptFramework` names. When none is named, the build of all frameworks compares what each made, and
   fails with `GW1003` when they differ. The projects of this repository name `net11.0`, the framework of the commands in
   the docs: a build of one framework alone writes the file only when it is that one.
6. **Tests run on one runtime after the other** (`TestTfmsInParallel`). The gateway tests depend on real time, and two
   suites on one machine made one of them fail.

## 4. What .NET 11 does differently

- **The dashboard with only a policy as raw metadata.** ASP.NET Core 11 refuses an endpoint with an
  `AuthorizationPolicy` or an `IAuthorizationRequirementData` when the app has no authorization middleware, as version 10
  did only for `IAuthorizeData`. The dashboard, which stays closed in that case, therefore answers `500` in place of its
  own `403`. Its rule is unchanged on both ([Who may open it](../dashboard.md#who-may-open-it)).
- **BL0016**, a new check of Blazor, asks for a try/catch around every JavaScript call. It is off in the two Blazor
  samples, whose only such calls read and write the page's local storage.

## 5. Cost

Every assembly is built twice and every .NET test runs twice; a package holds one more assembly and its documentation.
The code adds nothing to an operation or a connection. On .NET 11 a gateway holds about 2.5 KB more for each connection,
most of which MqttWire measured in ASP.NET Core 11 itself. The measurement is in
[the benchmarks](../benchmarks.md#measured-2026-12-22-net-11).

## 6. Not in this change

Dropping .NET 10, an API that only .NET 11 has, runtime-async, C# 15.
