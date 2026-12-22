//! Phrase chunking, ported from `PhraseBuffer` in desktop/app/audio-worklet.js.
//!
//! Audio arrives in quanta of [`QUANTUM`] samples per input, all inputs on one clock. A phrase ends
//! at a pause of 0.55 seconds or after 8 seconds of speech; with drafts on, the phrase so far is
//! also sent every second, or as `drafts_every` says. A quiet or missing input must not stall the others.

/// Samples per input in one step, as in a Web Audio render quantum.
pub const QUANTUM: usize = 128;
const MAX_SECONDS: usize = 8;
const PAUSE_SECONDS: f64 = 0.55;
/// Mean power above which a quantum counts as speech.
const SPEECH_POWER: f64 = 0.000025;

/// A finished phrase, or a draft of the phrase so far.
#[derive(Debug, Clone, PartialEq)]
pub struct Phrase {
    pub draft: bool,
    /// One buffer per input, all the same length. Trailing silence is included.
    pub samples: Vec<Vec<f32>>,
    /// The first sample's position, counted from the start of the stream.
    pub start: u64,
}

pub struct PhraseChunker {
    rate: usize,
    drafts: bool,
    buffers: Vec<Vec<f32>>,
    used: usize,
    silence: usize,
    elapsed: u64,
    next_draft: usize,
    draft_every: usize,
}

impl PhraseChunker {
    pub fn new(inputs: usize, rate: usize, drafts: bool) -> Self {
        Self {
            rate,
            drafts,
            buffers: (0..inputs).map(|_| Vec::with_capacity(MAX_SECONDS * rate + QUANTUM)).collect(),
            used: 0,
            silence: 0,
            elapsed: 0,
            next_draft: rate,
            draft_every: rate,
        }
    }

    /// Sends the phrase so far every `samples` instead of every second.
    pub fn drafts_every(mut self, samples: usize) -> Self {
        self.draft_every = samples.max(QUANTUM);
        self.next_draft = self.draft_every;
        self
    }

    pub fn inputs(&self) -> usize {
        self.buffers.len()
    }

    /// Ends the current phrase, as when transcription stops. `None` if it held only silence.
    pub fn finish(&mut self) -> Option<Phrase> {
        self.send(false)
    }

    fn send(&mut self, draft: bool) -> Option<Phrase> {
        let phrase = (self.used > self.silence).then(|| Phrase {
            draft,
            samples: self.buffers.iter().map(|b| b[..self.used].to_vec()).collect(),
            start: self.elapsed - self.used as u64,
        });
        if draft {
            self.next_draft += self.draft_every;
        } else {
            self.used = 0;
            self.silence = 0;
            self.next_draft = self.draft_every;
            self.buffers.iter_mut().for_each(Vec::clear);
        }
        phrase
    }

    /// Takes one quantum per input; `None` is a missing input, counted as silence.
    /// Every present input must hold exactly `count` samples.
    pub fn process(&mut self, inputs: &[Option<&[f32]>], count: usize) -> Option<Phrase> {
        assert_eq!(inputs.len(), self.buffers.len(), "one entry per input");
        let mut talking = false;
        for (buffer, input) in self.buffers.iter_mut().zip(inputs) {
            match input {
                Some(channel) => {
                    assert_eq!(channel.len(), count, "inputs share one clock");
                    buffer.extend_from_slice(channel);
                    let power: f64 = channel.iter().map(|&v| f64::from(v) * f64::from(v)).sum();
                    if power / count as f64 > SPEECH_POWER {
                        talking = true;
                    }
                }
                None => buffer.resize(buffer.len() + count, 0.0),
            }
        }
        self.used += count;
        self.elapsed += count as u64;
        self.silence = if talking { 0 } else { self.silence + count };
        if self.used >= MAX_SECONDS * self.rate || self.silence as f64 >= PAUSE_SECONDS * self.rate as f64 {
            self.send(false)
        } else if self.drafts && self.used >= self.next_draft {
            self.send(true)
        } else {
            None
        }
    }
}

/// The finished phrases of one recording, with no drafts, as `audioPhrases` does for imported files.
pub fn phrases(samples: &[f32], rate: usize) -> Vec<Phrase> {
    let mut chunker = PhraseChunker::new(1, rate, false);
    let mut found: Vec<Phrase> = samples.chunks(QUANTUM).filter_map(|block| chunker.process(&[Some(block)], block.len())).collect();
    found.extend(chunker.finish());
    found
}
