//! Which hosts draw the OCR overlay, and painting it.
//!
//! Two things share this module because they share one clock. The sweep
//! band travels down the selection while recognition runs, loops until the
//! outcome lands, then plays exactly one more pass as the reveal wave; each
//! recognised line's bubble starts rising the moment that wave's centre
//! crosses its top edge. Both are pure functions of the phase anchor's
//! elapsed time (`crate::ocr::anim`) rather than of any per-host clock,
//! which is what lets two monitors draw the same seam-crossing shape.
//!
//! The band was a fragment shader with a gaussian falloff and a rounded-rect
//! clip. egui has neither a scissor nor a shader here, so it is built as a
//! horizontal strip mesh instead: one row per sample across the band's
//! visible width, each row's x-extent the selection's rounded chord at that
//! height intersected with this monitor, each row's vertex alpha the
//! gaussian. Clamping the row edges rather than clipping them is what makes
//! two hosts tile a seam exactly.
//!
//! The geometry is authored in virtual-desktop physical pixels and converted
//! per host by [`Local`], because everything here can straddle a seam and a
//! straddling shape must come out the same physical size on both sides.

use std::sync::Arc;
use std::time::Instant;

use egui::epaint::TextShape;
use egui::{vec2, Color32, Context, FontFamily, FontId, Galley, Mesh, Painter, Pos2, Rect, Shadow, Shape, Stroke, StrokeKind, Vec2};

use crate::interaction::OcrState;
use crate::ocr::bubbles::{outlines, Bubbles, FontFit};
use crate::ocr::{anim, OcrLine, OcrOutcome};
use crate::ui::components::pill;
use crate::ui::components::{InputCtx, Local};
use crate::ui::egui_host::REPAINT_FLOOR;
use crate::ui::shared::{aabb_intersects, UiMonitor};
use prisc_shared::geometry::{RectExt, ScreenRect, ScreenRectF};

/// Peak opacity of the sweep band.
pub const SWEEP_ALPHA: f32 = 0.30;
/// Rows sampled across the band's visible width (±3.5σ). The band is a
/// smooth gradient over about a tenth of the region's height, so this is
/// far more than enough for the alpha ramp to read as continuous.
const ROWS: usize = 32;
/// Extra row pitch inside the corner arcs, where the chord curves and a
/// straight edge between two far-apart rows would cut the curve.
const CORNER_ROW_PX: f32 = 2.0;

/// Size a line is laid out at to learn its ink's proportions. One size for
/// every line, so measuring a page puts one set of glyphs in the atlas.
const MEASURE_PX: f32 = 32.0;

/// Largest size glyphs are rasterised at. A bigger line scales these up, which
/// is soft but cannot fill the atlas.
const MAX_RASTER_PX: f32 = 200.0;

/// How far the glyphs may be squeezed or stretched along one axis to fill the
/// source line's rect. Another font's text rarely needs more than a third;
/// past this the rect is not this text's shape (a dash, a vertical line), and
/// legible letters matter more than filling it.
const MAX_STRETCH: f32 = 2.0;

/// Corner radius of a bubble, as a fraction of its height.
const RADIUS: f32 = 0.25;

/// Bubble body, far more opaque than the other chips': the original text lies
/// right behind this one's, and showing through it makes both hard to read.
const FILL: Color32 = Color32::from_rgba_unmultiplied_const(255, 255, 255, 245);

/// Shadow under a resting bubble, under the one the pointer is on, and under
/// one being carried.
const SHADOW_REST: Shadow = shadow(1, 3, 70);
const SHADOW_HOVER: Shadow = shadow(4, 12, 170);
const SHADOW_DRAG: Shadow = shadow(7, 18, 190);
/// Width of the accent border of a hovered bubble, in points. Drawn outside
/// the outline, so it takes no room from the text.
const HOVER_BORDER_W: f32 = 3.0;
/// How far the soft halo in the border's colour reaches past it, in points, and
/// how strong it is. It keeps the border clear where the page is a like colour.
const HALO_W: u8 = 6;
const HALO_ALPHA: f32 = 0.55;
/// The furthest any of the above reaches past a bubble, in points.
const DECORATION_REACH: f32 = 24.0;

