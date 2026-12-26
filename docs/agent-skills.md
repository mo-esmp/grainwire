# Agent skills

A coding assistant such as Claude Code knows little about a young library. GrainWire and MqttWire therefore each come with
two small [agent skills](https://agentskills.io): text files that tell an assistant how to use one package. Each has a
complete example, a list of what is easy to get wrong, and where to read more.

| Skill | Package | For code that |
|---|---|---|
| [`grainwire-server`](../skills/grainwire-server/SKILL.md) | `GrainWire.Server` | Writes rooms, hosts them, signs users in, or sends a room a command from the server |
| [`grainwire-client`](../skills/grainwire-client/SKILL.md) | `GrainWire.Client` | Joins rooms from .NET or TypeScript. It points to the pages of the [other clients](clients.md) |
| [`mqttwire-server`](https://github.com/mo-esmp/mqttwire/blob/main/skills/mqttwire-server/SKILL.md) | `MqttWire.Server` | Accepts MQTT clients and decides where their messages go |
| [`mqttwire-client`](https://github.com/mo-esmp/mqttwire/blob/main/skills/mqttwire-client/SKILL.md) | `MqttWire` | Connects to an MQTT 5 server, publishes and subscribes |

An assistant that supports skills reads the first lines of each, and the rest when your task fits. An app on GrainWire needs
only the first two: GrainWire uses MqttWire for you.

A skill is text your assistant follows, so read it before you add it, as you would read a script.

## Add them to your project

Skills belong in your repository, where everyone who works on it gets them:

| Assistant | Folder |
|---|---|
| Claude Code | `.claude/skills` |
| Others that support agent skills | `.agents/skills` |

### By hand

This works today for both libraries. Copy the folders you need, here both of GrainWire's for Claude Code:

```bash
git clone --depth 1 https://github.com/mo-esmp/grainwire
mkdir -p my-app/.claude/skills
cp -r grainwire/skills/* my-app/.claude/skills/
```

For MqttWire, take them from `https://github.com/mo-esmp/mqttwire` in the same way.

### From the packages

The skills also travel inside the NuGet packages, so that they match the version you use. The tool
`dotnet-package-skills`, itself a preview, copies those of the packages your project references:

```bash
dotnet tool install -g dotnet-package-skills --prerelease
dotnet-package-skills install -d .claude/skills
```

Without `-d` it writes to `.agents/skills`. Run it again after an upgrade.

- **GrainWire** is not on NuGet yet, so copy its skills by hand until then.
- **MqttWire** has them in the releases after `0.1.0-preview.7`.

## What they bring

They save reading. Two models each built four small apps, two on GrainWire and two on MqttWire, once with the skills and once
without. With them they used about 17% fewer tokens, the units that assistants are billed in.

They are no promise of better code. All 16 apps built, and none had the mistakes we had listed beforehand, with the skills or
without. Every assistant could also read the docs on the web. Each case ran only once, so take the figure as rough.

## What they leave out

- **Everything the docs explain.** A skill is short on purpose, and points to these pages for the rest.
- **The clients for Dart, Kotlin, Swift, Python, Go and Rust** have no skill of their own. Give your assistant the page of
  [the client](clients.md) you use.
- **Work on GrainWire itself.** For that, assistants read [`AGENTS.md`](../AGENTS.md).

Is something in a skill wrong or missing? [Open an issue](https://github.com/mo-esmp/grainwire/issues).
