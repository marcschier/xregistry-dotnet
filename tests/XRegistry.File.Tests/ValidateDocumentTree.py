# Copyright (c) 2026 xregistry-dotnet contributors.
# SPDX-License-Identifier: MIT

"""Validate the test publication's records and indexes against local draft schemas."""

import json
import sys
from pathlib import Path

from jsonschema import Draft202012Validator, FormatChecker
from referencing import Registry, Resource


def main(root):
    folder = Path(__file__).parent / "Oracle" / "workingdrafts" / "bindings" / "schemas"
    schemas = {
        name: json.loads((folder / f"document-{name}.schema.json").read_bytes())
        for name in ("index", "record")
    }
    registry = Registry().with_resources(
        (schema["$id"], Resource.from_contents(schema)) for schema in schemas.values()
    )
    validators = {
        name: Draft202012Validator(schema, registry=registry, format_checker=FormatChecker())
        for name, schema in schemas.items()
    }
    invalid = []
    for path in [root / "registry.json", *root.glob("records/*.json"), *root.glob("indexes/*.json")]:
        validator = validators["index" if path.parent.name == "indexes" else "record"]
        if not validator.is_valid(json.loads(path.read_bytes())):
            invalid.append(path.relative_to(root).as_posix())
    print(json.dumps(sorted(invalid)))


if __name__ == "__main__":
    main(Path(sys.argv[1]))
