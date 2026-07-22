"""Load and validate extracted pull.json files against the C# contract schema."""

from __future__ import annotations

import json
from functools import cache
from pathlib import Path

import jsonschema

_SCHEMA_PATH = Path(__file__).parent / "schema" / "pull.schema.json"


class PullValidationError(ValueError):
    """A pull.json file failed schema validation or could not be parsed."""


@cache
def _validator() -> jsonschema.Validator:
    schema = json.loads(_SCHEMA_PATH.read_text())
    cls = jsonschema.validators.validator_for(schema)
    cls.check_schema(schema)
    return cls(schema)


def load_pull(path: Path) -> dict:
    """Parse and validate one extracted pull; raises PullValidationError with context."""
    try:
        pull = json.loads(path.read_text())
    except (OSError, json.JSONDecodeError) as e:
        raise PullValidationError(f"{path.name}: unreadable pull json: {e}") from e

    errors = sorted(_validator().iter_errors(pull), key=lambda e: e.json_path)
    if errors:
        first = errors[0]
        raise PullValidationError(
            f"{path.name}: {first.json_path}: {first.message} ({len(errors)} total errors)"
        )
    return pull
