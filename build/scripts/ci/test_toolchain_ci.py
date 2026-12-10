#!/usr/bin/env python3
# Copyright (c) 2026 Justin Wojciechowski.
# Licensed under the MIT License.
"""The workflows take every toolchain pin from build/toolchains/*.json, never a literal.

Run: python3 -B build/scripts/ci/test_toolchain_ci.py -v (also part of `nuke test`).
"""

import json
import os
from pathlib import Path
import re
import sys
import unittest

sys.path.insert(0, str(Path(__file__).parent))
import toolchain_ci  # noqa: E402

REPO = toolchain_ci.REPO
GITHUB = REPO / ".github"


def workflow_files():
    files = sorted((GITHUB / "workflows").glob("*.yml")) + sorted((GITHUB / "actions").glob("**/*.yml"))
    assert files, "no workflow files found"
    return files


def job_block(text, job):
    """The text of one top-level job in a workflow (two-space-indented key under jobs:)."""
    match = re.search(rf"^  {re.escape(job)}:\n(.*?)(?=^  \S|\Z)", text, re.M | re.S)
    if not match:
        raise AssertionError(f"job {job} not found")
    return match.group(1)


class WorkflowPinTests(unittest.TestCase):
    # Literals that would pin a toolchain outside the profile manifests.
    FORBIDDEN = {
        # SDK (10.0.107), workload set (11.0.100.1) or runtime (10.0.15); the repository's own
        # package versions (0.8.0, 26.2.0-smoke) do not match.
        ".NET version": re.compile(r"(?<![\w.])(?:[5-9]|\d{2})\.0\.\d+(\.\d+)?(?![\w.])"),
        # Profile names (net10-xcode26) are allowed; they are checked against the manifests below.
        "Xcode version or path": re.compile(r"(?<![\w-])Xcode[ _-]?\d", re.I),
        "literal dotnet-version": re.compile(r"dotnet-version:\s*['\"]?\d"),
        "literal macOS runner label": re.compile(r"runs-on:\s*['\"]?(macos|xcode)-", re.I),
        "literal xcode-select path": re.compile(r"xcode-select\s+(-s|--switch)\s+['\"]?/"),
        "literal workload set": re.compile(r"workload\s+(install|update)\b[^\n]*--version\s+\d"),
    }

    def test_workflows_hard_code_no_toolchain_pin(self):
        pins = set()
        for name in toolchain_ci.available_profiles():
            profile = toolchain_ci.load_profile(name)
            pins |= {profile["sdkVersion"], profile["workloadVersion"], *profile.get("hostRuntimes", [])}
        for path in workflow_files():
            text = path.read_text()
            for line_number, line in enumerate(text.splitlines(), 1):
                for label, pattern in self.FORBIDDEN.items():
                    with self.subTest(file=path.name, line=line_number, rule=label):
                        self.assertIsNone(pattern.search(line), f"{path.name}:{line_number} hard-codes a {label}: {line.strip()}")
                for pin in pins:
                    with self.subTest(file=path.name, line=line_number, pin=pin):
                        self.assertNotRegex(line, rf"(?<![\w.]){re.escape(pin)}(?![\w.])",
                                            f"{path.name}:{line_number} repeats the profile pin {pin}")

    def test_profile_names_in_workflows_exist(self):
        known = set(toolchain_ci.available_profiles())
        for path in workflow_files():
            for name in set(re.findall(r"\bnet\d+-xcode\d+\b", path.read_text())):
                with self.subTest(file=path.name, profile=name):
                    self.assertIn(name, known)

    def test_every_profile_gates_publish(self):
        text = (GITHUB / "workflows" / "release.yml").read_text()
        matrix = re.search(r"^  profile-gates:\n.*?^\s+profile:\s*\[([^\]]*)\]", text, re.M | re.S)
        self.assertIsNotNone(matrix, "release.yml has no profile-gates matrix")
        profiled = {p.strip() for p in matrix.group(1).split(",") if p.strip()}
        self.assertEqual(profiled | {toolchain_ci.UNPROFILED_PROFILE}, set(toolchain_ci.available_profiles()))
        self.assertNotIn(toolchain_ci.UNPROFILED_PROFILE, profiled)
        gates = job_block(text, "profile-gates")
        for gate in ("-- test", "--strict --compile-only", "ci_ios_test.py"):
            self.assertIn(gate, gates)
        self.assertNotIn("--class-filter", gates)
        self.assertIn("fail-fast: false", gates)
        publish = job_block(text, "publish-release")
        needs = set(re.findall(r"^      - ([A-Za-z0-9_-]+)$", publish.split("steps:", 1)[0], re.M))
        self.assertTrue({"profile-gates", "net11-tvos-debug", "bindingtests", "release-pack"} <= needs, needs)
        # The unprofiled lane's gates are the existing jobs; packing happens there, once.
        for job in ("bindingtests", "release-pack"):
            self.assertIn(f"['{toolchain_ci.UNPROFILED_PROFILE}']", job_block(text, job))
        self.assertNotRegex(gates, r"--\s+pack\b|nuke pack|dotnet pack")
        # net11-xcode27's unit tests run in net11-tvos-debug, off the net11 iOS leg; every other
        # profile's run in its profile-gates leg.
        unit = next(step for step in re.split(r"^      - name: ", gates, flags=re.M) if "-- test" in step)
        self.assertIn("if: matrix.profile != 'net11-xcode27'", unit)
        self.assertIn("-- test", job_block(text, "net11-tvos-debug"))

    def test_every_unprofiled_release_gate_runs_and_gates_publish(self):
        # The unprofiled lane's gates share two jobs so the release stays within the hosted macOS
        # concurrency limit; each must still run in a job publish-release needs.
        text = (GITHUB / "workflows" / "release.yml").read_text()
        where = {"dotnet nuke test": "release-pack", "test_ci_ios_test.py": "release-pack",
                 "dotnet nuke pack-gate": "release-pack", "dotnet nuke pack\n": "release-pack",
                 "dotnet nuke validate-blast-radius": "bindingtests",
                 "binding-tests --strict --compile-only --skip-surface": "bindingtests",
                 "Category=RequiresGeneratedBindingsOutput": "bindingtests", "ci_ios_test.py\n": "bindingtests"}
        for command, job in where.items():
            with self.subTest(command=command):
                self.assertIn(command, job_block(text, job))
        release_pack = job_block(text, "release-pack")
        # Unit tests read the checked-in SBApple.xcframework that Pack rebuilds, so they run first.
        order = [release_pack.index(c) for c in ("dotnet nuke test", "dotnet nuke pack-gate", "dotnet nuke pack\n")]
        self.assertEqual(order, sorted(order))
        self.assertIn("name: release-packages", release_pack)

    def test_macos_jobs_have_a_time_limit_and_publish_runs_on_linux(self):
        for path in sorted((GITHUB / "workflows").glob("*.yml")):
            text = path.read_text()
            for job in re.findall(r"^  ([A-Za-z0-9_-]+):\n", text.split("\njobs:\n", 1)[1], re.M):
                block = job_block(text, job)
                if "runs-on: ubuntu" in block:
                    continue
                # A job that calls a workflow of this repository takes no limit of its own; the
                # called workflow's jobs are checked as their own file.
                if called := re.search(r"^    uses: \./(\.github/workflows/\S+\.yml)$", block, re.M):
                    self.assertTrue((REPO / called.group(1)).is_file(), f"{path.name}:{job} calls {called.group(1)}")
                    continue
                with self.subTest(file=path.name, job=job):
                    self.assertRegex(block, re.compile(r"^    timeout-minutes: \d+$", re.M))
        publish = job_block((GITHUB / "workflows" / "release.yml").read_text(), "publish-release")
        self.assertIn("runs-on: ubuntu-latest", publish)

    def test_new_release_jobs_get_no_secrets_and_read_only_tokens(self):
        text = (GITHUB / "workflows" / "release.yml").read_text()
        for job in ("toolchains", "profile-gates", "net11-tvos-debug", "maui-consumer"):
            block = job_block(text, job)
            self.assertNotIn("secrets.", block)
            self.assertRegex(block, r"permissions:\n\s+contents: read\n")
        self.assertNotIn("pull_request_target", text)

    def test_a_maui_app_consumes_the_packages_before_publish(self):
        # Issue #51: the packages failed every MAUI app, and no gate built one.
        text = (GITHUB / "workflows" / "release.yml").read_text()
        self.assertIn("uses: ./.github/workflows/maui-consumer.yml", job_block(text, "maui-consumer"))
        self.assertNotRegex(job_block(text, "maui-consumer"), r"(?m)^    (if|continue-on-error):")
        self.assertIn("      - maui-consumer\n", job_block(text, "publish-release").split("steps:", 1)[0])
        called = job_block((GITHUB / "workflows" / "maui-consumer.yml").read_text(), "maui-consumer")
        self.assertNotIn("secrets.", called)
        self.assertNotIn("continue-on-error", called)
        self.assertIn("toolchain_ci.py retry -- dotnet workload install maui", called)
        for half in ("--build-only", "--skip-build"):
            self.assertIn(f"dotnet nuke binding-tests --maui-consumer {half}", called)

    def assert_runs_every_simulator_configuration(self, job, resolver_expression):
        """A job reads its configurations from the resolver and builds, then runs, each one."""
        self.assertIn(f"SIM_CONFIGURATIONS: ${{{{ {resolver_expression}.simulator_configurations }}}}", job)
        self.assertNotIn("--class-filter", job)
        steps = re.split(r"^      - name: ", job, flags=re.M)[1:]
        build = [s for s in steps if "--build-only" in s]
        run = [s for s in steps if "ci_ios_test.py" in s]
        self.assertEqual((len(build), len(run)), (1, 1))
        for step in (build[0], run[0]):
            self.assertIn("for configuration in $SIM_CONFIGURATIONS; do", step)
            self.assertIn('--binding-test-configuration "$configuration"', step)
        # Each configuration runs even when an earlier one failed; the step still fails.
        self.assertIn('|| failed="$failed $configuration"', run[0])
        self.assertRegex(run[0], r'if \[ -n "\$failed" \]; then\n[^\n]*\n\s+exit 1')

    def test_net11_runs_the_debug_interpreter_suite_and_release(self):
        # The owner's ruling: a consumer's Debug build must work, so the Debug (CoreCLR
        # interpreter) suite is a blocking, graded gate wherever net11 runs, and Release keeps its.
        net11 = toolchain_ci.resolve("net11-xcode27")["simulator_configurations"].split()
        self.assertEqual(net11[0], "Debug", "the Debug interpreter suite runs first")
        self.assertIn("Release", net11)
        self.assertEqual(toolchain_ci.resolve("net10-xcode27")["simulator_configurations"].split(), ["Debug"])

        ci = (GITHUB / "workflows" / "ci.yml").read_text()
        job = job_block(ci, "net11-coreclr")
        self.assertIn("['net11-xcode27']", job)
        self.assertIn("--strict --compile-only", job)
        self.assertNotIn("continue-on-error", job)
        self.assert_runs_every_simulator_configuration(job, "fromJSON(needs.toolchains.outputs.profiles)['net11-xcode27']")
        self.assertNotIn("CORECLR_CANARY", ci)

        release = job_block((GITHUB / "workflows" / "release.yml").read_text(), "profile-gates")
        self.assert_runs_every_simulator_configuration(
            release, "fromJSON(needs.toolchains.outputs.profiles)[matrix.profile]")

    def test_tvos_debug_runs_in_ci_and_gates_release(self):
        for workflow in ("ci.yml", "release.yml"):
            with self.subTest(workflow=workflow):
                job = job_block((GITHUB / "workflows" / workflow).read_text(), "net11-tvos-debug")
                self.assertIn("['net11-xcode27']", job)
                self.assertNotIn("continue-on-error", job)
                self.assertIn("simulator --platform tvOS", job)
                self.assertRegex(job, r"binding-tests --tvos --build-only --strict\s+--binding-test-configuration Debug")
                self.assertRegex(job, r"binding-tests --tvos --skip-build --binding-test-configuration Debug\s+"
                                      r"--device-udid \"\$SIM_UDID\"")

    # Every job that runs the simulator suite. A booted simulator slows builds on the hosted
    # runner two- to three-fold, so each builds its app before it boots one and only installs
    # and runs after.
    SIMULATOR_JOBS = (("ci.yml", "bindingtests"), ("ci.yml", "net11-coreclr"), ("ci.yml", "net11-tvos-debug"),
                      ("release.yml", "bindingtests"), ("release.yml", "profile-gates"),
                      ("release.yml", "net11-tvos-debug"), ("maui-consumer.yml", "maui-consumer"))

    def test_simulator_jobs_build_before_booting_and_only_run_after(self):
        for workflow, job in self.SIMULATOR_JOBS:
            with self.subTest(workflow=workflow, job=job):
                steps = re.split(r"^      - name: ", job_block((GITHUB / "workflows" / workflow).read_text(), job),
                                 flags=re.M)[1:]
                boot = next(i for i, step in enumerate(steps) if "simctl boot" in step or "simulator --platform" in step)
                build = [i for i, step in enumerate(steps) if "--build-only" in step]
                self.assertEqual(len(build), 1, "exactly one --build-only step")
                self.assertLess(build[0], boot, "the app is built before the simulator boots")
                if any("--compile-only" in step for step in steps[:build[0]]):
                    self.assertIn("--skip-regen", steps[build[0]], "the app builds from the compile gate's bindings")
                runs = [step for step in steps[boot:] if NUKE_INVOCATION.search(step)]
                self.assertTrue(runs, "the suite runs after the boot")
                for step in runs:
                    self.assertRegex(step, r"--skip-build\b|--prebuilt-app\b", "nothing builds once the simulator is up")
                    self.assertNotIn("reuse=", step)


