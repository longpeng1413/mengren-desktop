"""Size-limited error log with automatic clean-up.

The log lives in ``%APPDATA%\\AIShot\\logs``. One file holds at most 1 MB and at
most three files are kept, so the folder never exceeds about 3 MB. Files older
than 14 days, and anything else left in the folder (for example after a crash),
are removed at start-up and every 24 hours while the tray app keeps running.
Only error causes are written: never screenshot text or API keys.
"""

from __future__ import annotations

import json
import logging
import os
import sys
import time
from datetime import datetime
from logging.handlers import RotatingFileHandler
from pathlib import Path

from app.branding import APP_DISPLAY_NAME, APP_VERSION, PRODUCT_NAME

LOG_FILE_NAME = f"{PRODUCT_NAME}.log"
MAX_BYTES = 1024 * 1024
BACKUP_COUNT = 2
MAX_AGE_DAYS = 14
CLEANUP_INTERVAL_MS = 24 * 60 * 60 * 1000
SESSION_FILE_NAME = "上次运行.json"

_handler: RotatingFileHandler | None = None
_qt_message_handler = None


def log_folder() -> Path:
    """Return the folder holding the log files."""
    return Path(os.environ.get("APPDATA", Path.home())) / "AIShot" / "logs"


def _log_files_kept() -> set[str]:
    return {LOG_FILE_NAME, *(f"{LOG_FILE_NAME}.{index}" for index in range(1, BACKUP_COUNT + 1))}


def setup_logging() -> Path:
    """Clean old files, then send warnings and errors to the rotating log."""
    global _handler
    folder = log_folder()
    folder.mkdir(parents=True, exist_ok=True)
    clean_logs()
    if _handler is None:
        _handler = RotatingFileHandler(
            folder / LOG_FILE_NAME,
            maxBytes=MAX_BYTES,
            backupCount=BACKUP_COUNT,
            encoding="utf-8",
            delay=True,
        )
        _handler.setFormatter(
            logging.Formatter("%(asctime)s %(levelname)s %(name)s：%(message)s")
        )
        root = logging.getLogger()
        root.addHandler(_handler)
        root.setLevel(logging.INFO)
        sys.excepthook = _log_uncaught
    logging.getLogger(__name__).info("%s 启动", APP_DISPLAY_NAME)
    return folder


def session_file() -> Path:
    """Return the file that marks a copy of the app as currently running."""
    return log_folder().parent / SESSION_FILE_NAME


def begin_session(expected_pid: int | None = None) -> dict | None:
    """Mark this copy as running and return the previous unclean session.

    A crash, a forced kill or a power cut leaves the marker behind.  The next
    start reports it, so the user learns that the tray icon disappeared
    without a normal exit instead of finding out much later.  The expected
    process is the old copy that an in-app update is closing; that is not a
    crash.
    """
    path = session_file()
    previous: dict | None = None
    if path.is_file():
        try:
            value = json.loads(path.read_text(encoding="utf-8"))
            previous = value if isinstance(value, dict) else {}
        except (OSError, ValueError):
            previous = {}
        if expected_pid is not None and previous.get("pid") == expected_pid:
            logging.getLogger(__name__).info("更新交接：上一个版本由本次更新关闭")
            previous = None
        if previous is not None:
            logging.getLogger(__name__).warning("上次运行没有正常退出：%s", previous)
    state = {
        "pid": os.getpid(),
        "version": APP_VERSION,
        "started_at": datetime.now().isoformat(timespec="seconds"),
    }
    try:
        path.parent.mkdir(parents=True, exist_ok=True)
        temporary = path.with_name(path.name + ".tmp")
        temporary.write_text(json.dumps(state, ensure_ascii=False), encoding="utf-8")
        temporary.replace(path)
    except OSError:
        logging.getLogger(__name__).warning("无法写入运行状态文件，本次不检测异常退出", exc_info=True)
    return previous


def end_session() -> None:
    """Remove the running marker after a normal exit."""
    try:
        session_file().unlink()
    except OSError:
        pass


def install_qt_message_handler() -> None:
    """Write Qt errors and fatal messages to the app log.

    A Qt fatal message previously went to a stderr that a windowed EXE does
    not have, so the process vanished without a trace.  The log now records
    the exact reason before Qt aborts, and the marker above reports the crash
    on the next start.
    """
    global _qt_message_handler
    if _qt_message_handler is not None:
        return
    from PySide6.QtCore import QtMsgType, qInstallMessageHandler

    def handler(mode, context, message) -> None:
        if mode == QtMsgType.QtFatalMsg:
            logging.getLogger("Qt").critical("Qt 致命错误：%s", message)
        elif mode == QtMsgType.QtCriticalMsg:
            logging.getLogger("Qt").error("Qt 错误：%s", message)
        elif mode == QtMsgType.QtWarningMsg:
            # Warnings can repeat every few seconds; keep the 1 MB log useful
            # for errors while still making them visible when debugging.
            logging.getLogger("Qt").debug("Qt 警告：%s", message)
            return
        else:
            return
        if mode == QtMsgType.QtFatalMsg:
            for item in logging.getLogger().handlers:
                try:
                    item.flush()
                except (OSError, ValueError):
                    pass

    qInstallMessageHandler(handler)
    _qt_message_handler = handler


def clean_logs(now: float | None = None) -> int:
    """Delete expired or unexpected files in the log folder; return how many."""
    folder = log_folder()
    if not folder.is_dir():
        return 0
    current = time.time() if now is None else now
    removed = 0
    for path in folder.iterdir():
        if not path.is_file():
            continue
        expired = current - path.stat().st_mtime > MAX_AGE_DAYS * 24 * 60 * 60
        if path.name in _log_files_kept() and not expired:
            continue
        if _handler is not None and path.name == LOG_FILE_NAME:
            # The open log is emptied instead of deleted while it is in use.
            _truncate_active_log()
            continue
        try:
            path.unlink()
            removed += 1
        except OSError:
            pass
    return removed


def log_size() -> int:
    """Return the bytes used by the log folder."""
    folder = log_folder()
    if not folder.is_dir():
        return 0
    return sum(path.stat().st_size for path in folder.iterdir() if path.is_file())


def clear_logs() -> None:
    """Remove every log file now (the button in the main window)."""
    folder = log_folder()
    if not folder.is_dir():
        return
    for path in folder.iterdir():
        if not path.is_file():
            continue
        if _handler is not None and path.name == LOG_FILE_NAME:
            _truncate_active_log()
            continue
        try:
            path.unlink()
        except OSError:
            pass


def format_size(size: int) -> str:
    """Return a short human-readable size such as ``12 KB``."""
    if size < 1024:
        return f"{size} 字节"
    if size < 1024 * 1024:
        return f"{size / 1024:.0f} KB"
    return f"{size / 1024 / 1024:.1f} MB"


def _truncate_active_log() -> None:
    if _handler is None:
        return
    _handler.acquire()
    try:
        if _handler.stream is not None:
            _handler.stream.close()
            _handler.stream = None
        Path(_handler.baseFilename).write_text("", encoding="utf-8")
    finally:
        _handler.release()


def _log_uncaught(kind, value, traceback) -> None:
    logging.getLogger("未处理的错误").error("程序出现未处理的错误", exc_info=(kind, value, traceback))
    sys.__excepthook__(kind, value, traceback)
