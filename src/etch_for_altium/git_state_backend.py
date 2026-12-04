from __future__ import annotations

"""Local Git backend for canonical provider state with optimistic head locking."""

from pathlib import Path
import os
import subprocess
import tempfile
from typing import Iterable


class StateConflict(RuntimeError): pass


class GitStateBackend:
    def __init__(self, root: Path): self.root=root.resolve()

    def _run(self,*args: str,check: bool=True,env: dict[str,str] | None=None) -> subprocess.CompletedProcess[str]:
        return subprocess.run(["git","-C",str(self.root),*args],text=True,capture_output=True,check=check,env=env)

    def initialize(self) -> str | None:
        self.root.mkdir(parents=True,exist_ok=True)
        if not (self.root/".git").exists():
            self._run("init","--initial-branch=main");self._run("config","user.name","Altium Provider");self._run("config","user.email","altium-provider@localhost")
        ignore=self.root/".gitignore";content="*.lock\n*.tmp\n"
        if not ignore.exists() or ignore.read_text(encoding="utf-8")!=content:ignore.write_text(content,encoding="utf-8")
        return self.head()

    def head(self) -> str | None:
        result=self._run("rev-parse","--verify","HEAD",check=False)
        return result.stdout.strip() if result.returncode==0 else None

    def commit(self, paths: Iterable[Path], *, expected_head: str | None, message: str) -> dict:
        actual=self.head()
        if actual!=expected_head: raise StateConflict(f"provider state head changed: expected {expected_head}, actual {actual}")
        relative=[]
        for supplied in paths:
            path=supplied.resolve()
            try:relative_path=path.relative_to(self.root)
            except ValueError as error:raise ValueError(f"state artifact outside backend: {path}") from error
            if relative_path.parts and relative_path.parts[0]==".git":raise ValueError("provider state cannot stage Git internals")
            relative.append(str(relative_path))
            if not path.is_file():raise FileNotFoundError(path)
        if not relative:raise ValueError("no state artifacts selected")
        selected=sorted(set(relative));git_dir=(self.root/".git").resolve();descriptor,index_name=tempfile.mkstemp(prefix="provider-index-",dir=git_dir);os.close(descriptor);Path(index_name).unlink()
        environment=dict(os.environ);environment["GIT_INDEX_FILE"]=index_name
        try:
            if actual:self._run("read-tree",actual,env=environment)
            else:self._run("read-tree","--empty",env=environment)
            self._run("add","--",*selected,env=environment)
            tree=self._run("write-tree",env=environment).stdout.strip()
            prior_tree=self._run("rev-parse",f"{actual}^{{tree}}",env=environment).stdout.strip() if actual else None
            if tree==prior_tree:return {"status":"unchanged","before_head":actual,"after_head":actual,"paths":selected,"explicit_staging":True,"atomic_compare_and_swap":True}
            arguments=["commit-tree",tree,"-m",message]
            if actual:arguments.extend(["-p",actual])
            commit=self._run(*arguments,env=environment).stdout.strip()
            expected=actual or "0"*40
            updated=self._run("update-ref","refs/heads/main",commit,expected,check=False,env=environment)
            if updated.returncode!=0:raise StateConflict(f"provider state head changed during commit: expected {actual}, actual {self.head()}")
            return {"status":"committed","before_head":actual,"after_head":commit,"paths":selected,"explicit_staging":True,"atomic_compare_and_swap":True}
        finally:
            Path(index_name).unlink(missing_ok=True)
