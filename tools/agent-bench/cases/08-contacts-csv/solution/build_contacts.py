"""Reference solution (not part of the task workspace)."""
import csv
import re
from pathlib import Path

DATE_RE = re.compile(r"(\d{4}-\d{2}-\d{2})\s*$")


def parse_line(line: str):
    stripped = line.strip()
    match = DATE_RE.search(stripped)
    if not match:
        return None
    date = match.group(1)
    body = stripped[: match.start()].strip()
    body = body.rstrip(",").strip()
    if "<" in body and ">" in body:
        left, _, rest = body.partition("<")
        email, _, _ = rest.partition(">")
        name = left
    else:
        parts = body.split(",", 1)
        if len(parts) != 2:
            return None
        email, name = parts[0], parts[1]
    email = email.strip().lower()
    name = " ".join(name.split())
    if not email:
        return None
    return name, email, date


def main() -> None:
    text = Path("contacts.txt").read_text(encoding="utf-8")
    records: dict[str, tuple[str, str]] = {}
    for raw in text.splitlines():
        line = raw.strip()
        if not line or line.startswith("#"):
            continue
        parsed = parse_line(raw)
        if parsed is None:
            continue
        name, email, date = parsed
        prior = records.get(email)
        if prior is None or date >= prior[1]:
            keep_name = name if name else (prior[0] if prior else "")
            records[email] = (keep_name, date)
    rows = [
        [records[email][0], email, records[email][1]]
        for email in sorted(records)
    ]
    with Path("contacts.csv").open("w", newline="", encoding="utf-8") as handle:
        writer = csv.writer(handle)
        writer.writerow(["name", "email", "updated"])
        writer.writerows(rows)


if __name__ == "__main__":
    main()
