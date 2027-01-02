#!/usr/bin/env python3
"""StructaDoc CI 测试证据校验器。

只使用 Python 标准库，供 GitHub Actions 的测试任务与 `CI gate` 任务调用：

* `record-manifest`：在测试任务中把当前提交、运行号和报告文件哈希写入 `evidence.json`；
* `verify`：在 `CI gate` 中校验必需任务结果、报告完整性、动态测试清单一致性，
  以及 `build-and-test` 中每条跳过用例是否在专项任务中有真实通过记录。

这里不使用固定测试总数作为基线：每个测试任务用自己的 `--list-tests` 动态清单校验
自己的 TRX，因此新增测试会自动纳入，只修改基线计数无法绕过。
"""

from __future__ import annotations

import argparse
import hashlib
import json
import re
import sys
import xml.etree.ElementTree as ET
from collections import Counter, defaultdict
from dataclasses import dataclass
from pathlib import Path
from typing import Any

TRX_NAMESPACE = {"t": "http://microsoft.com/schemas/VisualStudio/TeamTest/2010"}
MANIFEST_FILE = "evidence.json"
DISCOVERY_FILE = "discovery.txt"
MANIFEST_SCHEMA = 1

REQUIRED_JOBS = (
    "audit-web",
    "build-and-test",
    "format-check",
    "libreoffice-integration",
    "layout-worker",
    "sdk-generation",
    "database-contracts",
    "container-and-browser",
)

# 每个测试结果 artifact 对应的任务与预期 TRX 分片。
# projects=None 表示由解决方案中引用 xunit.v3 的测试项目动态决定。
ARTIFACT_SPECS: dict[str, dict[str, Any]] = {
    "unit-test-results": {
        "job": "build-and-test",
        "projects": None,
        "allow_skips": True,
    },
    "libreoffice-integration-results": {
        "job": "libreoffice-integration",
        "projects": ("StructaDoc.Persistence.Tests",),
        "allow_skips": False,
    },
    "database-contract-results": {
        "job": "database-contracts",
        "projects": ("StructaDoc.DatabaseContractTests",),
        "allow_skips": False,
    },
}


class VerificationError(Exception):
    """测试证据校验失败。"""


@dataclass(frozen=True)
class TestCase:
    artifact: str
    trx_file: str
    project: str
    test_id: str
    execution_id: str
    display_name: str
    class_name: str
    method_name: str
    outcome: str

    @property
    def base_name(self) -> str:
        return f"{self.class_name}.{self.method_name}"

    @property
    def identity(self) -> str:
        return f"{self.class_name}.{self.method_name}"


def _local_name(tag: str) -> str:
    return tag.rsplit("}", 1)[-1]


def _sha256_bytes(data: bytes) -> str:
    return hashlib.sha256(data).hexdigest()


def discover_test_projects(repo_root: Path) -> list[str]:
    """从解决方案与项目文件动态找出所有 xunit.v3 测试程序集名。"""
    solution = repo_root / "StructaDoc.slnx"
    if not solution.is_file():
        raise VerificationError(f"缺少解决方案文件: {solution}")
    try:
        tree = ET.parse(solution)
    except ET.ParseError as exc:
        raise VerificationError(f"解决方案文件无法解析: {solution}: {exc}") from exc

    projects: list[str] = []
    for element in tree.getroot().iter():
        if _local_name(element.tag) != "Project":
            continue
        relative = element.attrib.get("Path", "").strip()
        if not relative.lower().endswith(".csproj"):
            continue
        project_path = repo_root / relative.replace("\\", "/")
        if not project_path.is_file():
            raise VerificationError(f"解决方案引用的项目不存在: {relative}")
        text = project_path.read_text(encoding="utf-8-sig")
        if not re.search(r'PackageReference\s+Include="xunit\.v3"', text):
            continue
        match = re.search(r"<AssemblyName>\s*([^<\s]+)\s*</AssemblyName>", text)
        name = match.group(1) if match else project_path.stem
        if name in projects:
            raise VerificationError(f"测试项目程序集名重复: {name}")
        projects.append(name)

    if not projects:
        raise VerificationError("解决方案中没有找到引用 xunit.v3 的测试项目")
    return sorted(projects)


