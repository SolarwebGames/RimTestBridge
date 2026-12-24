# Scenarios

`scenario.apply` builds a test setup from a declarative spec in one call, so a test can start with a few lines of data instead of dozens of `spawn.*` calls. Write the spec as JSON or YAML; the client and the CLI convert YAML to JSON before sending it.

```csharp
var r = await client.ApplyScenarioFileAsync("Scenarios/heated-lab.yaml");
int heater = r.GetProperty("ids").GetProperty("heater").GetInt32();
```

```sh
rimbridge scenario Scenarios/heated-lab.yaml
```

## Example

```yaml
seed: 42                 # game.seed
isolation: true          # game.isolation: no storyteller, raids, weather changes, wildlife, disease or breakdowns
weather: Clear           # weather.set
research: all            # research.unlock: "all" or a list of defNames
conditions:              # condition.start
  - { defName: Aurora, durationTicks: 20000 }

clear:                   # map.clearRect
  - { x1: 60, z1: 60, x2: 75, z2: 72, includePawns: true }
terrain:                 # map.setTerrain
  - { terrainDef: Concrete, x1: 60, z1: 60, x2: 75, z2: 72 }
roof:                    # map.setRoof
  - { roofDef: RoofConstructed, x1: 62, z1: 62, x2: 70, z2: 68 }

rooms:                   # map.buildRoom
  - { id: lab, x: 62, z: 62, width: 9, height: 7, doorSide: south, stuff: Steel }

things:                  # spawn.thing
  - { id: heater, defName: Heater, x: "${lab.center.x}", z: "${lab.center.z}" }
  - { id: steel, defName: Steel, x: 64, z: 64, stackCount: 50 }

pawns:                   # spawn.pawn, then pawn.setSkill / pawn.setNeed / pawn.addHediff
  - id: tester
    kindDef: Colonist
    faction: player
    x: 66
    z: 63
    skills: { Construction: 12, Cooking: 4 }
    needs: { Food: 0.4, Rest: 0.9 }
    hediffs:
      - { hediff: Flu, severity: 0.2 }

commands:                # anything else, including mod commands
  - command: thing.forbid
    params: { thingId: "${steel}", forbidden: true }
  - command: mymod.reactor.configure
    params: { thingId: "${heater}", output: 0.5 }
```

## Rules

- **Order.** Sections always run in this order, whatever order the file lists them in: `seed`, `isolation`, `weather`, `conditions`, `research`, `clear`, `terrain`, `roof`, `rooms`, `things`, `pawns`, `commands`.
- **Entries are command params.** Each entry in a list section is passed as the params of that section's command (shown in the comments above), so any parameter the command takes works, for example `rot`, `quality`, `faction` or `mapIndex`. `rimbridge commands map.buildRoom` lists them. A section may be one object instead of a list.
- **Names and references.** Give an entry an `id` and later entries can refer to it:
  - `"${heater}"` is the thing id of the entry named `heater` (its result's `thingId`).
  - `"${lab.center.x}"` reads a path in that entry's result.
  - A string that is exactly one reference takes the value's type, so a number stays a number. References inside longer strings are interpolated as text.
- **Map.** Top-level `mapIndex` (or the command's `mapIndex` parameter) applies to every entry that doesn't set its own.
- **Failures.** The first failing entry stops the scenario with `SCENARIO_STEP_FAILED`, naming the step, its section, id and command. Earlier steps are not undone, so start from a clean map or a `game.restore` snapshot.
- **Result.** `{ ok, steps, ids: { name: thingId }, results: { name: full result }, log }`.