def nuke_parameter_key(name):
    """How Nuke matches an environment variable to a parameter: letters and digits only, any
    case, with or without a NUKE_ prefix."""
    key = re.sub(r"[^a-z0-9]", "", name.lower())
    return key[len("nuke"):] if key.startswith("nuke") else key


def nuke_parameter_names():
    # Nuke's own parameters, then every [Parameter] member (and its Name alias) of the build.
    names = {"continue", "help", "host", "nologo", "plan", "profile", "root", "skip", "target", "verbosity"}
    for path in (REPO / "build").glob("*.cs"):
        text = path.read_text()
        for match in re.finditer(r"\[Parameter\b(?:\((?:[^()\"]|\"(?:[^\"\\]|\\.)*\")*\))?\]", text):
            names.update(re.findall(r"\bName\s*=\s*\"([^\"]+)\"", match.group(0)))
            member = re.match(r"(?:\s*\[[^\]]*\])*\s*(?:(?:readonly|public|private|internal|protected|static)\s+)*"
                              r"[\w<>\[\]?,. ]+?\s+(\w+)\s*[=;{]", text[match.end():])
            if member:
                names.add(member.group(1))
    return {nuke_parameter_key(n) for n in names}


NUKE_INVOCATION = re.compile(r"\bnuke\b|\bbuild\.sh\b|\bci_ios_test\.py\b")


