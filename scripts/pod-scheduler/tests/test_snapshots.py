"""Snapshot tests: regenerate the committed YAML files and compare.

Run from the ``scripts/pod-scheduler`` directory:

    python -m unittest discover tests
"""

import os
import re
import tempfile
import unittest

import tests  # noqa: F401  # ensures sys.path is set up

from config_loader import load_config
from generator import generate_yamls
from scheduler import create_schedule, split_schedule


_HERE = os.path.dirname(os.path.abspath(__file__))
_REPO = os.path.abspath(os.path.join(_HERE, "..", "..", ".."))
_BUILD = os.path.join(_REPO, "build")


CASES = [
    ("benchmarks_ci_pods.json", "benchmarks-ci",
     ["benchmarks-ci-01.yml", "benchmarks-ci-02.yml"]),
    ("benchmarks_ci_azure_pods.json", "benchmarks-ci-azure",
     ["benchmarks-ci-azure.yml"]),
    ("benchmarks_ci_cobalt_pods.json", "benchmarks-ci-cobalt",
     ["benchmarks-ci-cobalt.yml"]),
]


class TestSnapshots(unittest.TestCase):
    def test_current_coreclr_templates_select_daily_versions_for_each_role(self):
        templates = [
            "trend", "trend-database", "mvc", "pgo", "singlefile",
            "proxies", "proxies-custom", "grpc", "httpclient", "signalr",
            "sslstream", "websocket", "efcore", "gc", "build-perf", "crossgen2",
            "blazor", "nativeaot",
        ]
        framework_selector = re.compile(r"--([a-z]+)\.framework\s+(net\d+\.\d+)")
        channel_selector = re.compile(r"--([a-z]+)\.channel\b")
        for template in templates:
            with self.subTest(template=template):
                with open(os.path.join(_BUILD, f"{template}-scenarios.yml"),
                          encoding="utf-8") as f:
                    current_roles = [
                        (role, framework, channel_selector.findall(line))
                        for line in f
                        if not (template == "proxies" and "--property proxy=yarp-net80" in line)
                        for role, framework in framework_selector.findall(line)
                    ]
                self.assertTrue(current_roles, "current cohort has no managed roles")
                for role, framework, channel_roles in current_roles:
                    self.assertEqual(
                        framework, "net12.0",
                        f"{template}: {role} must use the intended framework",
                    )
                    self.assertNotIn(
                        role, channel_roles,
                        f"{template}: {role} must omit the channel and use the agent default",
                    )

    def test_baseline_matrices_include_net10_net11_and_net12_once(self):
        for template in ("baselines", "baselines-database"):
            with self.subTest(template=template):
                with open(os.path.join(_BUILD, f"{template}-scenarios.yml"),
                          encoding="utf-8") as f:
                    text = f.read()
                matrices = re.findall(
                    r"^- name: (?:baselines|orchardBaselines)\s*\n"
                    r"(.*?)(?=^- name:|^steps:|\Z)",
                    text, re.MULTILINE | re.DOTALL,
                )
                self.assertEqual(len(matrices), 2 if template == "baselines" else 1)
                for matrix in matrices:
                    versions = re.findall(
                        r'  - displayName: "(\d+\.\d+)"\s*\n'
                        r"\s+arguments: --application.framework (net\d+\.\d+)"
                        r" --property framework=(net\d+\.\d+)",
                        matrix,
                    )
                    self.assertEqual(versions, [
                        ("10.0", "net10.0", "net10.0"),
                        ("11.0", "net11.0", "net11.0"),
                        ("12.0", "net12.0", "net12.0"),
                    ])

    def test_mono_matrices_use_net12_only_for_coreclr(self):
        for template in ("mono", "mono-database"):
            with self.subTest(template=template):
                with open(os.path.join(_BUILD, f"{template}-scenarios.yml"),
                          encoding="utf-8") as f:
                    text = f.read()
                runtimes = re.findall(
                    r'^    - displayName: "([^"]+)"\s*\n'
                    r"      framework: (net\d+\.\d+)\s*\n"
                    r"      arguments: ([^\n]+)",
                    text, re.MULTILINE,
                )
                self.assertEqual(
                    len(runtimes),
                    len(re.findall(r"^    - displayName:", text, re.MULTILINE)),
                )
                self.assertIn("Core CLR", [name for name, _, _ in runtimes])
                self.assertIn("Mono - JIT", [name for name, _, _ in runtimes])
                for name, framework, arguments in runtimes:
                    is_mono = "--application.useMonoRuntime" in arguments
                    self.assertEqual(framework, "net11.0" if is_mono else "net12.0", name)
                self.assertIn("--application.framework ${{ runtime.framework }}", text)

    def test_net11_workload_selectors_are_limited_to_baselines_and_mono(self):
        allowed = {
            "baselines-scenarios.yml", "baselines-database-scenarios.yml",
            "mono-scenarios.yml", "mono-database-scenarios.yml",
        }
        selector = re.compile(r"\.framework\s+net11\.0\b|^\s*framework:\s*net11\.0\b",
                              re.MULTILINE)
        for directory in (_BUILD, os.path.join(_REPO, "scenarios")):
            for root, _, files in os.walk(directory):
                for name in files:
                    if not name.endswith((".yml", ".yaml")):
                        continue
                    with open(os.path.join(root, name), encoding="utf-8") as f:
                        if selector.search(f.read()):
                            self.assertTrue(
                                root == _BUILD and name in allowed,
                                f"{os.path.join(root, name)} has an unmigrated net11 selector",
                            )

    def test_each_config_produces_committed_yaml(self):
        for config_name, base_name, expected_files in CASES:
            with self.subTest(config=config_name):
                config_path = os.path.join(_BUILD, config_name)
                self.assertTrue(
                    os.path.exists(config_path), f"missing {config_path}"
                )
                config = load_config(config_path)
                schedule = create_schedule(config)
                schedules = split_schedule(schedule, config.target_yaml_count)

                with tempfile.TemporaryDirectory() as tmp:
                    generate_yamls(
                        schedules, config, tmp, base_name=base_name,
                        source_config=f"./build/{config_name}",
                    )
                    for name in expected_files:
                        generated = os.path.join(tmp, name)
                        committed = os.path.join(_BUILD, name)
                        self.assertTrue(
                            os.path.exists(generated),
                            f"generator did not produce {generated}",
                        )
                        self.assertTrue(
                            os.path.exists(committed),
                            f"committed YAML missing: {committed}",
                        )
                        with open(generated, encoding="utf-8") as f:
                            gen_text = f.read()
                        with open(committed, encoding="utf-8") as f:
                            comm_text = f.read()
                        self.assertEqual(
                            gen_text,
                            comm_text,
                            f"{name} differs from committed snapshot. "
                            f"Run from repo root: python "
                            f"scripts/pod-scheduler/main.py "
                            f"--config build/{config_name} "
                            f"--yaml-output build "
                            f"--base-name {base_name}",
                        )


if __name__ == "__main__":
    unittest.main()
