#!/usr/bin/env python3
# SimRailConnect - SimRailConnect WebSocket vs SimRail MQTT comparison
# SPDX-License-Identifier: Apache-2.0
# Copyright (c) 2026 rinnyanneko
"""
Record SimRailConnect's WebSocket telemetry and SimRail's built-in MQTT at the
same time, on one clock, and compare the quantities both of them provide:
agreement, update rate (messages and real value changes), and relative lag.

Read-only on both sides: the WebSocket client only sends `subscribe`; the MQTT
client only sends one catalog query to `request_topics`.

Usage:
  python simrail_compare.py                       # 60 s capture while driving
  python simrail_compare.py --duration 180 --ws-rate 20
  python simrail_compare.py --ws-url "ws://localhost:5556/ws?token=SECRET"

Drive during the capture (accelerate, brake, pass signals): lag can only be
measured on values that change.
"""

from __future__ import annotations

import argparse
import base64
import csv
import json
import math
import os
import socket
import struct
import sys
import threading
import time
from bisect import bisect_right
from datetime import datetime
from pathlib import Path
from typing import Any, Dict, List, Optional, Tuple
from urllib.parse import urlparse

sys.path.insert(0, str(Path(__file__).resolve().parent))
from simrail_mqtt_probe import (  # noqa: E402
    REQUEST_TOPIC, RESPONSE_TOPIC, MiniMqtt, decode_payload, parse_catalog,
)

# name, MQTT topic suffixes (any category, e.g. physics_output_163/...), WS field path, tolerance
PAIRS: List[Tuple[str, List[str], str, float]] = [
    ("speed (km/h)", ["velocity", "speedometer"], "train.velocity", 1.0),
    ("brake pipe (bar)", ["pipe_pressure"], "brakes.bp", 0.05),
    ("brake cylinder (bar)", ["brakecyl_pressure"], "brakes.bc", 0.05),
    ("supply/main reservoir (bar)", ["supply_pressure"], "brakes.sp", 0.05),
    ("line voltage (V)", ["supply_voltage"], "electrical.voltage", 50.0),
    ("odometer", ["odometer"], "train.distanceDriven", 1.0),
    ("next signal distance (m)", ["trainset/next_signal_distance"], "signals.distanceMeters", 5.0),
    ("next signal speed (km/h)", ["trainset/next_signal_speed"], "signals.speedLimitKmh", 0.5),
    ("speed after next signal (km/h)", ["trainset/next_signal_next_speed"], "signals.nextSpeedLimitKmh", 0.5),
    ("clock seconds", ["physics_output_general/time_seconds"], "environment.seconds", 0.5),
    ("SHP active", ["shp_lamp", "shp"], "safety.shp", 0.5),
    ("CA / alerter active", ["ca_lamp", "alerter_lit"], "safety.ca", 0.5),
]

Sample = Tuple[float, Any]  # (perf_counter seconds, value)

# Step-like values (clock, lamps, speed limits): no interpolation and no lag search,
# because a sawtooth or rarely switching value gives a meaningless best lag.
STEP_FIELDS = {"environment.seconds", "safety.shp", "safety.ca",
               "signals.speedLimitKmh", "signals.nextSpeedLimitKmh"}


def clean(v: Any) -> Any:
    """Numbers as float, sentinels ("no target" / "unlimited") as the string 'none'."""
    if isinstance(v, bool):
        return 1.0 if v else 0.0
    if v is None:
        return "none"
    if isinstance(v, (int, float)):
        f = float(v)
        if math.isnan(f) or abs(f) >= 1e30 or abs(f - 32767) < 0.5:
            return "none"
        return f
    return v


# --------------------------------------------------------------------------
# Minimal WebSocket client (RFC 6455, text frames)
# --------------------------------------------------------------------------