def parse_discovery(path: Path) -> Counter[str]:
    """解析 `dotnet test --list-tests` 输出中的 StructaDoc 测试全名。"""
    if not path.is_file():
        raise VerificationError(f"缺少测试发现清单: {path.name}")
    raw = path.read_bytes()
    if not raw:
        raise VerificationError(f"测试发现清单为空: {path.name}")
    try:
        text = raw.decode("utf-8-sig")
    except UnicodeDecodeError as exc:
        raise VerificationError(f"测试发现清单不是有效 UTF-8: {path.name}") from exc

    names: list[str] = []
    for line in text.splitlines():
        if re.match(r"^  StructaDoc\.\S", line):
            names.append(line[2:].strip())
    if not names:
        raise VerificationError(f"测试发现清单中没有任何测试: {path.name}")
    return Counter(names)


def parse_trx(path: Path, artifact: str, project: str) -> list[TestCase]:
    """解析一个 TRX 文件并验证内部结构、定义/结果对应关系与计数器。"""
    if not path.is_file():
        raise VerificationError(f"缺少测试报告: {path.name}")
    raw = path.read_bytes()
    if not raw:
        raise VerificationError(f"测试报告为空: {path.name}")
    try:
        root = ET.fromstring(raw)
    except ET.ParseError as exc:
        raise VerificationError(f"测试报告损坏，无法解析 XML: {path.name}: {exc}") from exc
    if _local_name(root.tag) != "TestRun":
        raise VerificationError(f"测试报告根节点不是 TestRun: {path.name}")

    definitions: dict[str, tuple[str, str]] = {}
    for unit_test in root.findall(".//t:UnitTest", TRX_NAMESPACE):
        test_id = unit_test.attrib.get("id", "").strip()
        method = unit_test.find("t:TestMethod", TRX_NAMESPACE)
        if not test_id or method is None:
            raise VerificationError(f"测试报告定义不完整: {path.name}")
        class_name = method.attrib.get("className", "").strip()
        method_name = method.attrib.get("name", "").strip()
        if not class_name or not method_name:
            raise VerificationError(f"测试报告缺少 TestMethod 类名或方法名: {path.name}")
        if test_id in definitions:
            raise VerificationError(f"测试报告存在重复测试定义 id: {path.name}: {test_id}")
        definitions[test_id] = (class_name, method_name)

    result_elements = root.findall(".//t:UnitTestResult", TRX_NAMESPACE)
    if not result_elements:
        raise VerificationError(f"测试报告未执行任何测试（无 UnitTestResult）: {path.name}")
    if not definitions:
        raise VerificationError(f"测试报告缺少测试定义（无 UnitTest）: {path.name}")

    cases: list[TestCase] = []
    seen_test_ids: set[str] = set()
    seen_execution_ids: set[str] = set()
    for element in result_elements:
        test_id = element.attrib.get("testId", "").strip()
        execution_id = element.attrib.get("executionId", "").strip() or test_id
        display_name = element.attrib.get("testName", "").strip()
        outcome = element.attrib.get("outcome", "").strip()
        if not test_id or not display_name or not outcome:
            raise VerificationError(f"测试结果条目缺少 testId/testName/outcome: {path.name}")
        if test_id not in definitions:
            raise VerificationError(
                f"测试结果引用了不存在的测试定义 id: {path.name}: {test_id} ({display_name})"
            )
        if test_id in seen_test_ids:
            raise VerificationError(f"测试报告存在重复测试结果: {path.name}: {display_name} ({test_id})")
        if execution_id in seen_execution_ids:
            raise VerificationError(f"测试报告存在重复执行 id: {path.name}: {execution_id}")
        seen_test_ids.add(test_id)
        seen_execution_ids.add(execution_id)
        class_name, method_name = definitions[test_id]
        cases.append(
            TestCase(
                artifact=artifact,
                trx_file=path.name,
                project=project,
                test_id=test_id,
                execution_id=execution_id,
                display_name=display_name,
                class_name=class_name,
                method_name=method_name,
                outcome=outcome,
            )
        )

    if set(definitions) != seen_test_ids:
        missing = sorted(set(definitions) - seen_test_ids)
        raise VerificationError(
            f"测试定义与测试结果数量不一致: {path.name}: 缺失结果的 testId {missing[:5]}"
        )

    counters = root.find(".//t:Counters", TRX_NAMESPACE)
    if counters is None:
        raise VerificationError(f"测试报告缺少 Counters 汇总: {path.name}")
    outcome_counts = Counter(case.outcome for case in cases)
    expected_counters = {
        "total": len(cases),
        "executed": len(cases) - outcome_counts.get("NotExecuted", 0),
        "passed": outcome_counts.get("Passed", 0),
        "failed": outcome_counts.get("Failed", 0),
        "error": outcome_counts.get("Error", 0),
        "timeout": outcome_counts.get("Timeout", 0),
        "aborted": outcome_counts.get("Aborted", 0),
        "inconclusive": outcome_counts.get("Inconclusive", 0),
        "notExecuted": outcome_counts.get("NotExecuted", 0),
    }
    for required_key in ("total", "executed", "passed", "failed", "notExecuted"):
        if required_key not in counters.attrib:
            raise VerificationError(
                f"测试报告 Counters 缺少字段 {required_key}: {path.name}"
            )
    for key, expected in expected_counters.items():
        if key not in counters.attrib:
            continue
        try:
            actual = int(counters.attrib[key])
        except ValueError as exc:
            raise VerificationError(
                f"测试报告 Counters.{key} 不是整数: {path.name}: {counters.attrib[key]}"
            ) from exc
        if actual != expected:
            raise VerificationError(
                f"测试报告 Counters.{key}={actual} 与明细统计 {expected} 不一致: {path.name}"
            )

    return cases