def nuke_visible_environment(text):
    """Variables a step that runs Nuke can see: workflow- and job-level env, step env on a step
    that runs Nuke, and anything a step appends to $GITHUB_ENV (it persists into later steps)."""
    lines = text.splitlines()
    indent = lambda line: len(line) - len(line.lstrip())
    names = set(re.findall(r"\b([A-Za-z_]\w*)=[^\n]*>>\s*\"?\$\{?GITHUB_ENV\b", text))
    # A shell export reaches any Nuke command after it in the same step; counted wherever it is.
    names.update(re.findall(r"\bexport\s+([A-Za-z_]\w*)=", text))
    for number, line in enumerate(lines):
        if re.match(r"\s*env:\s*[^\s#]", line):
            raise AssertionError(f"inline env mapping the check cannot read: {line.strip()!r}; "
                                 "write it as a block mapping")
        if line.strip() != "env:":
            continue
        level = indent(line)
        keys = []
        for child in lines[number + 1:]:
            if not child.strip() or child.lstrip().startswith("#"):
                continue
            if indent(child) <= level:
                break
            key = re.match(r"\s*([A-Za-z_]\w*):", child)
            if key and indent(child) == level + 2:
                keys.append(key.group(1))
        owner = next((i for i in range(number - 1, -1, -1)
                      if lines[i].strip() and indent(lines[i]) < level), None)
        if owner is not None and lines[owner].lstrip().startswith("- "):
            # Step env: only what this step's own command sees.
            step_indent, end = indent(lines[owner]), len(lines)
            for i in range(owner + 1, len(lines)):
                if lines[i].strip() and indent(lines[i]) <= step_indent:
                    end = i
                    break
            if not NUKE_INVOCATION.search("\n".join(lines[owner:end])):
                continue
        names.update(keys)
    return names


