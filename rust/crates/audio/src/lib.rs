//! Audio for the ToolBox call path: phrase chunking and, with the `capture` feature, the agent and
//! caller inputs.

pub mod chunker;

pub use chunker::{Phrase, PhraseChunker, QUANTUM, phrases};