const fn shadow(drop: i8, blur: u8, alpha: u8) -> Shadow {
    Shadow {
        offset: [0, drop],
        blur,
        spread: 0,
        color: Color32::from_black_alpha(alpha),
    }
}

/// What this host draws of the OCR overlay. The region and the radius are
/// virtual-desktop physical pixels, as every straddling overlay's are.
#[derive(Clone)]
pub struct OcrInputs {
    pub region: ScreenRect,
    /// The selection's corner radius in physical px, 0 for square. The
    /// region IS the frozen selection, so the band stops at the same curve
    /// the desktop pass draws the border around.
    pub radius: f32,
    /// The border colour of the bubble under the pointer.
    pub accent: Color32,
    pub phase: Phase,
}

/// The two phases that draw anything. `Retracting` and `Idle` do not: the
/// only exit animation is the region's colour fade, which belongs to the
/// desktop pass.
#[derive(Clone)]
pub enum Phase {
    Scanning {
        anchor: Instant,
    },
    Lifted {
        anchor: Instant,
        req: u64,
        /// The scale of the monitor holding the region's centre — ONE value
        /// for every host, so a bubble crossing a mixed-DPI seam rises by
        /// the same physical amount on both halves.
        dpi: f32,
        outcome: Arc<OcrOutcome>,
        bubbles: Arc<Bubbles>,
    },
}

impl PartialEq for OcrInputs {
    /// Never the recognised text itself: `req` is unique within the cycle,
    /// so two inputs carrying the same request carry the same outcome, and
    /// comparing thousands of glyphs per host per tick would not.
    fn eq(&self, o: &Self) -> bool {
        self.region == o.region
            && self.radius == o.radius
            && self.accent == o.accent
            && match (&self.phase, &o.phase) {
                (
                    Phase::Scanning {
                        anchor: a,
                    },
                    Phase::Scanning {
                        anchor: b,
                    },
                ) => a == b,
                (
                    Phase::Lifted {
                        anchor: a,
                        req: ra,
                        dpi: da,
                        bubbles: ba,
                        ..
                    },
                    Phase::Lifted {
                        anchor: b,
                        req: rb,
                        dpi: db,
                        bubbles: bb,
                        ..
                    },
                ) => a == b && ra == rb && da == db && ba == bb,
                _ => false,
            }
    }
}

/// Whether this monitor draws the OCR overlay.
///
/// While scanning, every host whose bounds strictly intersect the region
/// does. Once lifted, so does every host a bubble reaches: the user can drag
/// one onto a monitor the region itself does not touch.
///
/// The host's index is unused — both tests are geometric — but the
/// signature matches every other overlay's builder.
pub fn inputs(_index: usize, monitor: &UiMonitor, c: &InputCtx<'_>) -> Option<OcrInputs> {
    let mon = monitor.bounds.to_f32();
    let radius = c.input.selection_radius.max(0.0);
    match &c.input.ocr {
        OcrState::Scanning {
            anchor,
            region,
            ..
        } => aabb_intersects(region.to_f32(), mon).then_some(OcrInputs {
            region: *region,
            radius,
            accent: c.accent,
            phase: Phase::Scanning {
                anchor: *anchor,
            },
        }),
        OcrState::Lifted {
            anchor,
            req,
            region,
            dpi_scale,
            outcome,
            bubbles,
        } => {
            let rf = region.to_f32();
            let reach = aabb_intersects(rf, mon)
                || visible_lines(outcome, bubbles)
                    .any(|(i, _)| aabb_intersects(painted_bounds(bubbles.outline(i), *dpi_scale, monitor.dpi_scale), mon));
            reach.then(|| OcrInputs {
                region: *region,
                radius,
                accent: c.accent,
                phase: Phase::Lifted {
                    anchor: *anchor,
                    req: *req,
                    dpi: *dpi_scale,
                    outcome: outcome.clone(),
                    bubbles: bubbles.clone(),
                },
            })
        }
        OcrState::Idle
        | OcrState::Retracting {
            ..
        } => None,
    }
}

