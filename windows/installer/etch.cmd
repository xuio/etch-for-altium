@echo off
rem etch launcher (installed by etch-for-altium-setup): the bundled Python in isolated mode (-I), so no
rem PYTHONPATH, user site-packages or current folder is imported.
"%~dp0..\python\python.exe" -I -m etch_for_altium.etch_cli %*
