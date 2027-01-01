"""Executable examples for the incremental profile; not a provider."""

import importlib.util
import json
from pathlib import Path

import pytest
from rfc3986_validator import validate_rfc3986

from workingdrafts.models.wot.tests.resolution.check_vectors import increment_numeric

ROOT = Path(__file__).resolve().parents[4]
WOT = ROOT / "workingdrafts" / "models" / "wot"
LINE_A = "urn:example:line:A"
LINE_B = "urn:example:line:B"
ABSENT = object()


def test_incremental_model_does_not_inherit_semver_compatibility_policy():
    spec = importlib.util.spec_from_file_location(
        "schema_generator", ROOT / "tools" / "schema-generator.py"
    )
    generator = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(generator)
    path = WOT / "model-incremental.json"
    model = generator.resolve_imports(str(path.parent), json.loads(path.read_bytes()))
    for plural, collection in [
        ("thingmodelgroups", "thingmodels"),
        ("thingdescriptiongroups", "thingdescriptions"),
    ]:
        resource = model["groups"][plural]["resources"][collection]
        assert resource["versionmode"] == "manual"
        assert not resource["singleversionroot"]
        assert "compatibility" not in resource.get("metaattributes", {})
        line = resource["attributes"]["compatibilityline"]
        assert "immutable" not in line
        assert line["type"] == "uriabsolute"
        assert resource["attributes"]["wotid"]["matchversions"]
    assert model["attributes"]["wotversionprofile"]["enum"] == ["incremental"]


def valid_line(line):
    match = validate_rfc3986(line, rule="URI") if isinstance(line, str) else None
    return match is not None and match.end() == len(line) and "#" not in line


def select(history, line, floor, sticky=None):
    if line is ABSENT:
        return "compatibility-required"
    if not valid_line(line):
        return "invalid-line"
    candidates = [sticky] if sticky is not None else history
    numeric = lambda value: (len(value), value)
    return max(
        (
            revision
            for revision in candidates
            if history[revision] == line
            and (floor is None or numeric(revision) >= numeric(floor))
        ),
        key=numeric,
        default="unsatisfied",
    )


@pytest.mark.parametrize(
    "line,floor,sticky,expected",
    [
        (LINE_A, "42", None, "44"),
        (LINE_A, "42", "43", "unsatisfied"),
        (LINE_A, "45", None, "unsatisfied"),
        (ABSENT, "42", None, "compatibility-required"),
        (None, "42", None, "invalid-line"),
        ("A", "42", None, "invalid-line"),
        ("urn:example:line:a", "42", None, "unsatisfied"),
    ],
)
def test_compatibility_line_examples(line, floor, sticky, expected):
    assert select({"42": LINE_A, "43": LINE_B, "44": LINE_A, "45": None},
                  line, floor, sticky) == expected


def test_numeric_order_and_counter_do_not_sort_lexically():
    assert select({"9": LINE_A, "10": LINE_A}, LINE_A, "9") == "10"
    assert increment_numeric("99") == "100"