/// Whether the reveal has fully settled at elapsed time `t`: the bottom-most
/// possible line has finished its rise, so nothing on screen moves again.
pub fn at_rest(t: f32) -> bool {
    t >= anim::reveal_start_secs(1.0) + anim::LIFT_DURATION_SECS
}

/// `over_tray` is whether the pointer is on the button tray, which covers the
/// bubbles: one underneath it is not what a press would pick up.
pub fn show(ctx: &Context, p: &Painter, o: &OcrInputs, monitor: &UiMonitor, over_tray: bool) {
    let local = Local::of(monitor);
    let region = o.region.to_f32();
    let clip = monitor.bounds.to_f32();
    let (anchor, animating) = match &o.phase {
        Phase::Scanning {
            anchor,
        } => (*anchor, true),
        Phase::Lifted {
            anchor,
            ..
        } => (*anchor, !at_rest(anchor.elapsed().as_secs_f32())),
    };
    let t = anchor.elapsed().as_secs_f32();

    // Scanning loops the band; Lifted plays exactly one more pass — the
    // reveal wave the bubbles rise under, wrap-aligned by the app thread so
    // the band re-enters seamlessly.
    let sweep = matches!(o.phase, Phase::Scanning { .. }) || t < anim::reveal_pass_secs();
    if sweep {
        let band = anim::sweep_band(anim::scan_phase(t));
        if let Some(mesh) = sweep_mesh(&sweep_strips(region, o.radius, band, clip), &local) {
            p.add(Shape::mesh(mesh));
        }
    }
    if let Phase::Lifted {
        dpi,
        outcome,
        bubbles,
        ..
    } = &o.phase
    {
        let highlight = bubbles
            .hovered()
            .filter(|_| bubbles.dragging() || !over_tray);
        for (i, line) in visible_lines(outcome, bubbles) {
            // Laid out even when it is not painted: the first Lifted pass, with
            // nothing revealed yet, is where the page's glyphs enter the atlas.
            let text = fit_text(p, &line.text, line.rect, local.ppp);
            let e = anim::reveal_progress(t, anim::line_rel_top(line.rect.top(), region.top(), region.height()));
            let outline = bubbles.outline(i);
            if e <= 0.001 || !aabb_intersects(painted_bounds(outline, *dpi, local.ppp), clip) {
                continue;
            }
            let rise = (1.0 - e) * anim::LIFT_PX * *dpi;
            let moved = |r: ScreenRectF, (dx, dy): (f32, f32)| {
                local.rect(ScreenRectF::from_xy_size(r.left() + dx, r.top() + dy + rise, r.width(), r.height()))
            };
            let look = match (highlight == Some(i), bubbles.dragging()) {
                (false, _) => Look::Rest,
                (true, false) => Look::Hover(o.accent),
                (true, true) => Look::Drag(o.accent),
            };
            paint_pill(p, moved(outline, (0.0, 0.0)), outline.height() * RADIUS / local.ppp, e, look);
            if let Some(text) = text {
                p.add(text.at(moved(line.rect, bubbles.offset(i)), pill::TEXT.gamma_multiply(e)));
            }
        }
    }
    if animating {
        ctx.request_repaint_after(REPAINT_FLOOR);
    }
}

