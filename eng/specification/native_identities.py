#!/usr/bin/env python3
# Copyright (c) 2026 xregistry-dotnet contributors.
# SPDX-License-Identifier: MIT

from __future__ import annotations

from collections import defaultdict
from typing import Any

from . import manage, native_receipt


MAX_METHOD_GROUPS = 250_000
MAX_INDEX_CHARACTERS = 32 * 1024 * 1024
MAX_TEST_IDS = 100_000
MAX_CANDIDATES_PER_ID = 16
MAX_REPORT_ESTIMATE = 32 * 1024 * 1024


def require(condition: bool, message: str) -> None:
    if not condition:
        raise ValueError(message)


def map_observed_test_ids(ledger: Any, inventories: list[dict[str, Any]], *,
                          discovered_only: tuple[tuple[str, str, str], ...] = ()) -> list[dict[str, Any]]:
    require(isinstance(ledger, dict) and isinstance(ledger.get("requirements"), list),
            "The requirement ledger is invalid.")
    test_ids: set[str] = set()
    for row in ledger["requirements"]:
        require(isinstance(row, dict), "A requirement is not an object.")
        manage.validate_review(row)
        for test_id in row["implementation"]["testIds"]:
            test_ids.add(test_id)
            require(len(test_ids) <= MAX_TEST_IDS, "The observed test-ID limit was exceeded.")

    identities: set[tuple[str, str, str]] = set()
    groups: list[dict[str, Any]] = []
    name_characters = 0

    def add_group(project: str, class_name: str, method_name: str, passed_cases: int) -> None:
        nonlocal name_characters
        identity = (project, class_name, method_name)
        require(identity not in identities, "The observed method inventory contains a duplicate group.")
        identities.add(identity)
        require(len(identities) <= MAX_METHOD_GROUPS, "The observed method-group limit was exceeded.")
        name_characters += len(project) + len(class_name) + len(method_name)
        require(name_characters <= MAX_INDEX_CHARACTERS, "The observed method-name limit was exceeded.")
        groups.append({
            "project": project,
            "className": class_name,
            "methodName": method_name,
            "passedCases": passed_cases,
        })

    for inventory in inventories:
        require(isinstance(inventory, dict), "A method inventory is not an object.")
        project = inventory.get("project")
        observed = inventory.get("methodGroups")
        require(isinstance(project, str) and bool(project.strip()) and isinstance(observed, list),
                "A method inventory has an invalid project or method-group list.")
        for group in observed:
            require(isinstance(group, dict) and set(group) == {"className", "methodName", "passedCases"},
                    "A method group has invalid fields.")
            class_name = group["className"]
            method_name = group["methodName"]
            passed_cases = group["passedCases"]
            require(isinstance(class_name, str) and bool(class_name.strip())
                    and isinstance(method_name, str) and bool(method_name.strip())
                    and type(passed_cases) is int and 0 < passed_cases <= native_receipt.MAX_TRX_BYTES,
                    "A method group has an invalid identity or case count.")
            add_group(project, class_name, method_name, passed_cases)

    for project, class_name, method_name in discovered_only:
        add_group(project, class_name, method_name, 0)

    groups.sort(key=lambda group: (group["project"], group["className"], group["methodName"]))
    by_method: dict[str, list[dict[str, Any]]] = defaultdict(list)
    by_short_class: dict[tuple[str, str], list[dict[str, Any]]] = defaultdict(list)
    by_full_class: dict[tuple[str, str], list[dict[str, Any]]] = defaultdict(list)
    for group in groups:
        class_name, method_name = group["className"], group["methodName"]
        by_method[method_name].append(group)
        by_short_class[(class_name.rsplit(".", 1)[-1], method_name)].append(group)
        by_full_class[(class_name, method_name)].append(group)

    result: list[dict[str, Any]] = []
    estimate = 0
    for test_id in sorted(test_ids):
        class_name, separator, method_name = test_id.rpartition(".")
        if not separator:
            matches = by_method.get(test_id, [])
        elif "." in class_name:
            matches = by_full_class.get((class_name, method_name), [])
        else:
            matches = by_short_class.get((class_name, method_name), [])
        candidates = matches[:MAX_CANDIDATES_PER_ID]
        discovery_only_count = sum(group["passedCases"] == 0 for group in matches) if discovered_only else 0
        estimate += 256 + 12 * len(test_id)
        for group in candidates:
            estimate += 256 + 12 * sum(len(group[key]) for key in ("project", "className", "methodName"))
        require(estimate <= MAX_REPORT_ESTIMATE, "The observed test-ID report limit was exceeded.")
        result.append({
            "testId": test_id,
            "observedGroupCount": len(matches) - discovery_only_count,
            "candidateGroups": candidates,
            "candidatesTruncated": len(candidates) != len(matches),
            **({"discoveredOnlyGroupCount": discovery_only_count} if discovery_only_count else {}),
        })
    return result


def test_id_resolution(observation: dict[str, Any]) -> tuple[str, str | None]:
    observed = observation["observedGroupCount"]
    discovered_only = observation.get("discoveredOnlyGroupCount", 0)
    if observed + discovered_only > 1:
        return "ambiguous", None
    if not observed and not discovered_only:
        return "not-observed", None
    group = observation["candidateGroups"][0]
    signatures = group.get("discoveredSignatures")
    if signatures is None:
        return "unchecked", None
    if signatures != 1:
        return "ambiguous", None
    return ("matched" if observed else "platform-excluded"), group["singleDiscoveredSignatureSha256"]


def requirement_diagnostics(rows: list[dict[str, Any]], mapped: list[dict[str, Any]]) -> list[dict[str, Any]]:
    by_id = {entry["testId"]: entry for entry in mapped}
    result = []
    for row in rows:
        if row["review"]["status"] == "informative":
            continue
        test_ids = row["implementation"]["testIds"]
        missing, ambiguous, unchecked = [], [], []
        for test_id in test_ids:
            status, _ = test_id_resolution(by_id[test_id])
            if status in ("not-observed", "platform-excluded"):
                missing.append(test_id)
            elif status == "ambiguous":
                ambiguous.append(test_id)
            elif status == "unchecked":
                unchecked.append(test_id)
        result.append({
            "requirementId": row["id"],
            "mappedTestIds": len(test_ids),
            "withoutObservedGroups": missing,
            "ambiguousTestIds": ambiguous,
            "withoutCheckedSignatures": unchecked,
        })
    return result
