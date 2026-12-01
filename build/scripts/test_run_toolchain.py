# Copyright (c) 2026 Justin Wojciechowski.
# Licensed under the MIT License.

import importlib.util
import json
import os
import stat
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest
from unittest.mock import patch

spec = importlib.util.spec_from_file_location("run_toolchain", Path(__file__).with_name("run-toolchain.py"))
profile = importlib.util.module_from_spec(spec)
spec.loader.exec_module(profile)


class ToolchainIsolationTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.addCleanup(self.temp.cleanup)
        self.root = Path(self.temp.name).resolve()
        self.source = self.root / "source"
        self.source.mkdir()
        self.state = self.root / "state"
        self.state.mkdir()
        self.git("init", "--quiet")
        (self.source / ".gitignore").write_text("bin/\nartifacts/\n.build/\n")
        (self.source / "global.json").write_text('{"sdk":{"version":"10.0.100"}}\n')
        (self.source / "original.txt").write_text("original\n")
        (self.source / "deleted.txt").write_text("delete me\n")
        (self.source / "tools/SwiftInterfaceParser/Sources").mkdir(parents=True)
        (self.source / "tools/SwiftInterfaceParser/Package.swift").write_text("package inputs")
        (self.source / "tools/SwiftInterfaceParser/Sources/Parser.swift").write_text("parser inputs")
        (self.source / "build").mkdir()
        (self.source / "build/Build.SwiftInterfaceParser.cs").write_text("parser recipe")
        self.git("add", ".")
        self.git("-c", "user.name=Fixture", "-c", "user.email=fixture@example.invalid",
                 "-c", "core.hooksPath=/dev/null", "commit", "--quiet", "-m", "fixture")

    def git(self, *args):
        return subprocess.check_output(["git", *args], cwd=self.source, text=True).strip()

    def identity(self):
        inventory = profile.source_inventory(self.source)
        return {"schema": profile.SCHEMA, "owner": str(self.source), "head": self.git("rev-parse", "HEAD"),
                "source": profile.digest(inventory), "toolchain": "a" * 64,
                "globalJson": {"sdk": {"version": "10.0.402"}}}, inventory

    def prepare(self, args=()):
        identity, inventory = self.identity()
        workspace = profile.prepare_workspace(self.source, self.state, identity, inventory, args)
        profile.write_json(self.state / "source.json", {"identity": identity, "files": inventory})
        return workspace

    def seed_parser_cache(self, workspace):
        cache = workspace / "tools/SwiftInterfaceParser/.build"
        cache.mkdir()
        (cache / "swift-syntax.o").write_text("compiled dependency")
        return cache

    def test_snapshot_contains_current_source_and_git_context_without_old_outputs(self):
        (self.source / "original.txt").write_text("uncommitted\n")
        (self.source / "new.txt").write_text("untracked\n")
        (self.source / "deleted.txt").unlink()
        (self.source / "bin").mkdir()
        (self.source / "bin/old.dll").write_text("stale product")
        before = self.git("status", "--porcelain")
        workspace = self.prepare()
        self.assertEqual((workspace / "original.txt").read_text(), "uncommitted\n")
        self.assertEqual((workspace / "new.txt").read_text(), "untracked\n")
        self.assertFalse((workspace / "deleted.txt").exists())
        self.assertFalse((workspace / "bin").exists())
        tracked = subprocess.check_output(["git", "ls-files"], cwd=workspace, text=True)
        self.assertIn("new.txt", tracked)
        self.assertEqual(self.git("status", "--porcelain"), before)
        self.assertEqual(json.loads((self.source / "global.json").read_text())["sdk"]["version"], "10.0.100")
        self.assertEqual(json.loads((workspace / "global.json").read_text())["sdk"]["version"], "10.0.402")
        (workspace / "original.txt").write_text("snapshot-only write")
        self.assertEqual((self.source / "original.txt").read_text(), "uncommitted\n")

    def test_changed_source_rejects_shortcut_without_discarding_evidence(self):
        workspace = self.prepare()
        (workspace / "evidence.log").write_text("previous run")
        (self.source / "original.txt").write_text("new source")
        with self.assertRaisesRegex(RuntimeError, "Cannot reuse artifacts"):
            self.prepare(["binding-tests", "--skip-build"])
        self.assertTrue((workspace / "evidence.log").exists())

    def test_same_receipt_reuses_workspace_and_toolchain_change_rebuilds(self):
        workspace = self.prepare()
        (workspace / "old-artifact").write_text("old")
        self.assertEqual(self.prepare(["--skip-regen"]), workspace)
        self.assertTrue((workspace / "old-artifact").exists())
        identity, inventory = self.identity()
        identity["toolchain"] = "b" * 64
        profile.prepare_workspace(self.source, self.state, identity, inventory, [])
        self.assertFalse((workspace / "old-artifact").exists())
        self.assertTrue((self.source / "original.txt").exists())

    def test_unowned_directory_is_never_removed(self):
        workspace = self.state / "workspace"
        workspace.mkdir()
        (workspace / "keep.txt").write_text("valuable")
        with self.assertRaisesRegex(RuntimeError, "unowned"):
            self.prepare()
        self.assertEqual((workspace / "keep.txt").read_text(), "valuable")

    def test_workspace_libraries_are_the_profiles_own_and_survive_a_rebuild(self):
        (self.source / ".gitignore").write_text("bin/\nartifacts/\n.build/\n.libraries\n")
        (self.source / ".libraries/Owner").mkdir(parents=True)
        (self.source / ".libraries/Owner/owner.txt").write_text("owner's fetch")
        workspace = self.prepare()
        libraries = profile.link_libraries(self.state, workspace)
        self.assertEqual(libraries, self.state / "libraries")
        self.assertEqual(os.readlink(workspace / ".libraries"), str(libraries))
        self.assertFalse((libraries / "Owner").exists())
        (workspace / ".libraries/Fetched").mkdir()
        (self.source / "original.txt").write_text("changed source")
        workspace = self.prepare()
        self.assertFalse((workspace / ".libraries").exists())
        profile.link_libraries(self.state, workspace)
        self.assertTrue((workspace / ".libraries/Fetched").is_dir())
        self.assertEqual(profile.link_libraries(self.state, workspace), libraries)
        self.assertEqual((self.source / ".libraries/Owner/owner.txt").read_text(), "owner's fetch")

    def test_workspace_libraries_never_replace_a_real_directory_or_follow_a_link(self):
        workspace = self.prepare()
        (workspace / ".libraries").mkdir()
        with self.assertRaisesRegex(RuntimeError, "not this profile's link"):
            profile.link_libraries(self.state, workspace)
        (workspace / ".libraries").rmdir()
        (self.state / "libraries").rmdir()
        (self.state / "libraries").symlink_to(self.source, target_is_directory=True)
        with self.assertRaisesRegex(RuntimeError, "symlink libraries"):
            profile.link_libraries(self.state, workspace)

    def test_symlink_workspace_is_never_followed(self):
        (self.state / "workspace").symlink_to(self.source, target_is_directory=True)
        with self.assertRaisesRegex(RuntimeError, "symlink workspace"):
            self.prepare()
        self.assertTrue((self.source / "original.txt").exists())

    def test_source_symlink_cannot_escape_checkout(self):
        outside = self.root / "outside.txt"
        outside.write_text("private")
        (self.source / "escape").symlink_to(outside)
        with self.assertRaisesRegex(RuntimeError, "escapes"):
            profile.source_inventory(self.source)

    def test_mutation_arguments_rejected_but_comparison_allowed(self):
        for arguments in (["seed-parity-baseline"], ["--target", "promote-validation-baseline"],
                          ["binding-tests", "--seed-runtime-identity-baseline=true"]):
            with self.assertRaisesRegex(RuntimeError, "Baseline mutation"):
                profile.validate_arguments(arguments)
        profile.validate_arguments(["binding-tests", "--skip-surface"])
        with self.assertRaisesRegex(RuntimeError, "escape"):
            profile.validate_arguments(["test", "--root=/another/checkout"])

    def committed_profile(self, name):
        return json.loads((Path(spec.origin).resolve().parents[1] / "toolchains" / (name + ".json")).read_text())

    def test_only_the_net11_profile_may_seed_its_runtime_identity_floor(self):
        net11 = self.committed_profile("net11-xcode27")
        for arguments in (["binding-tests", "--sim", "--seed-runtime-identity-baseline"],
                          ["BindingTests", "--seed-runtime-identity-baseline=true"]):
            profile.validate_arguments(arguments, net11)
            self.assertTrue(profile.seeds_net11_identity(arguments, net11))
        self.assertFalse(profile.seeds_net11_identity(
            ["binding-tests", "--seed-runtime-identity-baseline=false"], net11))
        # Every other mutation stays refused on the net11 profile, and the seed flag stays refused
        # on a non-BindingTests target and on every .NET 10 profile.
        for arguments in (["seed-parity-baseline"], ["seed-runtime-identity-baseline"],
                          ["binding-tests", "--seed-runtime-identity-baseline", "--seed-skip-surface-baseline"],
                          ["test", "--seed-runtime-identity-baseline"]):
            with self.subTest(arguments=arguments), self.assertRaisesRegex(RuntimeError, "Baseline mutation"):
                profile.validate_arguments(arguments, net11)
        for name in ("net10-xcode26", "net10-xcode27"):
            with self.subTest(profile=name), self.assertRaisesRegex(RuntimeError, "Baseline mutation"):
                profile.validate_arguments(["binding-tests", "--seed-runtime-identity-baseline"],
                                           self.committed_profile(name))

    def seeded_workspace(self, baseline=None):
        baselines = self.source / "build/baselines"
        baselines.mkdir(parents=True, exist_ok=True)
        (baselines / "runtime-identity-baseline.json").write_text('{"platforms": {"device": {}}}\n')
        (baselines / "swift-call-plans").mkdir(exist_ok=True)
        (baselines / "swift-call-plans/Runtime.swift-call-plans.json").write_text('{"plans": []}\n')
        if baseline is not None:
            (self.source / profile.NET11_IDENTITY_BASELINE).write_text(baseline)
        workspace = self.prepare()
        inventory = profile.source_inventory(self.source)
        (workspace / profile.NET11_IDENTITY_BASELINE).write_text('{"platforms": {"net11.0_macos": {}}}\n')
        return workspace, inventory

    def test_seed_write_back_copies_only_the_net11_identity_baseline(self):
        workspace, inventory = self.seeded_workspace()
        self.assertTrue(profile.write_back_seeded_baseline(self.source, workspace, inventory))
        self.assertEqual((self.source / profile.NET11_IDENTITY_BASELINE).read_text(),
                         '{"platforms": {"net11.0_macos": {}}}\n')
        # A second run that seeds identical content leaves the checkout alone.
        workspace, inventory = self.seeded_workspace('{"platforms": {"net11.0_macos": {}}}\n')
        self.assertFalse(profile.write_back_seeded_baseline(self.source, workspace, inventory))

    def test_seed_write_back_refuses_any_other_baseline_change(self):
        for mutate in (lambda w: (w / "build/baselines/runtime-identity-baseline.json").write_text("{}"),
                       lambda w: (w / "build/baselines/skip-surface-baseline.json").write_text("{}"),
                       lambda w: (w / "build/baselines/runtime-identity-baseline.json").unlink(),
                       lambda w: (w / "build/baselines/swift-call-plans/Runtime.swift-call-plans.json").write_text("{}"),
                       lambda w: (w / "build/baselines/swift-call-plans/Added.swift-call-plans.json").write_text("{}"),
                       lambda w: (w / "build/baselines/swift-call-plans/Runtime.swift-call-plans.json").unlink()):
            with self.subTest(mutate=mutate):
                workspace, inventory = self.seeded_workspace()
                mutate(workspace)
                with self.assertRaisesRegex(RuntimeError, "only .*may be written back|removed"):
                    profile.write_back_seeded_baseline(self.source, workspace, inventory)
                self.assertFalse((self.source / profile.NET11_IDENTITY_BASELINE).exists())
                self.assertFalse((self.source / "build/baselines/skip-surface-baseline.json").exists())

    def test_seed_write_back_refuses_a_checkout_change_during_the_run(self):
        workspace, inventory = self.seeded_workspace('{"platforms": {}}\n')
        (self.source / profile.NET11_IDENTITY_BASELINE).write_text('{"platforms": {"edited": {}}}\n')
        with self.assertRaisesRegex(RuntimeError, "changed in the checkout"):
            profile.write_back_seeded_baseline(self.source, workspace, inventory)
        self.assertIn("edited", (self.source / profile.NET11_IDENTITY_BASELINE).read_text())

    def test_a_failed_seed_leaves_no_floor_in_the_reused_workspace(self):
        for published in (None, '{"platforms": {"net11.0_ios": {}}}\n'):
            with self.subTest(published=published):
                # A multi-lane seed saved the macOS floor, then a later lane failed: no write-back.
                workspace, inventory = self.seeded_workspace(published)
                profile.reset_workspace_seed(self.source, workspace, inventory)
                # The next run with unchanged source reuses this workspace and must see the checkout's floor.
                self.assertEqual(self.prepare(), workspace)
                seeded = workspace / profile.NET11_IDENTITY_BASELINE
                if published is None:
                    self.assertFalse(seeded.exists())
                else:
                    self.assertEqual(seeded.read_text(), published)

    def test_audit_suppression_is_scoped_to_the_xcode26_profile(self):
        # An unprofiled Nuke run that starts a profile exports its own lane's list; the profile
        # replaces both, so a profile never inherits the unprofiled lane's suppressions.
        stray = {"SWIFT_BINDINGS_NUGET_AUDIT_SUPPRESS": "https://github.com/advisories/GHSA-aaaa-bbbb-cccc",
                 "SWIFT_BINDINGS_TOOLCHAIN_LANE": "net10-xcode26"}
        for name in ("net10-xcode26", "net10-xcode27", "net11-xcode27"):
            with self.subTest(profile=name):
                # An inherited value never leaks into a profile; only the Xcode 26.3 pin declares one.
                env = profile.environment(self.committed_profile(name), self.state, stray)
                self.assertNotIn("SWIFT_BINDINGS_TOOLCHAIN_LANE", env)
                if name == "net10-xcode26":
                    self.assertEqual(env["SWIFT_BINDINGS_NUGET_AUDIT_SUPPRESS"],
                                     "https://github.com/advisories/GHSA-p3jp-9v83-76w9")
                else:
                    self.assertNotIn("SWIFT_BINDINGS_NUGET_AUDIT_SUPPRESS", env)

    def test_audit_suppression_requires_an_exact_advisory_and_a_reason(self):
        base = {"dotnetRoot": str(self.root / "sdk"), "developerDirectory": str(self.root / "xcode")}
        url = "https://github.com/advisories/GHSA-p3jp-9v83-76w9"
        for entries in ([{"advisory": url}], [{"advisory": url, "reason": " "}],
                        [{"advisory": "NU1903", "reason": "all audit warnings"}],
                        [{"advisory": url + "*", "reason": "wildcard"}],
                        [{"advisory": url, "reason": "x"}, {"advisory": url, "reason": "y"}],
                        [{"advisory": url, "reason": "x", "noWarn": "NU1903"}], {"advisory": url}):
            with self.subTest(entries=entries), self.assertRaisesRegex(RuntimeError, "nugetAuditSuppress"):
                profile.environment(dict(base, nugetAuditSuppress=entries), self.state, {})

    def test_environment_selects_child_tools_and_clears_foreign_overrides(self):
        old = {"PATH": "/usr/bin:/bin", "DOTNET_ROOT": "/wrong", "DOTNET_HOST_PATH": "/wrong/dotnet",
               "GIT_DIR": "/wrong/git", "SDKROOT": "/wrong/sdk", "MSBuildSDKsPath": "/wrong/msbuild",
               "SWIFT_INTERFACE_PARSER_PATH": "/wrong/parser"}
        new = profile.environment({"dotnetRoot": str(self.root / "sdk"),
                                   "developerDirectory": str(self.root / "xcode")}, self.state, old)
        self.assertEqual(old["DOTNET_ROOT"], "/wrong")
        self.assertEqual(new["DOTNET_HOST_PATH"], str(self.root / "sdk/dotnet"))
        self.assertEqual(new["TMPDIR"], str(profile.temporary_root(self.state)) + "/")
        self.assertFalse(Path(new["TMPDIR"]).is_relative_to(self.source))
        self.assertFalse(Path(new["TMPDIR"]).is_relative_to(self.state))
        self.assertNotEqual(profile.temporary_root(self.state), profile.temporary_root(self.state / "other-profile"))
        self.assertTrue(new["PATH"].startswith(str(self.root / "sdk") + os.pathsep))
        for key in ("GIT_DIR", "SDKROOT", "MSBuildSDKsPath", "SWIFT_INTERFACE_PARSER_PATH"):
            self.assertNotIn(key, new)

    def test_package_cache_cannot_discover_owner_source_or_another_profile(self):
        selected = {"dotnetRoot": str(self.root / "sdk"),
                    "developerDirectory": str(self.root / "xcode")}
        # Real profiles nest state under the checkout. Installed package executables
        # must not inherit that ancestry, or source discovery crosses the boundary.
        states = [self.source / "artifacts/toolchains" / name for name in ("old", "new")]
        caches = [Path(profile.environment(selected, state, {})["NUGET_PACKAGES"])
                  for state in states]
        self.assertNotEqual(caches[0], caches[1])
        for state, cache in zip(states, caches):
            packaged_generator = cache / "swiftbindings.sdk/0.20.1/tools/net10.0/any"
            self.assertNotIn(self.source, packaged_generator.parents)
            self.assertNotIn(state, packaged_generator.parents)
            self.assertEqual(cache.parent, profile.temporary_root(state))

    def test_net11_profile_selects_framework_without_global_runtime_rollforward(self):
        selected = {"dotnetRoot": str(self.root / "sdk"),
                    "developerDirectory": str(self.root / "xcode"),
                    "managedFramework": "net11.0",
                    "sdkVersion": "11.0.100", "workloadVersion": "11.0.100.1"}
        env = profile.environment(selected, self.state, {
            "SWIFT_BINDINGS_MANAGED_FRAMEWORK": "net10.0",
            "DOTNET_ROLL_FORWARD_TO_PRERELEASE": "1", "DOTNET_ROLL_FORWARD": "Major"})
        self.assertEqual(env["SWIFT_BINDINGS_MANAGED_FRAMEWORK"], "net11.0")
        self.assertNotIn("DOTNET_ROLL_FORWARD_TO_PRERELEASE", env)
        self.assertNotIn("DOTNET_ROLL_FORWARD", env)
        self.assertEqual(profile.global_json(selected)["sdk"], {
            "version": selected["sdkVersion"], "rollForward": "disable",
            "allowPrerelease": False, "workloadVersion": selected["workloadVersion"]})
        # A prerelease pin must opt in explicitly; the SDK pin itself never rolls forward.
        preview = dict(selected, allowPrerelease=True,
                       sdkVersion="11.0.100-rc.2.26504.105", workloadVersion="11.0.100-rc.2.26509.2")
        self.assertTrue(profile.global_json(preview)["sdk"]["allowPrerelease"])
        self.assertEqual(profile.global_json(preview)["sdk"]["rollForward"], "disable")

    def test_committed_profiles_allow_prerelease_only_for_prerelease_pins(self):
        manifests = sorted((Path(spec.origin).resolve().parents[1] / "toolchains").glob("*.json"))
        self.assertEqual({path.stem for path in manifests},
                         {"net10-xcode26", "net10-xcode27", "net11-xcode27"})
        for path in manifests:
            with self.subTest(profile=path.stem):
                selected = json.loads(path.read_text())
                prerelease = "-" in selected["sdkVersion"] or "-" in selected["workloadVersion"]
                self.assertEqual(selected.get("allowPrerelease", False), prerelease)
                self.assertEqual(selected.get("managedFramework", "net10.0"),
                                 "net11.0" if path.stem.startswith("net11-") else "net10.0")

    def test_host_runtimes_must_be_installed_in_the_selected_root(self):
        listing = ("Microsoft.AspNetCore.App 11.0.0 [/sdk/shared/Microsoft.AspNetCore.App]\n"
                   "Microsoft.NETCore.App 10.0.15 [/sdk/shared/Microsoft.NETCore.App]\n"
                   "Microsoft.NETCore.App 11.0.0 [/sdk/shared/Microsoft.NETCore.App]\n")
        self.assertEqual(profile.missing_host_runtimes({"hostRuntimes": ["10.0.15"]}, listing), [])
        self.assertEqual(profile.missing_host_runtimes({}, listing), [])
        self.assertEqual(profile.missing_host_runtimes({"hostRuntimes": ["10.0.16"]}, listing), ["10.0.16"])
        # An ASP.NET Core runtime of the pinned version does not satisfy the pin.
        self.assertEqual(profile.missing_host_runtimes(
            {"hostRuntimes": ["11.0.0"]}, listing.replace("NETCore.App 11.0.0", "NETCore.App 11.0.1")), ["11.0.0"])
        with self.assertRaisesRegex(RuntimeError, "hostRuntimes must be a list"):
            profile.missing_host_runtimes({"hostRuntimes": "10.0.15"}, listing)
        # The net11 root keeps a .NET 10 runtime for the net10 Nuke global tool and generator.
        manifests = Path(spec.origin).resolve().parents[1] / "toolchains"
        net11 = json.loads((manifests / "net11-xcode27.json").read_text())
        self.assertTrue(any(v.startswith("10.") for v in net11["hostRuntimes"]))

    def test_legacy_profile_keeps_net10_and_rejects_unknown_framework(self):
        selected = {"dotnetRoot": str(self.root / "sdk"),
                    "developerDirectory": str(self.root / "xcode"),
                    "sdkVersion": "10.0.107", "workloadVersion": "10.0.107"}
        env = profile.environment(selected, self.state, {"SWIFT_BINDINGS_MANAGED_FRAMEWORK": "net11.0"})
        self.assertEqual(env["SWIFT_BINDINGS_MANAGED_FRAMEWORK"], "net10.0")
        self.assertFalse(profile.global_json(selected)["sdk"]["allowPrerelease"])
        selected["managedFramework"] = "net12.0"
        with self.assertRaisesRegex(RuntimeError, "Unsupported profile managed framework"):
            profile.environment(selected, self.state, {})

    def test_external_temporary_directory_requires_matching_ownership(self):
        scratch = self.root / "external-tmp"
        selected = {"sdkVersion": "10.0.402", "workloadVersion": "10.0.402.1"}
        profile.prepare_temporary_directory(scratch, self.state, selected)
        (scratch / "evidence.txt").write_text("retained")
        profile.prepare_temporary_directory(scratch, self.state, selected)
        with self.assertRaisesRegex(RuntimeError, "unowned"):
            profile.prepare_temporary_directory(scratch, self.state / "other", selected)
        self.assertEqual((scratch / "evidence.txt").read_text(), "retained")
        unowned = self.root / "unowned-tmp"
        unowned.mkdir(mode=0o755)
        unowned.chmod(0o755)  # mkdir's mode is masked: under umask 077 it would be a private, adoptable directory
        with self.assertRaisesRegex(RuntimeError, "unowned"):
            profile.prepare_temporary_directory(unowned, self.state, selected)
        link = self.root / "linked-tmp"
        link.symlink_to(scratch)
        with self.assertRaisesRegex(RuntimeError, "symlink"):
            profile.prepare_temporary_directory(link, self.state, selected)

    def test_external_temporary_directory_whose_marker_was_reaped_is_readopted(self):
        # macOS's daily /tmp cleaner deletes the marker once it is three days old; the directory
        # (this user's, mode 0700, keyed on the state path) must still be usable afterwards.
        scratch = self.root / "external-tmp"
        selected = {"sdkVersion": "10.0.402", "workloadVersion": "10.0.402.1"}
        profile.prepare_temporary_directory(scratch, self.state, selected)
        self.assertEqual(stat.S_IMODE(scratch.lstat().st_mode), 0o700)
        marker = scratch / ".swift-bindings-profile-owner.json"
        (scratch / "evidence.txt").write_text("retained")
        marker.unlink()
        profile.prepare_temporary_directory(scratch, self.state, selected)
        self.assertEqual(json.loads(marker.read_text()), {"state": str(self.state.resolve())})
        self.assertEqual((scratch / "evidence.txt").read_text(), "retained")
        # Re-adoption claims it for this state: another state is still refused afterwards.
        with self.assertRaisesRegex(RuntimeError, "unowned"):
            profile.prepare_temporary_directory(scratch, self.state / "other", selected)

    def test_external_temporary_directory_marker_is_refreshed_on_every_run(self):
        scratch = self.root / "external-tmp"
        selected = {"sdkVersion": "10.0.402", "workloadVersion": "10.0.402.1"}
        profile.prepare_temporary_directory(scratch, self.state, selected)
        marker = scratch / ".swift-bindings-profile-owner.json"
        aged = marker.stat().st_mtime - 4 * 24 * 3600
        os.utime(marker, (aged, aged))
        profile.prepare_temporary_directory(scratch, self.state, selected)
        self.assertGreater(marker.stat().st_mtime, aged + 3 * 24 * 3600)

    def test_external_temporary_directory_without_marker_needs_private_mode_and_no_symlinks(self):
        selected = {"sdkVersion": "10.0.402", "workloadVersion": "10.0.402.1"}
        shared = self.root / "shared-tmp"
        shared.mkdir(mode=0o755)
        shared.chmod(0o755)
        with self.assertRaisesRegex(RuntimeError, "unowned"):
            profile.prepare_temporary_directory(shared, self.state, selected)
        self.assertFalse((shared / ".swift-bindings-profile-owner.json").exists())
        # A matching marker does not excuse wider permissions either.
        owned = self.root / "owned-tmp"
        profile.prepare_temporary_directory(owned, self.state, selected)
        owned.chmod(0o755)
        with self.assertRaisesRegex(RuntimeError, "unowned"):
            profile.prepare_temporary_directory(owned, self.state, selected)
        owned.chmod(0o700)
        marker = owned / ".swift-bindings-profile-owner.json"
        marker.unlink()
        marker.symlink_to(self.source / "original.txt")
        with self.assertRaisesRegex(RuntimeError, "unowned"):
            profile.prepare_temporary_directory(owned, self.state, selected)
        self.assertEqual((self.source / "original.txt").read_text(), "original\n")
        marker.unlink()
        marker.mkdir()
        with self.assertRaisesRegex(RuntimeError, "unowned"):
            profile.prepare_temporary_directory(owned, self.state, selected)
        marker.rmdir()
        marker.write_text("not json")
        with self.assertRaisesRegex(RuntimeError, "unowned"):
            profile.prepare_temporary_directory(owned, self.state, selected)
        not_a_directory = self.root / "file-tmp"
        not_a_directory.write_text("file")
        with self.assertRaisesRegex(RuntimeError, "unowned"):
            profile.prepare_temporary_directory(not_a_directory, self.state, selected)

    def test_external_temporary_directory_of_another_owner_is_refused(self):
        scratch = self.root / "external-tmp"
        selected = {"sdkVersion": "10.0.402", "workloadVersion": "10.0.402.1"}
        profile.prepare_temporary_directory(scratch, self.state, selected)
        (scratch / ".swift-bindings-profile-owner.json").unlink()
        with patch.object(profile.os, "getuid", return_value=os.getuid() + 1):
            with self.assertRaisesRegex(RuntimeError, "unowned"):
                profile.prepare_temporary_directory(scratch, self.state, selected)
        self.assertFalse((scratch / ".swift-bindings-profile-owner.json").exists())

    def test_external_temporary_directory_pins_sdk_and_updates_pin(self):
        scratch = self.root / "external-tmp"
        selected = {"sdkVersion": "10.0.402", "workloadVersion": "10.0.402.1"}
        profile.prepare_temporary_directory(scratch, self.state, selected)
        self.assertEqual(json.loads((scratch / "global.json").read_text()), profile.global_json(selected))
        self.assertFalse((scratch / "Directory.Build.props").exists())
        selected = {"sdkVersion": "10.0.107", "workloadVersion": "10.0.107"}
        profile.prepare_temporary_directory(scratch, self.state, selected)
        self.assertEqual(json.loads((scratch / "global.json").read_text()), profile.global_json(selected))
        (scratch / "global.json").unlink()
        (scratch / "global.json").symlink_to(self.source / "global.json")
        with self.assertRaisesRegex(RuntimeError, "symlink temporary SDK pin"):
            profile.prepare_temporary_directory(scratch, self.state, selected)
        self.assertEqual(json.loads((self.source / "global.json").read_text())["sdk"]["version"], "10.0.100")

    def test_unrelated_source_change_preserves_only_parser_build_cache(self):
        workspace = self.prepare()
        cache = self.seed_parser_cache(workspace)
        (cache / "release").symlink_to("swift-syntax.o")
        staged = workspace / "src/Swift.Bindings.Sdk/tools/swift-interface-parser/SwiftInterfaceParser"
        staged.parent.mkdir(parents=True)
        staged.write_text("staged executable")
        (workspace / "bin").mkdir()
        (workspace / "bin/managed.dll").write_text("managed output")
        (self.source / "original.txt").write_text("unrelated change")
        self.prepare()
        self.assertEqual((cache / "swift-syntax.o").read_text(), "compiled dependency")
        self.assertTrue((cache / "release").is_symlink())
        self.assertFalse(staged.exists())
        self.assertFalse((workspace / "bin").exists())
        self.assertEqual(list(self.state.glob("parser-cache-*")), [])

    def test_parser_input_changes_discard_cache(self):
        for name in ("tools/SwiftInterfaceParser/Sources/Parser.swift",
                     "tools/SwiftInterfaceParser/Package.swift", "build/Build.SwiftInterfaceParser.cs"):
            with self.subTest(name=name):
                workspace = self.prepare()
                cache = self.seed_parser_cache(workspace)
                (self.source / name).write_text((self.source / name).read_text() + " change")
                self.prepare()
                self.assertFalse(cache.exists())

    def test_toolchain_change_discards_parser_cache(self):
        workspace = self.prepare()
        cache = self.seed_parser_cache(workspace)
        identity, inventory = self.identity()
        identity["toolchain"] = "b" * 64
        profile.prepare_workspace(self.source, self.state, identity, inventory, [])
        self.assertFalse(cache.exists())

    def test_unverified_source_receipts_cannot_authorize_parser_cache(self):
        for invalid in ("missing", "identity", "files", "malformed", "symlink", "incomplete"):
            with self.subTest(invalid=invalid):
                workspace = self.prepare()
                cache = self.seed_parser_cache(workspace)
                receipt_path = self.state / "source.json"
                receipt = json.loads(receipt_path.read_text())
                if invalid == "missing":
                    receipt_path.unlink()
                elif invalid == "identity":
                    receipt["identity"]["owner"] = "/unowned"
                    profile.write_json(receipt_path, receipt)
                elif invalid == "files":
                    receipt["files"] = []
                    profile.write_json(receipt_path, receipt)
                elif invalid == "malformed":
                    receipt_path.write_text("not json")
                elif invalid == "symlink":
                    outside = self.root / "outside-receipt.json"
                    outside.write_text(receipt_path.read_text())
                    receipt_path.unlink()
                    receipt_path.symlink_to(outside)
                else:
                    receipt["identity"]["incomplete"] = True
                    profile.write_json(workspace / profile.MARKER, receipt["identity"])
                    profile.write_json(receipt_path, receipt)
                (self.source / "original.txt").write_text(invalid)
                self.prepare()
                self.assertFalse(cache.exists())
                if receipt_path.is_symlink():
                    receipt_path.unlink()

    def test_symlink_parser_cache_is_not_followed(self):
        workspace = self.prepare()
        outside = self.root / "outside-cache"
        outside.mkdir()
        (outside / "valuable").write_text("keep")
        cache = workspace / "tools/SwiftInterfaceParser/.build"
        cache.symlink_to(outside, target_is_directory=True)
        (self.source / "original.txt").write_text("unrelated change")
        self.prepare()
        self.assertFalse(cache.exists())
        self.assertEqual((outside / "valuable").read_text(), "keep")

    def test_unowned_workspace_receipt_and_abandoned_holders_are_not_trusted(self):
        workspace = self.prepare()
        cache = self.seed_parser_cache(workspace)
        previous = json.loads((workspace / profile.MARKER).read_text())
        previous["owner"] = "/unowned"
        profile.write_json(workspace / profile.MARKER, previous)
        receipt = json.loads((self.state / "source.json").read_text())
        receipt["identity"] = previous
        profile.write_json(self.state / "source.json", receipt)
        (self.source / "original.txt").write_text("unrelated change")
        with self.assertRaisesRegex(RuntimeError, "unowned"):
            self.prepare()
        self.assertTrue((cache / "swift-syntax.o").exists())
        # A stale holder is never consulted or removed, even when its name looks valid.
        holder = self.state / "parser-cache-abandoned"
        holder.mkdir()
        (holder / ".build").mkdir()
        (holder / ".build/valuable").write_text("keep")
        previous["owner"] = str(self.source)
        profile.write_json(workspace / profile.MARKER, previous)
        self.prepare()
        self.assertFalse(cache.exists())
        self.assertEqual((holder / ".build/valuable").read_text(), "keep")

    def test_failed_refresh_cannot_recover_cache_from_holder(self):
        workspace = self.prepare()
        self.seed_parser_cache(workspace)
        (self.source / "original.txt").write_text("unrelated change")
        identity, inventory = self.identity()
        with patch.object(profile.subprocess, "run", side_effect=RuntimeError("interrupted clone")):
            with self.assertRaisesRegex(RuntimeError, "interrupted clone"):
                profile.prepare_workspace(self.source, self.state, identity, inventory, [])
        self.prepare()
        self.assertFalse((workspace / "tools/SwiftInterfaceParser/.build").exists())
        self.assertEqual(list(self.state.glob("parser-cache-*")), [])

    def test_profile_lock_prevents_concurrent_mutation(self):
        with profile.profile_lock(self.state):
            with self.assertRaisesRegex(RuntimeError, "Another invocation"):
                with profile.profile_lock(self.state):
                    self.fail("Acquired duplicate lock")


if __name__ == "__main__":
    unittest.main(testRunner=unittest.TextTestRunner(stream=sys.stdout, verbosity=2))
