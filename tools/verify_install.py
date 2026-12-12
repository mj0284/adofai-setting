# 릴리스 zip 안의 파일이 설치된 폴더에 똑같이(CRC 일치) 들어갔는지 확인합니다.
# 사용법: python -I verify_install.py <zip> <zip 안 접두어> <설치 폴더> [있는지만 볼 항목 정규식]
#   예) python -I verify_install.py mods.zip Mods/ "<게임>\Mods"
#   (설치기가 설치할 때 인터넷에서 최신판을 받아 바꾸는 파일은 CRC 대신 있는지만 확인)
import os
import re
import sys
import zipfile
import zlib


def long_path(p):
    p = os.path.abspath(p)
    if os.name == 'nt' and not p.startswith('\\\\?\\'):
        p = '\\\\?\\' + p
    return p


def crc_of(path):
    c = 0
    with open(long_path(path), 'rb') as f:
        for block in iter(lambda: f.read(1 << 20), b''):
            c = zlib.crc32(block, c)
    return c & 0xFFFFFFFF


def main():
    sys.stdout.reconfigure(encoding='utf-8', errors='replace')
    zip_path, prefix, root = sys.argv[1:4]
    exists_only = re.compile(sys.argv[4]) if len(sys.argv) > 4 and sys.argv[4] else None
    ok = missing = bad = 0
    with zipfile.ZipFile(zip_path) as z:
        for info in z.infolist():
            name = info.filename
            if name.endswith('/') or not name.startswith(prefix):
                continue
            target = os.path.join(root, name[len(prefix):].replace('/', os.sep))
            if not os.path.exists(long_path(target)):
                missing += 1
                print('MISSING', name)
            elif exists_only and exists_only.search(name):
                ok += 1
            elif crc_of(target) != info.CRC:
                bad += 1
                print('BAD', name)
            else:
                ok += 1
    print('%s %s: ok %d, missing %d, bad %d' % (os.path.basename(zip_path), prefix, ok, missing, bad))
    return 1 if (missing or bad or ok == 0) else 0


if __name__ == '__main__':
    sys.exit(main())
