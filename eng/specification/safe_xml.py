# Copyright (c) 2026 xregistry-dotnet contributors.
# SPDX-License-Identifier: MIT

from __future__ import annotations

import xml.etree.ElementTree as ET
from xml.parsers import expat


class UnsafeXmlError(ValueError):
    pass


class InvalidXmlError(ValueError):
    pass


def reject_doctype(name: str, system_id: str | None, public_id: str | None,
                   has_internal_subset: int) -> None:
    raise UnsafeXmlError("XML must not declare a DOCTYPE or entity.")


def parse(raw: bytes, *, tree_builder: ET.TreeBuilder | None = None) -> ET.Element:
    try:
        scanner = expat.ParserCreate()
        scanner.StartDoctypeDeclHandler = reject_doctype
        scanner.Parse(raw, True)
        parser = ET.XMLParser(target=tree_builder) if tree_builder is not None else None
        return ET.fromstring(raw, parser=parser)
    except UnsafeXmlError:
        raise
    except (expat.ExpatError, ET.ParseError, LookupError, ValueError) as error:
        raise InvalidXmlError(str(error)) from error
