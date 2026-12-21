//! Puts inputs that come from separate devices on one clock.
//!
//! In Electron every input fed one AudioContext, so the phrase chunker always saw one quantum per
//! input at a time. Here each device has its own thread and its own clock: samples are pushed as
//! they arrive and taken out a quantum at a time. An input that falls more than `max_lag` samples
//! behind the one furthest ahead counts as missing for that quantum (as a muted or unplugged input
//! did in the worklet), and the few samples it had are dropped so it starts level with the others.

use std::collections::VecDeque;

use crate::QUANTUM;

pub struct Aligner {
    queues: Vec<VecDeque<f32>>,
    closed: Vec<bool>,
    max_lag: usize,
    /// Quanta taken out so far.
    taken: u64,
    /// Samples dropped per input to keep it level, for diagnostics.
    dropped: Vec<u64>,
}

/// One quantum per input; `None` where the input had nothing to give.
pub type Block = Vec<Option<[f32; QUANTUM]>>;

impl Aligner {
    pub fn new(inputs: usize, max_lag: usize) -> Self {
        Self {
            queues: (0..inputs).map(|_| VecDeque::new()).collect(),
            closed: vec![false; inputs],
            max_lag,
            taken: 0,
            dropped: vec![0; inputs],
        }
    }

    pub fn push(&mut self, input: usize, samples: &[f32]) {
        if !self.closed[input] {
            self.queues[input].extend(samples);
        }
    }

    /// Marks an input as gone (device removed, stream error). It counts as missing from now on.
    pub fn close(&mut self, input: usize) {
        self.closed[input] = true;
        self.dropped[input] += self.queues[input].len() as u64;
        self.queues[input].clear();
    }

    pub fn is_closed(&self, input: usize) -> bool {
        self.closed[input]
    }

    pub fn dropped(&self, input: usize) -> u64 {
        self.dropped[input]
    }

    /// Quanta taken out so far, which is the stream position in quanta.
    pub fn taken(&self) -> u64 {
        self.taken
    }

    /// The next quantum, once every live input has one or the slow ones are too far behind.
    pub fn take(&mut self) -> Option<Block> {
        let lead = self.queues.iter().map(VecDeque::len).max().unwrap_or(0);
        if lead < QUANTUM {
            return None;
        }
        let waiting = self
            .queues
            .iter()
            .zip(&self.closed)
            .any(|(queue, &closed)| !closed && queue.len() < QUANTUM);
        if waiting && lead < QUANTUM + self.max_lag {
            return None;
        }
        let block = self
            .queues
            .iter_mut()
            .zip(&mut self.dropped)
            .map(|(queue, dropped)| {
                if queue.len() >= QUANTUM {
                    let mut out = [0f32; QUANTUM];
                    for (slot, sample) in out.iter_mut().zip(queue.drain(..QUANTUM)) {
                        *slot = sample;
                    }
                    Some(out)
                } else {
                    *dropped += queue.len() as u64;
                    queue.clear();
                    None
                }
            })
            .collect();
        self.taken += 1;
        Some(block)
    }

    /// Takes everything left at the end of a call, padding short inputs with silence.
    pub fn drain(&mut self) -> Vec<Block> {
        let mut blocks = Vec::new();
        while self.queues.iter().any(|queue| !queue.is_empty()) {
            let block = self
                .queues
                .iter_mut()
                .map(|queue| {
                    (!queue.is_empty()).then(|| {
                        let mut out = [0f32; QUANTUM];
                        let count = queue.len().min(QUANTUM);
                        for (slot, sample) in out.iter_mut().zip(queue.drain(..count)) {
                            *slot = sample;
                        }
                        out
                    })
                })
                .collect();
            self.taken += 1;
            blocks.push(block);
        }
        blocks
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn ramp(start: usize, count: usize) -> Vec<f32> {
        (start..start + count).map(|i| i as f32).collect()
    }

    #[test]
    fn waits_for_every_input_then_keeps_them_in_step() {
        let mut aligner = Aligner::new(2, 1024);
        aligner.push(0, &ramp(0, 300));
        assert!(aligner.take().is_none(), "input 1 has nothing yet and is within max_lag");
        aligner.push(1, &ramp(1000, 200));
        let block = aligner.take().unwrap();
        assert_eq!(block[0].unwrap()[0], 0.0);
        assert_eq!(block[1].unwrap()[0], 1000.0);
        assert!(aligner.take().is_none(), "input 1 has 72 left");
        aligner.push(1, &ramp(1200, 100));
        let block = aligner.take().unwrap();
        assert_eq!(block[0].unwrap()[0], 128.0);
        assert_eq!(block[1].unwrap()[0], 1128.0);
    }

    #[test]
    fn a_stalled_input_is_missing_after_max_lag() {
        let mut aligner = Aligner::new(2, 256);
        aligner.push(1, &ramp(0, 50));
        aligner.push(0, &ramp(0, 128 + 255));
        assert!(aligner.take().is_none());
        aligner.push(0, &ramp(383, 1));
        let block = aligner.take().unwrap();
        assert!(block[0].is_some());
        assert!(block[1].is_none());
        assert_eq!(aligner.dropped(1), 50);
        assert_eq!(aligner.taken(), 1);
    }

    #[test]
    fn closed_inputs_do_not_hold_others_back() {
        let mut aligner = Aligner::new(2, 10_000);
        aligner.close(1);
        aligner.push(1, &ramp(0, 500));
        aligner.push(0, &ramp(0, 256));
        assert!(aligner.take().unwrap()[1].is_none());
        assert!(aligner.take().is_some());
        assert!(aligner.take().is_none());
    }

    #[test]
    fn drain_pads_the_tail() {
        let mut aligner = Aligner::new(2, 10_000);
        aligner.push(0, &ramp(1, 130));
        aligner.push(1, &ramp(1, 10));
        let blocks = aligner.drain();
        assert_eq!(blocks.len(), 2);
        assert_eq!(blocks[0][1].unwrap()[9..11], [10.0, 0.0]);
        let tail = blocks[1][0].unwrap();
        assert_eq!(&tail[..3], &[129.0, 130.0, 0.0]);
        assert!(blocks[1][1].is_none());
    }
}