class NukeEnvironmentTests(unittest.TestCase):
    # Nuke binds any environment variable named after one of its parameters. A job-wide PROFILE
    # once made every Nuke run in that job demand .nuke/parameters.<profile>.json.
    def test_no_variable_a_nuke_step_sees_binds_a_nuke_parameter(self):
        parameters = nuke_parameter_names()
        self.assertGreater(len(parameters), 50, "found too few Nuke parameters to trust the check")
        self.assertTrue({"profile", "skipregen", "deviceudid"} <= parameters)
        exported = set(re.findall(r"\"([A-Za-z_]\w*)=", Path(toolchain_ci.__file__).read_text()))
        self.assertIn("SIM_UDID", exported)
        sources = [(path.name, nuke_visible_environment(path.read_text())) for path in workflow_files()]
        sources.append(("toolchain_ci.py", exported))
        for source, names in sources:
            for name in sorted(names):
                with self.subTest(file=source, variable=name):
                    self.assertNotIn(nuke_parameter_key(name), parameters,
                                     f"{source}: {name} would be read by Nuke as a parameter; rename it")

    def test_the_check_sees_job_step_and_exported_variables(self):
        workflow = (
            "env:\n  TOP: 1\njobs:\n  a:\n    env:\n      JOB_WIDE: 1\n    steps:\n"
            "      - name: x\n        env:\n          QUIET: 1\n        run: echo hi\n"
            "      - name: y\n        env:\n          LOUD: 1\n        run: >\n          dotnet nuke test\n"
            "      - run: echo \"EXPORTED=1\" >> \"$GITHUB_ENV\"\n"
            "      - run: echo \"BRACED=1\" >> \"${GITHUB_ENV}\"\n"
            "      - run: |\n          export SHELL_WIDE=1\n          dotnet nuke test\n")
        self.assertEqual(nuke_visible_environment(workflow),
                         {"TOP", "JOB_WIDE", "LOUD", "EXPORTED", "BRACED", "SHELL_WIDE"})
        with self.assertRaises(AssertionError):
            nuke_visible_environment("jobs:\n  a:\n    env: { PROFILE: x }\n")
        self.assertEqual(nuke_parameter_key("NUKE_SKIP_REGEN"), "skipregen")


