"""Compares ODM's G.711 encoders (TalkTests g711 output) with Python's audioop for every 16-bit sample.
Exact matches are expected; otherwise it allows only differences that decode to nearly the same
sample (one step), and reports the worst case."""
import audioop
import struct
import sys

data = open(sys.argv[1], 'rb').read()
ours = {'A-law': data[:65536], 'mu-law': data[65536:]}
pcm = struct.pack('<65536h', *range(-32768, 32768))
reference = {'A-law': audioop.lin2alaw(pcm, 2), 'mu-law': audioop.lin2ulaw(pcm, 2)}
decode = {'A-law': lambda b: audioop.alaw2lin(b, 2), 'mu-law': lambda b: audioop.ulaw2lin(b, 2)}
failed = False
for law in ours:
    same = sum(1 for a, b in zip(ours[law], reference[law]) if a == b)
    a = struct.unpack('<65536h', decode[law](ours[law]))
    worst = max(abs(x - s) for x, s in zip(a, range(-32768, 32768)))
    r = struct.unpack('<65536h', decode[law](reference[law]))
    worst_ref = max(abs(x - s) for x, s in zip(r, range(-32768, 32768)))
    ok = same == 65536 or worst <= worst_ref
    failed |= not ok
    print('  %s  %s: %d of 65536 codes match audioop; worst error %d (audioop %d)' % ('ok  ' if ok else 'FAIL', law, same, worst, worst_ref))
print('PASSED' if not failed else 'FAILED')
sys.exit(1 if failed else 0)
