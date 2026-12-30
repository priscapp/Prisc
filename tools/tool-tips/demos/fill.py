"""Bucket Fill: click the blue button and only its background turns the current colour; then click
the sidebar and it fills around the rows in it. Each fill ends up selected, with its outline."""
from PIL import ImageChops

from common import *

BTN = (196, 114, 230, 128)                  # the button in the artwork, frame coordinates
SIDE = (10, 28, 66, 134)                    # the sidebar
P1 = (202, 124)                             # both clicks land on plain background
P2 = (54, 116)

_masks = {}


def _mask(img, pt):
    """The area of one flat colour around pt, as a mask. The artwork is drawn without antialiasing at
    the supersampled size, so an exact match is the whole of it."""
    if pt not in _masks:
        marked = img.copy()
        marker = (1, 254, 3)                # a colour the scene does not use
        ImageDraw.floodfill(marked, (int(P(pt[0])), int(P(pt[1]))), marker)
        r, g, b = marked.split()
        hit = [ch.point(lambda v, want=want: 255 if v == want else 0) for ch, want in zip((r, g, b), marker)]
        _masks[pt] = ImageChops.multiply(ImageChops.multiply(hit[0], hit[1]), hit[2])
    return _masks[pt]


def _crosshair(d, x, y, pressed=False):
    """The system crosshair the tool uses: a thin black cross with a white edge."""
    r = 7.5 if pressed else 8.5
    for w, c, e in ((2.6, WHITE, 0.8), (1.0, BLACK, 0)):
        line(d, (x - r - e, y), (x + r + e, y), c, w)
        line(d, (x, y - r - e), (x, y + r + e), c, w)


def _outline(d, box, radius):
    """The selected effect's outline: accent over white."""
    rrect(d, box, radius, outline=WHITE, width=2.4)
    x0, y0, x1, y1 = box
    rrect(d, (x0 + 0.6, y0 + 0.6, x1 - 0.6, y1 - 0.6), radius, outline=ACCENT, width=1.2)


def frames():
    sb = Storyboard()
    sb.add("open", OPEN)        # 0-2
    sb.add("press1", 2)         # 3-4
    sb.add("release1", 2)       # 5-6: filled on release, and back to Selection
    sb.add("hold1", 12)
    sb.add("travel", 10)        # to the sidebar, the tool picked again on the way
    sb.add("press2", 2)
    sb.add("release2", 2)
    sb.add("hold2", 15)
    out = []

    for i in range(sb.total):
        img, d = new_frame()
        masks = _mask(img, P1), _mask(img, P2)
        if i >= sb.start("release1"):
            img.paste(INK, (0, 0), masks[0])
        if i >= sb.start("release2"):
            img.paste(INK, (0, 0), masks[1])

        # --- the newest fill is selected until the next press
        if sb.start("release1") <= i < sb.start("press2"):
            _outline(d, BTN, 3)
        elif i >= sb.start("release2"):
            _outline(d, SIDE, 0)

        # --- pointer
        tool, pressed, pos = True, False, P1
        if sb.during(i, "press1"):
            pressed = True
        elif sb.start("release1") <= i < sb.start("travel"):
            tool = False
        elif sb.during(i, "travel"):
            k = i - sb.start("travel")
            pos, tool = travel(P1, P2, clamp01(k / 8)), k >= 3
        elif sb.during(i, "press2"):
            pos, pressed = P2, True
        elif i >= sb.start("release2"):
            pos, tool = P2, False

        for beat, at in (("press1", P1), ("press2", P2)):
            if i >= sb.start(beat):
                press_pulse(d, at[0], at[1], (i - sb.start(beat)) / 4)

        if tool:
            _crosshair(d, pos[0], pos[1], pressed)
        else:
            cursor(img, pos[0], pos[1])
        out.append(Frame(img))
    return out
