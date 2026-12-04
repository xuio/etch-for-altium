@echo off
rem etch MCP server launcher (installed by etch-for-altium-setup): the bundled Python in isolated mode (-I).
"%~dp0..\python\python.exe" -I -m etch_for_altium.mcp_server %*