class MiniWs:
    def __init__(self, url: str, timeout: float = 5.0):
        u = urlparse(url)
        if u.scheme != "ws":
            raise ValueError("only ws:// URLs are supported")
        self.host = u.hostname or "localhost"
        self.port = u.port or 80
        self.path = (u.path or "/") + (f"?{u.query}" if u.query else "")
        self.sock = socket.create_connection((self.host, self.port), timeout=timeout)
        key = base64.b64encode(os.urandom(16)).decode()
        req = (f"GET {self.path} HTTP/1.1\r\nHost: {self.host}:{self.port}\r\n"
               f"Upgrade: websocket\r\nConnection: Upgrade\r\n"
               f"Sec-WebSocket-Key: {key}\r\nSec-WebSocket-Version: 13\r\n\r\n")
        self.sock.sendall(req.encode())
        buf = b""
        while b"\r\n\r\n" not in buf:
            chunk = self.sock.recv(4096)
            if not chunk:
                raise ConnectionError("server closed during handshake")
            buf += chunk
        head, _, rest = buf.partition(b"\r\n\r\n")
        status = head.split(b"\r\n", 1)[0].decode(errors="replace")
        if " 101 " not in status + " ":
            raise ConnectionError(f"handshake refused: {status}")
        self.buf = bytearray(rest)
        self.lock = threading.Lock()
        self.sock.settimeout(None)

    def send_text(self, text: str) -> None:
        self._send_frame(0x1, text.encode("utf-8"))

    def _send_frame(self, opcode: int, data: bytes) -> None:
        n = len(data)
        head = bytearray([0x80 | opcode])
        if n < 126:
            head.append(0x80 | n)
        elif n < 65536:
            head.append(0x80 | 126)
            head += struct.pack(">H", n)
        else:
            head.append(0x80 | 127)
            head += struct.pack(">Q", n)
        mask = os.urandom(4)
        head += mask
        masked = bytes(b ^ mask[i % 4] for i, b in enumerate(data))
        with self.lock:
            self.sock.sendall(bytes(head) + masked)

    def _read(self, n: int) -> bytes:
        while len(self.buf) < n:
            chunk = self.sock.recv(65536)
            if not chunk:
                raise ConnectionError("server closed the connection")
            self.buf += chunk
        out = bytes(self.buf[:n])
        del self.buf[:n]
        return out

    def recv_text(self) -> Optional[str]:
        """Next complete text message, or None when the server closes."""
        parts: List[bytes] = []
        while True:
            b0, b1 = self._read(2)
            opcode = b0 & 0x0F
            n = b1 & 0x7F
            if n == 126:
                n = struct.unpack(">H", self._read(2))[0]
            elif n == 127:
                n = struct.unpack(">Q", self._read(8))[0]
            mask = self._read(4) if b1 & 0x80 else None
            data = self._read(n)
            if mask:
                data = bytes(b ^ mask[i % 4] for i, b in enumerate(data))
            if opcode == 0x8:
                return None
            if opcode == 0x9:
                self._send_frame(0xA, data)
                continue
            if opcode in (0x1, 0x0):
                parts.append(data)
                if b0 & 0x80:
                    return b"".join(parts).decode("utf-8", "replace")

    def close(self) -> None:
        try:
            self._send_frame(0x8, b"")
            self.sock.close()
        except OSError:
            pass


# --------------------------------------------------------------------------
# Recorders
# --------------------------------------------------------------------------

class Recorder:
    def __init__(self) -> None:
        self.mqtt: Dict[str, List[Sample]] = {}
        self.ws: List[Tuple[float, Dict[str, Any]]] = []
        self.ws_meta: Dict[str, Any] = {}
        self.catalog: Optional[Dict[str, Any]] = None
        self.errors: List[str] = []
        self.stop = threading.Event()
        self.raw = None  # optional JSONL file handle
        self.raw_lock = threading.Lock()

    def log(self, rec: Dict[str, Any]) -> None:
        if self.raw:
            with self.raw_lock:
                self.raw.write(json.dumps(rec, ensure_ascii=False, default=str) + "\n")


