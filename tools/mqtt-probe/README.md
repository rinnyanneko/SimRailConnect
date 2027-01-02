# SimRail MQTT probe

`simrail_mqtt_probe.py` is a read-only tool that lists everything SimRail's built-in MQTT broker exposes. That broker is still a test version. Use it to fill gaps in the wiki and to find the topics and units a vehicle profile for `SimRailConnect.Mqtt` needs (see `docs/profiles.md`).

The only topic it ever publishes to is `request_topics`, the catalog query. It never writes to `physics_input_*` or any control topic. It needs Python 3.8+ and no extra packages.

## Before running

1. In SimRail, turn on **Options → Controls → External input**.
2. Start or restart a session. The broker does not run in the main menu or depot.
3. Sit in a train cab. The topics differ per locomotive.

## Run

```powershell
python tools/mqtt-probe/simrail_mqtt_probe.py
```

| Option | Default | Meaning |
| --- | --- | --- |
| `--host` / `--port` | `127.0.0.1` / `1883` | Broker address |
| `--duration` | `30` | Capture time in seconds |
| `--request` | `all` | Catalog query, either `all` or a topic prefix |
| `--repeat N` | `0` | Re-query the catalog every N seconds. Input values are not pushed, so this is how you see them change |
| `--raw-log` | off | Also write every message to `.jsonl` |
| `--live` | off | Print every message as it arrives |
| `--out-dir` | `mqtt-dumps` | Output folder (git-ignored) |

Suggested runs:

- **Catalog only:** run once per loco with the defaults.
- **What changes while driving:** `--duration 120 --repeat 1 --raw-log`, then move the controls, brake, and pass some signals.

## Output

- `simrail-mqtt-<time>.json` has the full catalog (`Inputs`/`Outputs` with type and current value), how often catalog values changed across repeated queries, and a per-topic table.
- `simrail-mqtt-<time>.csv` has the same per-topic table for a spreadsheet. Its columns:
  - `catalog_section`: `inputs` or `outputs`, or empty if the topic is not in the catalog
  - `pushed_count` and `pushed_rate_hz`: how many times, and how often, the game pushed the topic on its own
  - `payload_kinds`: the payload encodings seen
  - `min` / `max` / `distinct_values`
  - `last_hex`: the raw bytes, for checking the decoding
- `simrail-mqtt-<time>.jsonl` (with `--raw-log`) logs every message with a timestamp and its hex payload.

## Write test

`simrail_mqtt_write_test.py` checks which input topics the game accepts and what each write changes. It is a separate script so the probe stays read-only.

Only use it in single-player or a private session, with the train standing still.

```powershell
python tools/mqtt-probe/simrail_mqtt_write_test.py --list
```

`--list` shows every input with its type and current value, and writes nothing. To test topics:

```powershell
python tools/mqtt-probe/simrail_mqtt_write_test.py --test physics_input_163/cabin_light --test physics_input_general/drive_handle=0.1
```

For each topic it:

1. Reads the input's value and a snapshot of every output.
2. Writes the test value.
3. Waits `--settle` seconds.
4. Reads the input and the outputs again.
5. Writes the original value back and checks that the restore took effect.

Safeguards and options:

- **Nothing written without both:** the topic must be named with `--test TOPIC[=VALUE]` (or `--prefix`, optionally with `--bool-only`), and you must type `YES`.
- **Values:** Bool inputs toggle by default. Other types need an explicit value.
- **Refused topics:** names that look like emergency brake, RADIOSTOP, or safety-system isolation are refused unless you pass `--allow-dangerous`.
- **`--encoding raw|prefixed`:** a write is a 4-byte little-endian float32 by default. `prefixed` adds the `0x01` type byte, to test whether the game also accepts that.
- **`--no-restore`:** leaves the test value in place.

The output is `simrail-mqtt-write-<time>.json` / `.csv`. Each topic has these result columns:

- `accepted`: the catalog read back the written value
- `outputs_changed`: catalog outputs that changed
- `outputs_pushed`: outputs the game pushed after the write
- `restored`: whether the original value came back

## Payload decoding

Payloads are decoded best-effort, and each value is tagged with how it was decoded:

| Bytes | Shown as |
| --- | --- |
| `0x01` + 4 bytes | `float(0x01)`, read as little-endian float32 |
| `0x02` + text | `string(0x02)` |
| Exactly 4 bytes | `float(raw)` |
| Anything else | UTF-8 text, or hex if that fails |

The script first sends the catalog query as plain text. If nothing answers within 3 s, it retries with a `0x02` prefix and reports which format worked.

## Legacy script

`simrail_compare.py` compares MQTT against the WebSocket stream of the retired mod (branch `legacy-melonloader`). It needs that mod and is no longer maintained.
