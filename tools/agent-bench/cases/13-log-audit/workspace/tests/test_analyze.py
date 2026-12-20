import importlib.util
from pathlib import Path


def load_analyze():
    path = Path(__file__).resolve().parents[1] / "analyze.py"
    spec = importlib.util.spec_from_file_location("workspace_analyze", path)
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


def test_basic_summary(tmp_path):
    logs = tmp_path / "logs"
    logs.mkdir()
    (logs / "a.log").write_text(
        '{"ts":"2025-01-01T00:00:00Z","request_id":"r1","tenant":"acme","status":200,"latency_ms":10}\n'
        '{"ts":"2025-01-01T00:01:00Z","request_id":"r2","tenant":"acme","status":500,"latency_ms":20,"error_code":"E"}\n',
        encoding="utf-8",
    )
    summary = load_analyze().summarize(logs)
    assert summary["total_requests"] == 2
    assert summary["failed_requests"] == 1
    assert summary["error_breakdown"] == {"E": 1}
    assert summary["first_failure_utc"] == "2025-01-01T00:01:00Z"
