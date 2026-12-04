"""Convert an `etch render` output directory of PNGs into W_H_name.bgrx frames for the smoke test.

    python3 png_to_bgrx.py ./etch-render/example /tmp/frames && dotnet run -- /tmp/frames
"""
import sys
from pathlib import Path

from PIL import Image

source, target = Path(sys.argv[1]), Path(sys.argv[2])
target.mkdir(parents=True, exist_ok=True)
for png in sorted(source.glob("*.png")):
    image = Image.open(png).convert("RGB")
    red, green, blue = image.split()
    frame = Image.merge("RGBA", (blue, green, red, Image.new("L", image.size, 255))).tobytes()
    (target / f"{image.width}_{image.height}_{png.stem}.bgrx").write_bytes(frame)
