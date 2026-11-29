#!/usr/bin/env python3
"""Build a representative using job-local tools when needed."""

import hashlib
import copy
import json
import os
from pathlib import Path, PurePosixPath
import platform
import shutil
import subprocess
import tarfile
from urllib.request import urlopen

GO_ARTIFACTS = {
    "aarch64": ("go1.27.4.linux-arm64.tar.gz", "3392582988a273a87ab5043ee1b2c9c17a2c3c00580bf9326c47a2e0aaaeac92"),
    "x86_64": ("go1.27.4.linux-amd64.tar.gz", "7226736c2339719cda28fbf3a54d71aa63bcefe376e98cef00034268dab24840"),
}
RUST_ARTIFACTS = {
    "aarch64": ("aarch64-unknown-linux-gnu", "a48fb1e853be56ce9b8e2751f5464dbd5e16440cd81e237920f3a5e7e806333e"),
    "x86_64": ("x86_64-unknown-linux-gnu", "231fcae47ee950621374725b5fc3b5441d2fbda2955ac45dd7dc816d8876cfe7"),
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


def job_local_rust(root, architecture):
    if architecture not in RUST_ARTIFACTS:
        raise RuntimeError(f"No pinned Rust artifact for architecture: {architecture}")
    triple, expected = RUST_ARTIFACTS[architecture]
    name = f"rust-1.99.1-{triple}.tar.xz"
    directory = root / ".rust-sdk"
    directory.mkdir()
    archive_path = download_verified(directory, "https://static.rust-lang.org/dist/" + name,
                                     name, expected, 220 * 1024 * 1024)
    components = {"rustc", "cargo", f"rust-std-{triple}"}
    prefix = f"rust-1.99.1-{triple}"
    with tarfile.open(archive_path, "r|xz") as archive:
        for member in archive:
            parts = PurePosixPath(member.name).parts
            if len(parts) < 3 or parts[0] != prefix or parts[1] not in components:
                continue
            if ".." in parts or not (member.isfile() or member.isdir()):
                raise RuntimeError(f"Unsafe Rust archive entry: {member.name}")
            if parts[2] == "manifest.in":
                continue
            mapped = copy.copy(member)
            mapped.name = "/".join(parts[2:])
            archive.extract(mapped, directory, filter="data")
    archive_path.unlink()
    rustc, cargo = directory / "bin/rustc", directory / "bin/cargo"
    if not rustc.is_file() or not cargo.is_file():
        raise RuntimeError("Pinned Rust archive did not contain rustc and cargo")
    return str(rustc), str(cargo)


def main():
    root = Path(__file__).resolve().parent
    slot = os.environ["MEDIUM_APP"]
    entries = json.loads((root / "apps.json").read_bytes())
    entry = entries[slot]
    app = root / slot.split("-")[0]
    if slot.startswith("go-"):
        build_environment = dict(os.environ, GOTOOLCHAIN="local", GOCACHE=str(app / ".build-cache"),
                                 GOMODCACHE=str(app / ".module-cache"))
        go = shutil.which("go") or job_local_go(root, platform.machine())
        subprocess.run([go, "version"], cwd=app, env=build_environment, check=True)
        subprocess.run([go, "build", "-o", "app-run", "."], cwd=app, env=build_environment, check=True)
        executable = app / "app-run"
    elif slot.startswith("rust-"):
        build_environment = dict(os.environ, CARGO_HOME=str(app / ".cargo-home"),
                                 CARGO_TARGET_DIR=str(app / "target"), CARGO_BUILD_JOBS="1")
        rustc, cargo = shutil.which("rustc"), shutil.which("cargo")
        if not rustc or not cargo:
            rustc, cargo = job_local_rust(root, platform.machine())
            build_environment["PATH"] = str(Path(rustc).parent) + os.pathsep + build_environment["PATH"]
        subprocess.run([rustc, "--version"], cwd=app, env=build_environment, check=True)
        subprocess.run([cargo, "--version"], cwd=app, env=build_environment, check=True)
        subprocess.run([cargo, "build", "--locked", "--release"], cwd=app, env=build_environment, check=True)
        executable = app / "target" / "release" / entry["binary"]
    else:
        raise ValueError("native launcher accepts only Go/Rust; C# uses Crank project builds")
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
