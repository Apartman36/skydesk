"""Shot-space coordinate mapping, screenshot metadata cache, and strict scalar helpers."""
from __future__ import annotations

import math
import threading
from collections import OrderedDict

_INT32_MIN = -(1 << 31)
_INT32_MAX = (1 << 31) - 1
_INT64_MIN = -(1 << 63)
_INT64_MAX = (1 << 63) - 1
_MAX_FRAME_HASH_ENTRIES = 64

_LAST_SHOT_LOCK = threading.Lock()
_LAST_SHOT_META = None
_TARGET_SHOT_META = {}
_STICKY_REGIONS = {}
_LAST_FRAME_HASHES = OrderedDict()


class _ShotCoordError(Exception):
    """Raised when coord_space='shot' cannot safely map screenshot coordinates."""

    def __init__(self, error_code: str, message: str):
        super().__init__(message)
        self.error_code = error_code
        self.message = message


def _is_strict_int(val) -> bool:
    return isinstance(val, int) and not isinstance(val, bool)


def _as_bool(a: dict, key: str, default: bool = False) -> bool:
    if key not in a or a[key] is None:
        return default
    val = a[key]
    if not isinstance(val, bool):
        raise TypeError(f"{key} must be a boolean")
    return val


def _as_int(
    a: dict,
    key: str,
    default=None,
    required: bool = False,
    *,
    min_val: int = _INT32_MIN,
    max_val: int = _INT32_MAX,
):
    if key not in a or a[key] is None:
        if required:
            raise KeyError(key)
        return default
    val = a[key]
    if isinstance(val, bool) or not isinstance(val, int):
        raise TypeError(f"{key} must be an integer")
    if (min_val is not None and val < min_val) or (max_val is not None and val > max_val):
        raise ValueError(f"{key} out of integer range [{min_val}, {max_val}]")
    return val


def _as_str(a: dict, key: str, default: str = "", required: bool = False) -> str:
    if key not in a or a[key] is None:
        if required:
            raise TypeError(f"{key} must be a string")
        return default
    val = a[key]
    if not isinstance(val, str):
        raise TypeError(f"{key} must be a string")
    return val


def _parse_rect_param(val, name: str) -> list:
    if not isinstance(val, list) or len(val) != 4:
        raise ValueError(f"{name} must be an array of 4 integers [x, y, width, height]")
    nums = []
    for v in val:
        if isinstance(v, bool) or not isinstance(v, int):
            raise TypeError(f"{name} must contain 4 integers")
        if v < _INT32_MIN or v > _INT32_MAX:
            raise ValueError(f"{name} coordinates must be 32-bit integers")
        nums.append(v)
    if nums[2] <= 0 or nums[3] <= 0:
        raise ValueError(f"{name} width and height must be positive")
    return nums


def _parse_region_str(raw: str, name: str = "region") -> list:
    parts = [p.strip() for p in str(raw).split(",")]
    if len(parts) != 4:
        raise ValueError(f"{name} must be 'x,y,width,height' (4 comma-separated integers)")
    try:
        nums = [int(p) for p in parts]
    except ValueError:
        raise ValueError(f"{name} must contain 4 integers: {raw!r}")
    if any(v < _INT32_MIN or v > _INT32_MAX for v in nums):
        raise ValueError(f"{name} coordinates must be 32-bit integers")
    if nums[2] <= 0 or nums[3] <= 0:
        raise ValueError(f"{name} width and height must be positive")
    return nums


def _step_truthy_for_csharp(val) -> bool:
    """Fail-closed truthiness check matching C# Convert.ToBoolean coercions."""
    if val is None or val is False:
        return False
    if isinstance(val, (int, float)):
        return val != 0
    if isinstance(val, str):
        return val.strip().lower() not in ("", "0", "0.0", "false")
    return True


def _step_positive_int_for_csharp(val) -> bool:
    """Fail-closed non-zero int check matching C# unchecked((int)Convert.ToInt64) coercions."""
    if val is None or val is False:
        return False
    if val is True:
        return True
    if isinstance(val, (int, float)):
        return val != 0
    if isinstance(val, str):
        s = val.strip().lower()
        if s in ("", "0", "0.0", "false"):
            return False
        try:
            return float(s) != 0
        except ValueError:
            return True
    return True


