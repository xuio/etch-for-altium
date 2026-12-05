"""A client may set its own host_work_root (any folder the host's path guard allows, e.g. C:\\Etch\\work\\proj) and the
client then asks for large result files under <that root>\\_results\\. The host grants those the job-result download
limit (2 GiB) like its own <work root>\\_results\; every other path keeps 256 MiB. `etch clean` lists the result
folders of such a nested work root as result slots too."""
from __future__ import annotations

from pathlib import Path

from providerdata_cli import run_json

ROOT = Path(__file__).resolve().parents[1]
HOST = ROOT / "native/managed-plugin/src/Etch.Plugin/ManagedHttpHost.cs"
CONFIG = ROOT / "native/managed-plugin/src/Etch.Plugin/ServerConfig.cs"
WORK = ROOT / "native/managed-plugin/src/Etch.Plugin/WorkActions.cs"
MIB = 1024 * 1024
ACCEPTED = ["C:\\Etch", "C:\\Etch\\work"]


def test_result_files_under_a_client_work_root_get_the_job_result_limit():
    big = [
        "C:\\Etch\\work\\proj\\_results\\aba303842d4e\\design.annotation_swap.inspect.json",   # custom host_work_root
        "C:\\Etch\\work\\_results\\job-1\\result.json",                                       # the host's own root
        "c:\\etch\\OTHER\\_Results\\k\\r.json",                                               # any root inside C:\Etch
        "C:\\Etch\\_results\\k\\r.json",                                                      # the allowed root itself
    ]
    small = [
        "C:\\Etch\\work\\proj\\_export\\k\\design-state.json",
        "C:\\Etch\\work\\proj\\_results",
        "C:\\Etch\\work\\proj\\_results\\",
        "C:\\Etch\\work\\proj\\_results\\..\\big.bin",
        "C:\\Etch\\work\\proj\\_resultsx\\k\\r.json",
        "C:\\Etch\\work\\proj\\big.bin",
        "D:\\other\\_results\\k\\r.json",                                                     # outside every root
        "C:\\Etchx\\_results\\k\\r.json",
    ]
    cases = [{"path": path, "roots": ACCEPTED} for path in big + small] + [{"path": big[0], "roots": []}]
    assert run_json("artifact-download-limit", cases) == [2048 * MIB] * len(big) + [256 * MIB] * (len(small) + 1)


def test_host_download_route_uses_the_roots_its_path_guard_accepts():
    text = HOST.read_text(encoding="utf-8")
    body = text[text.index("private static async Task WriteArtifact("):text.index("private static async Task ReceiveArtifact(")]
    assert "ArtifactDownloadLimitCore.MaximumFor(Path.GetFullPath(path), ServerConfig.Load().ResultFileRoots)" in body
    roots = CONFIG.read_text(encoding="utf-8")
    roots = roots[roots.index("internal IEnumerable<string> ResultFileRoots"):]
    assert roots.splitlines()[0].count("AllowedRoots") == 1 and "DailyWorkRoots" in roots.splitlines()[0]


def test_clean_lists_result_folders_of_a_nested_client_work_root():
    text = WORK.read_text(encoding="utf-8")
    slots = text[text.index("private static IEnumerable<string> Slots("):text.index("private static bool IsLocalSlot(")]
    assert "ArtifactDownloadLimitCore.IsResultSlot(slot, ResultWorkRoot(slot)) && !IsLink(slot)" in slots
    assert "nested.Any(folder => Under(directory, folder))" in slots      # never listed again as a repo slot
    remove = text[text.index("internal static object Remove("):text.index("private static IEnumerable<string> Slots(")]
    assert remove.index("ArtifactDownloadLimitCore.IsResultSlot(path, ResultWorkRoot(path))") < remove.index("Directory.Delete(path, true)")