/// One row of the band as `(y, x0, x1, alpha)`, in virtual-desktop physical
/// px, top to bottom.
///
/// Rows are sampled uniformly across the band's visible width, with extra
/// edges through both corner zones so the curved chord is not cut by a
/// straight edge spanning it. Each row's x-extent is the region's rounded
/// chord at that height clamped to `clip`, and the rows themselves are
/// clamped to `clip` vertically — clamped, not cut, so the alpha at the
/// clamped edge is exactly the alpha the neighbouring host computes there
/// and the two tile a seam with no scissor.
pub fn sweep_strips(region: ScreenRectF, radius: f32, band: f32, clip: ScreenRectF) -> Vec<(f32, f32, f32, f32)> {
    let (l, t, r, b) = (region.left(), region.top(), region.right(), region.bottom());
    let (w, h) = (r - l, b - t);
    if w <= 0.0 || h <= 0.0 {
        return Vec::new();
    }
    let rad = radius.clamp(0.0, (w / 2.0).min(h / 2.0));
    // Past 3.5σ the gaussian is under 0.3 % of peak: nothing to draw.
    let (v0, v1) = ((band - 3.5 * anim::SWEEP_SIGMA).max(0.0), (band + 3.5 * anim::SWEEP_SIGMA).min(1.0));
    if v1 <= v0 {
        return Vec::new();
    }
    let (y_lo, y_hi) = ((t + v0 * h).max(clip.top()), (t + v1 * h).min(clip.bottom()));
    if y_hi <= y_lo {
        return Vec::new();
    }

    let mut ys: Vec<f32> = (0..=ROWS)
        .map(|i| t + (v0 + (v1 - v0) * i as f32 / ROWS as f32) * h)
        .collect();
    if rad > 0.0 {
        let mut y = t;
        while y <= t + rad {
            ys.push(y);
            y += CORNER_ROW_PX;
        }
        let mut y = b - rad;
        while y <= b {
            ys.push(y);
            y += CORNER_ROW_PX;
        }
    }
    ys.push(y_lo);
    ys.push(y_hi);
    ys.retain(|y| *y >= y_lo && *y <= y_hi);
    ys.sort_by(f32::total_cmp);
    ys.dedup();

    let chord = |y: f32| {
        let dy = ((y - (t + h / 2.0)).abs() - (h / 2.0 - rad)).max(0.0);
        let inset = rad - (rad * rad - dy * dy).max(0.0).sqrt();
        ((l + inset).max(clip.left()), (r - inset).min(clip.right()))
    };
    let alpha = |y: f32| {
        let dv = (y - t) / h - band;
        SWEEP_ALPHA * (-(dv * dv) / (2.0 * anim::SWEEP_SIGMA * anim::SWEEP_SIGMA)).exp()
    };
    ys.iter()
        .map(|&y| {
            let (x0, x1) = chord(y);
            (y, x0, x1, alpha(y))
        })
        // A row narrower than nothing, or one whose alpha rounds to zero in
        // eight bits, is not worth two triangles.
        .filter(|r| r.2 > r.1 && r.3 * 255.0 >= 0.5)
        .collect()
}

/// Stitch consecutive rows into a quad strip, in this host's points. The
/// vertex colours are premultiplied white, exactly what the old shader
/// wrote, so the interpolation between two rows is the same gradient.
pub fn sweep_mesh(rows: &[(f32, f32, f32, f32)], local: &Local) -> Option<Mesh> {
    let mut m = Mesh::default();
    for w in rows.windows(2) {
        let ((y0, a0, b0, al0), (y1, a1, b1, al1)) = (w[0], w[1]);
        let c0 = Color32::from_white_alpha((al0 * 255.0).round() as u8);
        let c1 = Color32::from_white_alpha((al1 * 255.0).round() as u8);
        let i = m.vertices.len() as u32;
        m.colored_vertex(local.pos(a0, y0), c0);
        m.colored_vertex(local.pos(b0, y0), c0);
        m.colored_vertex(local.pos(a1, y1), c1);
        m.colored_vertex(local.pos(b1, y1), c1);
        m.add_triangle(i, i + 1, i + 2);
        m.add_triangle(i + 1, i + 3, i + 2);
    }
    (!m.indices.is_empty()).then_some(m)
}

/// The lines that have a bubble, with their indices, bottom to top.
fn visible_lines<'a>(outcome: &'a OcrOutcome, bubbles: &'a Bubbles) -> impl Iterator<Item = (usize, &'a OcrLine)> {
    bubbles
        .order()
        .iter()
        .filter_map(|&i| Some((i, outcome.lines.get(i)?)))
        .filter(|(_, l)| !l.text.trim().is_empty())
}

/// Everything a bubble can paint on, in virtual-desktop px: its outline, the
/// shadow and border around it, and the distance it rises through.
fn painted_bounds(outline: ScreenRectF, dpi: f32, ppp: f32) -> ScreenRectF {
    let r = outline.inflate(DECORATION_REACH * ppp, DECORATION_REACH * ppp);
    ScreenRectF::from_exact(r.left(), r.top(), r.right(), r.bottom() + anim::LIFT_PX * dpi)
}