def expected_shards(directory: Path, projects: list[str] | tuple[str, ...]) -> dict[str, Path]:
    """每个测试项目必须有且只有一个 TRX 分片。"""
    trx_files = sorted(
        (
            path
            for path in directory.iterdir()
            if path.is_file() and path.name.lower().endswith(".trx")
        ),
        key=lambda path: path.name,
    )
    assigned: dict[str, Path] = {}
    for project in projects:
        matches = [
            path
            for path in trx_files
            if path.name == f"{project}.trx"
            or (path.name.startswith(f"{project}_") and path.name.lower().endswith(".trx"))
        ]
        if not matches:
            raise VerificationError(
                f"缺少测试分片报告: {project}（预期 {project}_*.trx）"
            )
        if len(matches) > 1:
            raise VerificationError(
                f"测试分片报告重复: {project}: {[path.name for path in matches]}"
            )
        assigned[project] = matches[0]

    unexpected = [path.name for path in trx_files if path not in set(assigned.values())]
    if unexpected:
        raise VerificationError(f"存在未预期的测试分片报告: {unexpected}")
    return assigned


def record_manifest(
    directory: Path,
    job: str,
    repository: str,
    commit: str,
    run_id: str,
    run_attempt: str,
) -> Path:
    """记录当前 artifact 目录的提交来源与文件哈希。"""
    if not job or not repository or not commit or not run_id or not run_attempt:
        raise VerificationError("record-manifest 的 job/repository/commit/run-id/run-attempt 均不能为空")
    directory.mkdir(parents=True, exist_ok=True)
    files: dict[str, dict[str, Any]] = {}
    for path in sorted(directory.iterdir(), key=lambda item: item.name):
        if path.name == MANIFEST_FILE:
            continue
        if not path.is_file():
            raise VerificationError(f"测试证据目录中存在非文件条目: {path.name}")
        data = path.read_bytes()
        files[path.name] = {"bytes": len(data), "sha256": _sha256_bytes(data)}
    if not files:
        raise VerificationError(f"测试证据目录为空，无法记录清单: {directory}")

    manifest = {
        "schema": MANIFEST_SCHEMA,
        "job": job,
        "repository": repository,
        "commit": commit,
        "run_id": str(run_id),
        "run_attempt": str(run_attempt),
        "files": files,
    }
    manifest_path = directory / MANIFEST_FILE
    manifest_path.write_text(
        json.dumps(manifest, ensure_ascii=False, indent=2, sort_keys=True) + "\n",
        encoding="utf-8",
        newline="\n",
    )
    return manifest_path


