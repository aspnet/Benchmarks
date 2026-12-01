#!/usr/bin/env python3
"""Build the Go representative using a job-local toolchain when needed."""

import hashlib
import json
import os
from pathlib import Path
import platform
import shutil
import subprocess
import tarfile
from urllib.request import urlopen

GO_ARTIFACTS = {
    "aarch64": ("go1.27.4.linux-arm64.tar.gz", "3392582988a273a87ab5043ee1b2c9c17a2c3c00580bf9326c47a2e0aaaeac92"),
    "x86_64": ("go1.27.4.linux-amd64.tar.gz", "7226736c2339719cda28fbf3a54d71aa63bcefe376e98cef00034268dab24840"),
}


def download_verified(directory, url, name, expected, max_bytes):
    archive_path = directory / name
    digest, size = hashlib.sha256(), 0
    with urlopen(url, timeout=60) as response, archive_path.open("xb") as archive:
        while chunk := response.read(1024 * 1024):
            size += len(chunk)
            if size > max_bytes:
                raise RuntimeError(f"{name} exceeds size limit")
            digest.update(chunk)
            archive.write(chunk)
    if digest.hexdigest() != expected:
        raise RuntimeError(f"{name} SHA256 mismatch: {digest.hexdigest()}")
    print(f"Verified job-local {name} sha256={expected} bytes={size}", flush=True)
    return archive_path


def job_local_go(root, architecture):
    if architecture not in GO_ARTIFACTS:
        raise RuntimeError(f"No pinned Go artifact for architecture: {architecture}")
    name, expected = GO_ARTIFACTS[architecture]
    directory = root / ".go-sdk"
    directory.mkdir()
    archive_path = download_verified(directory, "https://go.dev/dl/" + name, name, expected, 120 * 1024 * 1024)
    with tarfile.open(archive_path, "r:gz") as archive:
        archive.extractall(directory, filter="data")
    archive_path.unlink()
    executable = directory / "go/bin/go"
    if not executable.is_file():
        raise RuntimeError("Pinned Go archive did not contain go/bin/go")
    return str(executable)


def main():
    root = Path(__file__).resolve().parent
    slot = os.environ["MEDIUM_APP"]
    entries = json.loads((root / "apps.json").read_bytes())
    entry = entries[slot]
    app = root / slot.split("-")[0]
    if not slot.startswith("go-"):
        raise ValueError("native launcher accepts only Go; C# uses Crank project builds")
    build_environment = dict(os.environ, GOTOOLCHAIN="local", GOCACHE=str(app / ".build-cache"),
                             GOMODCACHE=str(app / ".module-cache"))
    go = shutil.which("go") or job_local_go(root, platform.machine())
    subprocess.run([go, "version"], cwd=app, env=build_environment, check=True)
    subprocess.run([go, "build", "-o", "app-run", "."], cwd=app, env=build_environment, check=True)
    executable = app / "app-run"
    values = {"listen": os.environ["MEDIUM_LISTEN"],
              "address": os.environ["MEDIUM_LISTEN"].removeprefix("http://"),
              "sink": os.environ["MEDIUM_SINK"], "run": os.environ["MEDIUM_RUN"]}
    environment = dict(os.environ)
    environment.update({key: value.format(**values) for key, value in entry.get("environment", {}).items()})
    arguments = [str(executable)] + [value.format(**values) for value in entry.get("arguments", [])]
    os.chdir(app)
    os.execve(executable, arguments, environment)


if __name__ == "__main__":
    main()
