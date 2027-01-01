"""Generate the neutral Windows cursor templates from the shared vector catalog."""

from pathlib import Path
import sys

from PIL import Image

sys.dont_write_bytecode = True

from cursor_vector_renderer import colorize_grayscale, save_application_icon, save_preview, write_cursor_set


SOURCE = Path(__file__).resolve().parent
PORTABLE = SOURCE.parent
FILL = (0, 0, 0)
EDGE = (255, 255, 255)
BRAND_FILL = (255, 232, 241)
BRAND_EDGE = (205, 67, 112)


write_cursor_set(PORTABLE / "cursors", FILL, EDGE)
save_preview(PORTABLE / "CodexCursorPreview.png", {"fill": FILL, "edge": EDGE})
save_application_icon(SOURCE / "Pointerworks.ico", FILL, EDGE)

reference = Image.open(SOURCE / "codex-original-cursor.png").convert("RGBA")
colorize_grayscale(reference, BRAND_FILL, BRAND_EDGE).save(SOURCE / "melody-pink-cursor.png")
cache_directory = SOURCE / "__pycache__"
if cache_directory.is_dir() and cache_directory.resolve().parent == SOURCE.resolve():
    for cache_file in cache_directory.glob("*.pyc"):
        cache_file.unlink()
    try:
        cache_directory.rmdir()
    except OSError:
        pass