def _load_and_verify_manifest(
    directory: Path,
    spec: dict[str, Any],
    repository: str,
    commit: str,
    run_id: str,
    run_attempt: str,
) -> dict[str, Any]:
    manifest_path = directory / MANIFEST_FILE
    if not manifest_path.is_file():
        raise VerificationError(f"缺少测试证据清单: {manifest_path.name}")
    raw = manifest_path.read_bytes()
    if not raw:
        raise VerificationError(f"测试证据清单为空: {manifest_path.name}")
    try:
        manifest = json.loads(raw.decode("utf-8"))
    except (UnicodeDecodeError, json.JSONDecodeError) as exc:
        raise VerificationError(f"测试证据清单损坏: {manifest_path.name}: {exc}") from exc
    if not isinstance(manifest, dict):
        raise VerificationError("测试证据清单格式错误：根节点不是对象")
    if manifest.get("schema") != MANIFEST_SCHEMA:
        raise VerificationError(
            f"测试证据清单版本不匹配: schema={manifest.get('schema')!r}，预期 {MANIFEST_SCHEMA}"
        )
    if manifest.get("job") != spec["job"]:
        raise VerificationError(
            f"测试证据清单 job 不匹配: {manifest.get('job')!r}，预期 {spec['job']!r}"
        )
    if str(manifest.get("repository", "")).lower() != repository.lower():
        raise VerificationError(
            f"测试证据来自其他仓库: {manifest.get('repository')!r}，预期 {repository!r}"
        )
    if str(manifest.get("commit", "")).lower() != commit.lower():
        raise VerificationError(
            f"测试证据与当前提交不匹配（疑似旧构建产物）: "
            f"manifest={manifest.get('commit')!r}，当前={commit!r}"
        )
    if str(manifest.get("run_id", "")) != str(run_id):
        raise VerificationError(
            f"测试证据与当前工作流运行不匹配（疑似旧运行产物）: "
            f"manifest={manifest.get('run_id')!r}，当前={run_id!r}"
        )
    manifest_attempt = str(manifest.get("run_attempt", "")).strip()
    if not manifest_attempt.isdigit() or int(manifest_attempt) < 1:
        raise VerificationError(f"测试证据清单 run_attempt 无效: {manifest_attempt!r}")
    if str(run_attempt).isdigit() and int(manifest_attempt) > int(run_attempt):
        raise VerificationError(
            f"测试证据清单 run_attempt 晚于当前运行: {manifest_attempt} > {run_attempt}"
        )

    files = manifest.get("files")
    if not isinstance(files, dict) or not files:
        raise VerificationError("测试证据清单缺少 files 列表")
    actual_entries = {
        path.name: path
        for path in directory.iterdir()
        if path.name != MANIFEST_FILE
    }
    for name in actual_entries:
        if Path(name).name != name or name in ("", ".", ".."):
            raise VerificationError(f"测试证据文件名非法: {name!r}")
    unexpected = sorted(set(actual_entries) - set(files))
    missing = sorted(set(files) - set(actual_entries))
    if missing:
        raise VerificationError(f"证据清单中的文件缺失: {missing}")
    if unexpected:
        raise VerificationError(f"测试证据目录中存在未列入清单的文件: {unexpected}")
    for name, expected in files.items():
        if not isinstance(expected, dict):
            raise VerificationError(f"证据清单文件条目不完整: {name}")
        path = actual_entries[name]
        if not path.is_file():
            raise VerificationError(f"测试证据条目不是普通文件: {name}")
        data = path.read_bytes()
        if expected.get("bytes") != len(data):
            raise VerificationError(
                f"测试证据文件大小与清单不一致: {name}: {len(data)} != {expected.get('bytes')}"
            )
        digest = _sha256_bytes(data)
        if expected.get("sha256") != digest:
            raise VerificationError(f"测试证据文件哈希与清单不一致（文件被改写）: {name}")
    return manifest


