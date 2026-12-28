"""Opt-in LRU UIA snapshot cache and structural diff engine for win_gui_uia."""
from __future__ import annotations

import threading
import time
from collections import OrderedDict, deque

MAX_UIA_CACHE_ENTRIES = 32
MAX_CACHE_TTL_MS = 60000
DEFAULT_SELECTOR_KEY = "foreground"

_COMPARE_FIELDS = (
    "role",
    "name",
    "id",
    "enabled",
    "rect",
    "value",
    "accelerator_key",
    "access_key",
)


def _norm_target(target_name) -> str:
    return "" if target_name is None else str(target_name)


def _clone_value(val):
    """Fast recursive clone for JSON-compatible scalars/lists/dicts without copy.deepcopy."""
    if isinstance(val, list):
        if not val:
            return []
        for item in val:
            if isinstance(item, (dict, list)):
                return [_clone_value(x) for x in val]
        return list(val)
    if isinstance(val, dict):
        return {k: _clone_value(v) for k, v in val.items()}
    return val


def _clone_node(el: dict) -> dict:
    """Fast shallow-plus-rect clone for flat UIA element dictionaries."""
    out = {}
    for k, v in el.items():
        if isinstance(v, list):
            if v and isinstance(v[0], (dict, list)):
                out[k] = [_clone_value(x) for x in v]
            else:
                out[k] = list(v)
        elif isinstance(v, dict):
            out[k] = _clone_value(v)
        else:
            out[k] = v
    return out


def _extract_layout_hash(resp: dict) -> str:
    if not isinstance(resp, dict):
        return ""
    return str(resp.get("layout_hash") or "").strip()


def _extract_active_hwnd(resp: dict):
    if not isinstance(resp, dict):
        return None
    raw = resp.get("active_hwnd")
    if raw is None:
        scr = resp.get("screen")
        if isinstance(scr, dict):
            raw = scr.get("active_hwnd")
    if isinstance(raw, int) and not isinstance(raw, bool):
        return raw
    return None


def _extract_active_window(resp: dict) -> str:
    if not isinstance(resp, dict):
        return ""
    raw = resp.get("active_window")
    if raw is None:
        scr = resp.get("screen")
        if isinstance(scr, dict):
            raw = scr.get("active_window")
    return str(raw or "").strip()


def _has_active_window_field(resp: dict) -> bool:
    if not isinstance(resp, dict):
        return False
    if "active_window" in resp:
        return True
    scr = resp.get("screen")
    return isinstance(scr, dict) and "active_window" in scr


def _extract_mutation_seq(resp: dict):
    if not isinstance(resp, dict):
        return None
    raw = resp.get("mutation_seq")
    if isinstance(raw, int) and not isinstance(raw, bool):
        return raw
    return None


def _compact_node(el) -> dict:
    if not isinstance(el, dict):
        return {}
    out = {}
    has_rect = "rect" in el and el["rect"] is not None
    for k, v in el.items():
        if k == "center" and has_rect:
            continue
        if k == "enabled" and v is True:
            continue
        if k in ("id", "name", "value", "access_key", "accelerator_key") and (v is None or v == ""):
            continue
        out[k] = list(v) if isinstance(v, list) else _clone_value(v) if isinstance(v, dict) else v
    return out


def _node_role(el: dict) -> str:
    return str(el.get("role") or el.get("control_type") or "").strip()


def _node_aid(el: dict) -> str:
    return str(el.get("id") or el.get("automation_id") or "").strip()


def _node_name(el: dict) -> str:
    return str(el.get("name") or "").strip()


def _node_loc(el: dict):
    path = el.get("path")
    if path is not None and str(path).strip():
        return ("path", str(path).strip())
    rect = el.get("rect")
    if isinstance(rect, (list, tuple)) and len(rect) == 4:
        return ("rect", tuple(rect))
    return None


def _node_identity(el: dict) -> tuple:
    return (_node_role(el), _node_aid(el), _node_name(el), _node_loc(el))


