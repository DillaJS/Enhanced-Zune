"""Route an unset or invalid Zune interface scale to the existing Auto branch."""
from argparse import ArgumentParser
import hashlib
from pathlib import Path
import struct

BASELINE = '7E37D3722805BB2F44BCCE532A9C37B15161B7CD8BC121311C119DCDE12C5F12'
QUALIFIED = '3B8183A554AC41F11FBCC827DCB4D097012343FDD7ED47AA87F10C9FDD3134C8'
FALLBACK_FILE_OFFSET = 0x1ABED3
FALLBACK_RVA = 0x1B30D3
EXISTING_AUTO_RVA = 0x1B30BE
ORIGINAL = bytes.fromhex('B8 C0 00 00 00')


def apply(data):
    if hashlib.sha256(data).hexdigest().upper() != BASELINE:
        raise ValueError('Use the exact supported UIXRender.dll baseline.')
    start = FALLBACK_FILE_OFFSET
    end = start + len(ORIGINAL)
    if data[start:end] != ORIGINAL:
        raise ValueError('Unexpected native fallback instruction.')
    # Replace MOV EAX,192 with a relative jump to the original Auto branch.
    branch = b'\xE9' + struct.pack('<i', EXISTING_AUTO_RVA - (FALLBACK_RVA + len(ORIGINAL)))
    result = data[:start] + branch + data[end:]
    if hashlib.sha256(result).hexdigest().upper() != QUALIFIED:
        raise ValueError('Output differs from the qualified renderer.')
    return result


def main():
    parser = ArgumentParser(description=__doc__)
    parser.add_argument('source', type=Path, help='Read-only local baseline DLL')
    parser.add_argument('output', type=Path, help='New file in a staging directory')
    args = parser.parse_args()
    result = apply(args.source.read_bytes())
    with args.output.open('xb') as output:
        output.write(result)
    print(f'{QUALIFIED}  {args.output}')


if __name__ == '__main__':
    main()
