#!/usr/bin/env python3
# SimRailConnect - SimRail MQTT probe
# SPDX-License-Identifier: Apache-2.0
# Copyright (c) 2026 rinnyanneko
"""
Read-only probe for SimRail's built-in (test-version) MQTT broker.

What it does:
  1. Connects to the game's broker (default 127.0.0.1:1883, MQTT 3.1.1, no auth).
  2. Subscribes to "#" and records every message the game pushes.
  3. Publishes a catalog query ("all" by default) to `request_topics` and parses
     the JSON answer on `request_topics_response` (Inputs / Outputs lists).
  4. After --duration seconds writes a JSON report, a CSV topic table and an
     optional JSONL log of every raw message, then prints a summary.

Safety: the ONLY topic this script ever publishes to is `request_topics`
(a catalog query). It never writes to physics_input_* or any control topic.

No third-party packages: a minimal MQTT 3.1.1 client over the stdlib socket
module is included so the script can be shared as a single file.

Usage:
  python simrail_mqtt_probe.py                      # 30 s capture
  python simrail_mqtt_probe.py --duration 120 --raw-log
  python simrail_mqtt_probe.py --repeat 1           # re-query catalog every 1 s
  python simrail_mqtt_probe.py --live               # print every message
"""

from __future__ import annotations

import argparse
import csv
import json
import math
import socket
import struct
import sys
import time
from collections import OrderedDict
from datetime import datetime
from pathlib import Path
from typing import Any, Dict, List, Optional, Tuple

REQUEST_TOPIC = "request_topics"
RESPONSE_TOPIC = "request_topics_response"
MAX_DISTINCT = 12


# --------------------------------------------------------------------------
# Minimal MQTT 3.1.1 client (QoS 0 publish, QoS 0 subscribe, receives QoS 0-2)
# --------------------------------------------------------------------------

def _enc_len(n: int) -> bytes:
    out = bytearray()
    while True:
        b = n % 128
        n //= 128
        if n:
            b |= 0x80
        out.append(b)
        if not n:
            return bytes(out)


def _enc_str(s: str) -> bytes:
    raw = s.encode("utf-8")
    return struct.pack(">H", len(raw)) + raw


