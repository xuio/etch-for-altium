# Production golden fixture

The managed multi-board tests copy their source projects into independent
local-NTFS workspaces, then run native authoring, assembly, connectivity,
inspection and compile gates. The committed fixture contains no copied product
schematic and does not pretend that small ASCII `.PrjPcb` files used by unit
tests are native acceptance evidence.

The workflow is deliberately fail-closed: until native SchDoc extraction and
the requested writer families have zero completeness blockers, the final
receipt says `passed=false` even if both seed projects compile.
