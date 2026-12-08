"""Forward-encodes a PNG-predicted image (ISO 32000-2 7.4.4.4 / PNG spec filters) for the Predictor 15 test.
Prints C# byte arrays: the expected decoded rows and the filtered rows (tag byte + data)."""
import random

COLORS, COLUMNS = 3, 4
ROW = COLORS * COLUMNS
TAGS = [1, 2, 3, 4, 4, 0]


def paeth(a, b, c):
    p = a + b - c
    pa, pb, pc = abs(p - a), abs(p - b), abs(p - c)
    return a if pa <= pb and pa <= pc else (b if pb <= pc else c)


rng = random.Random(3)
rows = [[rng.randrange(256) for _ in range(ROW)] for _ in TAGS]
enc, picks = [], set()
for r, (row, tag) in enumerate(zip(rows, TAGS)):
    out = [tag]
    for x in range(ROW):
        a = row[x - COLORS] if x >= COLORS else 0
        b = rows[r - 1][x] if r else 0
        c = rows[r - 1][x - COLORS] if r and x >= COLORS else 0
        pred = [0, a, b, (a + b) // 2, paeth(a, b, c)][tag]
        if tag == 4 and len({a, b, c}) == 3:
            picks.add("a" if pred == a else "b" if pred == b else "c")
        out.append((row[x] - pred) & 255)
    enc.append(out)
print("paeth picks with distinct a,b,c:", picks)
fmt = lambda v: ", ".join(str(i) for i in v)
print("expected:", fmt([v for row in rows for v in row]))
print("encoded:", fmt([v for row in enc for v in row]))
