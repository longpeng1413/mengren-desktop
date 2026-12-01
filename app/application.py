"""Application startup and lifetime wiring."""

from __future__ import annotations

import logging
import os
from pathlib import Path
import sys

from PySide6.QtCore import QTimer, Qt
from PySide6.QtWidgets import QApplication, QMessageBox

from app import autostart, logs, single_instance, update_handoff
from app.branding import APP_DISPLAY_NAME, APP_VERSION
from app.hotkeys import GlobalHotkey
from app.icon import application_icon
from app.preferences import HotkeySettings, load_hotkey_settings, save_hotkey_settings
from app.presentation_hotkeys import PresentationHotkeys
from app.qt_translation import install_chinese_translation
from app.system_actions import put_computer_to_sleep, toggle_calculator
from app.tray import ApplicationTray
from core import update
from core.capture.capture_service import CaptureService
from ui.main_window import MainWindow
from ui.reminder_widget import DesktopReminderManager
from ui.translation_task import abandon_translation_tasks
from ui.update_dialog import UpdateChecker, UpdateDialog, quit_now


def _repair_startup_settings(settings: HotkeySettings) -> HotkeySettings:
    """Replace invalid persisted shortcuts before native filters are created."""
    try:
        global_bindings = GlobalHotkey._parse_bindings(
            settings.normal_capture,
            settings.long_capture,
            settings.presentation_mode,
            settings.reminder,
            settings.calculator,
            settings.sleep,
        )
        presentation_bindings = PresentationHotkeys._parse_settings(
            settings.presentation_tools
        )
    except ValueError:
        return HotkeySettings()

    global_signatures = {
        (binding.modifiers, binding.virtual_key)
        for binding in global_bindings.values()
        if binding.sequence
    }
    presentation_signatures = {
        (binding.modifiers, binding.virtual_key)
        for _action, binding in presentation_bindings.values()
    }
    if global_signatures & presentation_signatures:
        return HotkeySettings()
    return settings


SMOKE_TEST_VARIABLE = "MENGREN_SMOKE_TEST"
SMOKE_READY_VARIABLE = "MENGREN_SMOKE_READY_FILE"


