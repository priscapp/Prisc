//! Where the lifted text bubbles sit: which is on top, how far each has been
//! dragged off its source line, and which one the pointer is on.
//!
//! Pure state, in virtual-desktop physical pixels. The app thread moves it
//! and the overlay paints from it, and both take a bubble's outline from
//! [`Bubbles::outline`], so what is drawn and what can be grabbed are one rect.

use std::sync::Arc;

use prisc_shared::geometry::{RectExt, ScreenPointF, ScreenRectF};

use super::{anim, OcrLine};

/// Height of a capital and depth of a descender in the overlay's font, as
/// fractions of the font size.
const CAPITAL: f32 = 0.73;
const DESCENDER: f32 = 0.21;
/// Space over a capital, under a descender, and left and right, as fractions of
/// [`padding_size`]. There is less under a descender than over a capital
/// because most lines are mostly letters without one, and those should look
/// centred. Single-spaced lines overlap a little, padding over padding, never
/// over each other's letters.
const PAD_TOP: f32 = 0.32;
const PAD_BOTTOM: f32 = 0.16;
/// Extra space over large text, as a fraction of how far it outgrows its
/// padding: the room for its descenders outgrows it too.
const TOP_BALANCE: f32 = 0.05;
const PAD_H: f32 = 0.33;
/// Font size up to which padding is in proportion to the text, in 100 % pixels.
const BODY_SIZE: f32 = 16.0;
/// Least space around ink that outgrows the above, such as an icon's or a
/// Chinese character's.
const MIN_PAD: f32 = 0.08;

/// Font sizes within this ratio of each other are one size. A line's is worked
/// out from ink measured in whole pixels, so equal lines come out a little
/// apart, and small text most of all.
const SAME_SIZE: f32 = 1.2;

/// How the overlay's own font sits on a source line, in virtual-desktop px.
#[derive(Debug, Clone, Copy, PartialEq)]
pub struct FontFit {
    pub size: f32,
    pub baseline: f32,
}

/// Every line's bubble. The text itself fills its line's rect exactly (see
/// `ui::components::ocr::show`); the bubble's height and padding come from the
/// font size instead, so that lines of one size get one shape of bubble
/// whichever letters are in them.
///
/// `dpi` is the scale of the monitor the text is on.
pub fn outlines(lines: &[(ScreenRectF, FontFit)], dpi: f32) -> Vec<ScreenRectF> {
    let mut by_size: Vec<usize> = (0..lines.len()).collect();
    by_size.sort_by(|&a, &b| lines[a].1.size.total_cmp(&lines[b].1.size));
    let mut out = vec![ScreenRectF::zero(); lines.len()];
    let mut rest = &by_size[..];
    while let Some(&smallest) = rest.first() {
        let limit = lines[smallest].1.size * SAME_SIZE;
        // At least the smallest itself, so that the loop always advances.
        let count = rest
            .iter()
            .take_while(|&&i| lines[i].1.size <= limit)
            .count()
            .max(1);
        let (group, larger) = rest.split_at(count);
        let size = lines[group[count / 2]].1.size;
        for &i in group {
            out[i] = outline(lines[i].0, lines[i].1.baseline, size, padding_size(size, dpi));
        }
        rest = larger;
    }
    out
}

/// The font size to take padding from: the text's own up to body size, and then
/// growing with its square root, because a headline needs more room than body
/// text but not in proportion.
fn padding_size(size: f32, dpi: f32) -> f32 {
    let body = BODY_SIZE * dpi.max(0.1);
    if size <= body {
        size
    } else {
        (size * body).sqrt()
    }
}

/// Whole pixels throughout, so that equal bubbles are also drawn equal.
fn outline(ink: ScreenRectF, baseline: f32, size: f32, padding: f32) -> ScreenRectF {
    let pad_h = (padding * PAD_H).round().max(3.0);
    let min_pad = (padding * MIN_PAD).round().max(1.0);
    let above = size * CAPITAL + padding * PAD_TOP + (size - padding) * TOP_BALANCE;
    let below = size * DESCENDER + padding * PAD_BOTTOM;
    let top = (baseline - above).round();
    let bottom = top + (above + below).round();
    ScreenRectF::from_exact(
        ink.left().round() - pad_h,
        top.min((ink.top() - min_pad).floor()),
        ink.right().round() + pad_h,
        bottom.max((ink.bottom() + min_pad).ceil()),
    )
}

#[derive(Debug, Clone, Copy, PartialEq)]
struct Drag {
    index: usize,
    /// What to add to the cursor position to get the bubble's offset.
    grab: (f32, f32),
}

