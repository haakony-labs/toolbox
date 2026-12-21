"""Splits a practice call into an agent file and a caller file for the call test.

The practice recordings pan the agent left and the caller right, but each voice is also heard on
the other side. A real call has them apart, so every 50 ms goes only to the louder side.
python3 split-practice.py <practice.wav> <agent.wav> <caller.wav>
"""
import struct
import sys
import wave

source, agent_file, caller_file = sys.argv[1:4]
with wave.open(source) as w:
    rate, frames = w.getframerate(), w.getnframes()
    samples = struct.unpack('<%dh' % (2 * frames), w.readframes(frames))
left, right = samples[0::2], samples[1::2]
agent, caller = [0] * frames, [0] * frames
window = int(0.05 * rate)
for i in range(0, frames, window):
    l = sum(x * x for x in left[i:i + window])
    r = sum(x * x for x in right[i:i + window])
    target, source_side = (agent, left) if l > r else (caller, right)
    target[i:i + window] = source_side[i:i + window]
for data, name in ((agent, agent_file), (caller, caller_file)):
    with wave.open(name, 'wb') as out:
        out.setnchannels(1)
        out.setsampwidth(2)
        out.setframerate(rate)
        out.writeframes(struct.pack('<%dh' % frames, *data))
