import json
import os
from pathlib import Path
import tempfile
import unittest
from unittest.mock import patch

import launch_native


class NativeLauncherTests(unittest.TestCase):
    def test_go_representative_builds_and_execs_from_relocated_source(self):
        manifest = json.loads((Path(__file__).parent / "apps.json").read_bytes())
        self.assertEqual(set(manifest), {"go-02"})
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            (root / "apps.json").write_text(json.dumps(manifest))
            (root / "go").mkdir()
            env = {
                "MEDIUM_APP": "go-02", "MEDIUM_LISTEN": "http://127.0.0.1:5017",
                "MEDIUM_SINK": "http://127.0.0.1:5018", "MEDIUM_RUN": "test-run",
            }
            with patch.object(launch_native, "__file__", str(root / "launch_native.py")), \
                 patch.dict(os.environ, env), \
                 patch.object(launch_native.shutil, "which", side_effect=lambda name: name), \
                 patch.object(launch_native.subprocess, "run") as build, \
                 patch.object(launch_native.os, "chdir") as chdir, \
                 patch.object(launch_native.os, "execve") as execute:
                launch_native.main()
            self.assertTrue(all(call.kwargs["cwd"] == root / "go" for call in build.call_args_list))
            chdir.assert_called_once_with(root / "go")
            binary, arguments, _ = execute.call_args.args
            self.assertEqual(binary, root / "go" / "app-run")
            self.assertEqual(arguments, [
                str(binary), "--listen", "127.0.0.1:5017", "--sink", "http://127.0.0.1:5018",
                "--run-id", "test-run", "--profile", "production",
            ])

    def test_non_go_slot_is_rejected(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            (root / "apps.json").write_text(json.dumps({"rust-04": {}}))
            with patch.object(launch_native, "__file__", str(root / "launch_native.py")), \
                 patch.dict(os.environ, {"MEDIUM_APP": "rust-04"}), \
                 patch.object(launch_native.os, "execve") as execute:
                with self.assertRaises(ValueError):
                    launch_native.main()
            execute.assert_not_called()


if __name__ == "__main__":
    unittest.main()