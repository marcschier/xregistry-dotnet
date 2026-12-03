# Copyright (c) 2026 xregistry-dotnet contributors.
# SPDX-License-Identifier: MIT

"""Contract tests for the CRDT-aligned release pipeline: a tag-triggered GitHub
Packages publish job in packages.yml, and a workflow_dispatch nuget.yml that
promotes an already-published version from GitHub Packages to nuget.org.
These are offline text/structure checks; they do not execute the workflows or
contact GitHub, GitHub Packages or nuget.org."""

from __future__ import annotations

import json
from pathlib import Path
import re
import unittest


ROOT = Path(__file__).resolve().parents[2]
WORKFLOWS = ROOT / ".github" / "workflows"
PINNED_ACTIONS = {
    "actions/checkout": "3d3c42e5aac5ba805825da76410c181273ba90b1",
    "actions/setup-python": "6d4fd22b20465ccc0f7354476588e8df7c9ca0e0",
    "actions/setup-dotnet": "0f4a354dd5547a28c70b7853dbd95d5b67886e73",
    "actions/upload-artifact": "cf430e030ddbb5b0abf93d22962f4752f3646cd9",
    "NuGet/login": "8d196754b4036150537f80ac539e15c2f1028841",
}


def job_text(workflow: str, job: str) -> str:
    text = (WORKFLOWS / workflow).read_text(encoding="utf-8")
    match = re.search(rf"(?m)^  {re.escape(job)}:\n((?:    .*\n|\n)+)", text)
    assert match is not None, f"Job {job!r} not found in {workflow}"
    return match.group(1)


class PinnedActionTests(unittest.TestCase):
    def test_every_action_reference_in_release_workflows_is_an_immutable_pinned_commit(self) -> None:
        for name in ("packages.yml", "nuget.yml"):
            text = (WORKFLOWS / name).read_text(encoding="utf-8")
            actions = re.findall(r"uses: ([^@\s]+)@([^\s]+)", text)
            self.assertGreater(len(actions), 0)
            for action, pinned in actions:
                with self.subTest(workflow=name, action=action):
                    self.assertRegex(pinned, r"^[0-9a-f]{40}$")
                    self.assertIn(action, PINNED_ACTIONS)
                    self.assertEqual(pinned, PINNED_ACTIONS[action])


class PackagesWorkflowTests(unittest.TestCase):
    def setUp(self) -> None:
        self.text = (WORKFLOWS / "packages.yml").read_text(encoding="utf-8")

    def test_packages_job_runs_on_push_pr_and_tags_but_has_no_publish_authority(self) -> None:
        self.assertIn("tags: ['v*']", self.text)
        job = job_text("packages.yml", "packages")
        self.assertIn("eng/package_build.py", job)
        for forbidden in (
            "id-token: write", "packages: write", "contents: write", "secrets.",
            "NuGet/login", "dotnet nuget push",
        ):
            self.assertNotIn(forbidden, job)

    def test_publish_github_job_only_fires_on_tag_push_after_packages_succeeds(self) -> None:
        job = job_text("packages.yml", "publish-github")
        self.assertIn("needs: packages", job)
        self.assertIn("startsWith(github.ref, 'refs/tags/v')", job)
        self.assertIn("packages: write", job)
        self.assertNotIn("id-token: write", job)
        self.assertNotIn("environment:", job)

    def test_publish_github_job_qualifies_and_pushes_only_nupkg_with_skip_duplicate(self) -> None:
        job = job_text("packages.yml", "publish-github")
        self.assertIn("python eng/check_packages.py --release", job)
        self.assertIn("python eng/specification/manage.py release", job)
        self.assertIn('dotnet nuget push "artifacts/publish/*.nupkg"', job)
        self.assertIn("https://nuget.pkg.github.com/marcschier/index.json", job)
        self.assertIn("--api-key ${{ secrets.GITHUB_TOKEN }}", job)
        self.assertIn("--skip-duplicate", job)
        self.assertNotIn(".snupkg", job)
        self.assertNotIn("release.py", job)

    def test_no_custom_python_release_orchestrator_remains(self) -> None:
        self.assertNotIn("release.py", self.text)
        self.assertFalse((ROOT / "eng" / "release").exists())
        self.assertFalse((WORKFLOWS / "release.yml").exists())


