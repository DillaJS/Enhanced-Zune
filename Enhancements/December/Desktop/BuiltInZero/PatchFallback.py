"""Apply the existing theme selector to the default Zero background branch."""
from argparse import ArgumentParser
import hashlib
from pathlib import Path
import struct

BASELINE = '4B92240FDBAAFFAA500A49B6FFE56C0A78C6772E0B177414FD6CFCAF41384B2A'
QUALIFIED = '8DE503147F60B9DF1A6D559D78367B760E52BFBCAB1D80DE22E1EF00A4977FE0'
SHARED_TABLE = 'E7447A6F9CEA3530192EFBE6FE8E330DF786A7310906C780FE3103F6A536254D'
READ = 163
STORE = 166
RESUME = 170


def sha(data):
    return hashlib.sha256(data).hexdigest().upper()


def jump(address):
    return struct.pack('<BI', 43, address)


def indexed_op(opcode, index):
    return struct.pack('<BH', opcode, index)


def apply(data, table):
    if sha(data) != BASELINE or sha(table) != SHARED_TABLE:
        raise ValueError('Use the exact supported, locally extracted STYLES.UIX and _DATATABLE.UIB.')
    object_start, object_end, lines_start, lines_end = struct.unpack_from('<4I', data, 8)
    original = data[object_start:object_end]
    # Use the existing slot assignment and continue at the original common return path.
    thunk = (original[READ:STORE] + indexed_op(26, 2987) + indexed_op(23, 1143) +
             indexed_op(26, 30) + original[STORE:RESUME] + jump(RESUME))
    code = original[:READ] + jump(len(original)) + bytes([37, 37]) + original[RESUME:] + thunk
    result = bytearray(data[:object_start] + code + data[object_end:])
    growth = len(thunk)
    struct.pack_into('<3I', result, 12, object_end + growth, lines_start + growth, lines_end + growth)
    if sha(result) != QUALIFIED:
        raise ValueError('Output differs from the qualified style leaf.')
    return result


def main():
    parser = ArgumentParser(description=__doc__)
    parser.add_argument('source', type=Path)
    parser.add_argument('shared_table', type=Path)
    parser.add_argument('output', type=Path)
    args = parser.parse_args()
    result = apply(args.source.read_bytes(), args.shared_table.read_bytes())
    with args.output.open('xb') as output:
        output.write(result)
    print(f'{QUALIFIED}  {args.output}')


if __name__ == '__main__':
    main()
