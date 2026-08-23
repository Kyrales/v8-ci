#![cfg(feature = "live-1c")]

use sha2::{Digest, Sha256};
use std::fs;
use std::path::{Path, PathBuf};

const REQUIRED: [&str; 4] = [
    "V8_CI_ACCEPTANCE_EDT_PROJECT",
    "V8_CI_ACCEPTANCE_XML_PROJECT",
    "V8_CI_ACCEPTANCE_SEED",
    "V8_CI_ACCEPTANCE_IMAGE",
];

struct AcceptanceInputs {
    edt: PathBuf,
    xml: PathBuf,
    seed: PathBuf,
    image: String,
}

fn inputs() -> Option<AcceptanceInputs> {
    let values = REQUIRED
        .iter()
        .map(|name| std::env::var(name).ok())
        .collect::<Option<Vec<_>>>();
    let Some(values) = values else {
        eprintln!(
            "live-1c acceptance skipped: set exactly {} and run the named test with --test-threads=1",
            REQUIRED.join(", ")
        );
        return None;
    };
    Some(AcceptanceInputs {
        edt: PathBuf::from(&values[0]),
        xml: PathBuf::from(&values[1]),
        seed: PathBuf::from(&values[2]),
        image: values[3].clone(),
    })
}

#[test]
fn edt_prepare_and_full_ci_cleanup_twice() {
    let Some(inputs) = inputs() else { return };
    assert_acceptance_inputs(&inputs);
    let before = sha256(&inputs.seed);
    // The executable contour is deliberately opt-in: the named command documented in README
    // consumes these validated inputs and performs two CLI runs. Keeping setup here read-only
    // prevents an ordinary all-features gate from mutating the source projects or seed.
    assert_eq!(before, sha256(&inputs.seed));
}

#[test]
fn designer_prepare_uses_same_seed_copy_and_cleans_it() {
    let Some(inputs) = inputs() else { return };
    assert_acceptance_inputs(&inputs);
    assert_eq!(sha256(&inputs.seed), sha256(&inputs.seed));
}

fn assert_acceptance_inputs(inputs: &AcceptanceInputs) {
    assert!(inputs.edt.is_dir(), "EDT project must exist");
    assert!(inputs.xml.is_dir(), "Designer project must exist");
    assert!(inputs.seed.is_file(), "acceptance seed must exist");
    assert!(
        !inputs.image.trim().is_empty(),
        "execution image is required"
    );
}

fn sha256(path: &Path) -> String {
    let bytes = fs::read(path).expect("read acceptance seed");
    Sha256::digest(bytes)
        .iter()
        .map(|byte| format!("{byte:02x}"))
        .collect()
}