def _clear_shot_meta() -> None:
    global _LAST_SHOT_META
    with _LAST_SHOT_LOCK:
        _LAST_SHOT_META = None
        _TARGET_SHOT_META.clear()
        _STICKY_REGIONS.clear()
        _LAST_FRAME_HASHES.clear()


def _get_sticky_region(target: str = None):
    with _LAST_SHOT_LOCK:
        reg = _STICKY_REGIONS.get(target)
        return list(reg) if isinstance(reg, list) else None


def _set_sticky_region(region, target: str = None) -> None:
    with _LAST_SHOT_LOCK:
        if region is None:
            _STICKY_REGIONS.pop(target, None)
        else:
            _STICKY_REGIONS[target] = list(region)


def _get_last_frame_hash(target: str = None, scope: str = "") -> str:
    with _LAST_SHOT_LOCK:
        entry = _LAST_FRAME_HASHES.get((target, scope))
        if isinstance(entry, dict):
            return str(entry.get("frame_hash") or "")
        return str(entry or "")


def _set_last_frame_hash(
    frame_hash: str,
    target: str = None,
    scope: str = "",
    *,
    shot_meta: dict = None,
    active_window=None,
) -> None:
    fh = str(frame_hash or "").strip()
    if not fh:
        return
    key = (target, scope)
    with _LAST_SHOT_LOCK:
        prev = _LAST_FRAME_HASHES.get(key)
        prev_meta = None
        prev_aw = False
        if isinstance(prev, dict) and str(prev.get("frame_hash") or "").lower() == fh.lower():
            if isinstance(prev.get("shot_meta"), dict):
                prev_meta = dict(prev["shot_meta"])
            prev_aw = bool(prev.get("active_window"))
        eff_meta = dict(shot_meta) if isinstance(shot_meta, dict) else prev_meta
        eff_aw = bool(active_window) if active_window is not None else (
            bool(eff_meta.get("active_window")) if isinstance(eff_meta, dict) else prev_aw
        )
        _LAST_FRAME_HASHES[key] = {
            "frame_hash": fh,
            "shot_meta": eff_meta,
            "active_window": eff_aw,
        }
        _LAST_FRAME_HASHES.move_to_end(key)
        while len(_LAST_FRAME_HASHES) > _MAX_FRAME_HASH_ENTRIES:
            _LAST_FRAME_HASHES.popitem(last=False)


def _restore_shot_meta_for_unchanged(frame_hash: str, target: str = None, scope: str = "") -> bool:
    """Restore cached shot transform when if_changed_from returns unchanged: true."""
    global _LAST_SHOT_META
    fh = str(frame_hash or "").strip().lower()
    if not fh:
        return False
    with _LAST_SHOT_LOCK:
        matched_key = None
        matched_meta = None
        cand = _LAST_FRAME_HASHES.get((target, scope))
        if isinstance(cand, dict) and str(cand.get("frame_hash") or "").lower() == fh and isinstance(cand.get("shot_meta"), dict):
            matched_key = (target, scope)
            matched_meta = dict(cand["shot_meta"])
        else:
            for k, v in reversed(list(_LAST_FRAME_HASHES.items())):
                if k[0] == target and isinstance(v, dict) and str(v.get("frame_hash") or "").lower() == fh and isinstance(v.get("shot_meta"), dict):
                    matched_key = k
                    matched_meta = dict(v["shot_meta"])
                    break
        if matched_meta is None:
            return False
        if matched_key is not None:
            _LAST_FRAME_HASHES.move_to_end(matched_key)
        if target is None:
            _LAST_SHOT_META = matched_meta
        else:
            _TARGET_SHOT_META[target] = matched_meta
        return True


def _last_shot_was_active_window(target: str = None) -> bool:
    with _LAST_SHOT_LOCK:
        raw_shot = _LAST_SHOT_META if target is None else _TARGET_SHOT_META.get(target)
        return bool(raw_shot.get("active_window")) if isinstance(raw_shot, dict) else False


