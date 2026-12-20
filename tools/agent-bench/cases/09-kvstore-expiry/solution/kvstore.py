"""Reference solution (not part of the task workspace)."""

import json
import re
import time
from pathlib import Path

KEY_RE = re.compile(r"^[A-Za-z0-9_.-]+$")


class Store:
    def __init__(self, path):
        self.path = Path(path)
        self.items = {}
        if self.path.exists():
            text = self.path.read_text(encoding="utf-8")
            if text.strip():
                self.items = json.loads(text)

    def _save(self):
        self.path.write_text(json.dumps(self.items), encoding="utf-8")

    def _expired(self, record, now):
        expires = record.get("expires_at")
        return expires is not None and now >= expires

    def set(self, key, value, ttl=0, now=None):
        if not isinstance(key, str) or KEY_RE.fullmatch(key) is None:
            raise ValueError("invalid key")
        if isinstance(ttl, bool) or not isinstance(ttl, int) or ttl < 0:
            raise ValueError("invalid ttl")
        now = time.time() if now is None else now
        expires = now + ttl if ttl > 0 else None
        old = self.items.get(key)
        version = (old["version"] if old else 0) + 1
        record = {"key": key, "value": value, "expires_at": expires, "version": version}
        self.items[key] = record
        self._save()
        return record

    def get(self, key, now=None):
        now = time.time() if now is None else now
        record = self.items.get(key)
        if record is None:
            return None
        if self._expired(record, now):
            del self.items[key]
            self._save()
            return None
        return record["value"]

    def delete(self, key, now=None):
        now = time.time() if now is None else now
        record = self.items.get(key)
        if record is None:
            return False
        del self.items[key]
        self._save()
        return not self._expired(record, now)

    def keys(self, now=None):
        now = time.time() if now is None else now
        return sorted(
            key
            for key, record in self.items.items()
            if not self._expired(record, now)
        )
