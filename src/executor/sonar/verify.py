import hashlib
import os
from pathlib import Path
import stat
import sys

root, work = map(Path, sys.argv[1:])
expected = (work / 'expected.list').read_text().splitlines()
actual = []
def unreadable(error):
    raise error

for directory, directories, files in os.walk(root, onerror=unreadable):
    for name in directories + files:
        path = Path(directory) / name
        mode = path.lstat().st_mode
        if not (stat.S_ISDIR(mode) or stat.S_ISREG(mode)):
            raise SystemExit('scanner input is not a regular file or directory')
        if stat.S_ISREG(mode):
            actual.append(path.relative_to(root).as_posix())
if sorted(actual) != sorted(expected):
    raise SystemExit('scanner file inventory differs from manifest')
for line in (work / 'inputs.sha256').read_text().splitlines():
    checksum, relative = line.split('  ', 1)
    with (root / relative).open('rb') as source:
        if hashlib.file_digest(source, 'sha256').hexdigest() != checksum:
            raise SystemExit('scanner input checksum differs from manifest')