class ProfileTests(unittest.TestCase):
    def test_global_json_is_the_unprofiled_lane(self):
        # The repository workflow (no --toolchain-profile) is net10-xcode26. A profile run reads
        # the launcher workspace, whose global.json is the launcher's exact pin instead; the
        # unprofiled `nuke test` checks the checked-in file.
        pin = json.loads((REPO / "global.json").read_text())
        running = os.environ.get("SWIFT_BINDINGS_TOOLCHAIN_PROFILE")
        if running:
            self.assertEqual(pin, toolchain_ci.global_json(toolchain_ci.load_profile(running)))
            return
        pin = pin["sdk"]
        lane = toolchain_ci.load_profile(toolchain_ci.UNPROFILED_PROFILE)
        self.assertEqual(pin["workloadVersion"], lane["workloadVersion"])
        self.assertEqual(pin.get("rollForward"), "latestPatch")
        band = lambda v: tuple(int(x) for x in v.split("-")[0].split("."))
        sdk, wanted = band(pin["version"]), band(lane["sdkVersion"])
        # latestPatch stays within the feature band (10.0.1xx), so the pin must reach the lane's SDK.
        self.assertEqual((sdk[0], sdk[1], sdk[2] // 100), (wanted[0], wanted[1], wanted[2] // 100))
        self.assertLessEqual(sdk, wanted)

    def test_every_profile_resolves_to_a_hosted_runner(self):
        for name in toolchain_ci.available_profiles():
            with self.subTest(profile=name):
                resolved = toolchain_ci.resolve(name)
                profile = toolchain_ci.load_profile(name)
                self.assertEqual(resolved["sdk_version"], profile["sdkVersion"])
                self.assertEqual(resolved["workload_version"], profile["workloadVersion"])
                self.assertEqual(resolved["xcode_app"], f"/Applications/Xcode_{profile['xcodeVersion']}.app")
                self.assertEqual(resolved["developer_dir"], resolved["xcode_app"] + "/Contents/Developer")
                self.assertIn(resolved["runner"], toolchain_ci.HOSTED_RUNNERS.values())
                self.assertEqual(resolved["managed_framework"], profile.get("managedFramework", "net10.0"))
                configurations = resolved["simulator_configurations"].split()
                self.assertTrue(configurations)
                self.assertEqual(len(configurations), len(set(configurations)))
                self.assertLessEqual(set(configurations), {"Debug", "Release"})
                if resolved["managed_framework"] == "net10.0":
                    # Mono JIT; the harness refuses a .NET 10 Release simulator build.
                    self.assertEqual(configurations, ["Debug"])
                self.assertEqual(resolved["unprofiled"], name == toolchain_ci.UNPROFILED_PROFILE)

    def test_launch_global_json_matches_the_launcher(self):
        import importlib.util
        spec = importlib.util.spec_from_file_location("run_toolchain", REPO / "build/scripts/run-toolchain.py")
        launcher = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(launcher)
        for name in toolchain_ci.available_profiles():
            with self.subTest(profile=name):
                profile = toolchain_ci.load_profile(name)
                self.assertEqual(toolchain_ci.global_json(profile), launcher.global_json(profile))
                self.assertEqual(toolchain_ci.host_runtimes(profile), profile.get("hostRuntimes", []))

    def test_unknown_profile_is_rejected(self):
        with self.assertRaises(SystemExit):
            toolchain_ci.load_profile("net12-xcode28")
        with self.assertRaises(SystemExit):
            toolchain_ci.load_profile("../global")


class SimulatorSelectionTests(unittest.TestCase):
    @staticmethod
    def runtime(version, platform="iOS", available=True, devices=("iPhone 18 Pro", "iPhone 17")):
        return {"platform": platform, "version": version, "isAvailable": available,
                "name": f"{platform} {version}",
                "identifier": f"com.apple.CoreSimulator.SimRuntime.{platform}-{version.replace('.', '-')}",
                "supportedDeviceTypes": [
                    {"name": d, "productFamily": "Apple TV" if platform == "tvOS" else "iPhone",
                     "identifier": "com.apple.CoreSimulator.SimDeviceType." + d.replace(" ", "-")} for d in devices]
                + [{"name": "iPad Air", "productFamily": "iPad", "identifier": "ipad"}]}

    def test_prefers_the_sdk_version_then_the_nearest_newer_runtime(self):
        runtimes = [self.runtime("27.0"), self.runtime("27.3"), self.runtime("27.2"), self.runtime("28.0")]
        runtime, device = toolchain_ci.select_simulator("iOS", "27.2", runtimes)
        self.assertEqual(runtime["version"], "27.2")
        self.assertEqual(device["name"], "iPhone 18 Pro")
        # Xcode 26.3's simulator SDK is 26.2; a 26.3 runtime serves it when 26.2 is absent.
        runtime, _ = toolchain_ci.select_simulator("iOS", "26.2", [self.runtime("26.3"), self.runtime("27.2")])
        self.assertEqual(runtime["version"], "26.3")

    def test_never_falls_back_to_another_major_platform_or_unavailable_runtime(self):
        runtimes = [self.runtime("26.4"), self.runtime("28.0"), self.runtime("27.2", available=False),
                    self.runtime("27.2", platform="tvOS", devices=("Apple TV 4K",)), self.runtime("27.1")]
        self.assertIsNone(toolchain_ci.select_simulator("iOS", "27.2", runtimes))
        runtime, device = toolchain_ci.select_simulator("tvOS", "27.2", runtimes)
        self.assertEqual((runtime["platform"], device["name"]), ("tvOS", "Apple TV 4K"))

    def test_a_runtime_without_a_matching_device_family_is_an_error(self):
        with self.assertRaises(SystemExit):
            toolchain_ci.select_simulator("iOS", "27.2", [self.runtime("27.2", devices=())])


class RetryTests(unittest.TestCase):
    def test_network_installs_retry_with_backoff_then_give_up(self):
        import subprocess
        calls, sleeps = [], []

        def flaky(failures):
            def action():
                calls.append(len(calls))
                if len(calls) <= failures:
                    raise subprocess.CalledProcessError(1, ["dotnet", "workload", "install"])
                return "done"
            return action

        self.assertEqual(toolchain_ci.with_retries(flaky(2), "install", sleep=sleeps.append), "done")
        self.assertEqual((len(calls), sleeps), (3, list(toolchain_ci.RETRY_DELAYS)))
        calls.clear(), sleeps.clear()
        # Three failures exhaust the budget and the last one propagates: the step still fails.
        with self.assertRaises(subprocess.CalledProcessError):
            toolchain_ci.with_retries(flaky(3), "install", sleep=sleeps.append)
        self.assertEqual((len(calls), len(sleeps)), (toolchain_ci.NETWORK_ATTEMPTS, toolchain_ci.NETWORK_ATTEMPTS - 1))

    def test_a_truncated_download_is_retried(self):
        import http.client
        sleeps, calls = [], []

        def truncated_once():
            calls.append(1)
            if len(calls) == 1:
                raise http.client.IncompleteRead(b"partial", 100)
            return "script"
        self.assertEqual(toolchain_ci.with_retries(truncated_once, "download", sleep=sleeps.append), "script")
        self.assertEqual(sleeps, [toolchain_ci.RETRY_DELAYS[0]])

    def test_a_missing_executable_is_not_retried(self):
        sleeps = []

        def missing():
            raise FileNotFoundError("dotnet")
        with self.assertRaises(FileNotFoundError):
            toolchain_ci.with_retries(missing, "install", sleep=sleeps.append)
        self.assertEqual(sleeps, [])

    def test_unprofiled_workload_restores_go_through_the_retry(self):
        for path in workflow_files():
            for line_number, line in enumerate(path.read_text().splitlines(), 1):
                if re.search(r"\bdotnet workload (restore|install)\b", line):
                    with self.subTest(file=path.name, line=line_number):
                        self.assertIn("toolchain_ci.py retry --", line)


if __name__ == "__main__":
    # stdout, so Nuke does not log passing results as errors.
    unittest.main(testRunner=unittest.TextTestRunner(stream=sys.stdout, verbosity=2))