/// One recognition's bubbles, indexed as `OcrOutcome::lines`.
#[derive(Debug, Clone, PartialEq)]
pub struct Bubbles {
    /// Where each bubble starts out, over its source line.
    outlines: Vec<ScreenRectF>,
    offsets: Vec<(f32, f32)>,
    /// Paint order, bottom to top.
    order: Vec<usize>,
    hovered: Option<usize>,
    drag: Option<Drag>,
}

impl Bubbles {
    /// `outlines` has one per line: see [`outlines`].
    pub fn new(outlines: Vec<ScreenRectF>) -> Self {
        let count = outlines.len();
        Self {
            outlines,
            offsets: vec![(0.0, 0.0); count],
            order: (0..count).collect(),
            hovered: None,
            drag: None,
        }
    }

    /// Line indices in paint order, bottom to top.
    pub fn order(&self) -> &[usize] {
        &self.order
    }

    /// Where the bubble is now.
    pub fn outline(&self, index: usize) -> ScreenRectF {
        let (r, (dx, dy)) = (self.outlines[index], self.offsets[index]);
        ScreenRectF::from_xy_size(r.left() + dx, r.top() + dy, r.width(), r.height())
    }

    /// How far the bubble has been dragged off its line.
    pub fn offset(&self, index: usize) -> (f32, f32) {
        self.offsets[index]
    }

    /// The bubble under the pointer; the dragged one for as long as a drag
    /// lasts, whatever the pointer crosses.
    pub fn hovered(&self) -> Option<usize> {
        self.drag.map(|d| d.index).or(self.hovered)
    }

    pub fn dragging(&self) -> bool {
        self.drag.is_some()
    }

    /// The topmost bubble at `p` that has finished rising at reveal time `t`.
    /// One still on its way in cannot be grabbed: it is not fully there yet.
    fn hit(&self, lines: &[OcrLine], region: ScreenRectF, t: f32, p: ScreenPointF) -> Option<usize> {
        self.order.iter().rev().copied().find(|&i| {
            let r = self.outline(i);
            let inside = p.x >= r.left() && p.x < r.right() && p.y >= r.top() && p.y < r.bottom();
            let rel_top = anim::line_rel_top(lines[i].rect.top(), region.top(), region.height());
            inside && anim::reveal_progress(t, rel_top) >= 1.0
        })
    }

    /// Follow the pointer: carry the dragged bubble along, or work out which
    /// one is hovered. Copies the state only when something changed, because
    /// this runs on every mouse move and the workers share the old one.
    pub fn track(this: &mut Arc<Self>, lines: &[OcrLine], region: ScreenRectF, t: f32, p: ScreenPointF) {
        if let Some(Drag {
            index,
            grab,
        }) = this.drag
        {
            let to = (p.x + grab.0, p.y + grab.1);
            if this.offsets[index] != to {
                Arc::make_mut(this).offsets[index] = to;
            }
            return;
        }
        let hovered = this.hit(lines, region, t, p);
        if this.hovered != hovered {
            Arc::make_mut(this).hovered = hovered;
        }
    }

    /// Press at `p`: the bubble there goes to the top of the pile and starts
    /// following the pointer. `false` when there is none.
    pub fn press(this: &mut Arc<Self>, lines: &[OcrLine], region: ScreenRectF, t: f32, p: ScreenPointF) -> bool {
        let Some(index) = this.hit(lines, region, t, p) else {
            return false;
        };
        let b = Arc::make_mut(this);
        b.order.retain(|&i| i != index);
        b.order.push(index);
        let (dx, dy) = b.offsets[index];
        b.hovered = Some(index);
        b.drag = Some(Drag {
            index,
            grab: (dx - p.x, dy - p.y),
        });
        true
    }

