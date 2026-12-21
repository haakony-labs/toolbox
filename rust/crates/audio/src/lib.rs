//! Audio for the ToolBox call path: phrase chunking, conversion to 16 kHz, putting inputs from
//! separate devices on one clock and, with the `capture` feature, the live agent and caller inputs.

pub mod aligner;
#[cfg(feature = "capture")]
pub mod capture;
pub mod chunker;
pub mod resample;

pub use aligner::{Aligner, Block};
pub use chunker::{Phrase, PhraseChunker, QUANTUM, phrases};
pub use resample::{Resampler, downmix};
