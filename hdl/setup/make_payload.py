import os
import sys
import zipfile

src, dst = sys.argv[1], sys.argv[2]
count = 0
with zipfile.ZipFile(dst, "w", zipfile.ZIP_DEFLATED, compresslevel=9) as z:
    for base, _dirs, files in os.walk(src):
        for name in files:
            full = os.path.join(base, name)
            rel = os.path.relpath(full, src).replace(os.sep, "/")
            z.write(full, rel)
            count += 1
print(f"payload: {count} files -> {os.path.getsize(dst)} bytes")