#[derive(Clone, Copy)]
enum Look {
    Rest,
    /// Under the pointer: the accent border and a deeper shadow say it can be
    /// picked up.
    Hover(Color32),
    /// In hand, and so further off the page again.
    Drag(Color32),
}

fn paint_pill(p: &Painter, rect: Rect, radius: f32, alpha: f32, look: Look) {
    let (shadow, accent) = match look {
        Look::Rest => (SHADOW_REST, None),
        Look::Hover(accent) => (SHADOW_HOVER, Some(accent)),
        Look::Drag(accent) => (SHADOW_DRAG, Some(accent)),
    };
    let shadow = Shadow {
        color: shadow.color.gamma_multiply(alpha),
        ..shadow
    };
    // Pixel rounding off throughout: it would move the outline off the text,
    // which is not rounded, and make the rise step instead of glide.
    p.add(
        shadow
            .as_shape(rect, radius)
            .with_round_to_pixels(false),
    );
    if let Some(accent) = accent {
        let halo = Shadow {
            offset: [0, 0],
            blur: HALO_W,
            spread: HOVER_BORDER_W as u8 + HALO_W / 2,
            color: accent.gamma_multiply(alpha * HALO_ALPHA),
        };
        p.add(
            halo.as_shape(rect, radius)
                .with_round_to_pixels(false),
        );
    }
    let mut body = pill::body(rect, radius, alpha, accent.is_none());
    body.fill = FILL.gamma_multiply(alpha);
    p.add(body.with_round_to_pixels(false));
    if let Some(accent) = accent {
        let stroke = Stroke::new(HOVER_BORDER_W, accent.gamma_multiply(alpha));
        p.add(egui::epaint::RectShape::stroke(rect, radius, stroke, StrokeKind::Outside).with_round_to_pixels(false));
    }
}

/// Each line's bubble, from the size and baseline its text will be drawn at.
pub fn bubble_outlines(ctx: &Context, lines: &[OcrLine], dpi: f32) -> Vec<ScreenRectF> {
    let ppp = ctx.pixels_per_point();
    let fits: Vec<(ScreenRectF, FontFit)> = lines
        .iter()
        .map(|line| (line.rect, font_fit(ctx, &line.text, line.rect, ppp)))
        .collect();
    outlines(&fits, dpi)
}

/// Where [`fit_text`] and [`FittedText::at`] put `text` in `line`.
fn font_fit(ctx: &Context, text: &str, line: ScreenRectF, ppp: f32) -> FontFit {
    let font = FontId::new(MEASURE_PX / ppp, FontFamily::Proportional);
    let galley = ctx.fonts_mut(|f| f.layout_no_wrap(text.to_owned(), font, Color32::PLACEHOLDER));
    let ink = galley.mesh_bounds;
    let baseline = galley
        .rows
        .first()
        .and_then(|r| Some(r.pos.y + r.glyphs.first()?.pos.y));
    let (true, Some(baseline)) = (ink.is_positive(), baseline) else {
        return FontFit {
            size: line.height(),
            baseline: line.bottom(),
        };
    };
    let scale = fit_scale(ink.size() * ppp, vec2(line.width(), line.height())).y;
    let middle = (line.top() + line.bottom()) / 2.0;
    FontFit {
        size: MEASURE_PX * scale,
        baseline: middle + (baseline - ink.center().y) * ppp * scale,
    }
}

/// A line's text laid out, and the size its ink is to be drawn at.
struct FittedText {
    galley: Arc<Galley>,
    /// In points.
    size: Vec2,
}

