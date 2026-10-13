use super::RunStore;
use std::path::{Path, PathBuf};
use std::sync::Mutex;

/// One store remains owned by the block. Transactions cannot await, so running
/// processes, file copies, and database restores never retain its mutable borrow.
pub struct SharedRunStore<'store> {
    root: PathBuf,
    store: Mutex<&'store mut RunStore>,
}

trait StoreTransactions: Send + Sync {
    fn transact(&self, action: &mut dyn FnMut(&mut RunStore));
}

impl StoreTransactions for SharedRunStore<'_> {
    fn transact(&self, action: &mut dyn FnMut(&mut RunStore)) {
        let mut store = self.store.lock().expect("run store transaction poisoned");
        action(&mut store);
    }
}

impl<'store> SharedRunStore<'store> {
    pub fn new(store: &'store mut RunStore) -> Self {
        Self {
            root: store.root().to_path_buf(),
            store: Mutex::new(store),
        }
    }

    pub fn access(&self) -> RunStoreAccess<'_> {
        RunStoreAccess {
            root: self.root.clone(),
            owner: StoreOwner::Shared(self),
        }
    }
}

enum StoreOwner<'store> {
    Borrowed(&'store mut RunStore),
    Shared(&'store dyn StoreTransactions),
}

/// A short-lived view used by a worker; it cannot expose a store guard.
pub struct RunStoreAccess<'store> {
    root: PathBuf,
    owner: StoreOwner<'store>,
}

impl<'store> RunStoreAccess<'store> {
    pub fn new(store: &'store mut RunStore) -> Self {
        Self {
            root: store.root().to_path_buf(),
            owner: StoreOwner::Borrowed(store),
        }
    }

    pub fn root(&self) -> &Path {
        &self.root
    }

    pub(crate) fn borrowed_store(&mut self) -> Option<&mut RunStore> {
        match &mut self.owner {
            StoreOwner::Borrowed(store) => Some(store),
            StoreOwner::Shared(_) => None,
        }
    }

    pub(crate) fn reborrow(&mut self) -> RunStoreAccess<'_> {
        let owner = match &mut self.owner {
            StoreOwner::Borrowed(store) => StoreOwner::Borrowed(store),
            StoreOwner::Shared(store) => StoreOwner::Shared(*store),
        };
        RunStoreAccess {
            root: self.root.clone(),
            owner,
        }
    }

    pub(crate) fn with<T>(&mut self, action: impl FnOnce(&mut RunStore) -> T) -> T {
        match &mut self.owner {
            StoreOwner::Borrowed(store) => action(store),
            StoreOwner::Shared(store) => {
                let mut action = Some(action);
                let mut result = None;
                store.transact(&mut |store| {
                    result = Some(action.take().expect("single store transaction")(store));
                });
                result.expect("store transaction completed")
            }
        }
    }
}
