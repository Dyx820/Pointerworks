from pathlib import Path
import json
import hashlib
import struct
import sys


ROOT = Path(sys.argv[1]).resolve() if len(sys.argv) > 1 else Path(__file__).resolve().parent.parent
CATALOG = json.loads((ROOT / "source" / "cursor-vectors.json").read_text(encoding="utf-8"))
ROLES = [role["name"] for role in CATALOG["roles"]]
ANIMATED = {role["name"] for role in CATALOG["roles"] if role["format"] == "ani"}
SYSTEM_FRAME_COUNT = CATALOG["animation"]["systemAnimation"]["frameCount"]
EXPECTED_SIZES = [32, 48, 64, 96]


def check_cur(path):
    data = path.read_bytes()
    reserved, kind, count = struct.unpack_from("<HHH", data)
    assert (reserved, kind, count) == (0, 2, 4), path
    sizes = []
    for index in range(count):
        width, height, _, _, hot_x, hot_y, length, offset = struct.unpack_from(
            "<BBBBHHII", data, 6 + index * 16
        )
        width = width or 256
        height = height or 256
        sizes.append(width)
        assert width == height and hot_x < width and hot_y < height, path
        assert offset + length <= len(data), path
    assert sizes == EXPECTED_SIZES, (path, sizes)


def check_ani(path):
    data = path.read_bytes()
    assert data[:4] == b"RIFF" and data[8:12] == b"ACON", path
    assert b"anih" in data and b"fram" in data and data.count(b"icon") == SYSTEM_FRAME_COUNT, path


def check_brand_icon(path):
    data = path.read_bytes()
    reserved, kind, count = struct.unpack_from("<HHH", data)
    assert (reserved, kind) == (0, 1), path
    sizes = []
    for index in range(count):
        width, height, _, _, _, _, length, offset = struct.unpack_from("<BBBBHHII", data, 6 + index * 16)
        sizes.append(width or 256)
        assert (height or 256) == (width or 256) and offset + length <= len(data), path
    assert sizes == [16, 24, 32, 48, 64, 128, 256], (path, sizes)


def check_brand_mark(path):
    from PIL import Image

    with Image.open(path) as image:
        assert image.format == "PNG" and image.size == (48, 48), (path, image.format, image.size)
        assert image.mode == "RGBA" and image.getpixel((0, 0))[3] == 0, (path, image.mode)


def check_pe_x64(path):
    data = path.read_bytes()
    pe_offset = struct.unpack_from("<I", data, 0x3C)[0]
    assert data[pe_offset:pe_offset + 4] == b"PE\0\0", path
    assert struct.unpack_from("<H", data, pe_offset + 4)[0] == 0x8664, path


def check_previous_resources():
    fingerprint = "2bf6aa4459f0e215426a2f5598bfb2ae42fecd373c3deb9ce50febccca583d34"
    previous = ROOT / "source" / "cursor-vectors.previous.json"
    revision = ROOT / "revisions" / fingerprint
    current_hash = hashlib.sha256((ROOT / "source" / "cursor-vectors.json").read_bytes()).hexdigest()
    if current_hash == fingerprint and not previous.exists() and not revision.exists():
        return
    assert previous.is_file() and hashlib.sha256(previous.read_bytes()).hexdigest() == fingerprint, "previous catalog missing or changed"
    assert revision.is_dir(), "previous-version resource directory missing"
    expected = {"source/cursor-vectors.json", "source/cursor-render-styles.json", "source/codex-original-cursor.png"}
    expected.update("cursors/" + role + (".ani" if role in ANIMATED else ".cur") for role in ROLES)
    files = {path.relative_to(revision).as_posix(): path for path in revision.rglob("*") if path.is_file()}
    assert set(files) == expected, "previous-version resources must contain exactly 20 owned data files"
    canonical = "".join(name.replace("/", "\\") + "\0" + hashlib.sha256(files[name].read_bytes()).hexdigest() + "\n" for name in sorted(files))
    assert hashlib.sha256(canonical.encode("utf-8")).hexdigest() == "7e03d442860d69925bcfa60adaa885781ecba5d570499eeb5aaabf4f96cc2b2c", "previous-version resource checksum failed"


def main():
    check_previous_resources()
    icon = ROOT / "source" / "Pointerworks.ico"
    assert icon.is_file(), icon
    check_brand_icon(icon)
    mark = ROOT / "source" / "Pointerworks-mark.png"
    assert mark.is_file(), mark
    check_brand_mark(mark)

    for role in ROLES:
        path = ROOT / "cursors" / (role + (".ani" if role in ANIMATED else ".cur"))
        assert path.is_file(), path
        check_ani(path) if role in ANIMATED else check_cur(path)

    assert not (ROOT / "frames").exists(), "global click-animation frames must not ship"

    exe = ROOT / "CodexCursorMelodyPink.exe"
    check_pe_x64(exe)
    executables = {path.relative_to(ROOT).as_posix() for path in ROOT.rglob("*")
                   if path.is_file() and path.suffix.lower() == ".exe"}
    assert executables == {"CodexCursorMelodyPink.exe", "NativeUninstall.exe"}, (
        "unexpected or missing executable in the portable package", executables
    )
    launchers = list(ROOT.glob("*.cmd"))
    names = {launcher.name for launcher in launchers}
    assert "启动 Pointerworks.cmd" in names, "the neutral portable launcher is missing"
    assert "安装 Pointerworks 并开机启动.cmd" in names, "the optional startup launcher is missing"
    assert "启动 Pointloom.cmd" not in names and "安装 Pointloom 并开机启动.cmd" not in names, "old-brand launchers must not ship"
    assert "启动 NimblePoint.cmd" not in names, "a legacy-branded launcher remains in the package"
    assert "启动 少女粉鼠标.cmd" not in names, "a retired pink-branded launcher remains in the package"
    assert "安装 少女粉鼠标并开机启动.cmd" not in names, "a retired pink-branded launcher remains in the package"
    for launcher in launchers:
        assert "CodexCursorMelodyPink.exe" in launcher.read_text(encoding="utf-8"), launcher

    for suffix in ("*.py", "*.cs", "*.md", "*.cmd"):
        for path in ROOT.rglob(suffix):
            assert "C:\\Users\\86188" not in path.read_text(encoding="utf-8"), path

    total = sum(path.stat().st_size for path in ROOT.rglob("*") if path.is_file())
    print("PASS")
    print(f"system_roles={len(ROLES)}")
    print("global_click_animation_frames=0")
    print("dpi_sizes=32,48,64,96")
    print("pe_machine=x64")
    print(f"package_bytes={total}")


if __name__ == "__main__":
    try:
        main()
    except Exception as error:
        print(f"FAIL: {error}", file=sys.stderr)
        raise