/// Lay `text` out so that its INK, not its line box, can fill `line` edge to
/// edge: the bubble's first and last letters, ascenders and descenders land on
/// the original's. `None` for text with no ink at all.
///
/// The recogniser does not report the font, so this one's width and height
/// never agree with the source's together. The glyphs are rasterised at the
/// larger of the two sizes the axes ask for and only ever scaled down from
/// there, which stays sharp.
fn fit_text(p: &Painter, text: &str, line: ScreenRectF, ppp: f32) -> Option<FittedText> {
    let lay = |px: f32| {
        p.layout_no_wrap(
            text.to_owned(),
            FontId::new(px / ppp, FontFamily::Proportional),
            Color32::PLACEHOLDER,
        )
    };
    let reference = lay(MEASURE_PX).mesh_bounds;
    if !reference.is_positive() {
        return None;
    }
    let scale = fit_scale(reference.size() * ppp, vec2(line.width(), line.height()));
    Some(FittedText {
        galley: lay(raster_px(MEASURE_PX * scale.max_elem())),
        size: reference.size() * scale,
    })
}

/// Per-axis scale that takes `ink` to `target`, both in px, with the two axes
/// kept within [`MAX_STRETCH`] of each other. Never larger than `target`.
fn fit_scale(ink: Vec2, target: Vec2) -> Vec2 {
    let s = target / ink;
    vec2(s.x.min(s.y * MAX_STRETCH), s.y.min(s.x * MAX_STRETCH))
}

/// Round a font size up to one worth rasterising: lines of nearly the same
/// size share glyphs, and the mesh is scaled to the exact size anyway.
fn raster_px(px: f32) -> f32 {
    let step = if px <= 32.0 { 1.0 } else { 4.0 };
    ((px / step).ceil() * step).clamp(1.0, MAX_RASTER_PX)
}

