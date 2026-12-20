"""Tiny persistent key-value store."""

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

    def set(self, key, value, ttl=0, now=None):
        if not KEY_RE.match(key):
            raise ValueError("invalid key")
        now = time.time() if now is None else now
        expires = now + ttl if ttl > 0 else None
        old = self.items.get(key)
        version = (old["version"] if old else 0) + 1
        record = {"key": key, "value": value, "expires_at": expires, "version": version}
        self.items[key] = record
        self._save()
        return record

    def get(self, key, now=None):
        record = self.items.get(key)
        if record is None:
            return None
        return record["value"]

    def delete(self, key, now=None):
        if key in self.items:
            del self.items[key]
            self._save()
            return True
        return False

    def keys(self, now=None):
        return list(self.items.keys())