def mqtt_thread(rec: Recorder, host: str, port: int, t0: float) -> None:
    client = MiniMqtt(host, port, f"simrail-compare-{int(time.time())}")
    try:
        client.connect()
        client.subscribe("#")
        client.publish(REQUEST_TOPIC, b"all")
        while not rec.stop.is_set():
            for topic, payload, _ in client.poll():
                now = time.perf_counter()
                _, value = decode_payload(payload)
                if topic == RESPONSE_TOPIC:
                    if rec.catalog is None and isinstance(value, str):
                        rec.catalog = parse_catalog(value)
                    continue
                if topic == REQUEST_TOPIC:
                    continue
                rec.mqtt.setdefault(topic, []).append((now, value))
                rec.log({"t": round(now - t0, 4), "src": "mqtt", "topic": topic, "value": value})
            client.ping_if_needed()
    except (OSError, ConnectionError, TimeoutError) as e:
        rec.errors.append(f"MQTT: {e}")
    finally:
        client.disconnect()


def ws_connect(url: str) -> Tuple[MiniWs, str]:
    try:
        return MiniWs(url), url
    except ConnectionRefusedError:
        u = urlparse(url)
        base_port = u.port or 80
        for p in range(base_port + 1, base_port + 10):  # SimRailConnect falls back to the next nine ports
            alt = url.replace(f":{base_port}", f":{p}", 1)
            try:
                return MiniWs(alt), alt
            except ConnectionRefusedError:
                continue
        raise


def ws_thread(rec: Recorder, url: str, rate: int, t0: float) -> None:
    try:
        ws, used = ws_connect(url)
    except (OSError, ConnectionError, ValueError) as e:
        rec.errors.append(f"WebSocket: {e}")
        return
    rec.ws_meta["url"] = used
    ws.sock.settimeout(0.5)
    try:
        ws.send_text(json.dumps({"type": "subscribe", "id": "compare", "channels": ["full"], "rateHz": rate}))
        while not rec.stop.is_set():
            try:
                text = ws.recv_text()
            except socket.timeout:
                continue
            if text is None:
                rec.errors.append("WebSocket: server closed the connection")
                break
            now = time.perf_counter()
            try:
                msg = json.loads(text)
            except ValueError:
                continue
            mtype = msg.get("type")
            if mtype == "state" and isinstance(msg.get("data"), dict):
                rec.ws.append((now, msg["data"]))
                rec.log({"t": round(now - t0, 4), "src": "ws", "seq": msg.get("seq"), "data": msg["data"]})
            elif mtype in ("hello", "ack"):
                rec.ws_meta[mtype] = msg
            elif mtype == "error":
                rec.errors.append(f"WebSocket error: {msg}")
    except (OSError, ConnectionError) as e:
        rec.errors.append(f"WebSocket: {e}")
    finally:
        ws.close()


# --------------------------------------------------------------------------
# Analysis
# --------------------------------------------------------------------------

def ws_path(data: Dict[str, Any], path: str) -> Any:
    cur: Any = data
    for key in path.split("."):
        if not isinstance(cur, dict):
            return None
        lower = {k.lower(): v for k, v in cur.items()}
        cur = lower.get(key.lower())
    return cur


def pick_mqtt_topic(mqtt: Dict[str, List[Sample]], suffixes: List[str]) -> Optional[str]:
    for suffix in suffixes:  # suffix order = preference
        matches = [t for t in mqtt if t == suffix or t.endswith("/" + suffix)]
        if matches:
            return max(matches, key=lambda t: len(mqtt[t]))
    return None


def value_at(times: List[float], vals: List[Any], t: float) -> Any:
    i = bisect_right(times, t) - 1
    return vals[i] if i >= 0 else None


def value_interp(times: List[float], vals: List[Any], t: float) -> Any:
    """Linear interpolation between numeric samples (removes push-interval quantisation from lag search)."""
    i = bisect_right(times, t) - 1
    if i < 0:
        return None
    a = vals[i]
    if i + 1 < len(vals) and isinstance(a, float) and isinstance(vals[i + 1], float):
        t1, t2 = times[i], times[i + 1]
        if t2 > t1:
            return a + (vals[i + 1] - a) * (t - t1) / (t2 - t1)
    return a


def changes(samples: List[Sample]) -> int:
    n, last = 0, object()
    for _, v in samples:
        if v != last:
            n += 1
            last = v
    return max(0, n - 1)


