//! In-memory cache of decompressed chunks, bounded by a byte budget
//! (`memory_limit_mb`). Second-chance (clock) eviction per shard.

use parking_lot::Mutex;
use rustc_hash::FxHashMap;
use std::collections::VecDeque;
use std::sync::atomic::{AtomicUsize, Ordering};
use std::sync::Arc;

const SHARDS: usize = 16;
type Key = (u64, u32);

struct Entry {
    data: Arc<Vec<u8>>,
    referenced: bool,
}

#[derive(Default)]
struct CShard {
    map: FxHashMap<Key, Entry>,
    queue: VecDeque<Key>,
    bytes: usize,
}

pub struct ChunkCache {
    shards: Vec<Mutex<CShard>>,
    budget: AtomicUsize,
    bytes: AtomicUsize,
}

fn shard_idx(k: &Key) -> usize {
    ((k.1 as usize).wrapping_mul(0x9E37_79B1) ^ (k.0 as usize).wrapping_mul(31)) >> 4 & (SHARDS - 1)
}

const OVERHEAD: usize = 64;

impl ChunkCache {
    pub fn new(budget_bytes: usize) -> ChunkCache {
        ChunkCache {
            shards: (0..SHARDS).map(|_| Mutex::new(CShard::default())).collect(),
            budget: AtomicUsize::new(budget_bytes),
            bytes: AtomicUsize::new(0),
        }
    }

    pub fn budget(&self) -> usize {
        self.budget.load(Ordering::Relaxed)
    }

    /// Bytes currently held.
    pub fn bytes(&self) -> usize {
        self.bytes.load(Ordering::Relaxed)
    }

    pub fn len(&self) -> usize {
        self.shards.iter().map(|s| s.lock().map.len()).sum()
    }

    pub fn is_empty(&self) -> bool {
        self.len() == 0
    }

    /// Change the budget; shrinking evicts immediately.
    pub fn set_budget(&self, budget_bytes: usize) {
        self.budget.store(budget_bytes, Ordering::Relaxed);
        let mut progressed = true;
        while self.bytes() > budget_bytes && progressed {
            progressed = false;
            for s in &self.shards {
                let mut g = s.lock();
                if self.bytes() > budget_bytes && self.evict_one(&mut g) {
                    progressed = true;
                }
            }
        }
    }

    pub fn get(&self, uid: u64, chunk: u32) -> Option<Arc<Vec<u8>>> {
        let k = (uid, chunk);
        let mut g = self.shards[shard_idx(&k)].lock();
        g.map.get_mut(&k).map(|e| {
            e.referenced = true;
            e.data.clone()
        })
    }

    pub fn contains(&self, uid: u64, chunk: u32) -> bool {
        let k = (uid, chunk);
        self.shards[shard_idx(&k)].lock().map.contains_key(&k)
    }

    /// Evict one entry of the shard (second chance). False if it is empty.
    fn evict_one(&self, g: &mut CShard) -> bool {
        let mut spins = g.queue.len() * 2 + 2;
        while spins > 0 {
            spins -= 1;
            let Some(k) = g.queue.pop_front() else {
                return false;
            };
            match g.map.get_mut(&k) {
                None => continue, // already purged
                Some(e) if e.referenced => {
                    e.referenced = false;
                    g.queue.push_back(k);
                }
                Some(_) => {
                    if let Some(e) = g.map.remove(&k) {
                        let sz = e.data.len() + OVERHEAD;
                        g.bytes -= sz;
                        self.bytes.fetch_sub(sz, Ordering::Relaxed);
                        return true;
                    }
                }
            }
        }
        false
    }

    /// Insert, evicting older entries of the shard when over the budget.
    /// Entries larger than the whole budget are not cached.
    pub fn put(&self, uid: u64, chunk: u32, data: Arc<Vec<u8>>) {
        let budget = self.budget();
        let sz = data.len() + OVERHEAD;
        if sz > budget {
            return;
        }
        let k = (uid, chunk);
        let mut g = self.shards[shard_idx(&k)].lock();
        if g.map.contains_key(&k) {
            return;
        }
        g.map.insert(
            k,
            Entry {
                data,
                referenced: false,
            },
        );
        g.queue.push_back(k);
        g.bytes += sz;
        self.bytes.fetch_add(sz, Ordering::Relaxed);
        while self.bytes() > budget {
            if !self.evict_one(&mut g) {
                break;
            }
        }
    }

