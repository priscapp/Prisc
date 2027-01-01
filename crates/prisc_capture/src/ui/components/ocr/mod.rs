//! The OCR overlay: the scanning sweep band, the reveal wave it turns
//! into, and the text bubbles that rise under it.
//!
//! Everything lives in [`show`] — the per-host rule, the pure geometry
//! that turns a band position into strips, and the painting — because
//! fitting a bubble's text to its source line takes measured galleys,
//! which only exist inside a pass. Where the bubbles ARE is state the app
//! thread owns: see `crate::ocr::bubbles`.

pub mod show;