class MiniMqtt:
    def __init__(self, host: str, port: int, client_id: str, keepalive: int = 30):
        self.host, self.port, self.client_id, self.keepalive = host, port, client_id, keepalive
        self.sock: Optional[socket.socket] = None
        self.buf = bytearray()
        self.next_id = 1
        self.last_tx = time.monotonic()

    def connect(self, timeout: float = 5.0) -> None:
        self.sock = socket.create_connection((self.host, self.port), timeout=timeout)
        self.buf.clear()  # the rest of an earlier connection
        var = _enc_str("MQTT") + bytes([4, 0x02]) + struct.pack(">H", self.keepalive)
        self._send(0x10, var + _enc_str(self.client_id))
        ptype, _, body = self._read_packet(blocking_until=time.monotonic() + timeout)
        if ptype != 2 or len(body) < 2:
            raise ConnectionError(f"expected CONNACK, got packet type {ptype}")
        if body[1] != 0:
            raise ConnectionError(f"broker refused connection, return code {body[1]}")
        self.sock.settimeout(0.2)

    def subscribe(self, topic: str) -> None:
        pid = self._pid()
        self._send(0x82, struct.pack(">H", pid) + _enc_str(topic) + b"\x00")

    def publish(self, topic: str, payload: bytes) -> None:
        self._send(0x30, _enc_str(topic) + payload)

    def ping_if_needed(self) -> None:
        if time.monotonic() - self.last_tx > self.keepalive / 2:
            self._send(0xC0, b"")

    def disconnect(self) -> None:
        if self.sock:
            try:
                self._send(0xE0, b"")
                self.sock.close()
            except OSError:
                pass
            self.sock = None

    def poll(self) -> List[Tuple[str, bytes, bool]]:
        """Return incoming PUBLISH messages as (topic, payload, retain)."""
        msgs: List[Tuple[str, bytes, bool]] = []
        assert self.sock
        try:
            chunk = self.sock.recv(65536)
            if not chunk:
                raise ConnectionError("broker closed the connection")
            self.buf += chunk
        except socket.timeout:
            pass
        while True:
            pkt = self._try_parse()
            if pkt is None:
                break
            ptype, flags, body = pkt
            if ptype == 3:  # PUBLISH
                qos = (flags >> 1) & 3
                retain = bool(flags & 1)
                tlen = struct.unpack(">H", body[:2])[0]
                topic = body[2:2 + tlen].decode("utf-8", "replace")
                pos = 2 + tlen
                if qos:
                    pid = body[pos:pos + 2]
                    pos += 2
                    self._send(0x40 if qos == 1 else 0x50, pid)  # PUBACK / PUBREC
                msgs.append((topic, bytes(body[pos:]), retain))
            elif ptype == 6:  # PUBREL -> PUBCOMP
                self._send(0x70, bytes(body[:2]))
        return msgs

    # internals
    def _pid(self) -> int:
        pid = self.next_id
        self.next_id = self.next_id % 65535 + 1
        return pid

    def _send(self, header: int, body: bytes) -> None:
        assert self.sock
        self.sock.sendall(bytes([header]) + _enc_len(len(body)) + body)
        self.last_tx = time.monotonic()

    def _try_parse(self) -> Optional[Tuple[int, int, bytes]]:
        if len(self.buf) < 2:
            return None
        mult, length, i = 1, 0, 1
        while True:
            if i >= len(self.buf):
                return None
            b = self.buf[i]
            length += (b & 0x7F) * mult
            mult *= 128
            i += 1
            if not b & 0x80:
                break
        if len(self.buf) < i + length:
            return None
        first = self.buf[0]
        body = bytes(self.buf[i:i + length])
        del self.buf[:i + length]
        return first >> 4, first & 0x0F, body

    def _read_packet(self, blocking_until: float) -> Tuple[int, int, bytes]:
        assert self.sock
        while time.monotonic() < blocking_until:
            pkt = self._try_parse()
            if pkt:
                return pkt
            chunk = self.sock.recv(65536)
            if not chunk:
                raise ConnectionError("broker closed the connection")
            self.buf += chunk
        raise TimeoutError("no answer from broker")


# --------------------------------------------------------------------------
# Payload decoding
# --------------------------------------------------------------------------

def decode_payload(p: bytes) -> Tuple[str, Any]:
    """Best-effort decode. Returns (kind, value)."""
    if len(p) == 5 and p[0] == 0x01:
        return "float(0x01)", struct.unpack("<f", p[1:])[0]
    if p[:1] == b"\x02":
        text = p[1:].decode("utf-8", "replace")
        return "string(0x02)", text
    if len(p) == 4:
        return "float(raw)", struct.unpack("<f", p)[0]
    try:
        return "text", p.decode("utf-8")
    except UnicodeDecodeError:
        return "binary", p.hex()


def _num(v: Any) -> Optional[float]:
    if isinstance(v, (int, float)):
        return float(v)
    return None


def _short(v: Any, limit: int = 200) -> Any:
    """Keep the CSV table readable; full values stay in the JSON report / JSONL log."""
    if isinstance(v, str) and len(v) > limit:
        return v[:limit] + f"... ({len(v)} chars)"
    return v


def _ci_get(d: Dict[str, Any], *names: str) -> Any:
    lower = {k.lower(): v for k, v in d.items()}
    for n in names:
        if n.lower() in lower:
            return lower[n.lower()]
    return None


# --------------------------------------------------------------------------
# Probe
# --------------------------------------------------------------------------