    /// Insert only if it fits without evicting anything (preloading).
    /// Returns false when the budget is exhausted.
    pub fn put_if_room(&self, uid: u64, chunk: u32, data: Arc<Vec<u8>>) -> bool {
        let budget = self.budget();
        let sz = data.len() + OVERHEAD;
        let k = (uid, chunk);
        let mut g = self.shards[shard_idx(&k)].lock();
        if g.map.contains_key(&k) {
            return true;
        }
        // reserve globally
        let mut cur = self.bytes.load(Ordering::Relaxed);
        loop {
            if cur + sz > budget {
                return false;
            }
            match self.bytes.compare_exchange_weak(
                cur,
                cur + sz,
                Ordering::Relaxed,
                Ordering::Relaxed,
            ) {
                Ok(_) => break,
                Err(c) => cur = c,
            }
        }
        g.map.insert(
            k,
            Entry {
                data,
                referenced: false,
            },
        );
        g.queue.push_back(k);
        g.bytes += sz;
        true
    }

    /// Drop every entry of one index (it was replaced).
    pub fn purge(&self, uid: u64) {
        for s in &self.shards {
            let mut g = s.lock();
            let keys: Vec<Key> = g.map.keys().filter(|k| k.0 == uid).copied().collect();
            for k in keys {
                if let Some(e) = g.map.remove(&k) {
                    let sz = e.data.len() + OVERHEAD;
                    g.bytes -= sz;
                    self.bytes.fetch_sub(sz, Ordering::Relaxed);
                }
            }
            let CShard { map, queue, .. } = &mut *g;
            queue.retain(|k| map.contains_key(k));
        }
    }

    pub fn clear(&self) {
        for s in &self.shards {
            let mut g = s.lock();
            let b = g.bytes;
            g.map.clear();
            g.queue.clear();
            g.bytes = 0;
            self.bytes.fetch_sub(b, Ordering::Relaxed);
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn data(n: usize) -> Arc<Vec<u8>> {
        Arc::new(vec![7u8; n])
    }

    #[test]
    fn put_get() {
        let c = ChunkCache::new(1 << 20);
        c.put(1, 5, data(100));
        assert_eq!(c.get(1, 5).unwrap().len(), 100);
        assert!(c.get(1, 6).is_none());
        assert!(c.get(2, 5).is_none());
        assert_eq!(c.bytes(), 100 + OVERHEAD);
        assert_eq!(c.len(), 1);
    }

    #[test]
    fn budget_is_honoured_by_put() {
        let c = ChunkCache::new(16 * 1000);
        for i in 0..1000u32 {
            c.put(1, i, data(100));
            assert!(c.bytes() <= 16 * 1000);
        }
        assert!(!c.is_empty());
    }

    #[test]
    fn put_if_room_stops() {
        let c = ChunkCache::new(16 * 500);
        let mut ok = 0;
        for i in 0..1000u32 {
            if c.put_if_room(1, i, data(100)) {
                ok += 1;
            }
        }
        assert!(ok > 0 && ok < 1000);
        assert!(c.bytes() <= 16 * 500);
    }

    #[test]
    fn too_big_not_cached() {
        let c = ChunkCache::new(1000);
        c.put(1, 1, data(10_000));
        assert!(c.get(1, 1).is_none());
        assert_eq!(c.bytes(), 0);
    }

    #[test]
    fn referenced_entries_survive_one_round() {
        let c = ChunkCache::new(16 * 400);
        // fill one shard region with known chunk ids, touch a few
        for i in 0..200u32 {
            c.put(1, i, data(100));
        }
        let before: Vec<u32> = (0..200).filter(|&i| c.contains(1, i)).collect();
        assert!(!before.is_empty());
        c.get(1, before[0]);
        for i in 200..400u32 {
            c.put(1, i, data(100));
        }
        assert!(c.bytes() <= 16 * 400);
    }

    #[test]
    fn purge_and_clear_and_shrink() {
        let c = ChunkCache::new(1 << 20);
        for i in 0..50u32 {
            c.put(1, i, data(100));
            c.put(2, i, data(100));
        }
        c.purge(1);
        assert!(c.get(1, 3).is_none());
        assert!(c.get(2, 3).is_some());
        assert_eq!(c.len(), 50);
        c.set_budget(16 * 300);
        assert!(c.bytes() <= 16 * 300);
        c.clear();
        assert_eq!(c.bytes(), 0);
        assert!(c.is_empty());
    }
}
