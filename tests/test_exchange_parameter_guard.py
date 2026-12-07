"""pcb.import / pcb.export check command_parameters (no FileName, OutputFile or other path parameter) before anything
else: before a document is opened, a folder is created or the exporter command is looked up. It used to run after
the command lookup, so on a host without a headless STEP exporter the guard was never reached."""
from __future__ import annotations

from pathlib import Path

import pytest

ROOT = Path(__file__).resolve().parents[1]
SOURCE = ROOT / "native/managed-plugin/src/Etch.Plugin/PcbExchangeActions.cs"
GUARD = "ValidateCommandParameters(parameters);"


def _method(text: str, signature: str) -> str:
    start = text.index(signature)
    end = min(position for position in (text.find("\n    internal static ", start + len(signature)),
                                        text.find("\n    private static ", start + len(signature)), len(text))
              if position >= 0)
    return text[start:end]


@pytest.mark.parametrize("signature, later", [
    ("internal static object Import(IClient client, JsonElement parameters)",
     ["Path(parameters, \"path\")", "Hash(boardPath)", "OpenDocument(", "Backup(boardPath)", "ResolveImportCommand(",
      "NativeDxfImport.Apply("]),
    ("internal static object Export(IClient client, JsonElement parameters)",
     ["Path(parameters, \"path\")", "Directory.CreateDirectory(", "OpenDocument(", "ResolveCommand("]),
])
def test_the_path_guard_runs_before_any_lookup(signature, later):
    body = _method(SOURCE.read_text(encoding="utf-8"), signature)
    assert GUARD in body                                                    # old: only inside Parameters()
    guard = body.index(GUARD)
    for step in later:
        assert guard < body.index(step), step


def test_the_guard_refuses_path_parameters_and_delimiters():
    text = SOURCE.read_text(encoding="utf-8")
    guard = text[text.index("private static void ValidateCommandParameters("):text.index("private static string Parameters(")]
    assert "OutputFolderCore.IsPathProcessParameter(pair.Name)" in guard and "COMMAND_PARAMETER_PATH_FORBIDDEN" in guard
    assert "PROCESS_PARAMETER_DELIMITER_FORBIDDEN" in guard
