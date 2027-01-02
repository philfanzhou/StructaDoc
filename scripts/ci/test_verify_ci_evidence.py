#!/usr/bin/env python3
"""verify_ci_evidence.py 的反例与回归测试。

测试只使用临时目录与合成报告，不依赖 Docker、数据库、LibreOffice 或浏览器。
每个反例都先构造一份可以通过的完整证据，再只改坏一个维度，确认校验器精确拒绝。
"""

from __future__ import annotations

import copy
import json
import sys
import tempfile
import unittest
import xml.etree.ElementTree as ET
from collections import Counter
from dataclasses import dataclass
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
import verify_ci_evidence as verifier  # noqa: E402

REPOSITORY = "philfanzhou/StructaDoc"
COMMIT = "a" * 40
STALE_COMMIT = "b" * 40
RUN_ID = "9001"
STALE_RUN_ID = "8999"
RUN_ATTEMPT = "1"
TRX_NS = "http://microsoft.com/schemas/VisualStudio/TeamTest/2010"


@dataclass
class Case:
    base: str
    display: str
    outcome: str
    test_id: str

    @property
    def execution_id(self) -> str:
        return f"exec-{self.test_id}"


def build_trx(cases: list[Case]) -> bytes:
    root = ET.Element(f"{{{TRX_NS}}}TestRun", {"id": "synthetic-run", "name": "synthetic"})
    results = ET.SubElement(root, f"{{{TRX_NS}}}Results")
    definitions = ET.SubElement(root, f"{{{TRX_NS}}}TestDefinitions")
    for case in cases:
        class_name, method_name = case.base.rsplit(".", 1)
        ET.SubElement(
            results,
            f"{{{TRX_NS}}}UnitTestResult",
            {
                "executionId": case.execution_id,
                "testId": case.test_id,
                "testName": case.display,
                "outcome": case.outcome,
            },
        )
        unit_test = ET.SubElement(
            definitions,
            f"{{{TRX_NS}}}UnitTest",
            {"id": case.test_id, "name": case.display},
        )
        ET.SubElement(
            unit_test,
            f"{{{TRX_NS}}}TestMethod",
            {"className": class_name, "name": method_name},
        )
    counts = Counter(case.outcome for case in cases)
    summary = ET.SubElement(root, f"{{{TRX_NS}}}ResultSummary", {"outcome": "Completed"})
    counters = ET.SubElement(
        summary,
        f"{{{TRX_NS}}}Counters",
        {
            "total": str(len(cases)),
            "executed": str(len(cases) - counts["NotExecuted"]),
            "passed": str(counts["Passed"]),
            "failed": str(counts["Failed"]),
            "error": str(counts["Error"]),
            "timeout": str(counts["Timeout"]),
            "aborted": str(counts["Aborted"]),
            "inconclusive": str(counts["Inconclusive"]),
            "notExecuted": str(counts["NotExecuted"]),
        },
    )
    _ = counters
    ET.indent(root)
    return ET.tostring(root, encoding="utf-8", xml_declaration=True)


def build_empty_trx() -> bytes:
    root = ET.Element(f"{{{TRX_NS}}}TestRun", {"id": "empty", "name": "empty"})
    ET.SubElement(root, f"{{{TRX_NS}}}Results")
    ET.SubElement(root, f"{{{TRX_NS}}}TestDefinitions")
    summary = ET.SubElement(root, f"{{{TRX_NS}}}ResultSummary", {"outcome": "Completed"})
    ET.SubElement(
        summary,
        f"{{{TRX_NS}}}Counters",
        {
            "total": "0",
            "executed": "0",
            "passed": "0",
            "failed": "0",
            "error": "0",
            "timeout": "0",
            "aborted": "0",
            "inconclusive": "0",
            "notExecuted": "0",
        },
    )
    return ET.tostring(root, encoding="utf-8", xml_declaration=True)


