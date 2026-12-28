#!/usr/bin/env python3
# SimRailConnect - SimRail MQTT write test
# SPDX-License-Identifier: Apache-2.0
# Copyright (c) 2026 rinnyanneko
"""
Write test for SimRail's built-in MQTT inputs: which input topics does the
game actually accept, and what changes when you write them?

For every topic you name explicitly, the script:
  1. reads the input's current value and a snapshot of all outputs from the catalog,
  2. writes the test value (default for Bool inputs: toggle; others need =VALUE),
  3. waits --settle seconds, then reads the input and the outputs again,
  4. writes the ORIGINAL value back and checks that the restore took effect.

Nothing is written unless you name the topic with --test, and the script asks
you to type YES first (skip with --yes). Topics that look like safety-system
isolation, emergency brakes or RADIOSTOP are refused unless --allow-dangerous.

Use it only in single-player / a private session, with the train standing still.

Usage:
  python simrail_mqtt_write_test.py --list                 # list writable inputs, write nothing
  python simrail_mqtt_write_test.py --test physics_input_163/cabin_light
  python simrail_mqtt_write_test.py --test physics_input_general/drive_handle=0.1 --settle 2
  python simrail_mqtt_write_test.py --prefix physics_input_163 --bool-only
"""

from __future__ import annotations

import argparse
import csv
import json
import struct
import sys
import time
from datetime import datetime
from pathlib import Path
from typing import Any, Dict, List, Optional, Tuple

sys.path.insert(0, str(Path(__file__).resolve().parent))
from simrail_mqtt_probe import (  # noqa: E402
    REQUEST_TOPIC, RESPONSE_TOPIC, MiniMqtt, decode_payload, parse_catalog,
)

DANGEROUS_WORDS = ("emergency", "radiostop", "radio_stop", "isolat", "bypass", "disable",
                   "cutout", "cut_out", "override", "shp_off", "ca_off", "sifa_off",
                   "disruption", "motors_disabled", "decouple", "grounding")


# --------------------------------------------------------------------------
# Helpers
# --------------------------------------------------------------------------

def to_float(v: Any) -> Optional[float]:
    if isinstance(v, bool):
        return 1.0 if v else 0.0
    if isinstance(v, (int, float)):
        return float(v)
    if isinstance(v, str):
        s = v.strip().lower()
        if s in ("true", "on"):
            return 1.0
        if s in ("false", "off"):
            return 0.0
        try:
            return float(s.replace(",", "."))
        except ValueError:
            return None
    return None


def is_bool(row: Dict[str, Any]) -> bool:
    t = str(row.get("type") or "").lower()
    return "bool" in t


def encode_value(value: float, encoding: str) -> bytes:
    raw = struct.pack("<f", value)
    return raw if encoding == "raw" else b"\x01" + raw


def is_dangerous(topic: str) -> bool:
    t = topic.lower()
    return any(w in t for w in DANGEROUS_WORDS)


class CatalogClient:
    """Wraps MiniMqtt: catalog queries with automatic request-format detection."""

    def __init__(self, client: MiniMqtt):
        self.c = client
        self.fmt: Optional[str] = None
        self.pushed: List[Tuple[float, str, Any]] = []

    def _drain(self) -> Optional[Dict[str, Any]]:
        catalog = None
        for topic, payload, _ in self.c.poll():
            kind, value = decode_payload(payload)
            if topic == RESPONSE_TOPIC and isinstance(value, str):
                parsed = parse_catalog(value)
                if parsed is not None:
                    catalog = parsed
            else:
                self.pushed.append((time.monotonic(), topic, value))
        return catalog

    def query(self, prefix: str = "all", timeout: float = 3.0) -> Optional[Dict[str, Any]]:
        formats = [self.fmt] if self.fmt else ["plain", "0x02-prefixed"]
        for fmt in formats:
            self._drain()  # discard stale answers (broker retains the last one)
            payload = prefix.encode() if fmt == "plain" else b"\x02" + prefix.encode()
            self.c.publish(REQUEST_TOPIC, payload)
            end = time.monotonic() + timeout
            while time.monotonic() < end:
                cat = self._drain()
                if cat is not None:
                    self.fmt = fmt
                    return cat
                self.c.ping_if_needed()
        return None

    def wait(self, seconds: float) -> None:
        end = time.monotonic() + seconds
        while time.monotonic() < end:
            self._drain()
            self.c.ping_if_needed()


