"""Generates LZW test vectors from ISO 32000-2 7.4.4.2 (independent of the C# decoder).

Writes lzw_input.bin, lzw_early1.bin (EarlyChange 1) and lzw_early0.bin (EarlyChange 0).
Run: python make_lzw_vectors.py
"""
import random

CLEAR, EOD = 256, 257


def encode(data: bytes, early: int) -> bytes:
    out = []  # (code, width)
    table = {}
    nxt = 258
    width = 9

    def width_for(n):
        # Table with n entries: switch to the next width one code early when early == 1.
        w = 9
        while n + early >= (1 << w) and w < 12:
            w += 1
        return w

    out.append((CLEAR, 9))
    emitted = 0  # codes written since the last clear code

    def emit(code):
        nonlocal emitted
        out.append((code, width))
        emitted += 1
        # A decoder adds its table entry one code later than the encoder, so the width
        # for the following code follows the decoder's table size.
        return width_for(258 + emitted - 1)

    w = b""
    for byte in data:
        c = bytes([byte])
        wc = w + c
        if len(wc) == 1 or wc in table:
            w = wc
            continue
        width = emit(table[w] if len(w) > 1 else w[0])
        table[wc] = nxt
        nxt += 1
        if nxt >= 4094:
            out.append((CLEAR, width))
            table.clear()
            nxt = 258
            width = 9
            emitted = 0
        w = c
    if w:
        width = emit(table[w] if len(w) > 1 else w[0])
    out.append((EOD, width))

    bits, nbits, res = 0, 0, bytearray()
    for code, wd in out:
        bits = (bits << wd) | code
        nbits += wd
        while nbits >= 8:
            res.append((bits >> (nbits - 8)) & 0xFF)
            nbits -= 8
        bits &= (1 << nbits) - 1
    if nbits:
        res.append((bits << (8 - nbits)) & 0xFF)
    return bytes(res)


rng = random.Random(7)
data = bytes(rng.choice(b"abcdefghijklmnop") for _ in range(30000))
open("lzw_input.bin", "wb").write(data)
open("lzw_early1.bin", "wb").write(encode(data, 1))
open("lzw_early0.bin", "wb").write(encode(data, 0))