def verify_artifact(
    artifact_name: str,
    directory: Path,
    projects: list[str],
    spec: dict[str, Any],
    repository: str,
    commit: str,
    run_id: str,
    run_attempt: str,
) -> dict[str, Any]:
    if not directory.is_dir():
        raise VerificationError(f"缺少测试结果 artifact 目录: {artifact_name}")
    manifest = _load_and_verify_manifest(
        directory, spec, repository, commit, run_id, run_attempt
    )
    if DISCOVERY_FILE not in manifest["files"]:
        raise VerificationError(f"artifact 清单缺少 {DISCOVERY_FILE}: {artifact_name}")

    expected_projects = list(spec["projects"]) if spec["projects"] else list(projects)
    shards = expected_shards(directory, expected_projects)
    discovery = parse_discovery(directory / DISCOVERY_FILE)

    cases: list[TestCase] = []
    for project in expected_projects:
        cases.extend(parse_trx(shards[project], artifact_name, project))

    if not cases:
        raise VerificationError(f"artifact 中没有任何测试结果: {artifact_name}")

    passed = [case for case in cases if case.outcome == "Passed"]
    skipped = [case for case in cases if case.outcome == "NotExecuted"]
    failed = [case for case in cases if case.outcome not in ("Passed", "NotExecuted")]
    if failed:
        details = ", ".join(
            f"{case.display_name}({case.outcome})" for case in failed[:5]
        )
        raise VerificationError(
            f"artifact 存在失败或非通过测试 {len(failed)} 条: {artifact_name}: {details}"
        )
    if skipped and not spec["allow_skips"]:
        details = ", ".join(case.display_name for case in skipped[:5])
        raise VerificationError(
            f"专项任务不允许存在跳过测试 {len(skipped)} 条: {artifact_name}: {details}"
        )
    if not passed:
        raise VerificationError(f"artifact 没有实际执行的通过测试: {artifact_name}")

    result_names = Counter(case.display_name for case in cases)
    if result_names != discovery:
        missing = discovery - result_names
        extra = result_names - discovery
        missing_count = sum(missing.values())
        extra_count = sum(extra.values())
        details = []
        if missing:
            details.append(
                f"缺少 {missing_count} 条（例如 {list(missing)[:3]}）"
            )
        if extra:
            details.append(
                f"多出 {extra_count} 条（例如 {list(extra)[:3]}）"
            )
        raise VerificationError(
            f"测试结果与动态发现清单不一致: {artifact_name}: " + "；".join(details)
        )

    summary = {
        "job": spec["job"],
        "status": "passed",
        "manifest_commit": manifest.get("commit"),
        "manifest_run_id": manifest.get("run_id"),
        "manifest_run_attempt": manifest.get("run_attempt"),
        "shards": {project: shards[project].name for project in expected_projects},
        "discovered": sum(discovery.values()),
        "results": len(cases),
        "passed": len(passed),
        "skipped": len(skipped),
        "failed": len(failed),
    }
    return {"summary": summary, "cases": cases, "discovery": discovery}


def _verify_needs(needs_json: str) -> tuple[dict[str, str], list[str]]:
    errors: list[str] = []
    try:
        needs = json.loads(needs_json)
    except json.JSONDecodeError as exc:
        return {}, [f"needs 上下文不是有效 JSON: {exc}"]
    if not isinstance(needs, dict):
        return {}, ["needs 上下文不是 JSON 对象"]

    results: dict[str, str] = {}
    for job in REQUIRED_JOBS:
        entry = needs.get(job)
        if not isinstance(entry, dict):
            errors.append(f"needs 上下文缺少必需任务: {job}")
            continue
        result = str(entry.get("result", ""))
        results[job] = result
        if result != "success":
            errors.append(f"必需任务 {job} 的结果是 {result or '<empty>'}，不是 success")
    for job, entry in needs.items():
        if job in REQUIRED_JOBS:
            continue
        if not isinstance(entry, dict):
            errors.append(f"needs 上下文条目格式错误: {job}")
            continue
        result = str(entry.get("result", ""))
        results[job] = result
        if result != "success":
            errors.append(f"依赖任务 {job} 的结果是 {result or '<empty>'}，不是 success")
    return results, errors