class ReleaseInventoryConsistencyTests(unittest.TestCase):
    def test_publishing_and_promotion_account_for_the_package_inventory(self) -> None:
        manifest = json.loads((ROOT / "eng" / "packages.json").read_text(encoding="utf-8"))
        self.assert_inventory_matches_workflows(
            manifest["packages"],
            job_text("packages.yml", "publish-github"),
            job_text("nuget.yml", "publish"),
        )

    def assert_inventory_matches_workflows(
        self, packages: list[dict[str, str]], github_job: str, nuget_job: str
    ) -> None:
        projects = {package["project"].replace("\\", "/"): package["id"] for package in packages}
        inventory_ids = {package["id"] for package in packages}
        self.assertEqual(
            len({path.casefold() for path in projects}),
            len(packages),
            "Inventory project paths must be unique.",
        )
        self.assertEqual(
            len({package_id.casefold() for package_id in inventory_ids}),
            len(packages),
            "Inventory package IDs must be unique.",
        )

        packed_paths = re.findall(r"(?m)^[ \t]*dotnet[ \t]+pack[ \t]+([^ \t\r\n]+)", github_job)
        self.assertGreater(len(packed_paths), 0, "Publishing must pack at least one project.")
        self.assertEqual(
            len(packed_paths), len(set(packed_paths)), "Publishing project paths must be unique."
        )
        self.assertLessEqual(
            set(packed_paths), set(projects), "Publishing projects must be in the inventory."
        )
        published_ids = {projects[path] for path in packed_paths}

        loops = re.findall(r"(?m)^[ \t]*for[ \t]+id[ \t]+in[ \t]+([^;\r\n]+);[ \t]*do[ \t]*$", nuget_job)
        self.assertEqual(len(loops), 1, "Promotion must have exactly one package loop.")
        promoted_ids = loops[0].split()
        self.assertEqual(
            len(promoted_ids),
            len({package_id.casefold() for package_id in promoted_ids}),
            "Promoted package IDs must be unique.",
        )
        self.assertEqual(
            {package_id.casefold() for package_id in published_ids},
            {package_id.casefold() for package_id in promoted_ids},
            "Publishing and promotion package IDs must match.",
        )
        guards = re.findall(
            r'(?m)^[ \t]*if[ \t]+\[[ \t]*"\$count"[ \t]+-ne[ \t]+([0-9]+)[ \t]*\];[ \t]*then[ \t]*$',
            nuget_job,
        )
        self.assertEqual(len(guards), 1, "Promotion must have exactly one package-count guard.")
        self.assertEqual(
            int(guards[0]), len(promoted_ids), "Promotion count must match the package loop."
        )

        # Their release scope is unresolved; publishing either remains allowed.
        unresolved_ids = {"XRegistry.Bindings.OpcUa", "XRegistry.Bindings.OpcUa.Server"}
        self.assertLessEqual(
            inventory_ids - published_ids,
            unresolved_ids,
            "New package omissions require a publishing-scope decision.",
        )

    @staticmethod
    def inventory_fixture() -> list[dict[str, str]]:
        return [
            {"id": "XRegistry", "project": r"src\XRegistry\XRegistry.csproj"},
            {
                "id": "XRegistry.Bindings.OpcUa",
                "project": r"src\XRegistry.Bindings.OpcUa\XRegistry.Bindings.OpcUa.csproj",
            },
            {
                "id": "XRegistry.Bindings.OpcUa.Server",
                "project": r"src\XRegistry.Bindings.OpcUa.Server\XRegistry.Bindings.OpcUa.Server.csproj",
            },
        ]

    @staticmethod
    def workflow_fixture(packages: list[dict[str, str]]) -> tuple[str, str]:
        paths = [package["project"].replace("\\", "/") for package in packages]
        github_job = "\n".join(f"dotnet pack {path} -c Release" for path in paths)
        package_ids = " ".join(package["id"] for package in packages)
        nuget_job = (
            f"for id in {package_ids}; do\n"
            "  :\n"
            "done\n"
            f'if [ "$count" -ne {len(packages)} ]; then\n'
            "  exit 1\n"
            "fi\n"
        )
        return github_job, nuget_job

    def test_inventory_allows_each_classified_optional_package_combination(self) -> None:
        inventory = self.inventory_fixture()
        for selected in ([0], [0, 1], [0, 2], [0, 1, 2]):
            with self.subTest(selected=selected):
                github_job, nuget_job = self.workflow_fixture([inventory[index] for index in selected])
                self.assert_inventory_matches_workflows(inventory, github_job, nuget_job)

    def test_inventory_accepts_promotion_id_case_variants(self) -> None:
        inventory = self.inventory_fixture()
        github_job, _ = self.workflow_fixture(inventory[:2])
        _, nuget_job = self.workflow_fixture([
            dict(inventory[0], id="XREGISTRY"),
            dict(inventory[1], id="xregistry.bindings.opcua"),
        ])

        self.assert_inventory_matches_workflows(inventory, github_job, nuget_job)

    def test_inventory_rejects_an_unclassified_package_omission(self) -> None:
        inventory = self.inventory_fixture()
        inventory.append({"id": "XRegistry.Future", "project": r"src\XRegistry.Future\XRegistry.Future.csproj"})
        github_job, nuget_job = self.workflow_fixture(inventory[:1])

        with self.assertRaisesRegex(AssertionError, "New package omissions"):
            self.assert_inventory_matches_workflows(inventory, github_job, nuget_job)

    def test_inventory_rejects_duplicate_projects_and_package_ids(self) -> None:
        inventory = self.inventory_fixture()
        github_job, nuget_job = self.workflow_fixture(inventory[:1])
        duplicates = (
            ({"id": "XRegistry.Other", "project": "SRC/XREGISTRY/XREGISTRY.CSPROJ"}, "project paths"),
            ({"id": "xregistry", "project": r"src\Other\Other.csproj"}, "package IDs"),
        )

        for duplicate, message in duplicates:
            with self.subTest(duplicate=duplicate), self.assertRaisesRegex(AssertionError, message):
                self.assert_inventory_matches_workflows(inventory + [duplicate], github_job, nuget_job)

    def test_inventory_rejects_empty_duplicate_and_unknown_pack_commands(self) -> None:
        inventory = self.inventory_fixture()
        github_job, nuget_job = self.workflow_fixture(inventory[:1])
        invalid_jobs = (
            ("", "at least one project"),
            ("# " + github_job, "at least one project"),
            (github_job + "\n" + github_job, "project paths must be unique"),
            (github_job + "\ndotnet pack src/Unknown/Unknown.csproj", "must be in the inventory"),
        )

        for invalid_job, message in invalid_jobs:
            with self.subTest(message=message), self.assertRaisesRegex(AssertionError, message):
                self.assert_inventory_matches_workflows(inventory, invalid_job, nuget_job)

    def test_inventory_rejects_invalid_promotion_loops_and_id_sets(self) -> None:
        inventory = self.inventory_fixture()
        github_job, nuget_job = self.workflow_fixture(inventory[:1])
        loop = "for id in XRegistry; do"
        invalid_jobs = (
            (nuget_job.replace(loop, "for package in XRegistry; do"), "exactly one package loop"),
            (nuget_job + "\n" + nuget_job, "exactly one package loop"),
            (nuget_job.replace(loop, "for id in XRegistry xregistry; do"), "IDs must be unique"),
            (nuget_job.replace(loop, "for id in XRegistry.Other; do"), "package IDs must match"),
        )

        for invalid_job, message in invalid_jobs:
            with self.subTest(message=message), self.assertRaisesRegex(AssertionError, message):
                self.assert_inventory_matches_workflows(inventory, github_job, invalid_job)

    def test_inventory_rejects_missing_duplicate_and_incorrect_count_guards(self) -> None:
        inventory = self.inventory_fixture()
        github_job, nuget_job = self.workflow_fixture(inventory[:1])
        guard = 'if [ "$count" -ne 1 ]; then'
        invalid_jobs = (
            (nuget_job.replace(guard, 'if [ "$count" -eq 1 ]; then'), "exactly one package-count guard"),
            (nuget_job.replace(guard, "# " + guard), "exactly one package-count guard"),
            (nuget_job + "\n" + guard, "exactly one package-count guard"),
            (nuget_job.replace(guard, 'if [ "$count" -ne 2 ]; then'), "count must match"),
        )

        for invalid_job, message in invalid_jobs:
            with self.subTest(message=message), self.assertRaisesRegex(AssertionError, message):
                self.assert_inventory_matches_workflows(inventory, github_job, invalid_job)