class TopicStats:
    def __init__(self) -> None:
        self.count = 0
        self.first = 0.0
        self.last = 0.0
        self.kinds: "OrderedDict[str, int]" = OrderedDict()
        self.last_value: Any = None
        self.last_hex = ""
        self.retained = False
        self.min: Optional[float] = None
        self.max: Optional[float] = None
        self.distinct: List[Any] = []
        self.distinct_overflow = False

    def add(self, now: float, kind: str, value: Any, raw: bytes, retain: bool) -> None:
        if not self.count:
            self.first = now
        self.count += 1
        self.last = now
        self.kinds[kind] = self.kinds.get(kind, 0) + 1
        self.last_value = value
        self.last_hex = raw[:64].hex()
        self.retained = self.retained or retain
        n = _num(value)
        if n is not None and not math.isnan(n):
            self.min = n if self.min is None else min(self.min, n)
            self.max = n if self.max is None else max(self.max, n)
        key = round(value, 4) if isinstance(value, float) else value
        if key not in self.distinct:
            if len(self.distinct) < MAX_DISTINCT:
                self.distinct.append(key)
            else:
                self.distinct_overflow = True

    def rate(self) -> float:
        span = self.last - self.first
        return (self.count - 1) / span if self.count > 1 and span > 0 else 0.0


def parse_catalog(text: str) -> Optional[Dict[str, List[Dict[str, Any]]]]:
    try:
        data = json.loads(text)
    except ValueError:
        return None
    if not isinstance(data, dict):
        return None
    result: Dict[str, List[Dict[str, Any]]] = {}
    for section in ("Inputs", "Outputs"):
        items = _ci_get(data, section) or []
        rows = []
        for it in items if isinstance(items, list) else []:
            if isinstance(it, dict):
                rows.append({
                    "topic": _ci_get(it, "Topic", "Name"),
                    "type": _ci_get(it, "Type"),
                    "current_value": _ci_get(it, "CurrentValue", "Value"),
                    "raw": it,
                })
        result[section.lower()] = rows
    extra = [k for k in data if k.lower() not in ("inputs", "outputs")]
    if extra:
        result["other_keys"] = extra  # type: ignore[assignment]
    return result