def _canonical_field_value(el: dict, field: str):
    if field == "role":
        return _node_role(el)
    if field == "id":
        return _node_aid(el)
    if field == "name":
        return _node_name(el)
    if field == "enabled":
        val = el.get("enabled", True)
        return True if val is None else bool(val)
    if field == "rect":
        rect = el.get("rect")
        return tuple(rect) if isinstance(rect, (list, tuple)) else None
    val = el.get(field)
    return "" if val is None else str(val)


def _diff_node_fields(old_el: dict, new_el: dict) -> dict:
    prev = {}
    for field in _COMPARE_FIELDS:
        old_val = _canonical_field_value(old_el, field)
        new_val = _canonical_field_value(new_el, field)
        if old_val != new_val:
            if field == "rect":
                prev[field] = list(old_val) if old_val is not None else None
            else:
                prev[field] = old_val
    return prev


def _pair_unique_by_key(old_nodes: list, new_nodes: list, old_rem: list, new_rem: list, key_fn):
    old_by_key = {}
    old_counts = {}
    for idx in old_rem:
        k = key_fn(old_nodes[idx])
        if k is None:
            continue
        old_counts[k] = old_counts.get(k, 0) + 1
        old_by_key[k] = idx

    new_by_key = {}
    new_counts = {}
    for idx in new_rem:
        k = key_fn(new_nodes[idx])
        if k is None:
            continue
        new_counts[k] = new_counts.get(k, 0) + 1
        new_by_key[k] = idx

    matched = []
    matched_old = set()
    matched_new = set()
    for k, old_idx in old_by_key.items():
        if old_counts[k] == 1 and new_counts.get(k) == 1:
            new_idx = new_by_key[k]
            matched.append((old_idx, new_idx))
            matched_old.add(old_idx)
            matched_new.add(new_idx)
    next_old = [i for i in old_rem if i not in matched_old]
    next_new = [i for i in new_rem if i not in matched_new]
    return matched, next_old, next_new


def diff_uia_elements(prev_elements, new_elements) -> dict:
    """Compare two UIA element snapshots and return compact added/removed/updated diff."""
    old_nodes = [el for el in (prev_elements or ()) if isinstance(el, dict)]
    new_nodes = [el for el in (new_elements or ()) if isinstance(el, dict)]

    # Pass 1: exact (control_type, automation_id, name, path/rect) FIFO match
    old_buckets = {}
    for idx, el in enumerate(old_nodes):
        old_buckets.setdefault(_node_identity(el), deque()).append(idx)

    matched_pairs = []
    matched_old = set()
    matched_new = set()
    for new_idx, el in enumerate(new_nodes):
        q = old_buckets.get(_node_identity(el))
        if q:
            old_idx = q.popleft()
            matched_pairs.append((old_idx, new_idx))
            matched_old.add(old_idx)
            matched_new.add(new_idx)

    old_rem = [i for i in range(len(old_nodes)) if i not in matched_old]
    new_rem = [i for i in range(len(new_nodes)) if i not in matched_new]

    # Pass 2: unique stable fallbacks for updated nodes (renamed, moved, or toggled)
    for key_fn in (
        lambda el: (_node_role(el), _node_aid(el)) if _node_aid(el) else None,
        lambda el: (_node_role(el), _node_name(el)) if (not _node_aid(el) and _node_name(el)) else None,
        lambda el: (_node_role(el), _node_loc(el)) if (not _node_aid(el) and _node_loc(el) is not None) else None,
    ):
        if not old_rem or not new_rem:
            break
        pairs, old_rem, new_rem = _pair_unique_by_key(old_nodes, new_nodes, old_rem, new_rem, key_fn)
        matched_pairs.extend(pairs)

    matched_pairs.sort(key=lambda p: p[1])
    updated = []
    unchanged_count = 0
    for old_idx, new_idx in matched_pairs:
        prev_diff = _diff_node_fields(old_nodes[old_idx], new_nodes[new_idx])
        if not prev_diff:
            unchanged_count += 1
        else:
            item = _compact_node(new_nodes[new_idx])
            item["prev"] = prev_diff
            updated.append(item)

    removed = [_compact_node(old_nodes[i]) for i in old_rem]
    added = [_compact_node(new_nodes[i]) for i in new_rem]
    changed = bool(added or removed or updated)
    return {
        "changed": changed,
        "added": added,
        "removed": removed,
        "updated": updated,
        "unchanged_count": unchanged_count,
    }


