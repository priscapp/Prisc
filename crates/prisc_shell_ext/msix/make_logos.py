"""Regenerates the sparse package's list-icon logos from the app icon.

Explorer draws the package logo (Square44x44Logo) for Prisc in the Open With list, at 16 px on a
96 DPI screen and larger as the scale grows. Shrinking one 44 px bitmap that far blurs it, so the
package also carries the app icon's own hand-drawn frames as targetsize variants, which Windows
picks through the package's resources.pri (built by makepri in build-rust.yml).

Run from the repository root after the app icon changes:
    python crates/prisc_shell_ext/msix/make_logos.py
Needs Pillow. Square150x150Logo.png is not generated: no list draws it small.
"""

from pathlib import Path

from PIL import Image

ROOT = Path(__file__).resolve().parents[3]
ICON = ROOT / "ui" / "Prisc.Ui" / "Assets" / "prisc-default.ico"
ASSETS = Path(__file__).resolve().parent / "Assets"

# the targetsize qualifiers Windows asks for, limited to the sizes the .ico draws by hand
TARGET_SIZES = [16, 20, 24, 32, 40, 48, 64, 72]


def frame(icon: Image.Image, size: int) -> Image.Image:
    icon.size = (size, size)
    image = icon.convert("RGBA")
    assert image.size == (size, size), f"{ICON.name} has no {size}px frame"
    return image


def main() -> None:
    icon = Image.open(ICON)
    available = icon.info["sizes"]
    for size in TARGET_SIZES:
        assert (size, size) in available, f"{ICON.name} has no {size}px frame"
        image = frame(icon, size)
        # plated (on the BackgroundColor, transparent here) and unplated look the same for this
        # package, but Explorer asks for either depending on the surface
        image.save(ASSETS / f"Square44x44Logo.targetsize-{size}.png", optimize=True)
        image.save(ASSETS / f"Square44x44Logo.targetsize-{size}_altform-unplated.png", optimize=True)

    # the unqualified file: what Windows reads when it does not consult resources.pri
    largest = max(available)
    frame(icon, largest[0]).resize((44, 44), Image.LANCZOS).save(ASSETS / "Square44x44Logo.png", optimize=True)


if __name__ == "__main__":
    main()