def index(cat: Optional[Dict[str, Any]], section: str) -> Dict[str, Dict[str, Any]]:
    if not cat:
        return {}
    return {r["topic"]: r for r in cat.get(section, []) if r.get("topic")}


def diff_outputs(before: Dict[str, Dict[str, Any]], after: Dict[str, Dict[str, Any]]) -> List[str]:
    changed = []
    for t, row in after.items():
        old = before.get(t, {}).get("current_value")
        new = row.get("current_value")
        if old != new:
            changed.append(f"{t}: {old} -> {new}")
    return changed


# --------------------------------------------------------------------------
# Main flow
# --------------------------------------------------------------------------

def parse_tests(args: argparse.Namespace, inputs: Dict[str, Dict[str, Any]]) -> List[Tuple[str, Optional[float]]]:
    tests: List[Tuple[str, Optional[float]]] = []
    for spec in args.test or []:
        topic, _, val = spec.partition("=")
        tests.append((topic.strip(), to_float(val) if val else None))
    if args.prefix:
        for t, row in sorted(inputs.items()):
            if t.startswith(args.prefix) and (not args.bool_only or is_bool(row)):
                if t not in [x[0] for x in tests]:
                    tests.append((t, None))
    return tests


def main() -> int:
    ap = argparse.ArgumentParser(description="Write test for SimRail MQTT inputs (restores original values).")
    ap.add_argument("--host", default="127.0.0.1")
    ap.add_argument("--port", type=int, default=1883)
    ap.add_argument("--list", action="store_true", help="only list input topics, write nothing")
    ap.add_argument("--test", action="append", metavar="TOPIC[=VALUE]",
                    help="input topic to test; repeatable. Bool inputs toggle when no VALUE is given")
    ap.add_argument("--prefix", help="also test every input whose topic starts with this prefix")
    ap.add_argument("--bool-only", action="store_true",
                    help="with --prefix: only Bool-typed inputs (SimRail currently reports every "
                         "input as float, so this usually selects nothing; use TOPIC=VALUE)")
    ap.add_argument("--settle", type=float, default=1.0, help="seconds to wait after each write (default 1)")
    ap.add_argument("--encoding", choices=["raw", "prefixed"], default="raw",
                    help="raw = 4-byte little-endian float32 (default); prefixed = 0x01 + float32")
    ap.add_argument("--no-restore", action="store_true", help="leave the test value in place")
    ap.add_argument("--allow-dangerous", action="store_true",
                    help="allow topics that look like emergency brake / RADIOSTOP / safety isolation")
    ap.add_argument("--yes", action="store_true", help="do not ask for confirmation")
    ap.add_argument("--out-dir", default="mqtt-dumps")
    args = ap.parse_args()

    client = MiniMqtt(args.host, args.port, f"simrail-write-test-{int(time.time())}")
    try:
        client.connect()
    except (OSError, ConnectionError, TimeoutError) as e:
        print(f"Connection failed: {e}")
        print("Check: in a session, Options > Controls > External input ON, session restarted after toggling.")
        return 2
    client.subscribe("#")
    cc = CatalogClient(client)
    cc.wait(0.3)

    cat = cc.query("all")
    if cat is None:
        print("No catalog answer on request_topics_response; cannot read current values.")
        client.disconnect()
        return 3
    inputs = index(cat, "inputs")
    print(f"Catalog: {len(inputs)} inputs, {len(cat.get('outputs', []))} outputs (request format: {cc.fmt}).")

    if args.list or not (args.test or args.prefix):
        for t, row in sorted(inputs.items()):
            flag = "  [dangerous]" if is_dangerous(t) else ""
            print(f"  {t:<60} {str(row.get('type')):<10} {row.get('current_value')}{flag}")
        if not args.list:
            print("\nNothing written. Name topics with --test TOPIC[=VALUE] or --prefix.")
        client.disconnect()
        return 0

    # Build and vet the plan before touching anything.
    plan: List[Tuple[str, float, float]] = []
    for topic, value in parse_tests(args, inputs):
        row = inputs.get(topic)
        if row is None:
            print(f"  skip {topic}: not in the input catalog")
            continue
        if is_dangerous(topic) and not args.allow_dangerous:
            print(f"  skip {topic}: looks safety-critical (use --allow-dangerous)")
            continue
        original = to_float(row.get("current_value"))
        if original is None:
            print(f"  skip {topic}: cannot parse current value {row.get('current_value')!r}")
            continue
        if value is None:
            if not is_bool(row):
                print(f"  skip {topic}: type {row.get('type')} needs an explicit value (TOPIC=VALUE)")
                continue
            value = 0.0 if original >= 0.5 else 1.0
        plan.append((topic, original, value))

    if not plan:
        print("Nothing to test.")
        client.disconnect()
        return 0

    print("\nWill write (and then restore):")
    for topic, original, value in plan:
        print(f"  {topic}: {original:g} -> {value:g}")
    print("Single-player / private session only, train standing still.")
    if not args.yes:
        if input("Type YES to continue: ").strip() != "YES":
            print("Aborted, nothing written.")
            client.disconnect()
            return 0

    results = []
    try:
        for topic, original, value in plan:
            before_all = cc.query("all")
            # Baseline: outputs that are pushed anyway (pressures, battery, clock) during an
            # equally long window without a write. Only topics outside this set count as reactions.
            cc.pushed.clear()
            cc.wait(args.settle)
            baseline = {t for _, t, _ in cc.pushed}
            cc.pushed.clear()
            t_write = time.monotonic()
            client.publish(topic, encode_value(value, args.encoding))
            cc.wait(args.settle)
            after_all = cc.query("all")
            readback = to_float(index(after_all, "inputs").get(topic, {}).get("current_value"))
            accepted = readback is not None and abs(readback - value) < 1e-3
            changed = diff_outputs(index(before_all, "outputs"), index(after_all, "outputs"))
            last_pushed: Dict[str, Any] = {}
            for ts, t, v in cc.pushed:
                if ts >= t_write and t not in baseline and t not in (REQUEST_TOPIC, RESPONSE_TOPIC) \
                        and not t.startswith("physics_input"):
                    last_pushed[t] = v
            pushed = [f"{t}={v:g}" if isinstance(v, float) else f"{t}={v}" for t, v in sorted(last_pushed.items())]

            restored: Optional[bool] = None
            if not args.no_restore:
                client.publish(topic, encode_value(original, args.encoding))
                cc.wait(args.settle)
                rb = to_float(index(cc.query(topic), "inputs").get(topic, {}).get("current_value"))
                restored = rb is not None and abs(rb - original) < 1e-3

            if accepted:
                status = "ACCEPTED"
            elif changed or pushed:
                status = "input readback unchanged, but outputs reacted"
            else:
                status = "no effect"
            print(f"\n{topic}: wrote {value:g}, read back {readback} -> {status}"
                  + ("" if restored is None else f", restore {'OK' if restored else 'FAILED'}"))
            for line in pushed[:15]:
                print(f"    output pushed   {line}")
            for line in changed[:15]:
                print(f"    output changed  {line}")
            if len(changed) > 15:
                print(f"    ... {len(changed) - 15} more")
            results.append({
                "topic": topic, "type": inputs[topic].get("type"), "original": original,
                "written": value, "readback": readback, "accepted": accepted,
                "restored": restored, "outputs_changed": changed, "outputs_pushed": pushed,
            })
    except KeyboardInterrupt:
        print("\nInterrupted. Check the last tested input in game; it may not be restored.")
    finally:
        client.disconnect()

    out_dir = Path(args.out_dir)
    out_dir.mkdir(parents=True, exist_ok=True)
    base = out_dir / f"simrail-mqtt-write-{datetime.now().strftime('%Y%m%d-%H%M%S')}"
    Path(f"{base}.json").write_text(json.dumps({
        "broker": f"{args.host}:{args.port}", "encoding": args.encoding,
        "request_format": cc.fmt, "settle_s": args.settle, "results": results,
    }, ensure_ascii=False, indent=2), encoding="utf-8")
    with open(f"{base}.csv", "w", newline="", encoding="utf-8-sig") as f:
        w = csv.writer(f)
        w.writerow(["topic", "type", "original", "written", "readback", "accepted", "restored",
                    "outputs_changed", "outputs_pushed"])
        for r in results:
            w.writerow([r["topic"], r["type"], r["original"], r["written"], r["readback"], r["accepted"],
                        r["restored"], " | ".join(r["outputs_changed"]), " ".join(r["outputs_pushed"])])
    ok = sum(1 for r in results if r["accepted"])
    print(f"\n{ok}/{len(results)} inputs accepted the write.")
    print(f"Report: {base}.json\nTable:  {base}.csv")
    return 0


if __name__ == "__main__":
    sys.exit(main())
