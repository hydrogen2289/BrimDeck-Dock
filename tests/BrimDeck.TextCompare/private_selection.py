"""Run the active WPF selection check without displaying or switching desktops.

Usage: python private_selection.py path/to/BrimDeck.TextCompare.exe output_directory
"""
import ctypes
import subprocess
import sys
import uuid
from ctypes import wintypes
from pathlib import Path


class StartupInfo(ctypes.Structure):
    _fields_ = [
        ("size", wintypes.DWORD), ("reserved", wintypes.LPWSTR),
        ("desktop", wintypes.LPWSTR), ("title", wintypes.LPWSTR),
        *[(name, wintypes.DWORD) for name in
          ("x", "y", "width", "height", "columns", "rows", "fill", "flags")],
        ("show", wintypes.WORD), ("reserved_size", wintypes.WORD),
        ("reserved_data", ctypes.c_void_p),
        *[(name, wintypes.HANDLE) for name in ("stdin", "stdout", "stderr")],
    ]


class ProcessInfo(ctypes.Structure):
    _fields_ = [("process", wintypes.HANDLE), ("thread", wintypes.HANDLE),
                ("pid", wintypes.DWORD), ("tid", wintypes.DWORD)]


def run(executable, output):
    user = ctypes.WinDLL("user32", use_last_error=True)
    kernel = ctypes.WinDLL("kernel32", use_last_error=True)
    user.CreateDesktopW.restype = wintypes.HANDLE
    name = "BrimDeckTextProbe-" + uuid.uuid4().hex
    desktop = user.CreateDesktopW(name, None, None, 0, 0x01FF, None)
    if not desktop:
        raise ctypes.WinError(ctypes.get_last_error())
    process = ProcessInfo()
    try:
        startup = StartupInfo()
        startup.size = ctypes.sizeof(startup)
        startup.desktop = "winsta0\\" + name
        command = ctypes.create_unicode_buffer(subprocess.list2cmdline(
            [str(executable), "input-selection", str(output)]))
        if not kernel.CreateProcessW(str(executable), command, None, None, False, 0x08000000,
                                     None, None, ctypes.byref(startup), ctypes.byref(process)):
            raise ctypes.WinError(ctypes.get_last_error())
        child = wintypes.HANDLE(process.process)
        if kernel.WaitForSingleObject(child, 60000) != 0:
            kernel.TerminateProcess(child, 1)
            raise TimeoutError("Private selection test timed out")
        status = wintypes.DWORD()
        if not kernel.GetExitCodeProcess(child, ctypes.byref(status)):
            raise ctypes.WinError(ctypes.get_last_error())
        return status.value
    finally:
        if process.thread:
            kernel.CloseHandle(wintypes.HANDLE(process.thread))
        if process.process:
            kernel.CloseHandle(wintypes.HANDLE(process.process))
        user.CloseDesktop(wintypes.HANDLE(desktop))


if __name__ == "__main__":
    sys.exit(run(*(Path(arg).resolve() for arg in sys.argv[1:])))
