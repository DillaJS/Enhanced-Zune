"""Rebuild the approved theme variants from a local, sanitized resource DLL."""
from argparse import ArgumentParser
import ctypes
import hashlib
import io
import json
from pathlib import Path
from tempfile import TemporaryDirectory

import pefile
from PIL import Image, ImageOps

BASELINE = 'ABD55FBE8B2DA4524A2298111307D135130EE6F1EB90C8AC6ADD478E81A7B3BE'
FAMILIES = ('BASSBOOST', 'PODCAST.SPEED.DOWN', 'PODCAST.SPEED.UP')
STATES = ('OFF', 'HOVER', 'PRESSED', 'DISABLED')
SLIDESHOW = ('SLIDER.SLIDESHOW.FILLED.PNG', 'SLIDER.SLIDESHOW.TINKERBELL.PNG',
             'SLIDER.SLIDESHOW.TINKERBELL.HOVER.PNG')


def sha(data):
    return hashlib.sha256(data).hexdigest().upper()


def read_resources(image):
    with pefile.PE(data=image) as pe:
        leaves = {}
        for kind in pe.DIRECTORY_ENTRY_RESOURCE.entries:
            for resource in kind.directory.entries:
                identity = str(resource.name) if resource.name is not None else resource.id
                for language in resource.directory.entries:
                    entry = language.data.struct
                    leaves[(kind.id, identity, language.id)] = pe.get_data(entry.OffsetToData, entry.Size)
        native_sections = {section.Name: section.get_data() for section in pe.sections
                           if section.Name.rstrip(b'\0') != b'.rsrc'}
    return leaves, native_sections


def png(image):
    with io.BytesIO() as output:
        image.save(output, format='PNG', optimize=True)
        return output.getvalue()


def add_variants(leaves):
    # ButtonDark denotes dark ink on the light surface, and ButtonLight denotes light ink.
    music_controls = [f'{family}.{state}.PNG' for family in FAMILIES for state in STATES]
    result = {}
    for name in (*music_controls, *SLIDESHOW):
        stored = leaves[10, name, 1033]
        with Image.open(io.BytesIO(stored)) as source:
            original = source.convert('RGBA')
        if name in SLIDESHOW:
            dark_ink = ImageOps.invert(original.convert('RGB'))
        else:
            dark_ink = Image.new('RGB', original.size, '#000000')
        dark_ink.putalpha(original.getchannel('A'))
        result[10, 'BUTTONDARK.' + name, 1033] = png(dark_ink)
        result[10, 'BUTTONLIGHT.' + name, 1033] = stored
    return result


def write_resources(target, additions):
    api = ctypes.WinDLL('kernel32', use_last_error=True)
    api.BeginUpdateResourceW.argtypes = [ctypes.c_wchar_p, ctypes.c_bool]
    api.BeginUpdateResourceW.restype = ctypes.c_void_p
    api.UpdateResourceW.argtypes = [ctypes.c_void_p, ctypes.c_void_p, ctypes.c_wchar_p,
                                    ctypes.c_ushort, ctypes.c_void_p, ctypes.c_uint]
    api.EndUpdateResourceW.argtypes = [ctypes.c_void_p, ctypes.c_bool]
    handle = api.BeginUpdateResourceW(str(target), False)
    if not handle:
        raise ctypes.WinError(ctypes.get_last_error())
    try:
        for (kind, name, language), stored in additions.items():
            buffer = ctypes.create_string_buffer(stored)
            if not api.UpdateResourceW(handle, kind, name, language, buffer, len(stored)):
                raise ctypes.WinError(ctypes.get_last_error())
    except BaseException:
        api.EndUpdateResourceW(handle, True)
        raise
    if not api.EndUpdateResourceW(handle, False):
        raise ctypes.WinError(ctypes.get_last_error())


def main():
    parser = ArgumentParser(description=__doc__)
    parser.add_argument('source', type=Path, help='Exact sanitized R4 ZuneShellResources.dll')
    parser.add_argument('output', type=Path, help='New, staged resource DLL')
    args = parser.parse_args()
    raw = args.source.read_bytes()
    if sha(raw) != BASELINE:
        raise ValueError('Use the exact sanitized R4 resource DLL.')
    old, native_sections = read_resources(raw)
    additions = add_variants(old)
    expected = json.loads(Path(__file__).with_name('ThemeResourceHashes.json').read_text(encoding='utf-8'))
    if {name: sha(data) for (_, name, _), data in additions.items()} != expected:
        raise ValueError('Generated PNGs differ from the accepted variants.')
    if old.keys() & additions.keys():
        raise ValueError('A new variant collides with an existing resource.')

    with TemporaryDirectory(dir=args.output.parent) as staging:
        temporary = Path(staging) / 'ZuneShellResources.dll'
        temporary.write_bytes(raw)
        write_resources(temporary, additions)
        result = temporary.read_bytes()
        actual, final_sections = read_resources(result)
        if actual != old | additions or final_sections != native_sections:
            raise ValueError('The result changed an unrelated resource or PE section.')
        with args.output.open('xb') as output:
            output.write(result)
    print(f'{sha(result)}  {args.output}')


if __name__ == '__main__':
    main()