impl FittedText {
    /// The text with its ink on `target`. Where the stretch limit kept it
    /// smaller, it starts at the left edge, halfway down.
    fn at(&self, target: Rect, color: Color32) -> TextShape {
        let ink = self.galley.mesh_bounds;
        let to = Rect::from_min_size(Pos2::new(target.left(), target.center().y - self.size.y / 2.0), self.size);
        let scale = to.size() / ink.size();
        // The vertices carry the final position and the shape sits at the
        // origin, because the tessellator rounds a text shape's position to
        // whole pixels but leaves its vertices alone.
        let mut galley = Galley::clone(&self.galley);
        for placed in &mut galley.rows {
            let origin = placed.pos.to_vec2();
            let visuals = &mut Arc::make_mut(&mut placed.row).visuals;
            for v in &mut visuals.mesh.vertices {
                v.pos = to.min + (v.pos + origin - ink.min) * scale;
            }
            visuals.mesh_bounds = visuals.mesh.calc_bounds();
            placed.pos = Pos2::ZERO;
        }
        galley.mesh_bounds = to;
        galley.rect = to;
        TextShape::new(Pos2::ZERO, Arc::new(galley), color)
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::interaction::InteractionState;
    use crate::ui::shared::monitor_index_at;
    use prisc_shared::geometry::ScreenPointF;

    fn region() -> ScreenRectF {
        ScreenRectF::from_xy_size(100.0, 200.0, 400.0, 300.0)
    }

    /// A clip big enough to hold anything the tests build, so a row is
    /// clamped only where a test asks for it.
    fn wide_clip() -> ScreenRectF {
        ScreenRectF::from_exact(-10_000.0, -10_000.0, 10_000.0, 10_000.0)
    }

    fn monitors() -> [UiMonitor; 2] {
        [
            UiMonitor {
                bounds: ScreenRect::from_xy_size(0, 0, 1920, 1080),
                dpi_scale: 1.0,
                is_primary: true,
            },
            UiMonitor {
                bounds: ScreenRect::from_xy_size(1920, 0, 1920, 1080),
                dpi_scale: 1.0,
                is_primary: false,
            },
        ]
    }

    fn ctx<'a>(input: &'a InteractionState, monitors: &'a [UiMonitor]) -> InputCtx<'a> {
        InputCtx {
            input,
            monitors,
            cursor_index: monitor_index_at(monitors, input.virtual_cursor),
            accent: Color32::RED,
            hovered_window_title: None,
            hovered_monitor_name: None,
            hovered_pixel_bgra: None,
            cursor_image_rect: None,
            cursor_overlay_visible: true,
        }
    }

    fn outcome(lines: Vec<OcrLine>) -> Arc<OcrOutcome> {
        Arc::new(OcrOutcome {
            lines,
            full_text: String::new(),
            text_angle: 0.0,
        })
    }

    /// The band's shape: alpha climbs to the row nearest its centre and
    /// falls away either side, which is the whole of what the old gaussian
    /// fragment did.
    #[test]
    fn sweep_rows_are_monotone_either_side_of_the_band() {
        let rows = sweep_strips(region(), 0.0, 0.5, wide_clip());
        assert!(rows.len() > 8, "{} rows", rows.len());
        let peak = rows
            .iter()
            .enumerate()
            .max_by(|a, b| a.1 .3.total_cmp(&b.1 .3))
            .expect("a peak row")
            .0;
        for w in rows[..=peak].windows(2) {
            assert!(w[1].3 >= w[0].3, "rising side dips at y = {}", w[1].0);
        }
        for w in rows[peak..].windows(2) {
            assert!(w[1].3 <= w[0].3, "falling side climbs at y = {}", w[1].0);
        }
    }

    /// The loop wrap must happen with the band invisible, or every pass
    /// would start and end with a half band popping at an edge.
    #[test]
    fn sweep_is_invisible_at_the_wrap() {
        for phase in [0.0, 1.0] {
            let band = anim::sweep_band(phase);
            let peak = sweep_strips(region(), 0.0, band, wide_clip())
                .iter()
                .map(|r| r.3)
                .fold(0.0f32, f32::max);
            assert!(peak < 0.012 * SWEEP_ALPHA, "phase {phase} shows {peak}");
        }
    }

    /// The rounded selection's chord: rows inside a corner arc are inset on
    /// both sides, rows on the straight part are the region's full width.
    #[test]
    fn corner_rows_are_narrower_than_straight_rows() {
        let r = region();
        let rad = 16.0;
        // A band centred on the very top of the region reaches into the top
        // corner arc.
        let rows = sweep_strips(r, rad, 0.0, wide_clip());
        let top_row = rows.first().expect("rows at the top edge");
        assert!(top_row.1 > r.left(), "the top row is not inset");
        assert!(top_row.2 < r.right(), "the top row is not inset");

        let middle = sweep_strips(r, rad, 0.5, wide_clip());
        for row in &middle {
            assert_eq!((row.1, row.2), (r.left(), r.right()), "a straight row is inset");
        }
    }

    /// Two hosts tile a seam by clamping their rows to their own monitor:
    /// nothing is drawn outside it, and the clamped edge keeps the alpha the
    /// neighbour computes there.
    #[test]
    fn rows_are_clamped_to_the_clip() {
        let r = region();
        let clip = ScreenRectF::from_exact(200.0, 300.0, 400.0, 400.0);
        let rows = sweep_strips(r, 0.0, 0.5, clip);
        assert!(!rows.is_empty());
        for (y, x0, x1, _) in rows {
            assert!(y >= clip.top() && y <= clip.bottom(), "row at {y} escapes the clip");
            assert!(x0 >= clip.left() && x1 <= clip.right(), "row spans {x0}..{x1}");
        }
        // A monitor the band cannot reach draws nothing at all.
        let elsewhere = ScreenRectF::from_exact(2000.0, 0.0, 3000.0, 1000.0);
        assert!(sweep_strips(r, 0.0, 0.5, elsewhere).is_empty());
    }

    /// The reach rule: a host draws the overlay when it meets the region or a
    /// bubble, wherever that was dragged, and nothing when it meets neither.
    #[test]
    fn a_host_gets_inputs_only_where_the_region_or_a_bubble_reaches() {
        let m = monitors();
        let mut input = InteractionState::new();
        input.captured = true;
        input.virtual_cursor = ScreenPointF::new(300.0, 400.0);
        let region = ScreenRect::from_xy_size(100, 200, 400, 300);

        input.ocr = OcrState::Scanning {
            anchor: Instant::now(),
            req: 1,
            region,
        };
        assert!(inputs(0, &m[0], &ctx(&input, &m)).is_some(), "the region's own host");
        assert!(inputs(1, &m[1], &ctx(&input, &m)).is_none(), "a monitor the region misses");

        // The second monitor comes in once a bubble is dragged onto it.
        let lines = vec![OcrLine {
            text: "serial 0O1l".into(),
            rect: ScreenRectF::from_xy_size(200.0, 250.0, 100.0, 20.0),
        }];
        let mut bubbles = Arc::new(Bubbles::new(vec![lines[0].rect.inflate(5.0, 3.0)]));
        let settled = 10.0;
        for (to, reaches) in [(300.0, false), (2000.0, true)] {
            assert!(Bubbles::press(
                &mut bubbles,
                &lines,
                region.to_f32(),
                settled,
                ScreenPointF::new(210.0, 260.0)
            ));
            Bubbles::track(&mut bubbles, &lines, region.to_f32(), settled, ScreenPointF::new(to, 260.0));
            input.ocr = OcrState::Lifted {
                anchor: Instant::now(),
                req: 1,
                region,
                dpi_scale: 1.0,
                outcome: outcome(lines.clone()),
                bubbles: bubbles.clone(),
            };
            assert!(inputs(0, &m[0], &ctx(&input, &m)).is_some());
            assert_eq!(inputs(1, &m[1], &ctx(&input, &m)).is_some(), reaches, "dragged to x = {to}");
            bubbles = Arc::new(Bubbles::new(vec![lines[0].rect.inflate(5.0, 3.0)]));
        }

        // Nothing at all outside the two drawing phases.
        input.ocr = OcrState::Retracting {
            anchor: Instant::now(),
        };
        assert!(inputs(0, &m[0], &ctx(&input, &m)).is_none());
        input.ocr = OcrState::Idle;
        assert!(inputs(0, &m[0], &ctx(&input, &m)).is_none());
    }

    /// The point of the whole fit: whatever the text and the monitor scale,
    /// the drawn ink has the source line's four corners.
    #[test]
    fn ink_lands_on_the_source_lines_corners() {
        for ppp in [1.0, 1.25, 2.0] {
            let egui = Context::default();
            egui.set_fonts(crate::ui::fonts::font_definitions(&[]));
            let input = egui::RawInput {
                viewports: std::iter::once((
                    egui::ViewportId::ROOT,
                    egui::ViewportInfo {
                        native_pixels_per_point: Some(ppp),
                        ..Default::default()
                    },
                ))
                .collect(),
                ..Default::default()
            };
            let mut output = egui.run_ui(input, |ui| {
                let p = ui.painter();
                for (text, w, h) in [
                    ("SN: 8B0-O1lI-55", 171.0, 14.0),
                    ("gypsum", 60.5, 13.25),
                    ("ace", 22.0, 7.0),
                    ("Headline", 900.0, 260.0),
                ] {
                    let line = ScreenRectF::from_xy_size(100.3, 50.7, w, h);
                    let local = Local {
                        left: 0.0,
                        top: 0.0,
                        ppp,
                    };
                    let want = local.rect(line);
                    let shape = fit_text(p, text, line, ppp)
                        .expect("ink")
                        .at(want, Color32::BLACK);
                    let mut got = Rect::NOTHING;
                    for v in shape
                        .galley
                        .rows
                        .iter()
                        .flat_map(|r| &r.visuals.mesh.vertices)
                    {
                        got.extend_with(v.pos);
                    }
                    let off = (got.min - want.min)
                        .abs()
                        .max((got.max - want.max).abs());
                    assert!(off.max_elem() < 0.01, "{text} at {ppp}: {got:?} is not {want:?}");
                }
            });
            output.textures_delta.clear();
        }
    }

    /// A rect that is not the text's shape gets letters that still read,
    /// inside it, rather than a smear across it.
    #[test]
    fn fit_scale_fills_the_target_up_to_the_stretch_limit() {
        assert_eq!(fit_scale(vec2(100.0, 20.0), vec2(150.0, 20.0)), vec2(1.5, 1.0));
        assert_eq!(fit_scale(vec2(100.0, 20.0), vec2(1000.0, 20.0)), vec2(2.0, 1.0));
        assert_eq!(fit_scale(vec2(100.0, 20.0), vec2(10.0, 200.0)), vec2(0.1, 0.2));
    }
}