class EvidenceFixture:
    def __init__(self, root: Path):
        self.root = root
        self.repo = root / "repo"
        self.artifacts = root / "artifacts"
        self.repo.mkdir(parents=True)
        self.artifacts.mkdir(parents=True)
        self._next_id = 0
        self.project_entries: list[tuple[str, str, bool]] = [
            ("tests/StructaDoc.ArchitectureTests/StructaDoc.ArchitectureTests.csproj", "StructaDoc.ArchitectureTests", True),
            ("tests/StructaDoc.DatabaseContractTests/StructaDoc.DatabaseContractTests.csproj", "StructaDoc.DatabaseContractTests", True),
            ("tests/StructaDoc.Host.Tests/StructaDoc.Host.Tests.csproj", "StructaDoc.Host.Tests", True),
            ("tests/StructaDoc.Persistence.Tests/StructaDoc.Persistence.Tests.csproj", "StructaDoc.Persistence.Tests", True),
            ("tests/StructaDoc.Testing/StructaDoc.Testing.csproj", "StructaDoc.Testing", False),
        ]
        self._write_solution_and_projects()

        self.build: dict[str, list[Case]] = {
            "StructaDoc.ArchitectureTests": [
                self.new_case("StructaDoc.ArchitectureTests.ContainerTests.Image_contract"),
            ],
            "StructaDoc.Host.Tests": [
                self.new_case("StructaDoc.Host.Tests.HostTests.Starts"),
                self.new_case(
                    "StructaDoc.Host.Tests.HostTests.Theory",
                    'StructaDoc.Host.Tests.HostTests.Theory(value: "alpha")',
                ),
                self.new_case(
                    "StructaDoc.Host.Tests.HostTests.Theory",
                    'StructaDoc.Host.Tests.HostTests.Theory(value: "beta")',
                ),
            ],
            "StructaDoc.DatabaseContractTests": [
                self.new_case("StructaDoc.DatabaseContractTests.DatabaseTests.SqliteWorks"),
                self.new_case(
                    "StructaDoc.DatabaseContractTests.DatabaseTests.ServerWorks",
                    outcome="NotExecuted",
                ),
            ],
            "StructaDoc.Persistence.Tests": [
                self.new_case("StructaDoc.Persistence.Tests.PersistenceTests.Saves"),
                self.new_case(
                    "StructaDoc.Persistence.Tests.LegacyOfficeTests.ConvertsFixture",
                    outcome="NotExecuted",
                ),
            ],
        }
        self.lo: list[Case] = [
            self.new_case("StructaDoc.Persistence.Tests.PersistenceTests.Saves"),
            self.new_case(
                "StructaDoc.Persistence.Tests.LegacyOfficeTests.ConvertsFixture",
                'StructaDoc.Persistence.Tests.LegacyOfficeTests.ConvertsFixture(fileName: "a.doc")',
            ),
            self.new_case(
                "StructaDoc.Persistence.Tests.LegacyOfficeTests.ConvertsFixture",
                'StructaDoc.Persistence.Tests.LegacyOfficeTests.ConvertsFixture(fileName: "b.xls")',
            ),
        ]
        self.db: list[Case] = [
            self.new_case("StructaDoc.DatabaseContractTests.DatabaseTests.SqliteWorks"),
            self.new_case("StructaDoc.DatabaseContractTests.DatabaseTests.ServerWorks"),
        ]
        self.build_discovery_names: list[str] = [
            case.display for cases in self.build.values() for case in cases
        ]
        self.lo_discovery_names: list[str] = [case.display for case in self.lo]
        self.db_discovery_names: list[str] = [case.display for case in self.db]
        self.manifest_overrides: dict[str, dict[str, str]] = {}
        self.write_all()

    def _write_solution_and_projects(self) -> None:
        lines = ["<Solution>", '  <Folder Name="/tests/">']
        for relative, _, _ in self.project_entries:
            lines.append(f'    <Project Path="{relative}" />')
        lines.extend(["  </Folder>", "</Solution>"])
        (self.repo / "StructaDoc.slnx").write_text("\n".join(lines) + "\n", encoding="utf-8")
        for relative, assembly, is_xunit in self.project_entries:
            project_path = self.repo / relative
            project_path.parent.mkdir(parents=True, exist_ok=True)
            packages = (
                '    <PackageReference Include="xunit.v3" />\n' if is_xunit else ""
            )
            project_path.write_text(
                '<Project Sdk="Microsoft.NET.Sdk">\n'
                "  <PropertyGroup>\n"
                "    <OutputType>Exe</OutputType>\n"
                "  </PropertyGroup>\n"
                "  <ItemGroup>\n"
                f"{packages}"
                "  </ItemGroup>\n"
                "</Project>\n",
                encoding="utf-8",
            )

    def add_test_project(self, assembly: str) -> None:
        relative = f"tests/{assembly}/{assembly}.csproj"
        self.project_entries.append((relative, assembly, True))
        self._write_solution_and_projects()

    def new_case(
        self,
        base: str,
        display: str | None = None,
        outcome: str = "Passed",
        test_id: str | None = None,
    ) -> Case:
        if test_id is None:
            self._next_id += 1
            test_id = f"test-{self._next_id}"
        return Case(base=base, display=display or base, outcome=outcome, test_id=test_id)

    def clone_case(
        self,
        case: Case,
        *,
        outcome: str | None = None,
        display: str | None = None,
        base: str | None = None,
    ) -> Case:
        return Case(
            base=base or case.base,
            display=display or case.display,
            outcome=outcome or case.outcome,
            test_id=case.test_id,
        )

    @property
    def needs_ok(self) -> dict[str, dict[str, str]]:
        return {job: {"result": "success"} for job in verifier.REQUIRED_JOBS}

    @staticmethod
    def discovery_text(names: list[str]) -> str:
        lines = ["Test discovery", ""]
        lines.extend(f"  {name}" for name in names)
        lines.extend(["", f"Discovered {len(names)} tests."])
        return "\n".join(lines) + "\n"

    def write_artifact(
        self,
        artifact_name: str,
        job: str,
        project_cases: dict[str, list[Case]],
        discovery_names: list[str],
    ) -> None:
        directory = self.artifacts / artifact_name
        if directory.exists():
            for entry in directory.iterdir():
                if entry.is_file():
                    entry.unlink()
        directory.mkdir(parents=True, exist_ok=True)
        for project, cases in project_cases.items():
            filename = f"{project}_net10.0_x64.trx"
            (directory / filename).write_bytes(build_trx(cases))
        (directory / verifier.DISCOVERY_FILE).write_text(
            self.discovery_text(discovery_names), encoding="utf-8"
        )
        override = self.manifest_overrides.get(artifact_name, {})
        verifier.record_manifest(
            directory,
            override.get("job", job),
            override.get("repository", REPOSITORY),
            override.get("commit", COMMIT),
            override.get("run_id", RUN_ID),
            override.get("run_attempt", RUN_ATTEMPT),
        )

    def write_all(self) -> None:
        self.write_artifact(
            "unit-test-results",
            "build-and-test",
            self.build,
            self.build_discovery_names,
        )
        self.write_artifact(
            "libreoffice-integration-results",
            "libreoffice-integration",
            {"StructaDoc.Persistence.Tests": self.lo},
            self.lo_discovery_names,
        )
        self.write_artifact(
            "database-contract-results",
            "database-contracts",
            {"StructaDoc.DatabaseContractTests": self.db},
            self.db_discovery_names,
        )

    def refresh_manifest(self, artifact_name: str) -> None:
        job = verifier.ARTIFACT_SPECS[artifact_name]["job"]
        directory = self.artifacts / artifact_name
        override = self.manifest_overrides.get(artifact_name, {})
        verifier.record_manifest(
            directory,
            override.get("job", job),
            override.get("repository", REPOSITORY),
            override.get("commit", COMMIT),
            override.get("run_id", RUN_ID),
            override.get("run_attempt", RUN_ATTEMPT),
        )

    def verify(
        self,
        *,
        needs: dict[str, dict[str, str]] | None = None,
        commit: str = COMMIT,
        run_id: str = RUN_ID,
    ) -> dict:
        return verifier.verify(
            repo_root=self.repo,
            artifacts_root=self.artifacts,
            needs_json=json.dumps(needs if needs is not None else self.needs_ok),
            repository=REPOSITORY,
            commit=commit,
            run_id=run_id,
            run_attempt=RUN_ATTEMPT,
        )