class NuGetWorkflowTests(unittest.TestCase):
    def setUp(self) -> None:
        self.text = (WORKFLOWS / "nuget.yml").read_text(encoding="utf-8")

    def test_dispatch_only_with_optional_blank_default_version(self) -> None:
        self.assertNotIn("pull_request", self.text)
        self.assertNotIn("push:", self.text)
        self.assertRegex(self.text, r"workflow_dispatch:\s+inputs:\s+version:")
        self.assertIn("required: false", self.text)
        self.assertIn("default: ''", self.text)

    def test_publish_job_uses_the_release_environment_and_minimal_oidc_permissions(self) -> None:
        job = job_text("nuget.yml", "publish")
        self.assertIn("environment: release", job)
        self.assertIn("id-token: write", job)
        self.assertIn("packages: read", job)
        self.assertNotIn("packages: write", job)
        self.assertNotIn("contents: write", job)

    def test_downloads_configured_packages_from_github_packages_then_promotes_to_nuget_org(self) -> None:
        job = job_text("nuget.yml", "publish")
        self.assertIn("nuget.pkg.github.com/marcschier/index.json", job)
        self.assertIn("uses: NuGet/login@", job)
        self.assertIn("user: ${{ vars.NUGET_USER }}", job)
        self.assertIn('dotnet nuget push "./download/*.nupkg"', job)
        self.assertIn("--api-key ${{ steps.login.outputs.NUGET_API_KEY }}", job)
        self.assertIn("https://api.nuget.org/v3/index.json", job)
        self.assertIn("--skip-duplicate", job)
        self.assertIn('ver=$(curl -fsSL -H "$auth" "$base/xregistry/index.json" | jq -r \'.versions | last\')', job)
        self.assertIn('curl -fsSL -H "$auth" "$base/$lower/$ver/$lower.$ver.nupkg"', job)
        self.assertIn("Invalid package version", job)

    def test_verifies_nuget_user_is_resolved_before_login_to_surface_misconfiguration_early(
        self,
    ) -> None:
        # A NUGET_USER mismatch (e.g. an environment-scoped variable silently
        # shadowing the repository-level one) previously only surfaced as an
        # opaque 401 from nuget.org. Guard against regressing that: the
        # workflow must fail fast with a clear message and print the resolved
        # (non-secret) value before the login step ever runs.
        job = job_text("nuget.yml", "publish")
        verify_index = job.index("Verify NUGET_USER")
        login_index = job.index("NuGet login (OIDC trusted publishing)")
        self.assertLess(verify_index, login_index)
        verify_step = job[verify_index:login_index]
        self.assertIn("NUGET_USER: ${{ vars.NUGET_USER }}", verify_step)
        self.assertNotIn('if [ -z "${{ vars.NUGET_USER }}" ]', verify_step)
        self.assertNotIn('echo "Resolved NUGET_USER: ${{ vars.NUGET_USER }}"', verify_step)
        self.assertIn("vars.NUGET_USER is empty", job)
        self.assertIn("Resolved NUGET_USER", job)

    def test_no_custom_python_release_orchestrator_remains(self) -> None:
        self.assertNotIn("release.py", self.text)
        self.assertNotIn("python", self.text)
        self.assertNotIn("secrets.NUGET", self.text)


if __name__ == "__main__":
    unittest.main()
