"""`etch model preview` writes its renders under a root the host instance allows.

The default instance keeps C:\\Etch\\canaries\\model-preview; a named instance (work root
C:\\Etch\\instances\\<id>\\work) only allows paths under its own work root, so the previews go to
<work>\\canaries\\model-preview there (live: par5 refused C:\\Etch\\canaries\\... with PATH_NOT_ALLOWED).
"""
from types import SimpleNamespace

from etch_for_altium import etch_daily, etch_model


def test_default_instance_keeps_the_shared_preview_root():
    settings = SimpleNamespace(host_work_root=etch_daily.DEFAULT_HOST_WORK_ROOT)
    assert etch_model.preview_root(settings) == r"C:\Etch\canaries\model-preview"


def test_named_instance_previews_under_its_own_work_root():
    settings = SimpleNamespace(host_work_root=r"C:\Etch\instances\par5\work")
    assert etch_model.preview_root(settings) == r"C:\Etch\instances\par5\work\canaries\model-preview"


def test_trailing_separator_and_case_do_not_change_the_choice():
    assert etch_model.preview_root(SimpleNamespace(host_work_root="c:\\etch\\work\\")) == etch_model.PREVIEW_ROOT
    assert etch_model.preview_root(SimpleNamespace(host_work_root="D:\\w\\")) == r"D:\w\canaries\model-preview"


def test_missing_settings_keep_the_shared_preview_root():
    assert etch_model.preview_root(None) == etch_model.PREVIEW_ROOT
