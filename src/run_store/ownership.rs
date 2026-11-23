use super::*;
use crate::continuation::OrdinaryRunIdentity;

#[derive(Clone, Debug, Serialize, Deserialize)]
pub(super) struct CleanupServerTarget {
    cluster_host: Option<String>,
    ras_port: u16,
    docker: bool,
    #[serde(default)]
    extra_hosts: BTreeMap<String, String>,
}

#[derive(Clone, Debug, Serialize, Deserialize)]
#[serde(deny_unknown_fields)]
pub(super) struct OwnedServerResources {
    pub(super) version: u8,
    registry_root: PathBuf,
    identity: ReservationIdentity,
    profile: String,
    resources: Vec<ReservationResource>,
    released: bool,
    #[serde(default)]
    release_started: bool,
}

impl RunStore {
    pub(crate) fn set_cleanup_access(
        &mut self,
        access: Option<crate::config::CanonicalConfigSnapshot>,
        config: &crate::config::ResolvedConfig,
    ) -> Result<(), RunStoreError> {
        self.record.cleanup_access = access;
        if let crate::config::InfobaseConfig::Server(server) = &config.infobase {
            self.record.cleanup_server_target = Some(CleanupServerTarget {
                cluster_host: server.cluster_host.clone(),
                ras_port: server.ras_port,
                docker: matches!(&config.executor, crate::config::ExecutorConfig::Docker(_)),
                extra_hosts: match &config.executor {
                    crate::config::ExecutorConfig::Docker(executor) => executor.extra_hosts.clone(),
                    crate::config::ExecutorConfig::Local(_) => BTreeMap::new(),
                },
            });
        }
        self.persist()
    }

    pub(crate) fn restore_cleanup_server_target(
        &self,
        config: &mut crate::config::ResolvedConfig,
    ) -> Result<(), RunStoreError> {
        let target = self
            .record
            .cleanup_server_target
            .as_ref()
            .ok_or(RunStoreError::InvalidReservation)?;
        if target.docker != matches!(&config.executor, crate::config::ExecutorConfig::Docker(_)) {
            return Err(RunStoreError::InvalidReservation);
        }
        let crate::config::InfobaseConfig::Server(server) = &mut config.infobase else {
            return Err(RunStoreError::InvalidReservation);
        };
        server.cluster_host = target.cluster_host.clone();
        server.ras_port = target.ras_port;
        if let crate::config::ExecutorConfig::Docker(executor) = &mut config.executor {
            executor.extra_hosts = target.extra_hosts.clone();
        }
        Ok(())
    }

    pub(crate) fn cleanup_access(&self) -> Option<&crate::config::CanonicalConfigSnapshot> {
        self.record.cleanup_access.as_ref()
    }
    pub(crate) fn server_resource_references(&self) -> Vec<ReservationResource> {
        self.record
            .server_resources
            .as_ref()
            .filter(|owned| !owned.released && !owned.release_started)
            .map(|owned| owned.resources.clone())
            .unwrap_or_default()
    }
    pub(super) fn has_server_ownership(&self) -> bool {
        self.record
            .server_resources
            .as_ref()
            .is_some_and(|owned| !owned.released)
    }
    /// Record only this run's resources for history and cleanup. Ordinary
    /// execution locks remain responsible for concurrent access.
    pub fn record_server_resources(
        &mut self,
        resources: &[ReservationResource],
    ) -> Result<(), RunStoreError> {
        if resources
            .iter()
            .any(|resource| !matches!(resource, ReservationResource::Server { .. }))
        {
            return Err(RunStoreError::InvalidReservation);
        }
        if let Some(previous) = &self.record.server_resources {
            self.verify_server_resources()?;
            // Keep the release identity of runs written before registry removal.
            if previous.version == 1 {
                return if resources
                    .iter()
                    .all(|resource| previous.resources.contains(resource))
                {
                    Ok(())
                } else {
                    Err(RunStoreError::InvalidReservation)
                };
            }
        }
        let root = self
            .root
            .canonicalize()
            .map_err(|_| RunStoreError::InvalidReservation)?;
        let identity = match self.identity() {
            Some(identity) => ReservationIdentity::Managed {
                run: identity.clone(),
            },
            None => ReservationIdentity::Ordinary {
                local_run: OrdinaryRunIdentity {
                    run_id: self
                        .root
                        .file_name()
                        .and_then(|name| name.to_str())
                        .ok_or(RunStoreError::InvalidReservation)?
                        .to_owned(),
                    run_root: root.clone(),
                    registry_root: root.clone(),
                },
            },
        };
        let mut all = self
            .record
            .server_resources
            .as_ref()
            .map(|owned| owned.resources.clone())
            .unwrap_or_default();
        for resource in resources {
            if !all.contains(resource) {
                all.push(resource.clone());
            }
        }
        self.record.server_resources = Some(OwnedServerResources {
            version: 2,
            registry_root: root,
            identity,
            profile: self
                .record
                .profile
                .clone()
                .unwrap_or_else(|| "server".into()),
            resources: all,
            released: false,
            release_started: false,
        });
        self.persist()
    }

