//! The WeSpeaker CAM++ model through ONNX Runtime, loaded from a shared library at run time
//! (the same ONNX Runtime the Electron build ships). Ported from `recognizer` in speakers.cjs.

use std::path::Path;
use std::sync::OnceLock;

use ort::environment::Environment;
use ort::session::Session;
use ort::session::builder::GraphOptimizationLevel;
use ort::value::Tensor;
use sha2::{Digest, Sha256};

use crate::{Tracker, features, normalize, prepare};

/// SHA-256 of the pinned voxceleb CAM++ LM model (29,292,449 bytes), as in models.cjs.
pub const MODEL_SHA256: &str = "1068e4ac3a76bb9c769e6816ef30bf89363f6e966f1d938210cb8ed4038f8e93";

static ENVIRONMENT: OnceLock<Result<Environment, String>> = OnceLock::new();

/// Loads ONNX Runtime from `library` once per process.
pub(crate) fn environment(library: &Path) -> Result<&'static Environment, String> {
    ENVIRONMENT
        .get_or_init(|| {
            ort::init_from(library)
                .map_err(|e| format!("Could not load ONNX Runtime: {e}"))?
                .with_name("toolbox-speakers")
                .build()
                .map_err(|e| e.to_string())
        })
        .as_ref()
        .map_err(Clone::clone)
}

/// Voice vectors for one session, grouped into labels as phrases arrive.
pub struct Recognizer {
    session: Session,
    tracker: Tracker,
}

impl Recognizer {
    /// `library` is the ONNX Runtime shared library, `model` the downloaded CAM++ file.
    pub fn open(library: &Path, model: &Path) -> Result<Self, String> {
        let bytes = std::fs::read(model).map_err(|e| e.to_string())?;
        let digest: String = Sha256::digest(&bytes).iter().map(|b| format!("{b:02x}")).collect();
        if digest != MODEL_SHA256 {
            return Err("Damaged speaker model. Remove it and download again.".into());
        }
        // Graph fusions collapse different CAM++ voices into similar vectors, so they stay off.
        let session = Session::builder(environment(library)?)
            .and_then(|b| Ok(b.with_optimization_level(GraphOptimizationLevel::Disable)?))
            .and_then(|b| Ok(b.with_intra_threads(2)?))
            .and_then(|b| Ok(b.with_inter_threads(1)?))
            .and_then(|mut b| b.commit_from_memory(&bytes))
            .map_err(|e| e.to_string())?;
        Ok(Self { session, tracker: Tracker::new() })
    }

    /// The label for a phrase from `side` ("Me" or "Them"): 16 kHz mono samples.
    pub fn identify(&mut self, side: &str, samples: &[f32]) -> Result<String, String> {
        if !matches!(side, "Me" | "Them") || samples.len() > 480_000 {
            return Err("Invalid speaker sample.".into());
        }
        let seconds = samples.len() as f64 / 16000.0;
        let vector = self.embed(samples)?.unwrap_or_default();
        Ok(self.tracker.assign(side, &vector, seconds))
    }

    /// The unit-length voice vector for a phrase, or `None` when it is under 0.8 seconds.
    pub fn embed(&mut self, samples: &[f32]) -> Result<Option<Vec<f64>>, String> {
        let Some(audio) = prepare(samples) else { return Ok(None) };
        let data = features(&audio);
        let frames = data.len() / 80;
        let input = Tensor::from_array(([1usize, frames, 80], data)).map_err(|e| e.to_string())?;
        let outputs = self.session.run(ort::inputs!["feats" => input]).map_err(|e| e.to_string())?;
        let (_, embedding) = outputs["embs"].try_extract_tensor::<f32>().map_err(|e| e.to_string())?;
        Ok(Some(normalize(embedding)))
    }
}