    /// Let go, leaving the bubble where it is. `false` when none was held.
    pub fn release(this: &mut Arc<Self>) -> bool {
        this.drag.is_some() && Arc::make_mut(this).drag.take().is_some()
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    /// Long after every bubble has finished rising.
    const SETTLED: f32 = 10.0;

    fn region() -> ScreenRectF {
        ScreenRectF::from_xy_size(0.0, 0.0, 400.0, 300.0)
    }

    /// Two lines close enough for their bubbles to overlap at y = 32.
    fn lines() -> Vec<OcrLine> {
        [10.0, 34.0]
            .map(|y| OcrLine {
                text: "text".into(),
                rect: ScreenRectF::from_xy_size(50.0, y, 100.0, 20.0),
            })
            .to_vec()
    }

    fn bubbles() -> Arc<Bubbles> {
        let pad = |l: OcrLine| l.rect.inflate(5.0, 3.0);
        Arc::new(Bubbles::new(lines().into_iter().map(pad).collect()))
    }

    /// Lines of one font size get one shape of bubble, whatever letters they
    /// hold and however their measured sizes wobble.
    #[test]
    fn lines_of_one_size_share_their_height_and_padding() {
        // Ink top and bottom, baseline, size: "ace", "Agy", "ABC", a headline.
        let lines = [
            (12.0, 20.0, 20.0, 14.6),
            (40.0, 53.0, 50.0, 13.5),
            (70.0, 80.0, 80.0, 14.0),
            (100.0, 135.0, 135.0, 48.0),
        ];
        let out = outlines(
            &lines.map(|(top, bottom, baseline, size)| {
                (
                    ScreenRectF::from_exact(50.0, top, 150.0, bottom),
                    FontFit {
                        size,
                        baseline,
                    },
                )
            }),
            1.0,
        );
        let shape = |i: usize| (out[i].height(), out[i].top() - lines[i].2, out[i].left(), out[i].right());
        assert_eq!(shape(0), shape(1));
        assert_eq!(shape(0), shape(2));
        assert!(out[3].height() > 2.0 * out[0].height(), "the headline keeps its own");
        for (o, l) in out.iter().zip(lines) {
            assert!(o.top() < l.0 && o.bottom() > l.1, "{o:?} does not hold its ink");
        }
    }

    /// A headline's padding grows, but by less than its text does; and what
    /// counts as body text follows the monitor's scale.
    #[test]
    fn padding_grows_slower_than_large_text() {
        let pad = |size: f32, dpi: f32| {
            let ink = ScreenRectF::from_exact(50.0, 200.0 - size * CAPITAL, 150.0, 200.0);
            let fit = FontFit {
                size,
                baseline: 200.0,
            };
            let o = outlines(&[(ink, fit)], dpi)[0];
            (ink.left() - o.left(), ink.top() - o.top())
        };
        let (body, large) = (pad(16.0, 1.0), pad(64.0, 1.0));
        assert!(large.0 > body.0 && large.0 < 2.5 * body.0, "{body:?} {large:?}");
        assert!(large.1 > body.1 && large.1 < 3.5 * body.1, "{body:?} {large:?}");
        let retina = pad(32.0, 2.0);
        assert_eq!(retina.0, (32.0 * PAD_H).round());
    }

    fn at(x: f32, y: f32) -> ScreenPointF {
        ScreenPointF::new(x, y)
    }

    #[test]
    fn a_click_raises_the_bubble_it_lands_on() {
        let (lines, mut b) = (lines(), bubbles());
        assert_eq!(
            b.hit(&lines, region(), SETTLED, at(60.0, 32.0)),
            Some(1),
            "the later line starts on top"
        );
        assert!(Bubbles::press(&mut b, &lines, region(), SETTLED, at(60.0, 20.0)));
        assert!(Bubbles::release(&mut b));
        assert_eq!(b.order(), [1, 0]);
        assert_eq!(
            b.hit(&lines, region(), SETTLED, at(60.0, 32.0)),
            Some(0),
            "the clicked one now wins the overlap"
        );
        assert_eq!(b.offset(0), (0.0, 0.0), "a click alone moves nothing");
    }

    #[test]
    fn a_drag_carries_its_bubble_and_a_second_one_continues_from_there() {
        let (lines, mut b) = (lines(), bubbles());
        for step in 1..=2 {
            let from = at(60.0 + 30.0 * (step - 1) as f32, 20.0);
            assert!(Bubbles::press(&mut b, &lines, region(), SETTLED, from));
            // Crossing the other bubble must not hand the drag over.
            Bubbles::track(&mut b, &lines, region(), SETTLED, at(60.0, 45.0));
            assert_eq!(b.hovered(), Some(0));
            Bubbles::track(&mut b, &lines, region(), SETTLED, at(from.x + 30.0, from.y));
            assert!(Bubbles::release(&mut b));
            assert_eq!(b.offset(0), (30.0 * step as f32, 0.0));
        }
        assert_eq!(b.offset(1), (0.0, 0.0));
        assert!(!b.dragging());
    }

    #[test]
    fn a_press_beside_the_bubbles_or_before_they_rise_grabs_nothing() {
        let (lines, mut b) = (lines(), bubbles());
        assert!(!Bubbles::press(&mut b, &lines, region(), SETTLED, at(300.0, 20.0)));
        assert!(!Bubbles::press(&mut b, &lines, region(), 0.0, at(60.0, 20.0)));
        assert!(!Bubbles::release(&mut b));
        assert_eq!(b.order(), [0, 1]);
    }

    /// The hosts compare this state to decide whether to repaint, and the
    /// workers hold the previous one.
    #[test]
    fn a_move_that_changes_nothing_does_not_copy() {
        let (lines, mut b) = (lines(), bubbles());
        Bubbles::track(&mut b, &lines, region(), SETTLED, at(60.0, 20.0));
        let before = b.clone();
        Bubbles::track(&mut b, &lines, region(), SETTLED, at(61.0, 20.0));
        assert!(Arc::ptr_eq(&before, &b));
    }
}
