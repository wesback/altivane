import os
import shutil
import subprocess
import sys
from pathlib import Path


def shell_test_environment(bin_dir):
    if os.name != "nt":
        return None, f"{bin_dir}{os.pathsep}{os.environ['PATH']}"
    git = shutil.which("git")
    if git is None:
        raise RuntimeError("Git for Windows is required to run shell-script tests.")
    bash = Path(git).resolve().parent.parent / "bin" / "bash.exe"
    if not bash.is_file():
        raise RuntimeError("Git for Windows bash is required to run shell-script tests without WSL.")
    python_shim = bin_dir / "python3"
    python_shim.write_text('#!/bin/sh\nexec "$TEST_PYTHON" "$@"\n')
    python_shim.chmod(0o755)
    git_root = bash.parent.parent
    test_path = os.pathsep.join(map(str, (
        bin_dir, git_root / "bin", git_root / "usr" / "bin",
        Path(sys.executable).parent, Path(os.environ["SystemRoot"]) / "System32",
    )))
    return bash, test_path


def run_shell_script(script, args, *, bash, cwd, env, input_text=None):
    command = [str(script), *args]
    if bash is not None:
        command.insert(0, str(bash))
    result = subprocess.run(command, cwd=cwd, env=env,
                            input=None if input_text is None else input_text.encode("utf-8"),
                            capture_output=True)
    result.stdout = result.stdout.decode("utf-8")
    result.stderr = result.stderr.decode("utf-8")
    return result