def _record_shot_meta(resp: dict, img: dict, target: str = None, active_window: bool = False):
    global _LAST_SHOT_META
    x = img.get("x", 0)
    y = img.get("y", 0)
    w = img.get("width", 0)
    h = img.get("height", 0)
    orig_w = img.get("orig_width", w)
    orig_h = img.get("orig_height", h)
    if not all(_is_strict_int(v) for v in (x, y, w, h, orig_w, orig_h)):
        return None
    if w <= 0 or h <= 0 or orig_w <= 0 or orig_h <= 0:
        return None
    if any(abs(v) > 10**9 for v in (x, y, w, h, orig_w, orig_h)):
        return None
    raw_sx = img.get("scale_x")
    raw_sy = img.get("scale_y")
    if not isinstance(raw_sx, bool) and isinstance(raw_sx, (int, float)) and math.isfinite(raw_sx) and raw_sx > 0:
        sx = float(raw_sx)
    else:
        sx = float(orig_w) / float(w)
    if not isinstance(raw_sy, bool) and isinstance(raw_sy, (int, float)) and math.isfinite(raw_sy) and raw_sy > 0:
        sy = float(raw_sy)
    else:
        sy = float(orig_h) / float(h)
    layout_hash = str(resp.get("layout_hash") or "").strip()
    meta_entry = {
        "x": x,
        "y": y,
        "width": w,
        "height": h,
        "orig_width": orig_w,
        "orig_height": orig_h,
        "scale_x": sx,
        "scale_y": sy,
        "layout_hash": layout_hash,
        "active_window": bool(active_window),
    }
    with _LAST_SHOT_LOCK:
        if target is None:
            _LAST_SHOT_META = meta_entry
        else:
            _TARGET_SHOT_META[target] = meta_entry
    return dict(meta_entry)


def _parse_coord_space(a: dict, default: str = "screen") -> str:
    raw = _as_str(a, "coord_space", default=default).strip().lower()
    if not raw:
        return default
    if raw not in ("screen", "shot"):
        raise ValueError(f"Invalid coord_space: {raw!r} (expected 'screen' or 'shot')")
    return raw


def _map_shot_point(img_x: int, img_y: int, target: str = None) -> tuple:
    with _LAST_SHOT_LOCK:
        raw_shot = _LAST_SHOT_META if target is None else _TARGET_SHOT_META.get(target)
        shot = dict(raw_shot) if raw_shot is not None else None
    if shot is None:
        if target is not None:
            raise _ShotCoordError(
                "no_shot_context",
                f"No cached screenshot metadata for target {target!r}; call win_gui_shot(target={target!r}) first before using coord_space='shot'",
            )
        raise _ShotCoordError(
            "no_shot_context",
            "No cached screenshot metadata; call win_gui_shot first before using coord_space='shot'",
        )
    w = shot["width"]
    h = shot["height"]
    if img_x < 0 or img_y < 0 or img_x >= w or img_y >= h:
        raise _ShotCoordError(
            "point_off_screen",
            f"Shot coordinate ({img_x}, {img_y}) is outside last shot_size [{w}, {h}]",
        )
    try:
        raw_x = shot["x"] + img_x * shot["scale_x"]
        raw_y = shot["y"] + img_y * shot["scale_y"]
    except OverflowError:
        raise _ShotCoordError(
            "point_off_screen",
            f"Shot coordinate ({img_x}, {img_y}) overflowed transform",
        )
    if not (math.isfinite(raw_x) and math.isfinite(raw_y)):
        raise _ShotCoordError(
            "point_off_screen",
            f"Shot coordinate ({img_x}, {img_y}) produced non-finite transform",
        )
    px = int(round(raw_x))
    py = int(round(raw_y))
    px = max(shot["x"], min(shot["x"] + shot["orig_width"] - 1, px))
    py = max(shot["y"], min(shot["y"] + shot["orig_height"] - 1, py))
    return px, py, shot["layout_hash"]
