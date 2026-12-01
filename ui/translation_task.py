"""Run one screenshot translation away from the GUI thread.

A plain daemon thread replaces the old QThread child of the editor.  The
editor deletes itself when the user closes it (WA_DeleteOnClose); keeping
the work on a QThread parented to that dialog let Qt destroy a running QThread
and abort the whole application with "QThread: Destroyed while thread is still
running".  A daemon thread has no Qt parent, so closing the editor only drops
its result, exactly what cancel should do, and application shutdown never waits
for a slow network request.
"""

from __future__ import annotations

import threading

from PySide6.QtCore import QObject, Qt, Signal
from PySide6.QtGui import QImage

from ui.translation_worker import TranslationWorker

# Keep the task and its worker alive until the worker thread finishes.  The
# editor may be destroyed first; without this set Python would collect the
# QObject while its run() method is still executing.
_ACTIVE_TASKS: set["TranslationTask"] = set()


class TranslationTask(QObject):
    """Bridge one TranslationWorker run back to the GUI thread."""

    succeeded = Signal(QImage)
    failed = Signal(str)
    finished = Signal()

    def __init__(self, image: QImage) -> None:
        super().__init__()
        self._worker = TranslationWorker(image)
        # The worker runs in a plain Python thread.  Force queued delivery so
        # the editor's QImage and widget updates always happen on the GUI
        # thread.
        self._worker.succeeded.connect(self.succeeded, Qt.ConnectionType.QueuedConnection)
        self._worker.failed.connect(self.failed, Qt.ConnectionType.QueuedConnection)
        self._worker.finished.connect(self.finished, Qt.ConnectionType.QueuedConnection)
        self._thread = threading.Thread(
            target=self._worker.run,
            name="MengRen-Translation",
            daemon=True,
        )
        self._started = False

    def start(self) -> None:
        """Start the worker once."""
        if self._started:
            return
        self._started = True
        self.finished.connect(self._release)
        _ACTIVE_TASKS.add(self)
        self._thread.start()

    def abandon(self) -> None:
        """Drop GUI callbacks when the application is quitting."""
        for signal in (self._worker.succeeded, self._worker.failed, self._worker.finished):
            try:
                signal.disconnect()
            except (RuntimeError, TypeError):
                pass
        _ACTIVE_TASKS.discard(self)

    def _release(self) -> None:
        _ACTIVE_TASKS.discard(self)
        self.deleteLater()


def abandon_translation_tasks() -> None:
    """Stop delivering completed translations while the application exits."""
    for task in list(_ACTIVE_TASKS):
        task.abandon()


def active_translation_tasks() -> int:
    """Return how many translation tasks are still running (for diagnostics)."""
    return len(_ACTIVE_TASKS)