def analyse_pair(m: List[Sample], w: List[Sample], tol: float, grid: float, max_lag: float,
                 rec_end: float, step: bool) -> Dict[str, Any]:
    out: Dict[str, Any] = {}
    if not m or not w:
        return out
    mt, mv = [s[0] for s in m], [s[1] for s in m]
    wt, wv = [s[0] for s in w], [s[1] for s in w]
    # Values are held until the next message, so a rarely pushed topic stays valid to the end.
    start, end = max(mt[0], wt[0]), rec_end
    if end - start < grid * 3:
        out["note"] = "too little overlap"
        return out

    grid_ts = [start + i * grid for i in range(int((end - start) / grid))]
    both_num = within = none_both = none_mismatch = 0
    diffs: List[float] = []
    for t in grid_ts:
        a, b = value_at(mt, mv, t), value_at(wt, wv, t)
        if isinstance(a, float) and isinstance(b, float):
            both_num += 1
            d = abs(a - b)
            diffs.append(d)
            within += d <= tol
        elif a == "none" and b == "none":
            none_both += 1
        else:
            none_mismatch += 1
    out["grid_points"] = len(grid_ts)
    known = both_num + none_both + none_mismatch
    if known:
        # "none" on both sides (no target / unlimited) counts as agreement.
        out["within_tolerance_pct"] = round(100.0 * (within + none_both) / known, 1)
    if diffs:
        diffs.sort()
        out["mean_abs_diff"] = round(sum(diffs) / len(diffs), 4)
        out["p95_abs_diff"] = round(diffs[int(0.95 * (len(diffs) - 1))], 4)
        out["max_abs_diff"] = round(diffs[-1], 4)
    out["both_none_points"] = none_both
    out["one_side_none_points"] = none_mismatch

    # Lag: shift WS against MQTT in 10 ms steps; positive = WS lags MQTT.
    if step:
        out["lag_ms_ws_minus_mqtt"] = "n/a (step value)"
    elif changes(m) >= 3 and changes(w) >= 3:
        best: Optional[Tuple[float, float, float]] = None
        step = 0.01
        for k in range(-int(max_lag / step), int(max_lag / step) + 1):
            lag = k * step
            errs = []
            hits = 0
            for t in grid_ts[::2]:
                a, b = value_interp(mt, mv, t), value_interp(wt, wv, t + lag)
                if isinstance(a, float) and isinstance(b, float):
                    errs.append(abs(a - b))
                    hits += abs(a - b) <= tol
            if len(errs) >= 10:
                e = sum(errs) / len(errs)
                if best is None or e < best[1]:
                    best = (lag, e, 100.0 * hits / len(errs))
        if best:
            out["lag_ms_ws_minus_mqtt"] = round(best[0] * 1000)
            out["mean_abs_diff_at_best_lag"] = round(best[1], 4)
            out["within_tolerance_pct_at_best_lag"] = round(best[2], 1)
    else:
        out["lag_ms_ws_minus_mqtt"] = "n/a (value did not change enough)"
    return out


