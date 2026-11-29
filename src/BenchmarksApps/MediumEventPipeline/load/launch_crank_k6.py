#!/usr/bin/env python3
"""Use Crank's published k6 binary with the Medium fixed-arrival orchestrator."""

import hashlib
import os
from pathlib import Path
import platform
import stat
import tempfile
from urllib.request import urlopen

from launch_load import main as load_main


ARTIFACTS = {
    "aarch64": ("k6-linux-arm64", "9848e5960f6773ef80685134d578b79834fe044d3288079a98a5e537219a4030"),
    "x86_64": ("k6-linux-amd64", "dc710ef7025fa82b77883bf05643204c07fff9697bb79d4a5837a45012fbcaeb"),
}
BASE_URL = "https://aspnetbenchmarks.z5.web.core.windows.net/tools/"
MAX_BYTES = 100 * 1024 * 1024


def download_binary(directory, architecture):
    if architecture not in ARTIFACTS:
        raise RuntimeError(f"No Crank k6 artifact for architecture: {architecture}")
    name, expected = ARTIFACTS[architecture]
    target = directory / name
    digest = hashlib.sha256()
    size = 0
    with urlopen(BASE_URL + name, timeout=60) as response, target.open("xb") as output:
        while chunk := response.read(1024 * 1024):
            size += len(chunk)
            if size > MAX_BYTES:
                raise RuntimeError("Crank k6 artifact exceeds size limit")
            digest.update(chunk)
            output.write(chunk)
    if digest.hexdigest() != expected:
        raise RuntimeError(f"Crank k6 artifact SHA256 mismatch: {digest.hexdigest()}")
    target.chmod(target.stat().st_mode | stat.S_IXUSR)
    print(f"Verified Crank k6 {name} sha256={expected} bytes={size}", flush=True)
    return target


def main():
    root = Path(__file__).resolve().parent
    with tempfile.TemporaryDirectory(prefix="crank-k6-", dir=root) as directory:
        executable = download_binary(Path(directory), platform.machine())
        os.environ["MEDIUM_K6"] = str(executable)
        load_main()


if __name__ == "__main__":
    main()
