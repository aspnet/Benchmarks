import json
import os
from pathlib import Path
import tempfile
import unittest
from unittest.mock import patch

import launch_native


class NativeLauncherTests(unittest.TestCase):
    def test_selected_apps_build_and_exec_from_relocated_source(self):
        manifest = json.loads((Path(__file__).parent / "apps.json").read_bytes())
        for slot, language, executable in (
            ("go-02", "go", "app-run"),
            ("rust-04", "rust", "target/release/medium-event-pipeline-rust04"),
        ):
            with self.subTest(slot=slot), tempfile.TemporaryDirectory() as directory:
                root = Path(directory)
                (root / "apps.json").write_text(json.dumps(manifest))
                (root / language).mkdir()
                env = {
                    "MEDIUM_APP": slot, "MEDIUM_LISTEN": "http://127.0.0.1:5017",
                    "MEDIUM_SINK": "http://127.0.0.1:5018", "MEDIUM_RUN": "test-run",
                }
                with patch.object(launch_native, "__file__", str(root / "launch_native.py")), \
                     patch.dict(os.environ, env), \
                     patch.object(launch_native.shutil, "which", side_effect=lambda name: name), \
                     patch.object(launch_native.subprocess, "run") as build, \
                     patch.object(launch_native.os, "chdir") as chdir, \
                     patch.object(launch_native.os, "execve") as execute:
                    launch_native.main()
                self.assertTrue(all(call.kwargs["cwd"] == root / language
                                    for call in build.call_args_list))
                chdir.assert_called_once_with(root / language)
                binary, arguments, environment = execute.call_args.args
                self.assertEqual(binary, root / language / executable)
                self.assertEqual(arguments[0], str(binary))
                if language == "go":
                    self.assertEqual(arguments[1:], [
                        "--listen", "127.0.0.1:5017", "--sink", "http://127.0.0.1:5018",
                        "--run-id", "test-run", "--profile", "production",
                    ])
                else:
                    self.assertEqual(environment["LISTEN_ADDR"], "127.0.0.1:5017")
                    self.assertEqual(environment["SINK_URL"], "http://127.0.0.1:5018")
                    self.assertEqual(environment["RUN_IDENTIFIER"], "test-run")
                    self.assertEqual(environment["PROFILE"], "production")


if __name__ == "__main__":
    unittest.main()