def main() -> int:
    ap = argparse.ArgumentParser(description="Compare SimRailConnect WebSocket telemetry with SimRail MQTT.")
    ap.add_argument("--ws-url", default="ws://localhost:5556/ws")
    ap.add_argument("--ws-rate", type=int, default=20, help="WebSocket subscribe rate in Hz (server max 20)")
    ap.add_argument("--mqtt-host", default="127.0.0.1")
    ap.add_argument("--mqtt-port", type=int, default=1883)
    ap.add_argument("--duration", type=float, default=60.0)
    ap.add_argument("--grid-ms", type=float, default=50.0, help="alignment grid for comparison (default 50 ms)")
    ap.add_argument("--max-lag-ms", type=float, default=1500.0)
    ap.add_argument("--raw-log", action="store_true", help="write every message from both sides to .jsonl")
    ap.add_argument("--out-dir", default="mqtt-dumps")
    args = ap.parse_args()

    out_dir = Path(args.out_dir)
    out_dir.mkdir(parents=True, exist_ok=True)
    base = out_dir / f"simrail-compare-{datetime.now().strftime('%Y%m%d-%H%M%S')}"

    # Fail fast: without SimRailConnect there is nothing to compare against.
    try:
        probe_ws, probe_url = ws_connect(args.ws_url)
        probe_ws.close()
        print(f"SimRailConnect WebSocket found at {probe_url}.")
    except (OSError, ConnectionError, ValueError) as e:
        print(f"Cannot reach SimRailConnect at {args.ws_url} (or the next nine ports): {e}")
        print("  Is MelonLoader installed in the SimRail folder that is running, with SimRailConnect.dll in Mods?")
        print("  The MelonLoader console/log prints the WebSocket URL when the mod starts.")
        return 2

    rec = Recorder()
    if args.raw_log:
        rec.raw = open(f"{base}.jsonl", "w", encoding="utf-8")
    t0 = time.perf_counter()
    threads = [
        threading.Thread(target=mqtt_thread, args=(rec, args.mqtt_host, args.mqtt_port, t0), daemon=True),
        threading.Thread(target=ws_thread, args=(rec, args.ws_url, args.ws_rate, t0), daemon=True),
    ]
    for th in threads:
        th.start()
    print(f"Recording {args.duration:.0f} s: MQTT {args.mqtt_host}:{args.mqtt_port} + WebSocket {args.ws_url} "
          f"({args.ws_rate} Hz). Drive, brake and pass some signals.")
    try:
        end = t0 + args.duration
        next_status = t0 + 10
        while time.perf_counter() < end and any(th.is_alive() for th in threads):
            time.sleep(0.2)
            if time.perf_counter() >= next_status:
                next_status += 10
                print(f"  {time.perf_counter() - t0:5.0f} s: MQTT {sum(len(v) for v in rec.mqtt.values())} msgs, "
                      f"WS {len(rec.ws)} states")
    except KeyboardInterrupt:
        print("\nInterrupted, analysing what was captured.")
    rec.stop.set()
    for th in threads:
        th.join(timeout=2)
    if rec.raw:
        rec.raw.close()
    elapsed = time.perf_counter() - t0
    for e in rec.errors:
        print(f"  ! {e}")
    if not rec.ws or not rec.mqtt:
        print(f"Not enough data to compare (MQTT topics: {len(rec.mqtt)}, WS states: {len(rec.ws)}).")
        if not rec.ws:
            print("  WebSocket: is SimRailConnect loaded and the train active? Check the MelonLoader log for the URL.")
        if not rec.mqtt:
            print("  MQTT: External input ON, in a session, session restarted after toggling?")
        return 2

    ws_inactive = sum(1 for _, d in rec.ws if not d.get("isActive", True))
    grid = args.grid_ms / 1000.0
    results = []
    used_topics = set()
    for name, suffixes, path, tol in PAIRS:
        topic = pick_mqtt_topic(rec.mqtt, suffixes)
        w = [(t, clean(ws_path(d, path))) for t, d in rec.ws if d.get("isActive", True)]
        w = [s for s in w if s[1] is not None]
        m = [(t, clean(v)) for t, v in rec.mqtt.get(topic, [])] if topic else []
        if topic:
            used_topics.add(topic)
        row: Dict[str, Any] = {
            "quantity": name, "mqtt_topic": topic or "(not pushed)", "ws_field": path,
            "tolerance": tol,
            "mqtt_msgs_per_s": round(len(m) / elapsed, 2), "mqtt_changes_per_s": round(changes(m) / elapsed, 2),
            "ws_msgs_per_s": round(len(w) / elapsed, 2), "ws_changes_per_s": round(changes(w) / elapsed, 2),
            "mqtt_last": m[-1][1] if m else None, "ws_last": w[-1][1] if w else None,
        }
        row.update(analyse_pair(m, w, tol, grid, args.max_lag_ms / 1000.0, t0 + elapsed, path in STEP_FIELDS))
        results.append(row)

    last_ws = rec.ws[-1][1] if rec.ws else {}
    sig = last_ws.get("signals") or {}
    ws_only_signal = {k: sig.get(k) for k in ("name", "signalType", "color", "colorSource", "trackId") if k in sig}
    mqtt_only = sorted(t for t in rec.mqtt if t not in used_topics)

    report = {
        "generated": datetime.now().isoformat(timespec="seconds"),
        "duration_s": round(elapsed, 1),
        "ws": {**rec.ws_meta, "states": len(rec.ws), "inactive_states": ws_inactive, "rate_hz_requested": args.ws_rate},
        "mqtt": {"topics_pushed": len(rec.mqtt), "messages": sum(len(v) for v in rec.mqtt.values())},
        "errors": rec.errors,
        "pairs": results,
        "ws_only_signal_fields_last": ws_only_signal,
        "mqtt_only_topics_pushed": mqtt_only,
    }
    Path(f"{base}.json").write_text(json.dumps(report, ensure_ascii=False, indent=2, default=str), encoding="utf-8")
    cols = ["quantity", "mqtt_topic", "ws_field", "mqtt_msgs_per_s", "mqtt_changes_per_s", "ws_msgs_per_s",
            "ws_changes_per_s", "within_tolerance_pct", "mean_abs_diff", "p95_abs_diff", "max_abs_diff",
            "lag_ms_ws_minus_mqtt", "within_tolerance_pct_at_best_lag", "mean_abs_diff_at_best_lag", "one_side_none_points", "mqtt_last", "ws_last", "note"]
    with open(f"{base}.csv", "w", newline="", encoding="utf-8-sig") as f:
        wr = csv.DictWriter(f, fieldnames=cols, extrasaction="ignore")
        wr.writeheader()
        for r in results:
            wr.writerow(r)

    # Aligned time series for plotting (one column per side and quantity).
    with open(f"{base}-timeseries.csv", "w", newline="", encoding="utf-8-sig") as f:
        series = []
        for name, suffixes, path, _ in PAIRS:
            topic = pick_mqtt_topic(rec.mqtt, suffixes)
            m = [(t, clean(v)) for t, v in rec.mqtt.get(topic, [])] if topic else []
            w = [(t, clean(ws_path(d, path))) for t, d in rec.ws]
            series.append((f"{name} [mqtt]", [s[0] for s in m], [s[1] for s in m]))
            series.append((f"{name} [ws]", [s[0] for s in w], [s[1] for s in w]))
        wr2 = csv.writer(f)
        wr2.writerow(["t_s"] + [s[0] for s in series])
        t = t0
        while t <= t0 + elapsed:
            wr2.writerow([round(t - t0, 3)] + [value_at(ts, vs, t) if ts else "" for _, ts, vs in series])
            t += 0.1

    print(f"\nWS: {len(rec.ws)} states ({ws_inactive} inactive) from {rec.ws_meta.get('url')}; "
          f"MQTT: {report['mqtt']['messages']} msgs on {len(rec.mqtt)} topics; {elapsed:.0f} s.\n")
    hdr = (f"{'quantity':<32}{'MQTT chg/s':>11}{'WS chg/s':>10}{'match%':>8}{'mean|d|':>10}"
           f"{'lag ms':>9}{'match% @lag':>13}")
    print(hdr)
    print("-" * len(hdr))
    for r in results:
        lag = r.get("lag_ms_ws_minus_mqtt", "")
        lag_s = f"{lag:>9}" if isinstance(lag, int) else f"{'n/a':>9}"
        print(f"{r['quantity']:<32}{r['mqtt_changes_per_s']:>11}{r['ws_changes_per_s']:>10}"
              f"{str(r.get('within_tolerance_pct', '-')):>8}{str(r.get('mean_abs_diff', '-')):>10}{lag_s}"
              f"{str(r.get('within_tolerance_pct_at_best_lag', '-')):>13}"
              + ("" if r["mqtt_topic"] != "(not pushed)" else "   (no MQTT topic pushed)"))
    print("\nmatch%: share of time both sides agree within tolerance ('none' = no target/unlimited counts).")
    print("lag ms > 0: WebSocket is behind MQTT; < 0: WebSocket is ahead. match% @lag: agreement after removing lag.")
    if ws_only_signal:
        print(f"WS-only signal info (last): {ws_only_signal}")
    print(f"MQTT-only topics pushed: {len(mqtt_only)}")
    print(f"\nReport: {base}.json\nTable:  {base}.csv\nSeries: {base}-timeseries.csv")
    if args.raw_log:
        print(f"Raw:    {base}.jsonl")
    return 0


if __name__ == "__main__":
    sys.exit(main())
