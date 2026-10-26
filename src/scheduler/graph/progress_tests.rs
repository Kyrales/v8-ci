use super::*;
use crate::config::{EnvError, EnvSource, HostPolicy, RedactionSet, Selection};
use std::io::Write;
use std::sync::{Arc, Mutex};
use tokio::sync::{Semaphore, mpsc};

#[derive(Clone)]
struct TestEnv;
impl EnvSource for TestEnv {
    fn get(&self, name: &str) -> Result<Option<String>, EnvError> {
        Ok((name == "SONAR_TOKEN").then(|| "test-token".into()))
    }
    fn clone_box(&self) -> Box<dyn EnvSource> {
        Box::new(self.clone())
    }
}

#[derive(Clone, Default)]
struct Capture(Arc<Mutex<Vec<u8>>>);
impl Write for Capture {
    fn write(&mut self, bytes: &[u8]) -> std::io::Result<usize> {
        self.0.lock().unwrap().extend_from_slice(bytes);
        Ok(bytes.len())
    }
    fn flush(&mut self) -> std::io::Result<()> {
        Ok(())
    }
}
impl Capture {
    fn text(&self) -> String {
        String::from_utf8(self.0.lock().unwrap().clone()).unwrap()
    }
}

struct Workers {
    started: mpsc::UnboundedSender<String>,
    prepare: Semaphore,
    sonar: Semaphore,
}
#[async_trait]
impl GraphStepExecutor for Workers {
    async fn execute(
        &self,
        _: &mut RunStoreAccess<'_>,
        stage: GraphStage,
        cancellation: CancellationToken,
    ) -> GraphWorkerResult {
        let id = stage.node.id().clone();
        self.started.send(id.as_str().into()).unwrap();
        let gate = if id.as_str() == "v8.prepare" {
            &self.prepare
        } else {
            &self.sonar
        };
        let outcome = tokio::select! {
            permit = gate.acquire() => { permit.unwrap().forget(); StepExecutionOutcome::Succeeded },
            _ = cancellation.cancelled() => StepExecutionOutcome::Cancelled,
        };
        GraphWorkerResult {
            id,
            outcome,
            resources_quiescent: true,
            materialized: vec![],
            prepared: None,
            progress_message: None,
        }
    }
}
struct Serial;
#[async_trait]
impl StoreStepExecutor for Serial {
    async fn execute(
        &mut self,
        _: &mut RunStore,
        _: &PlanNode,
        _: StageExecutionContext,
        _: CancellationToken,
    ) -> StepExecutionOutcome {
        StepExecutionOutcome::Succeeded
    }
}

#[tokio::test(start_paused = true)]
async fn graph_reports_each_active_stage_every_minute_and_stops_after_completion() {
    let temp = tempfile::tempdir().unwrap();
    let path = temp.path().join("v8ci.yaml");
    std::fs::write(
        temp.path().join("sonar-project.properties"),
        "sonar.projectKey=test\n",
    )
    .unwrap();
    std::fs::write(&path, format!("version: 2\nscheduling: {{max_parallel: 2}}\ninfobase: {{type: file}}\npipelines:\n  ci:\n    - v8.prepare\n    - sonar.scan\n    - v8.cleanup\nsonar:\n  server_url: http://sonar:9000\n  scanner:\n    image: scanner@sha256:{}\n", "a".repeat(64))).unwrap();
    let mut policy = HostPolicy::deny_all();
    policy.allowed_env.insert("SONAR_TOKEN".into());
    policy.mount_roots.push(temp.path().to_owned());
    let config = crate::config::resolve_config(
        crate::config::load_config(&path, &TestEnv).unwrap(),
        Selection::default(),
        &policy,
    )
    .unwrap();
    let plan = crate::planner::Planner::build(&config, "ci").unwrap();
    let mut store = RunStore::create(temp.path(), RedactionSet::default()).unwrap();
    let capture = Capture::default();
    let mut scheduler = Scheduler::new_with_progress(
        &mut store,
        CancellationToken::new(),
        ProgressReporter::with_writer(capture.clone()),
    );
    let (tx, mut rx) = mpsc::unbounded_channel();
    let workers = Workers {
        started: tx,
        prepare: Semaphore::new(0),
        sonar: Semaphore::new(0),
    };
    let mut serial = Serial;
    let control = async {
        let mut starts = BTreeSet::new();
        // Keep simulated time fixed while stage-log filesystem I/O completes.
        while starts.len() < 2 {
            if let Ok(id) = rx.try_recv() {
                starts.insert(id);
            }
            tokio::task::yield_now().await;
        }
        assert!(!capture.text().contains("Step running:"));
        tokio::time::advance(std::time::Duration::from_secs(60)).await;
        for _ in 0..10 {
            tokio::task::yield_now().await;
        }
        let text = capture.text();
        assert!(
            text.contains("Step running: v8.prepare; attempt=1; elapsed=00:01:00"),
            "{text}"
        );
        assert!(
            text.contains("Step running: sonar.scan; attempt=1; elapsed=00:01:00"),
            "{text}"
        );
        workers.sonar.add_permits(1);
        while !capture.text().contains("Step completed: sonar.scan") {
            tokio::task::yield_now().await;
        }
        tokio::time::advance(std::time::Duration::from_secs(60)).await;
        for _ in 0..10 {
            tokio::task::yield_now().await;
        }
        let text = capture.text();
        assert!(
            text.contains("Step running: v8.prepare; attempt=1; elapsed=00:02:00"),
            "{text}"
        );
        assert_eq!(text.matches("Step running: sonar.scan").count(), 1);
        workers.prepare.add_permits(1);
    };
    let (result, ()) = tokio::join!(
        scheduler.run_graph(&plan, None, &workers, &mut serial),
        control
    );
    result.unwrap();
    let before = capture.text();
    tokio::time::advance(std::time::Duration::from_secs(180)).await;
    assert_eq!(capture.text(), before);
    assert_eq!(before.matches("Step running:").count(), 3);
}
