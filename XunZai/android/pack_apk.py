"""把 classes.dex 塞进 aapt2 生成的 APK。"""
import sys
import zipfile
import shutil

apk, dex, dst = sys.argv[1], sys.argv[2], sys.argv[3]
shutil.copyfile(apk, dst)
with zipfile.ZipFile(dst, "a", zipfile.ZIP_DEFLATED) as z:
    z.write(dex, "classes.dex")
print("packed", dex, "->", dst)
