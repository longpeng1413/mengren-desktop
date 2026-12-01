"""Tests for the crash marker and diagnostic log helpers."""

from __future__ import annotations

import os

from app import logs


def test_session_marker_reports_an_unclean_previous_run(tmp_path, monkeypatch) -> None:
    monkeypatch.setenv("APPDATA", str(tmp_path))
    marker = logs.session_file()

    assert logs.begin_session() is None
    assert marker.is_file()

    # An in-app update closes the old copy on purpose; that must not warn.
    assert logs.begin_session(expected_pid=os.getpid()) is None

    previous = logs.begin_session()
    assert previous is not None
    assert previous["pid"] == os.getpid()

    logs.end_session()
    assert not marker.exists()
    assert logs.begin_session() is None
    logs.end_session()