def run() -> None:
    """Start the application with its tray icon and configurable global shortcuts."""
    # scripts\smoke_test.ps1 starts a packaged build while the developer's own
    # copy keeps running: register no shortcut, touch no startup entry and show
    # no tray icon, so the test never fights the copy in use.
    smoke_test = os.environ.get(SMOKE_TEST_VARIABLE) == "1"
    QApplication.setHighDpiScaleFactorRoundingPolicy(
        Qt.HighDpiScaleFactorRoundingPolicy.PassThrough
    )
    app = QApplication(sys.argv)
    app.setApplicationName(APP_DISPLAY_NAME)
    app.setQuitOnLastWindowClosed(False)
    # Opening the app again (for example from the desktop icon while it sits in
    # the tray) only brings up the running copy's window; two copies would
    # fight over every global shortcut.
    # Started by the old copy after an update: let it quit completely first.
    handoff = None if smoke_test else update_handoff.parse_handoff(sys.argv)
    handoff_result = ""
    if handoff is not None:
        handoff_result = update_handoff.end_old_copy(handoff)
    instance_server = None
    if not smoke_test:
        if single_instance.notify_running_instance():
            return
        instance_server = single_instance.InstanceServer(parent=app)
    logs.setup_logging()
    logs.install_qt_message_handler()
    previous_session = logs.begin_session(handoff.old_pid if handoff is not None else None)
    if handoff_result:
        logging.getLogger(__name__).info("更新交接：%s", handoff_result)
    # The tray app may run for weeks: clean old log files once a day as well.
    log_cleanup = QTimer(app)
    log_cleanup.setInterval(logs.CLEANUP_INTERVAL_MS)
    log_cleanup.timeout.connect(logs.clean_logs)
    log_cleanup.start()
    # A download interrupted by a crash or shutdown is never needed again.
    update.clean_downloads()
    install_chinese_translation(app)
    icon = application_icon()
    app.setWindowIcon(icon)
    if not smoke_test:
        autostart.refresh_registration()

    loaded_settings = load_hotkey_settings()
    settings = _repair_startup_settings(loaded_settings)
    if settings != loaded_settings:
        try:
            save_hotkey_settings(settings)
        except OSError:
            pass
    current_settings = settings
    capture_service = CaptureService()
    reminder_manager = DesktopReminderManager()
    capture_service.configure_presentation_shortcuts(settings.presentation_tools)

    def toggle_calculator_from_hotkey() -> None:
        """Toggle Windows Calculator without blocking the native event filter."""
        if not toggle_calculator():
            tray.show_warning("无法打开或关闭计算器。")

    def sleep_from_hotkey() -> None:
        """Enter sleep immediately; the dedicated shortcut is an explicit action."""
        if not put_computer_to_sleep():
            tray.show_warning("电脑未能进入睡眠，请检查 Windows 电源设置。")

    hotkeys = GlobalHotkey(
        capture_service.start_capture,
        capture_service.start_long_capture,
        capture_service.toggle_presentation,
        settings.normal_capture,
        settings.long_capture,
        settings.presentation_mode,
        reminder_callback=reminder_manager.open_launcher,
        reminder_shortcut=settings.reminder,
        calculator_callback=toggle_calculator_from_hotkey,
        calculator_shortcut=settings.calculator,
        sleep_callback=sleep_from_hotkey,
        sleep_shortcut=settings.sleep,
    )
    presentation_hotkeys = PresentationHotkeys(
        capture_service.execute_presentation_shortcut
    )
    presentation_hotkeys.configure(settings.presentation_tools)

    def apply_hotkeys(updated: HotkeySettings) -> bool:
        """Register, persist, and display replacement screenshot shortcuts."""
        nonlocal current_settings
        if not hotkeys.reconfigure(
            updated.normal_capture,
            updated.long_capture,
            updated.presentation_mode,
            updated.reminder,
            updated.calculator,
            updated.sleep,
        ):
            return False
        if (
            not presentation_hotkeys.configure(updated.presentation_tools)
            or not presentation_hotkeys.check_availability()
        ):
            hotkeys.reconfigure(
                current_settings.normal_capture,
                current_settings.long_capture,
                current_settings.presentation_mode,
                current_settings.reminder,
                current_settings.calculator,
                current_settings.sleep,
            )
            presentation_hotkeys.configure(current_settings.presentation_tools)
            return False
        current_settings = updated
        capture_service.configure_presentation_shortcuts(updated.presentation_tools)
        save_hotkey_settings(updated)
        window.set_hotkey_status(updated, hotkeys.registration)
        tray.show_ready_message(
            updated,
            hotkeys.registration,
        )
        return True

    window = MainWindow(
        capture_service,
        apply_hotkeys,
        reminder_callback=reminder_manager.open_launcher,
        hotkey_suspend_handler=hotkeys.suspend,
        hotkey_resume_handler=hotkeys.resume,
    )
    window.setWindowIcon(icon)
    tray = ApplicationTray(
        window,
        quit_now,
        window.open_hotkey_dialog,
        window.open_translation_settings,
        autostart.is_enabled(),
        autostart.set_enabled,
        reminder_callback=reminder_manager.open_launcher,
    )
    if instance_server is not None:
        instance_server.show_requested.connect(tray.show_already_running)

    updates = None
    if not smoke_test:
        updates = UpdateChecker(app)
        announced: set[str] = set()

        def offer_update(release) -> None:
            window.show_update_available(release.version)
            if release.version not in announced:
                announced.add(release.version)
                tray.show_update_message(release.version)

        def open_update(release=None) -> None:
            release = release or updates.latest
            if release is None:
                updates.check_now(manual=True)
                return
            window.show()
            window.raise_()
            UpdateDialog(release, window).exec()

        def report_manual_check(release, error: str) -> None:
            if release is not None:
                open_update(release)
            elif error:
                QMessageBox.warning(window, APP_DISPLAY_NAME, f"检查更新失败：{error}")
            else:
                QMessageBox.information(
                    window, APP_DISPLAY_NAME, f"已经是最新版本 v{update.current_version()}。"
                )

        updates.update_available.connect(offer_update)
        updates.manual_check_finished.connect(report_manual_check)
        window.update_requested.connect(open_update)
        window.check_update_requested.connect(lambda: updates.check_now(manual=True))
        updates.start()

    if handoff is not None:
        def finish_update() -> None:
            current = update.running_exe()
            if current is not None:
                update_handoff.finish_update(handoff, current)
            tray.show_info(f"已更新到 v{APP_VERSION}。")

        QTimer.singleShot(1500, finish_update)
    app.installNativeEventFilter(hotkeys)
    app.installNativeEventFilter(presentation_hotkeys)

    presentation_hotkey_warning_shown = False
    presentation_action_names = {
        "pointer_brush_toggle": "鼠标/画笔切换",
        "brush": "画笔",
        "line": "直线",
        "rectangle": "方框",
        "ellipse": "圆形",
        "arrow": "箭头",
        "text": "文字",
        "eraser": "橡皮擦",
        "clear": "清除全部",
        "undo": "撤销",
        "redo": "恢复",
    }

    def set_presentation_hotkeys_active(active: bool) -> None:
        nonlocal presentation_hotkey_warning_shown
        if not active:
            presentation_hotkeys.set_active(False)
            presentation_hotkey_warning_shown = False
            return
        if (
            not presentation_hotkeys.set_active(True)
            and not presentation_hotkey_warning_shown
        ):
            presentation_hotkey_warning_shown = True
            unavailable = "、".join(
                presentation_action_names.get(action, action)
                for action in presentation_hotkeys.failed_actions
            )
            tray.show_warning(
                f"教鞭已启动，但这些工具快捷键暂不可用：{unavailable or '未知'}。"
                "仍可使用鼠标工具栏，或在“修改快捷键”中更换。"
            )
            QTimer.singleShot(0, capture_service.restore_presentation_toolbar)

    capture_service.presentation_active_changed.connect(
        set_presentation_hotkeys_active
    )

    registered = {} if smoke_test else hotkeys.register()
    window.set_hotkey_status(settings, registered)
    reminder_manager.restore()

    # A normal exit is logged; a copy that vanishes without this line was killed.
    app.aboutToQuit.connect(lambda: logging.getLogger(__name__).info("%s 退出", APP_DISPLAY_NAME))
    app.aboutToQuit.connect(abandon_translation_tasks)
    app.aboutToQuit.connect(hotkeys.unregister)
    app.aboutToQuit.connect(presentation_hotkeys.unregister)
    app.aboutToQuit.connect(reminder_manager.shutdown)
    app.aboutToQuit.connect(lambda: app.removeNativeEventFilter(hotkeys))
    app.aboutToQuit.connect(lambda: app.removeNativeEventFilter(presentation_hotkeys))
    app.aboutToQuit.connect(logs.end_session)
    if not smoke_test:
        tray.show()
        tray.show_ready_message(
            settings,
            registered,
        )
        if previous_session is not None:
            tray.show_warning(
                "上次运行没有正常退出，已记录到日志。"
                "如果再次发生，请在主窗口点“打开日志文件夹”查看原因。"
            )
    if smoke_test and (ready_file := os.environ.get(SMOKE_READY_VARIABLE)):
        # Only the Qt event loop can acknowledge a fully initialized application.
        QTimer.singleShot(0, lambda: Path(ready_file).write_text(APP_VERSION, encoding="ascii"))
    sys.exit(app.exec())