def run(args: argparse.Namespace) -> int:
    stamp = datetime.now().strftime("%Y%m%d-%H%M%S")
    out_dir = Path(args.out_dir)
    out_dir.mkdir(parents=True, exist_ok=True)
    base = out_dir / f"simrail-mqtt-{stamp}"

    client = MiniMqtt(args.host, args.port, f"simrail-probe-{stamp}")
    print(f"Connecting to {args.host}:{args.port} ...")
    if args.wait:
        print("  --wait: retrying every 0.2 s until the broker appears (start or load the session now).")
    while True:
        try:
            client.connect()
            break
        except (OSError, ConnectionError, TimeoutError) as e:
            if args.wait:
                client.disconnect()
                time.sleep(0.2)
                continue
            print(f"Connection failed: {e}")
            print("Check: game is in a session (not menu/depot), "
                  "Options > Controls > External input is ON, session restarted after toggling.")
            return 2
        except KeyboardInterrupt:
            return 1
    print("Connected. Subscribing to '#'.")
    client.subscribe("#")
    client.subscribe(RESPONSE_TOPIC)

    stats: Dict[str, TopicStats] = {}
    catalogs: List[Dict[str, Any]] = []
    raw_log = open(f"{base}.jsonl", "w", encoding="utf-8") if args.raw_log else None

    # Payload variants for the catalog query: plain text first, then 0x02-prefixed.
    variants = [("plain", args.request.encode()), ("0x02-prefixed", b"\x02" + args.request.encode())]
    variant_idx = 0
    working_variant: Optional[str] = None
    t0 = time.monotonic()
    deadline = t0 + args.duration
    last_req = 0.0
    sent_at = 0.0

    def send_request(now: float) -> None:
        nonlocal last_req, sent_at
        name, payload = variants[variant_idx]
        client.publish(REQUEST_TOPIC, payload)
        last_req = sent_at = now
        if args.live or not working_variant:
            print(f"  -> {REQUEST_TOPIC} ({name}): {args.request!r}")

    time.sleep(0.3)  # let SUBACKs and retained messages arrive first
    try:
        send_request(time.monotonic())
        while time.monotonic() < deadline:
            now = time.monotonic()
            for topic, payload, retain in client.poll():
                rel = time.monotonic() - t0
                kind, value = decode_payload(payload)
                stats.setdefault(topic, TopicStats()).add(rel, kind, value, payload, retain)
                if raw_log:
                    raw_log.write(json.dumps({"t": round(rel, 4), "topic": topic, "retain": retain,
                                              "kind": kind, "value": value, "hex": payload.hex()},
                                             ensure_ascii=False) + "\n")
                if topic == RESPONSE_TOPIC and isinstance(value, str):
                    cat = parse_catalog(value)
                    if cat is not None:
                        if not working_variant:
                            working_variant = variants[variant_idx][0]
                            print(f"  <- catalog received ({working_variant} request works): "
                                  f"{len(cat.get('inputs', []))} inputs, {len(cat.get('outputs', []))} outputs")
                        catalogs.append({"t": round(rel, 3), **cat})
                    elif args.live:
                        print(f"  <- {RESPONSE_TOPIC}: not JSON: {value[:120]!r}")
                elif args.live:
                    shown = value if not isinstance(value, str) else value[:100]
                    print(f"  [{rel:7.2f}] {topic} = {shown!r} ({kind}{', retained' if retain else ''})")

            # No answer to the first variant within 3 s -> try the next one.
            if not working_variant and now - sent_at > 3.0 and variant_idx + 1 < len(variants):
                variant_idx += 1
                print("  (no catalog answer yet, retrying with another payload format)")
                send_request(now)
            elif working_variant and args.repeat > 0 and now - last_req >= args.repeat:
                send_request(now)
            client.ping_if_needed()
    except KeyboardInterrupt:
        print("\nInterrupted, writing what was captured.")
    except (OSError, ConnectionError) as e:
        print(f"\nConnection lost: {e}. Writing what was captured.")
    finally:
        client.disconnect()
        if raw_log:
            raw_log.close()

    elapsed = time.monotonic() - t0
    write_reports(base, args, stats, catalogs, working_variant, elapsed)
    return 0


