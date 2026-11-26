"""Regenerate assets/logo.ico + assets/logo.png for FluentMonitor.

The source art lives in the repo's tooling history as a single large PNG (the gradient
performance-dashboard icon). Pillow downsamples it to every size Windows asks for, so the
multi-resolution .ico is reproducible instead of hand-edited.

Usage:  python tools/make-icon.py <source.png>
"""
import sys
from pathlib import Path

from PIL import Image

ROOT = Path(__file__).resolve().parent.parent
ASSETS = ROOT / "assets"
ICO_SIZES = [(16, 16), (20, 20), (24, 24), (32, 32), (40, 40), (48, 48), (64, 64), (128, 128), (256, 256)]


def main() -> int:
    if len(sys.argv) != 2:
        print("usage: python tools/make-icon.py <source.png>")
        return 2
    src = Path(sys.argv[1])
    img = Image.open(src).convert("RGBA")
    # Square canvas: the art is a rounded badge already, so pad instead of cropping.
    side = max(img.size)
    canvas = Image.new("RGBA", (side, side), (0, 0, 0, 0))
    canvas.paste(img, ((side - img.width) // 2, (side - img.height) // 2))
    canvas = canvas.resize((256, 256), Image.LANCZOS)

    ASSETS.mkdir(parents=True, exist_ok=True)
    ico = ASSETS / "logo.ico"
    canvas.save(ico, format="ICO", sizes=ICO_SIZES)
    canvas.save(ASSETS / "logo.png", format="PNG")
    print(f"wrote {ico} ({ico.stat().st_size} bytes) and assets/logo.png")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