def _cover_skips(
    build_cases: list[TestCase], specialized_cases: list[TestCase]
) -> tuple[list[dict[str, Any]], list[str]]:
    passed_by_base: dict[str, list[TestCase]] = defaultdict(list)
    passed_by_full: dict[tuple[str, str], list[TestCase]] = defaultdict(list)
    for case in specialized_cases:
        if case.outcome != "Passed":
            continue
        passed_by_base[case.base_name].append(case)
        passed_by_full[(case.base_name, case.display_name)].append(case)

    coverage: list[dict[str, Any]] = []
    errors: list[str] = []
    for skip in (case for case in build_cases if case.outcome == "NotExecuted"):
        display = skip.display_name
        base = skip.base_name
        parameterized = display != base and "(" in display
        if parameterized:
            matches = passed_by_full.get((base, display), [])
        else:
            matches = passed_by_base.get(base, [])

        if not matches:
            errors.append(
                "允许跳过但没有任何专项任务通过证据: "
                f"class={skip.class_name} test={skip.display_name}"
            )
            continue

        artifacts = sorted({case.artifact for case in matches})
        jobs = sorted({ARTIFACT_SPECS[artifact]["job"] for artifact in artifacts})
        coverage.append(
            {
                "class": skip.class_name,
                "base_name": base,
                "display_name": display,
                "parameterized": parameterized,
                "matched_artifacts": artifacts,
                "matched_jobs": jobs,
                "matched_cases": [case.display_name for case in matches],
                "matched_count": len(matches),
            }
        )
    return coverage, errors


def verify(
    repo_root: Path,
    artifacts_root: Path,
    needs_json: str,
    repository: str,
    commit: str,
    run_id: str,
    run_attempt: str,
    report_path: Path | None = None,
) -> dict[str, Any]:
    """执行完整 CI gate 校验，失败时写入报告并抛出 VerificationError。"""
    errors: list[str] = []
    needs_results, needs_errors = _verify_needs(needs_json)
    errors.extend(needs_errors)

    projects: list[str] = []
    try:
        projects = discover_test_projects(repo_root)
    except VerificationError as exc:
        errors.append(str(exc))

    artifact_reports: dict[str, Any] = {}
    loaded_cases: dict[str, list[TestCase]] = {}
    if projects:
        for artifact_name, spec in ARTIFACT_SPECS.items():
            try:
                verified = verify_artifact(
                    artifact_name,
                    artifacts_root / artifact_name,
                    projects,
                    spec,
                    repository=repository,
                    commit=commit,
                    run_id=run_id,
                    run_attempt=run_attempt,
                )
                artifact_reports[artifact_name] = verified["summary"]
                loaded_cases[artifact_name] = verified["cases"]
            except VerificationError as exc:
                artifact_reports[artifact_name] = {
                    "job": spec["job"],
                    "status": "failed",
                    "error": str(exc),
                }
                errors.append(f"{artifact_name}: {exc}")

    coverage: list[dict[str, Any]] = []
    build_cases = loaded_cases.get("unit-test-results")
    specialized_cases: list[TestCase] = []
    for artifact_name, cases in loaded_cases.items():
        if ARTIFACT_SPECS[artifact_name]["allow_skips"]:
            continue
        specialized_cases.extend(cases)
    if build_cases is not None:
        coverage, coverage_errors = _cover_skips(build_cases, specialized_cases)
        errors.extend(coverage_errors)

    build_skips = (
        [case for case in build_cases if case.outcome == "NotExecuted"]
        if build_cases is not None
        else []
    )
    covered_skips = len(coverage)
    unit_summary = artifact_reports.get("unit-test-results", {})
    report: dict[str, Any] = {
        "ok": not errors,
        "repository": repository,
        "commit": commit,
        "run_id": str(run_id),
        "run_attempt": str(run_attempt),
        "required_jobs": needs_results,
        "projects": projects,
        "artifacts": artifact_reports,
        "skipped_coverage": coverage,
        "totals": {
            "unit_discovered": unit_summary.get("discovered", 0),
            "unit_results": unit_summary.get("results", 0),
            "unit_passed": unit_summary.get("passed", 0),
            "unit_skipped": len(build_skips) if build_cases is not None else unit_summary.get("skipped", 0),
            "unit_failed": unit_summary.get("failed", 0),
            "skipped_total": len(build_skips) if build_cases is not None else unit_summary.get("skipped", 0),
            "skipped_covered": covered_skips,
            "skipped_uncovered": max(0, len(build_skips) - covered_skips) if build_cases is not None else 0,
            "expanded_covered_cases": sum(item["matched_count"] for item in coverage),
        },
        "errors": errors,
    }

    if report_path is not None:
        report_path.parent.mkdir(parents=True, exist_ok=True)
        report_path.write_text(
            json.dumps(report, ensure_ascii=False, indent=2, sort_keys=True) + "\n",
            encoding="utf-8",
            newline="\n",
        )

    if errors:
        raise VerificationError("\n".join(errors))
    return report


