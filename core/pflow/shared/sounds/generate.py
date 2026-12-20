"""Rebuild pFlow's original mono PCM cues and menu with Python 3, no dependencies."""
import argparse
import io
import json
import math
from pathlib import Path
import struct
import wave

ROOT = Path(__file__).resolve().parent
RATE = 48000
CHOICES = ["Classic", "Soft chime", "Pop", "Tick", "Bell"]


def sweep(t, duration, low, high):
    return math.sin(math.tau * t * (low + (high - low) * t / (2 * duration)))


def voice(name, end, t, length):
    if name == "Classic":
        return sweep(t, length, 880, 640) if end else sweep(t, length, 640, 880)
    if name == "Soft chime":
        notes = (784, 523) if end else (587, 880)
        # Two overlapping, rounded notes with their own fades.
        value = 0
        for offset, hz in zip((0, .038), notes):
            u = (t - offset) / .052
            if 0 < u < 1:
                value += math.sin(math.pi * u)**2 * math.sin(math.tau * hz * (t - offset))
        return value
    if name == "Pop":
        return sweep(t, length, 620, 290) if end else sweep(t, length, 370, 850)
    phase = math.tau * t
    if name == "Tick":
        hz = 860 if end else 1190
        return math.sin(phase * hz) + .24 * math.sin(phase * hz * 2.31)
    hz = 554 if end else 740
    return math.sin(phase * hz) + .29 * math.exp(-18*t) * math.sin(phase * hz * 2.01)


def render(name, end):
    ms = {"Tick": 52, "Pop": 74, "Bell": 148 if end else 90}.get(name, 90)
    n = RATE * ms // 1000
    samples = []
    for i in range(n):
        u = i / (n - 1)
        envelope = math.sin(math.pi * u)**2
        if name == "Soft chime":
            envelope = 1
        elif name == "Bell":
            envelope = math.sin(math.pi * min(u / .12, 1) / 2)**2 * (1-u)**2
        samples.append(envelope * voice(name, end, i / RATE, ms / 1000))
    rms = math.sqrt(sum(x*x for x in samples) / n)
    gain = .35 if name == "Classic" else .15 / rms
    pcm = [round(32767 * gain * x) for x in samples]
    assert pcm[0] == pcm[-1] == 0 and max(map(abs, pcm)) < 32767
    print(f"{name:11} {'end' if end else 'start':5} {ms:3} ms  "
          f"peak {20*math.log10(max(map(abs, pcm))/32768):6.2f} dBFS  "
          f"RMS {10*math.log10(sum(x*x for x in pcm)/n/32768**2):6.2f} dBFS")
    return struct.pack(f"<{n}h", *pcm)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--check", action="store_true", help="verify without writing")
    check = parser.parse_args().check
    files = {}
    choices = []
    for name in CHOICES:
        key = name.lower().replace(" ", "-")
        row = {"id": key, "name": name}
        for cue in ("start", "end"):
            row[cue] = f"{key}-{cue}.wav"
            data = io.BytesIO()
            with wave.open(data, "wb") as output:
                output.setparams((1, 2, RATE, 0, "NONE", ""))
                output.writeframes(render(name, cue == "end"))
            files[row[cue]] = data.getvalue()
        choices.append(row)
    files["sounds.json"] = (json.dumps(choices, indent=2) + "\n").encode()
    if check:
        actual = {p.name for p in ROOT.iterdir() if p.is_file() and p.name != "generate.py"}
        if actual != files.keys():
            raise SystemExit(f"Unexpected or missing files: {sorted(actual ^ files.keys())}")
    for name, data in files.items():
        if check:
            if (ROOT / name).read_bytes() != data:
                raise SystemExit(f"Rebuild {name}")
        else:
            (ROOT / name).write_bytes(data)


if __name__ == "__main__":
    main()
