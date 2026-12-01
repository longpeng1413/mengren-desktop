"""Regression tests for closing the editor while a translation runs."""

from __future__ import annotations

import os
from pathlib import Path
import subprocess
import sys
import textwrap

REPOSITORY = Path(__file__).resolve().parents[1]


def test_closing_the_editor_during_translation_does_not_abort() -> None:
    """Closing either WA_DeleteOnClose editor must not destroy running work.

    The old QThread was a child of the editor, so Qt aborted the whole process
    with "QThread: Destroyed while thread is still running" when the user
    closed the editor while a network translation was still in flight.
    """
    script = textwrap.dedent(
        """
        import gc
        import sys
        import time

        from PySide6.QtCore import QObject, QRect, QTimer, Signal, Slot
        from PySide6.QtGui import QImage
        from PySide6.QtWidgets import QApplication

        import ui.translation_task as task_module
        from core.capture.desktop_capture import DesktopSnapshot
        from ui.editor import Editor
        from ui.overlay_editor import OverlayEditor
        from ui.translation_task import active_translation_tasks


        class SlowWorker(QObject):
            succeeded = Signal(QImage)
            failed = Signal(str)
            finished = Signal()

            def __init__(self, image):
                super().__init__()
                self.image = image

            @Slot()
            def run(self):
                time.sleep(0.25)
                self.succeeded.emit(QImage(20, 10, QImage.Format.Format_ARGB32))
                self.finished.emit()


        task_module.TranslationWorker = SlowWorker
        app = QApplication(sys.argv)
        app.setQuitOnLastWindowClosed(False)

        editor = Editor(QImage(40, 20, QImage.Format.Format_ARGB32))
        editor.show()
        app.processEvents()
        editor._translate()
        app.processEvents()
        assert editor._translation_task is not None
        editor.reject()
        app.processEvents()
        del editor
        gc.collect()

        snapshot = DesktopSnapshot(
            QRect(0, 0, 400, 200),
            QImage(400, 200, QImage.Format.Format_ARGB32),
        )
        overlay = OverlayEditor(snapshot, QRect(10, 10, 200, 100))
        overlay.show()
        app.processEvents()
        overlay._translate()
        app.processEvents()
        assert overlay._translation_task is not None
        overlay.reject()
        app.processEvents()
        del overlay
        gc.collect()

        QTimer.singleShot(1200, app.quit)
        app.exec()
        assert active_translation_tasks() == 0
        print("translation tasks survived both editor closes")
        """
    )
    environment = {
        **os.environ,
        "QT_QPA_PLATFORM": "offscreen",
        "PYTHONIOENCODING": "utf-8",
    }
    result = subprocess.run(
        [sys.executable, "-u", "-c", script],
        cwd=REPOSITORY,
        env=environment,
        capture_output=True,
        text=True,
        encoding="utf-8",
        errors="replace",
        timeout=30,
    )
    assert result.returncode == 0, result.stderr
    assert "translation tasks survived both editor closes" in result.stdout