def format_summary(report: dict[str, Any]) -> str:
    lines = [
        "CI gate 校验通过",
        f"  仓库: {report['repository']}",
        f"  提交: {report['commit']}",
        f"  运行: {report['run_id']} (attempt {report['run_attempt']})",
        f"  必需任务: {len(report['required_jobs'])}/{len(REQUIRED_JOBS)} success",
    ]
    for artifact_name in ARTIFACT_SPECS:
        summary = report["artifacts"][artifact_name]
        lines.append(
            f"  {artifact_name}: 分片 {len(summary['shards'])}, "
            f"发现 {summary['discovered']}, 结果 {summary['results']}, "
            f"通过 {summary['passed']}, 跳过 {summary['skipped']}, 失败 {summary['failed']}"
        )
    totals = report["totals"]
    lines.append(
        f"  跳过覆盖: {totals['skipped_covered']}/{totals['skipped_total']} "
        f"有专项通过证据（展开覆盖 {totals['expanded_covered_cases']} 条）"
    )
    return "\n".join(lines)


def _build_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(description=__doc__)
    subparsers = parser.add_subparsers(dest="command", required=True)

    record = subparsers.add_parser("record-manifest", help="记录测试证据目录的来源与文件哈希")
    record.add_argument("--directory", required=True, type=Path)
    record.add_argument("--job", required=True)
    record.add_argument("--repository", required=True)
    record.add_argument("--commit", required=True)
    record.add_argument("--run-id", required=True)
    record.add_argument("--run-attempt", required=True)

    check = subparsers.add_parser("verify", help="校验 CI gate 必需任务与测试证据")
    check.add_argument("--repo-root", default=Path("."), type=Path)
    check.add_argument("--artifacts-root", required=True, type=Path)
    check.add_argument("--needs-json", required=True)
    check.add_argument("--repository", required=True)
    check.add_argument("--commit", required=True)
    check.add_argument("--run-id", required=True)
    check.add_argument("--run-attempt", default="1")
    check.add_argument("--report", type=Path)

    return parser


def main(argv: list[str] | None = None) -> int:
    parser = _build_parser()
    args = parser.parse_args(argv)
    try:
        if args.command == "record-manifest":
            path = record_manifest(
                args.directory,
                args.job,
                args.repository,
                args.commit,
                args.run_id,
                args.run_attempt,
            )
            print(f"已记录测试证据清单: {path}")
            return 0
        if args.command == "verify":
            report = verify(
                repo_root=args.repo_root,
                artifacts_root=args.artifacts_root,
                needs_json=args.needs_json,
                repository=args.repository,
                commit=args.commit,
                run_id=args.run_id,
                run_attempt=args.run_attempt,
                report_path=args.report,
            )
            print(format_summary(report))
            return 0
    except VerificationError as exc:
        print("CI gate 校验失败:", file=sys.stderr)
        for line in str(exc).splitlines():
            print(f"  - {line}", file=sys.stderr)
        return 1
    return 2


if __name__ == "__main__":
    raise SystemExit(main())