class UiaSnapshotCache:
    """Thread-safe bounded LRU cache for UIA snapshots and diff baselines.

    Snapshots are cloned once on store into immutable internal tuples and shared
    between TTL entries and diff baselines without redundant copy.deepcopy passes.
    """

    def __init__(self, max_entries: int = MAX_UIA_CACHE_ENTRIES, clock=None):
        self._lock = threading.Lock()
        self._max_entries = max(1, int(max_entries))
        self._clock = clock or time.monotonic
        self._ttl_entries: OrderedDict = OrderedDict()
        self._diff_baselines: OrderedDict = OrderedDict()

    @staticmethod
    def make_cache_key(
        target_name,
        selector_key: str,
        depth: int,
        max_nodes: int,
        format_flags: str = "compact",
    ) -> tuple:
        return (
            _norm_target(target_name),
            str(selector_key or DEFAULT_SELECTOR_KEY),
            int(depth),
            int(max_nodes),
            str(format_flags or "compact"),
        )

    def peek_ttl(self, cache_key: tuple, ttl_ms: int):
        if ttl_ms <= 0:
            return None
        now = self._clock()
        with self._lock:
            entry = self._ttl_entries.get(cache_key)
            if entry is None:
                return None
            age_ms = int((now - entry["stored_at"]) * 1000.0)
            if age_ms < 0:
                age_ms = 0
            if age_ms > ttl_ms:
                self._ttl_entries.pop(cache_key, None)
                return None
            self._ttl_entries.move_to_end(cache_key)
            # Shallow header copy only; elements tuple is treated as immutable
            return dict(entry), age_ms

    @staticmethod
    def is_ping_consistent(entry: dict, ping_resp: dict) -> bool:
        if not isinstance(entry, dict) or not isinstance(ping_resp, dict):
            return False
        if not ping_resp.get("ok") or ping_resp.get("locked"):
            return False

        cached_lh = str(entry.get("layout_hash") or "").strip()
        ping_lh = _extract_layout_hash(ping_resp)
        if cached_lh or ping_lh:
            if cached_lh.lower() != ping_lh.lower():
                return False

        cached_hwnd = entry.get("active_hwnd")
        ping_hwnd = _extract_active_hwnd(ping_resp)
        if cached_hwnd is not None and ping_hwnd is not None and cached_hwnd != ping_hwnd:
            return False

        cached_win = str(entry.get("active_window") or "").strip()
        ping_win = _extract_active_window(ping_resp)
        if _has_active_window_field(ping_resp) and cached_win != ping_win:
            return False

        cached_seq = entry.get("mutation_seq")
        ping_seq = _extract_mutation_seq(ping_resp)
        if cached_seq is not None and ping_seq is not None and cached_seq != ping_seq:
            return False

        return True

    @staticmethod
    def is_diff_baseline_compatible(baseline: dict, resp: dict, *, depth=None, max_nodes=None) -> bool:
        if not isinstance(baseline, dict) or not isinstance(resp, dict):
            return False
        b_hwnd = baseline.get("active_hwnd")
        r_hwnd = _extract_active_hwnd(resp)
        if (b_hwnd is not None or r_hwnd is not None) and b_hwnd != r_hwnd:
            return False
        b_lh = str(baseline.get("layout_hash") or "").strip()
        r_lh = _extract_layout_hash(resp)
        if (b_lh or r_lh) and b_lh.lower() != r_lh.lower():
            return False
        b_depth = baseline.get("depth")
        if b_depth is not None and depth is not None and int(b_depth) != int(depth):
            return False
        b_max = baseline.get("max_nodes")
        if b_max is not None and max_nodes is not None and int(b_max) != int(max_nodes):
            return False
        return True

    @staticmethod
    def build_cached_response(entry: dict, age_ms: int) -> dict:
        if "response_meta" in entry:
            out = {k: _clone_value(v) for k, v in entry["response_meta"].items()}
            if entry.get("has_elements"):
                out["elements"] = [_clone_node(el) for el in entry.get("elements") or ()]
        else:
            out = _clone_value(entry.get("response") or {})
        out["cached"] = True
        out["cache_age_ms"] = max(0, int(age_ms))
        return out

    def store(
        self,
        cache_key: tuple,
        resp: dict,
        *,
        target_name=None,
        selector_key: str = DEFAULT_SELECTOR_KEY,
        depth=None,
        max_nodes=None,
    ) -> None:
        if not isinstance(resp, dict) or not resp.get("ok"):
            return
        now = self._clock()
        tkey = _norm_target(target_name)
        skey = str(selector_key or DEFAULT_SELECTOR_KEY)
        eff_depth = int(depth) if depth is not None else (int(cache_key[2]) if isinstance(cache_key, tuple) and len(cache_key) >= 4 else None)
        eff_max = int(max_nodes) if max_nodes is not None else (int(cache_key[3]) if isinstance(cache_key, tuple) and len(cache_key) >= 4 else None)

        has_elements = "elements" in resp and isinstance(resp.get("elements"), list)
        stored_elements = tuple(
            _clone_node(el) for el in (resp.get("elements") or ()) if isinstance(el, dict)
        )
        response_meta = {k: _clone_value(v) for k, v in resp.items() if k != "elements"}
        layout_hash = _extract_layout_hash(resp)
        active_hwnd = _extract_active_hwnd(resp)
        active_window = _extract_active_window(resp)
        mutation_seq = _extract_mutation_seq(resp)

        entry = {
            "stored_at": now,
            "response_meta": response_meta,
            "has_elements": has_elements,
            "elements": stored_elements,
            "layout_hash": layout_hash,
            "active_hwnd": active_hwnd,
            "active_window": active_window,
            "mutation_seq": mutation_seq,
            "depth": eff_depth,
            "max_nodes": eff_max,
            "target_key": tkey,
            "selector_key": skey,
        }
        diff_key = (tkey, skey)
        baseline = {
            "stored_at": now,
            "elements": stored_elements,
            "layout_hash": layout_hash,
            "active_hwnd": active_hwnd,
            "active_window": active_window,
            "mutation_seq": mutation_seq,
            "depth": eff_depth,
            "max_nodes": eff_max,
        }
        with self._lock:
            self._ttl_entries[cache_key] = entry
            self._ttl_entries.move_to_end(cache_key)
            while len(self._ttl_entries) > self._max_entries:
                self._ttl_entries.popitem(last=False)

            self._diff_baselines[diff_key] = baseline
            self._diff_baselines.move_to_end(diff_key)
            while len(self._diff_baselines) > self._max_entries:
                self._diff_baselines.popitem(last=False)

    def get_diff_baseline(self, target_name=None, selector_key: str = DEFAULT_SELECTOR_KEY):
        diff_key = (_norm_target(target_name), str(selector_key or DEFAULT_SELECTOR_KEY))
        with self._lock:
            base = self._diff_baselines.get(diff_key)
            if base is None:
                return None
            self._diff_baselines.move_to_end(diff_key)
            # diff_uia_elements only reads elements; share immutable tuple directly
            return dict(base)

    def invalidate_target(self, target_name=None, *, clear_diff: bool = False) -> int:
        tkey = _norm_target(target_name)
        removed = 0
        with self._lock:
            for k in [k for k in self._ttl_entries if k[0] == tkey]:
                self._ttl_entries.pop(k, None)
                removed += 1
            if clear_diff:
                for k in [k for k in self._diff_baselines if k[0] == tkey]:
                    self._diff_baselines.pop(k, None)
        return removed

    def clear(self) -> None:
        with self._lock:
            self._ttl_entries.clear()
            self._diff_baselines.clear()

    def size(self) -> int:
        with self._lock:
            return len(self._ttl_entries)


_UIA_CACHE = UiaSnapshotCache()


def invalidate_target_uia_cache(target_name=None, *, clear_diff: bool = False) -> int:
    return _UIA_CACHE.invalidate_target(target_name=target_name, clear_diff=clear_diff)


def clear_uia_cache() -> None:
    _UIA_CACHE.clear()