class VerifyEvidenceTests(unittest.TestCase):
    def setUp(self) -> None:
        self._temp = tempfile.TemporaryDirectory(prefix="structadoc-ci-verify-")
        self.fixture = EvidenceFixture(Path(self._temp.name))

    def tearDown(self) -> None:
        self._temp.cleanup()

    def assert_rejected(self, expected: str) -> str:
        with self.assertRaises(verifier.VerificationError) as caught:
            self.fixture.verify()
        message = str(caught.exception)
        self.assertIn(expected, message)
        return message

    def test_valid_complete_evidence_passes(self) -> None:
        report = self.fixture.verify()
        self.assertTrue(report["ok"])
        self.assertEqual(report["required_jobs"], {job: "success" for job in verifier.REQUIRED_JOBS})
        self.assertEqual(report["totals"]["unit_discovered"], 8)
        self.assertEqual(report["totals"]["unit_results"], 8)
        self.assertEqual(report["totals"]["unit_passed"], 6)
        self.assertEqual(report["totals"]["unit_skipped"], 2)
        self.assertEqual(report["totals"]["skipped_covered"], 2)
        self.assertEqual(report["totals"]["skipped_uncovered"], 0)
        self.assertEqual(report["totals"]["expanded_covered_cases"], 3)
        self.assertEqual(report["artifacts"]["libreoffice-integration-results"]["passed"], 3)
        self.assertEqual(report["artifacts"]["database-contract-results"]["passed"], 2)

    def test_rejects_empty_report_file(self) -> None:
        host_trx = self.fixture.artifacts / "unit-test-results" / "StructaDoc.Host.Tests_net10.0_x64.trx"
        host_trx.write_bytes(b"")
        self.fixture.refresh_manifest("unit-test-results")
        self.assert_rejected("测试报告为空")

    def test_rejects_report_without_any_test_execution(self) -> None:
        host_trx = self.fixture.artifacts / "unit-test-results" / "StructaDoc.Host.Tests_net10.0_x64.trx"
        host_trx.write_bytes(build_empty_trx())
        self.fixture.refresh_manifest("unit-test-results")
        self.assert_rejected("未执行任何测试")

    def test_rejects_missing_single_test_result(self) -> None:
        self.fixture.build["StructaDoc.Host.Tests"].pop()
        self.fixture.write_all()
        message = self.assert_rejected("与动态发现清单不一致")
        self.assertIn("缺少 1 条", message)

    def test_rejects_duplicate_test_result(self) -> None:
        host_trx = self.fixture.artifacts / "unit-test-results" / "StructaDoc.Host.Tests_net10.0_x64.trx"
        root = ET.fromstring(host_trx.read_bytes())
        results = root.find(f"{{{TRX_NS}}}Results")
        assert results is not None
        results.append(copy.deepcopy(results[0]))
        ET.register_namespace("", TRX_NS)
        host_trx.write_bytes(ET.tostring(root, encoding="utf-8", xml_declaration=True))
        self.fixture.refresh_manifest("unit-test-results")
        self.assert_rejected("重复测试结果")

    def test_rejects_same_count_different_test_object(self) -> None:
        host = self.fixture.build["StructaDoc.Host.Tests"]
        self.assertEqual(len(host), 3)
        host[0] = self.fixture.new_case("StructaDoc.Host.Tests.HostTests.DifferentTest")
        self.fixture.write_all()
        self.assertEqual(len(host), 3)
        message = self.assert_rejected("与动态发现清单不一致")
        self.assertIn("缺少 1 条", message)
        self.assertIn("多出 1 条", message)

    def test_rejects_missing_shard_report(self) -> None:
        architecture_trx = (
            self.fixture.artifacts
            / "unit-test-results"
            / "StructaDoc.ArchitectureTests_net10.0_x64.trx"
        )
        architecture_trx.unlink()
        self.fixture.refresh_manifest("unit-test-results")
        self.assert_rejected("缺少测试分片报告: StructaDoc.ArchitectureTests")

    def test_rejects_corrupt_xml_report(self) -> None:
        host_trx = self.fixture.artifacts / "unit-test-results" / "StructaDoc.Host.Tests_net10.0_x64.trx"
        host_trx.write_bytes(b"<TestRun><broken")
        self.fixture.refresh_manifest("unit-test-results")
        self.assert_rejected("测试报告损坏")

    def test_rejects_failed_test_outcome(self) -> None:
        host = self.fixture.build["StructaDoc.Host.Tests"]
        host[0] = self.fixture.clone_case(host[0], outcome="Failed")
        self.fixture.write_all()
        self.assert_rejected("存在失败或非通过测试 1 条")

    def test_rejects_unexpected_skip_not_covered_by_specialized_job(self) -> None:
        host = self.fixture.build["StructaDoc.Host.Tests"]
        host[0] = self.fixture.clone_case(host[0], outcome="NotExecuted")
        self.fixture.write_all()
        self.assert_rejected("允许跳过但没有任何专项任务通过证据")

    def test_rejects_skip_in_specialized_report(self) -> None:
        self.fixture.lo[0] = self.fixture.clone_case(self.fixture.lo[0], outcome="NotExecuted")
        self.fixture.write_all()
        self.assert_rejected("专项任务不允许存在跳过测试 1 条")

    def test_rejects_allowed_skip_when_specialized_job_did_not_run_it(self) -> None:
        # 专项任务内部报告完整（清单与 TRX 都少了这条），但普通任务的跳过没有专项通过证据。
        self.fixture.db = [
            case
            for case in self.fixture.db
            if not case.display.endswith(".ServerWorks")
        ]
        self.fixture.db_discovery_names = [
            name
            for name in self.fixture.db_discovery_names
            if not name.endswith(".ServerWorks")
        ]
        self.fixture.write_all()
        message = self.assert_rejected("允许跳过但没有任何专项任务通过证据")
        self.assertIn("ServerWorks", message)

    def test_rejects_allowed_skip_when_specialized_artifact_missing(self) -> None:
        import shutil

        shutil.rmtree(self.fixture.artifacts / "database-contract-results")
        message = self.assert_rejected("缺少测试结果 artifact 目录: database-contract-results")
        self.assertIn("ServerWorks", message)

    def test_rejects_stale_commit_manifest(self) -> None:
        self.fixture.manifest_overrides["unit-test-results"] = {"commit": STALE_COMMIT}
        self.fixture.write_all()
        message = self.assert_rejected("与当前提交不匹配")
        self.assertIn("旧构建产物", message)

    def test_rejects_stale_run_id_manifest(self) -> None:
        self.fixture.manifest_overrides["libreoffice-integration-results"] = {"run_id": STALE_RUN_ID}
        self.fixture.write_all()
        self.assert_rejected("与当前工作流运行不匹配")

    def test_rejects_tampered_report_hash(self) -> None:
        host_trx = self.fixture.artifacts / "unit-test-results" / "StructaDoc.Host.Tests_net10.0_x64.trx"
        data = host_trx.read_bytes().replace(b"HostTests.Starts", b"HostTests.Startz")
        host_trx.write_bytes(data)
        self.assert_rejected("哈希与清单不一致")

    def test_accepts_newly_added_test_without_baseline_change(self) -> None:
        added = self.fixture.new_case("StructaDoc.Host.Tests.HostTests.NewlyAdded")
        self.fixture.build["StructaDoc.Host.Tests"].append(added)
        self.fixture.build_discovery_names.append(added.display)
        self.fixture.write_all()
        report = self.fixture.verify()
        self.assertTrue(report["ok"])
        self.assertEqual(report["totals"]["unit_results"], 9)

    def test_rejects_new_discovered_test_omitted_from_report(self) -> None:
        self.fixture.build_discovery_names.append(
            "StructaDoc.Host.Tests.HostTests.DiscoveredButNotReported"
        )
        self.fixture.write_all()
        message = self.assert_rejected("与动态发现清单不一致")
        self.assertIn("缺少 1 条", message)

    def test_accepts_new_gated_test_covered_by_specialized_job(self) -> None:
        new_base = "StructaDoc.DatabaseContractTests.DatabaseTests.NewGatedContract"
        build_gated = self.fixture.new_case(new_base, outcome="NotExecuted")
        specialized_gated = self.fixture.new_case(new_base)
        self.fixture.build["StructaDoc.DatabaseContractTests"].append(build_gated)
        self.fixture.build_discovery_names.append(build_gated.display)
        self.fixture.db.append(specialized_gated)
        self.fixture.db_discovery_names.append(specialized_gated.display)
        self.fixture.write_all()
        report = self.fixture.verify()
        self.assertTrue(report["ok"])
        self.assertEqual(report["totals"]["skipped_total"], 3)
        self.assertEqual(report["totals"]["skipped_covered"], 3)
        self.assertEqual(report["totals"]["expanded_covered_cases"], 4)

    def test_rejects_new_test_project_shard_omitted(self) -> None:
        self.fixture.add_test_project("StructaDoc.Extra.Tests")
        self.fixture.build_discovery_names.append(
            "StructaDoc.Extra.Tests.ExtraTests.Extra_smoke"
        )
        self.fixture.write_all()
        self.assert_rejected("缺少测试分片报告: StructaDoc.Extra.Tests")

        self.fixture.build["StructaDoc.Extra.Tests"] = [
            self.fixture.new_case("StructaDoc.Extra.Tests.ExtraTests.Extra_smoke")
        ]
        self.fixture.write_all()
        report = self.fixture.verify()
        self.assertTrue(report["ok"])
        self.assertIn("StructaDoc.Extra.Tests", report["artifacts"]["unit-test-results"]["shards"])

    def test_parameterized_tests_not_misjudged_duplicate(self) -> None:
        # 两个参数化用例即使显示名因截断而相同，只要 testId 不同就不是重复执行。
        truncated = (
            'StructaDoc.Host.Tests.HostTests.Theory(value: "same-prefix-..."'
            "···)"
        )
        host = self.fixture.build["StructaDoc.Host.Tests"]
        first = self.fixture.new_case("StructaDoc.Host.Tests.HostTests.Theory", truncated)
        second = self.fixture.new_case("StructaDoc.Host.Tests.HostTests.Theory", truncated)
        host.append(first)
        host.append(second)
        self.fixture.build_discovery_names.append(first.display)
        self.fixture.build_discovery_names.append(second.display)
        self.fixture.write_all()
        report = self.fixture.verify()
        self.assertTrue(report["ok"])
        self.assertEqual(report["totals"]["unit_results"], 10)

    def test_rejects_any_non_success_needed_job(self) -> None:
        needs = self.fixture.needs_ok
        needs["container-and-browser"] = {"result": "failure"}
        with self.assertRaises(verifier.VerificationError) as caught:
            self.fixture.verify(needs=needs)
        self.assertIn("必需任务 container-and-browser 的结果是 failure", str(caught.exception))

    def test_rejects_missing_needed_job(self) -> None:
        needs = self.fixture.needs_ok
        needs.pop("format-check")
        with self.assertRaises(verifier.VerificationError) as caught:
            self.fixture.verify(needs=needs)
        self.assertIn("needs 上下文缺少必需任务: format-check", str(caught.exception))

    def test_rejects_unmanifested_extra_file(self) -> None:
        extra = self.fixture.artifacts / "unit-test-results" / "unexpected.trx"
        extra.write_text("<TestRun />", encoding="utf-8")
        self.assert_rejected("未列入清单的文件")


if __name__ == "__main__":
    unittest.main(verbosity=2)