def write_reports(base: Path, args: argparse.Namespace, stats: Dict[str, TopicStats],
                  catalogs: List[Dict[str, Any]], working_variant: Optional[str], elapsed: float) -> None:
    latest = catalogs[-1] if catalogs else {}
    cat_rows: Dict[str, Dict[str, Any]] = {}
    for section in ("inputs", "outputs"):
        for row in latest.get(section, []):
            if row.get("topic"):
                cat_rows[row["topic"]] = {"section": section, **row}

    # How catalog values changed between repeated queries (useful for inputs, which are not pushed).
    catalog_changes: Dict[str, List[Any]] = {}
    for cat in catalogs:
        for section in ("inputs", "outputs"):
            for row in cat.get(section, []):
                t = row.get("topic")
                if not t:
                    continue
                vals = catalog_changes.setdefault(t, [])
                if not vals or vals[-1] != row.get("current_value"):
                    vals.append(row.get("current_value"))

    topics = sorted(set(stats) | set(cat_rows))
    table = []
    for t in topics:
        s = stats.get(t)
        c = cat_rows.get(t, {})
        table.append(OrderedDict([
            ("topic", t),
            ("category", t.split("/", 1)[0]),
            ("catalog_section", c.get("section", "")),
            ("catalog_type", c.get("type", "")),
            ("catalog_value", c.get("current_value", "")),
            ("catalog_value_changes", max(0, len(catalog_changes.get(t, [])) - 1)),
            ("pushed_count", s.count if s else 0),
            ("pushed_rate_hz", round(s.rate(), 2) if s else 0),
            ("retained", s.retained if s else False),
            ("payload_kinds", ";".join(f"{k}x{v}" for k, v in s.kinds.items()) if s else ""),
            ("last_value", _short(s.last_value) if s else ""),
            ("min", s.min if s and s.min is not None else ""),
            ("max", s.max if s and s.max is not None else ""),
            ("distinct_values", _short(json.dumps(s.distinct, ensure_ascii=False)
                                       + (" ..." if s.distinct_overflow else "")) if s else ""),
            ("last_hex", s.last_hex if s else ""),
        ]))

    report = {
        "generated": datetime.now().isoformat(timespec="seconds"),
        "broker": f"{args.host}:{args.port}",
        "duration_s": round(elapsed, 1),
        "catalog_request": args.request,
        "catalog_request_format": working_variant,
        "catalog_queries_answered": len(catalogs),
        "latest_catalog": latest,
        "catalog_value_history": {k: v for k, v in catalog_changes.items() if len(v) > 1},
        "topics": table,
    }
    json_path = Path(f"{base}.json")
    csv_path = Path(f"{base}.csv")
    json_path.write_text(json.dumps(report, ensure_ascii=False, indent=2, default=str), encoding="utf-8")
    with open(csv_path, "w", newline="", encoding="utf-8-sig") as f:
        w = csv.DictWriter(f, fieldnames=list(table[0].keys()) if table else ["topic"])
        w.writeheader()
        for row in table:
            w.writerow(row)

    # Console summary
    print()
    print(f"Captured {sum(s.count for s in stats.values())} messages on {len(stats)} topics "
          f"in {elapsed:.1f} s.")
    if not catalogs:
        print("No catalog answer on request_topics_response "
              "(both plain and 0x02-prefixed queries tried).")
    else:
        print(f"Catalog: {len(latest.get('inputs', []))} inputs, {len(latest.get('outputs', []))} outputs "
              f"(request format: {working_variant}).")
    by_cat: Dict[str, List[Dict[str, Any]]] = OrderedDict()
    for row in table:
        by_cat.setdefault(row["category"], []).append(row)
    for cat, rows in by_cat.items():
        pushed = sum(1 for r in rows if r["pushed_count"])
        print(f"  {cat:<40} {len(rows):4d} topics, {pushed:4d} pushed")
    not_pushed = [r["topic"] for r in table if r["catalog_section"] and not r["pushed_count"]]
    unlisted = [r["topic"] for r in table if not r["catalog_section"] and r["topic"] not in (RESPONSE_TOPIC, REQUEST_TOPIC)]
    print(f"In catalog but never pushed (poll-only): {len(not_pushed)}")
    print(f"Pushed but not in catalog: {len(unlisted)}" + (f" e.g. {unlisted[:5]}" if unlisted else ""))
    print(f"\nReport: {json_path}\nTable:  {csv_path}")
    if args.raw_log:
        print(f"Raw:    {base}.jsonl")


def main() -> int:
    ap = argparse.ArgumentParser(description="Read-only probe for SimRail's MQTT broker.")
    ap.add_argument("--host", default="127.0.0.1")
    ap.add_argument("--port", type=int, default=1883)
    ap.add_argument("--duration", type=float, default=30.0, help="capture time in seconds (default 30)")
    ap.add_argument("--request", default="all", help="catalog query: 'all' or a topic prefix")
    ap.add_argument("--repeat", type=float, default=0.0,
                    help="re-send the catalog query every N seconds (0 = once); "
                         "use this to watch input values, which the game does not push")
    ap.add_argument("--out-dir", default="mqtt-dumps")
    ap.add_argument("--raw-log", action="store_true", help="also write every message to a .jsonl file")
    ap.add_argument("--live", action="store_true", help="print every message as it arrives")
    ap.add_argument("--wait", action="store_true",
                    help="keep retrying until the broker appears, to catch whatever the game sends "
                         "right when a session starts")
    return run(ap.parse_args())


if __name__ == "__main__":
    sys.exit(main())