    pub fn verify_server_resources(&self) -> Result<(), RunStoreError> {
        let Some(owned) = &self.record.server_resources else {
            return Ok(());
        };
        if !matches!(owned.version, 1 | 2) || owned.released || owned.release_started {
            return Err(RunStoreError::InvalidReservation);
        }
        self.verify_server_resource_identity()?;
        if owned.version == 2 {
            return Ok(());
        }
        let registry = ReservationStore::open(&owned.registry_root)
            .map_err(|_| RunStoreError::InvalidReservation)?;
        for resource in &owned.resources {
            registry
                .continue_owner(resource, &owned.identity, &owned.profile)
                .map_err(|error| RunStoreError::reservation(resource, error))?;
        }
        Ok(())
    }

    fn verify_server_resource_identity(&self) -> Result<(), RunStoreError> {
        let owned = self
            .record
            .server_resources
            .as_ref()
            .ok_or(RunStoreError::InvalidReservation)?;
        match &owned.identity {
            ReservationIdentity::Ordinary { local_run } if self.managed.is_none() => {
                if self.root.canonicalize().ok().as_ref() != Some(&local_run.run_root)
                    || self.root.file_name().and_then(|name| name.to_str())
                        != Some(local_run.run_id.as_str())
                    || local_run.registry_root != owned.registry_root
                {
                    return Err(RunStoreError::InvalidReservation);
                }
            }
            ReservationIdentity::Managed { run } if self.identity() == Some(run) => {}
            _ => return Err(RunStoreError::InvalidReservation),
        }
        Ok(())
    }

    pub fn release_server_resources(&mut self) -> Result<(), RunStoreError> {
        let Some(owned) = self.record.server_resources.clone() else {
            return Ok(());
        };
        if owned.released {
            return Ok(());
        }
        if !self.consumer_resources_quiescent() {
            return Err(RunStoreError::InvalidReservation);
        }
        self.verify_server_resource_identity()?;
        if !owned.release_started {
            self.verify_server_resources()?;
            self.record
                .server_resources
                .as_mut()
                .expect("checked ownership")
                .release_started = true;
            self.persist()?;
        }
        if owned.version == 1 {
            let registry = ReservationStore::open(&owned.registry_root)
                .map_err(|_| RunStoreError::InvalidReservation)?;
            for resource in &owned.resources {
                registry
                    .finish_release(resource, &owned.identity)
                    .map_err(|_| RunStoreError::InvalidReservation)?;
            }
        }
        self.record
            .server_resources
            .as_mut()
            .expect("checked ownership")
            .released = true;
        self.persist()
    }

    pub(super) fn begin_server_resources_mutation(
        &self,
        operation: &str,
    ) -> Result<(), RunStoreError> {
        let Some(owned) = &self.record.server_resources else {
            return Ok(());
        };
        self.verify_server_resources()?;
        if owned.version == 2 {
            return Ok(());
        }
        let registry = ReservationStore::open(&owned.registry_root)
            .map_err(|_| RunStoreError::InvalidReservation)?;
        for resource in &owned.resources {
            registry
                .begin_mutation(resource, &owned.identity, operation)
                .map_err(|error| RunStoreError::reservation(resource, error))?;
        }
        Ok(())
    }

    pub(super) fn complete_server_resources_mutation(&self) -> Result<(), RunStoreError> {
        let Some(owned) = &self.record.server_resources else {
            return Ok(());
        };
        if owned.version == 2 {
            return Ok(());
        }
        let registry = ReservationStore::open(&owned.registry_root)
            .map_err(|_| RunStoreError::InvalidReservation)?;
        for resource in &owned.resources {
            registry
                .complete_mutation(resource, &owned.identity)
                .map_err(|_| RunStoreError::InvalidReservation)?;
        }
        Ok(())
    }
}
